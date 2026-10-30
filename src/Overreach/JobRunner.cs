using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Overreach;

public enum JobState { Running, Exited, Canceled, TimedOut, Failed }

/// <summary>
/// Broker for background processes (agent CLIs and installs). The app owns every process; callers
/// (the remote AI, via MCP tools) start, inspect, and cancel jobs indirectly through this registry.
/// Output is captured and bounded. A job is tagged with the connection that started it, so a
/// connection can only see and cancel its own jobs; the GUI kill switch can stop any job.
/// </summary>
public sealed class JobRunner(AppStore store)
{
    public sealed class Job
    {
        public required string Id { get; init; }
        public required string ConnectionId { get; init; }
        public required string Label { get; init; }
        public JobState State { get; set; } = JobState.Running;
        public int? ExitCode { get; set; }
        public DateTimeOffset StartedUtc { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? EndedUtc { get; set; }
        internal readonly StringBuilder Output = new();
        internal readonly object Sync = new();
        internal Process? Process;
        internal CancellationTokenSource? Timeout;
        // Completes the instant the process ends (or is killed) — this is what await_job waits on.
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly ConcurrentDictionary<string, Job> jobs = new();
    private const int MaxOutputChars = 200_000;

    public int RunningCount => jobs.Values.Count(j => j.State == JobState.Running);

    /// <summary>Start a background PowerShell command. The task text, if any, is passed out-of-band
    /// in the OVERREACH_PROMPT environment variable so it never touches the command line.</summary>
    public Job Start(string connectionId, string label, string psCommand, string? promptEnv,
        string workingDirectory, int timeoutSeconds, int maxConcurrent)
    {
        if (RunningCount >= maxConcurrent)
            throw new InvalidOperationException($"Too many jobs running (limit {maxConcurrent}). Wait for one to finish or cancel it.");

        var job = new Job { Id = Guid.NewGuid().ToString("N")[..12], ConnectionId = connectionId, Label = label };
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = workingDirectory
        };
        foreach (var a in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", psCommand }) psi.ArgumentList.Add(a);
        if (promptEnv != null) psi.Environment["OVERREACH_PROMPT"] = promptEnv;

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        job.Process = process;
        void Append(string? s)
        {
            if (s == null) return;
            lock (job.Sync) { if (job.Output.Length < MaxOutputChars) job.Output.Append(s).Append('\n'); }
        }
        process.OutputDataReceived += (_, e) => Append(e.Data);
        process.ErrorDataReceived += (_, e) => Append(e.Data);
        process.Exited += (_, _) =>
        {
            lock (job.Sync)
            {
                if (job.State == JobState.Running) { job.State = JobState.Exited; try { job.ExitCode = process.ExitCode; } catch { } }
                job.EndedUtc = DateTimeOffset.UtcNow;
            }
            job.Timeout?.Dispose();
            store.Audit(connectionId, $"job {job.Id} {job.State.ToString().ToLowerInvariant()} ({label})");
            job.Completion.TrySetResult();
        };

        jobs[job.Id] = job;
        try { if (!process.Start()) throw new InvalidOperationException("Could not start process."); }
        catch { jobs.TryRemove(job.Id, out _); throw; }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        job.Timeout = cts;
        cts.Token.Register(() =>
        {
            lock (job.Sync) { if (job.State != JobState.Running) return; job.State = JobState.TimedOut; }
            Kill(job);
        });
        store.Audit(connectionId, $"job {job.Id} started: {label}");
        return job;
    }

    public Job? Get(string connectionId, string id) =>
        jobs.TryGetValue(id, out var j) && j.ConnectionId == connectionId ? j : null;

    public IEnumerable<Job> List(string connectionId) =>
        jobs.Values.Where(j => j.ConnectionId == connectionId).OrderByDescending(j => j.StartedUtc);

    public IEnumerable<Job> All() => jobs.Values.OrderByDescending(j => j.StartedUtc);

    /// <summary>Cancel a job the given connection owns. Returns false if it does not exist.</summary>
    public bool Cancel(string connectionId, string id)
    {
        var job = Get(connectionId, id);
        if (job == null) return false;
        MarkCanceledAndKill(job);
        return true;
    }

    /// <summary>GUI kill switch — stops any job regardless of owner.</summary>
    public bool KillAny(string id)
    {
        if (!jobs.TryGetValue(id, out var job)) return false;
        MarkCanceledAndKill(job);
        return true;
    }

    private void MarkCanceledAndKill(Job job)
    {
        lock (job.Sync) { if (job.State == JobState.Running) job.State = JobState.Canceled; }
        Kill(job);
    }

    private static void Kill(Job job)
    {
        try { if (job.Process is { HasExited: false } p) p.Kill(entireProcessTree: true); } catch { /* already gone */ }
        job.EndedUtc ??= DateTimeOffset.UtcNow;
        job.Completion.TrySetResult();
    }

    public int OutputLength(Job job) { lock (job.Sync) return job.Output.Length; }

    public string Output(Job job, int fromOffset = 0)
    {
        lock (job.Sync)
        {
            string s = job.Output.ToString();
            return fromOffset > 0 && fromOffset <= s.Length ? s[fromOffset..] : s;
        }
    }
}
