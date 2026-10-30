using System.ComponentModel;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace Overreach;

[McpServerToolType]
public sealed class AgentTools(AgentSettings settings, PathGuard paths, AuditLog audit, JobRunner jobs)
{
    private bool JobsAllowed => settings.EnableAgents || settings.EnableInstall;
    private string JobReport(JobRunner.Job job, bool includeOutput = true) => Json(new
    {
        jobId = job.Id, label = job.Label, state = job.State.ToString(),
        done = job.State != JobState.Running, exitCode = job.ExitCode,
        startedUtc = job.StartedUtc, endedUtc = job.EndedUtc,
        nextOffset = jobs.OutputLength(job),
        output = includeOutput ? jobs.Output(job) : null
    });

    private sealed record ProcessEntry(string name, int pid, long workingSetBytes);
    private static string Json(object value) => JsonSerializer.Serialize(value, AgentSettings.JsonOptions);
    private static string Failure(Exception ex) => $"ERROR: {ex.GetType().Name}: {ex.Message}";
    private static int Limit(int count, int fallback = 100) => count <= 0 ? fallback : Math.Min(count, 500);

    [McpServerTool(Name = "allowed_locations", ReadOnly = true), Description("Lists the filesystem locations that this Windows machine has been configured to share with the AI.")]
    public string AllowedLocations() => Json(new
    {
        machine = Environment.MachineName,
        roots = settings.AllowedRoots, permissions = settings.Folders,
        writesEnabled = settings.EnableWrites,
        deletesEnabled = settings.EnableDeletes,
        shellEnabled = settings.EnableShell,
        serviceControlEnabled = settings.EnableServiceControl
    });

    [McpServerTool(Name = "list_directory", ReadOnly = true), Description("List names, sizes, timestamps and kinds of files/folders within an allowed absolute Windows directory. Reparse points are not traversable.")]
    public string ListDirectory(
        [Description("Absolute directory path, e.g. D:\\Movies")] string path,
        [Description("Maximum entries, 1-500; defaults to 100")] int maxEntries = 100)
    {
        try
        {
            string dir = paths.Check(path);
            var entries = Directory.EnumerateFileSystemEntries(dir)
                .Where(p => { try { paths.Check(p); return true; } catch { return false; } })
                .Take(Limit(maxEntries) + 1)
                .Select(p =>
                {
                    var info = new FileInfo(p);
                    FileAttributes attrs = File.GetAttributes(p);
                    bool directory = attrs.HasFlag(FileAttributes.Directory);
                    return new { name = Path.GetFileName(p), path = p, isDirectory = directory,
                        isReparsePoint = attrs.HasFlag(FileAttributes.ReparsePoint),
                        bytes = directory ? (long?)null : info.Length,
                        modifiedUtc = info.LastWriteTimeUtc };
                }).ToArray();
            return Json(new { directory = dir, truncated = entries.Length > Limit(maxEntries),
                entries = entries.Take(Limit(maxEntries)) });
        }
        catch (Exception ex) { return Failure(ex); }
    }

    [McpServerTool(Name = "find_files", ReadOnly = true), Description("Search for filenames by wildcard (* and ?) inside an allowed root. Recursively scans up to 20,000 items; skips junctions, symlinks and inaccessible directories.")]
    public string FindFiles(
        [Description("Absolute starting directory")] string directory,
        [Description("Filename wildcard, e.g. *movie*.mkv or *.log")] string pattern,
        [Description("Maximum matches, 1-100; default 50")] int maxMatches = 50)
    {
        try
        {
            string start = paths.Check(directory);
            if (!Directory.Exists(start)) return "ERROR: Start path is not a directory.";
            if (string.IsNullOrWhiteSpace(pattern) || pattern.Contains('/') || pattern.Contains('\\'))
                return "ERROR: Enter a filename wildcard without directory separators.";
            int limit = Math.Clamp(maxMatches, 1, 100);
            var results = new List<string>();
            var pending = new Stack<string>();
            pending.Push(start);
            int scanned = 0;
            while (pending.Count > 0 && scanned < 20_000 && results.Count < limit)
            {
                string dir = pending.Pop();
                try
                {
                    foreach (string path in Directory.EnumerateFileSystemEntries(dir))
                    {
                        if (++scanned > 20_000) break;
                        try
                        {
                            // This also excludes the agent's private token/certificate directory.
                            paths.Check(path);
                            FileAttributes attrs = File.GetAttributes(path);
                            if (attrs.HasFlag(FileAttributes.ReparsePoint)) continue;
                            if (FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(path), ignoreCase: true))
                            {
                                results.Add(path);
                                if (results.Count == limit) break;
                            }
                            if (attrs.HasFlag(FileAttributes.Directory)) pending.Push(path);
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return Json(new { startingDirectory = start, pattern, scanned,
                truncated = pending.Count > 0 || results.Count == limit || scanned >= 20_000, matches = results });
        }
        catch (Exception ex) { return Failure(ex); }
    }

    [McpServerTool(Name = "read_binary_chunk", ReadOnly = true), Description("Read a small byte range of an allowed binary file as Base64, for images, archives or other non-text files. Maximum 64 KiB per call. Not intended for streaming movies.")]
    public async Task<string> ReadBinaryChunk(
        [Description("Absolute file path")] string path,
        [Description("Offset in bytes, beginning at 0")] long offset = 0,
        [Description("Bytes to read, 1-65536; default 16384")] int length = 16384)
    {
        try
        {
            if (offset < 0) return "ERROR: Offset must be nonnegative.";
            length = Math.Clamp(length, 1, 65536);
            string full = paths.Check(path);
            await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                81920, FileOptions.Asynchronous);
            if (offset > stream.Length) return "ERROR: Offset is beyond end of file.";
            stream.Seek(offset, SeekOrigin.Begin);
            byte[] buffer = new byte[Math.Min(length, (int)Math.Min(stream.Length - offset, 65536))];
            int n = await stream.ReadAsync(buffer);
            return Json(new { file = full, offset, bytesRead = n, totalBytes = stream.Length,
                base64 = Convert.ToBase64String(buffer, 0, n) });
        }
        catch (Exception ex) { return Failure(ex); }
    }

    [McpServerTool(Name = "file_info", ReadOnly = true), Description("Get information about a file or folder. Must be inside an allowed Windows directory.")]
    public string GetFileInfo([Description("Absolute file or directory path")] string path)
    {
        try
        {
            string full = paths.Check(path);
            var attrs = File.GetAttributes(full);
            var info = new FileInfo(full);
            bool directory = attrs.HasFlag(FileAttributes.Directory);
            return Json(new { path = full, isDirectory = directory,
                sizeBytes = directory ? (long?)null : info.Length,
                createdUtc = info.CreationTimeUtc,
                modifiedUtc = info.LastWriteTimeUtc, attributes = attrs.ToString() });
        }
        catch (Exception ex) { return Failure(ex); }
    }

    [McpServerTool(Name = "read_text_file", ReadOnly = true), Description("Read a UTF-8 text file. With no range, reads the whole file up to MaxReadBytes. Pass offset/maxBytes to read a window of a larger file. Binary/video files are not supported.")]
    public async Task<string> ReadTextFile(
        [Description("Absolute path to a UTF-8 text file")] string path,
        [Description("Byte offset to start at; default 0")] long offset = 0,
        [Description("Max bytes to read from offset, up to MaxReadBytes; 0 (default) reads the whole file")] int maxBytes = 0)
    {
        try
        {
            if (offset < 0) return "ERROR: Offset must be nonnegative.";
            string full = paths.Check(path);
            using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                81920, FileOptions.Asynchronous);
            if (offset == 0 && maxBytes <= 0)
            {
                if (fs.Length > settings.MaxReadBytes)
                    return $"ERROR: File exceeds MaxReadBytes ({settings.MaxReadBytes} bytes). Pass offset and maxBytes to read a range.";
                byte[] all = new byte[settings.MaxReadBytes + 1];
                int read = 0;
                while (read < all.Length)
                {
                    int count = await fs.ReadAsync(all.AsMemory(read, all.Length - read));
                    if (count == 0) break;
                    read += count;
                }
                if (read > settings.MaxReadBytes) return "ERROR: File too large.";
                // Strict decode: a whole file must be valid UTF-8.
                return new UTF8Encoding(false, true).GetString(all, 0, read);
            }
            if (offset > fs.Length) return "ERROR: Offset is beyond end of file.";
            int window = Math.Min(maxBytes <= 0 ? settings.MaxReadBytes : maxBytes, settings.MaxReadBytes);
            byte[] buffer = new byte[Math.Min(window, (int)Math.Min(fs.Length - offset, settings.MaxReadBytes))];
            fs.Seek(offset, SeekOrigin.Begin);
            int got = 0;
            while (got < buffer.Length)
            {
                int count = await fs.ReadAsync(buffer.AsMemory(got, buffer.Length - got));
                if (count == 0) break;
                got += count;
            }
            // Lenient decode: a byte range may split a multi-byte character at its edges.
            return new UTF8Encoding(false, false).GetString(buffer, 0, got);
        }
        catch (Exception ex) { return Failure(ex); }
    }

    [McpServerTool(Name = "write_text_file", ReadOnly = false), Description("Write or replace a UTF-8 text file under an allowed root. Disabled unless EnableWrites=true in agent.json. Default does not overwrite.")]
    public async Task<string> WriteTextFile(
        [Description("Absolute target path")] string path,
        [Description("UTF-8 text content")] string content,
        [Description("True to replace an existing file; default false")] bool overwrite = false)
    {
        if (!settings.EnableWrites) return "ERROR: EnableWrites=false. An administrator must turn on writes in agent.json.";
        try
        {
            string full = paths.Check(path, requireExists: false, access: AccessLevel.Write);
            if (!Directory.Exists(Path.GetDirectoryName(full))) return "ERROR: Parent folder does not exist. Use CreateDirectory.";
            byte[] data = new UTF8Encoding(false).GetBytes(content);
            if (data.Length > settings.MaxWriteBytes) return "ERROR: Content is larger than MaxWriteBytes.";
            await using var fs = new FileStream(full, overwrite ? FileMode.Create : FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
            await fs.WriteAsync(data);
            audit.Record($"write_text_file {full} ({data.Length} bytes)");
            return $"Wrote {data.Length} bytes to {full}.";
        }
        catch (Exception ex) { return Failure(ex); }
    }

    [McpServerTool(Name = "create_directory", ReadOnly = false), Description("Create a new directory under an allowed root. Requires EnableWrites=true.")]
    public string CreateDirectory([Description("Absolute directory path")] string path)
    {
        if (!settings.EnableWrites) return "ERROR: EnableWrites=false.";
        try
        {
            string full = paths.Check(path, requireExists: false, access: AccessLevel.Write);
            Directory.CreateDirectory(full);
            audit.Record($"create_directory {full}");
            return $"Created {full}";
        }
        catch (Exception ex) { return Failure(ex); }
    }

    [McpServerTool(Name = "delete_file", ReadOnly = false), Description("Delete a single file. Requires EnableDeletes=true. Does not delete folders or use the Recycle Bin.")]
    public string DeleteFile([Description("Absolute file path")] string path)
    {
        if (!settings.EnableDeletes) return "ERROR: EnableDeletes=false.";
        try
        {
            string full = paths.Check(path, access: AccessLevel.Full);
            if (!File.Exists(full)) return "ERROR: Not a regular file.";
            File.Delete(full);
            audit.Record($"delete_file {full}");
            return $"Deleted {full}";
        }
        catch (Exception ex) { return Failure(ex); }
    }

    [McpServerTool(Name = "append_text_file", ReadOnly = false), Description("Append UTF-8 text to a file under an allowed root, creating it if needed. Requires Write permission.")]
    public async Task<string> AppendTextFile(
        [Description("Absolute target path")] string path,
        [Description("UTF-8 text to append")] string content)
    {
        if (!settings.EnableWrites) return "ERROR: EnableWrites=false.";
        try
        {
            string full = paths.Check(path, requireExists: false, access: AccessLevel.Write);
            if (!Directory.Exists(Path.GetDirectoryName(full))) return "ERROR: Parent folder does not exist. Use CreateDirectory.";
            byte[] data = new UTF8Encoding(false).GetBytes(content);
            if (data.Length > settings.MaxWriteBytes) return "ERROR: Content is larger than MaxWriteBytes.";
            await using var fs = new FileStream(full, FileMode.Append, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
            await fs.WriteAsync(data);
            audit.Record($"append_text_file {full} ({data.Length} bytes)");
            return $"Appended {data.Length} bytes to {full}.";
        }
        catch (Exception ex) { return Failure(ex); }
    }

    [McpServerTool(Name = "copy_file", ReadOnly = false), Description("Copy a file. Requires Read on the source and Write on the destination. Default does not overwrite.")]
    public string CopyFile(
        [Description("Absolute source file path")] string source,
        [Description("Absolute destination path")] string destination,
        [Description("True to replace an existing destination; default false")] bool overwrite = false)
    {
        if (!settings.EnableWrites) return "ERROR: EnableWrites=false.";
        try
        {
            string from = paths.Check(source, access: AccessLevel.Read);
            if (!File.Exists(from)) return "ERROR: Source is not a regular file.";
            string to = paths.Check(destination, requireExists: false, access: AccessLevel.Write);
            if (!Directory.Exists(Path.GetDirectoryName(to))) return "ERROR: Destination folder does not exist.";
            File.Copy(from, to, overwrite);
            audit.Record($"copy_file {from} -> {to}");
            return $"Copied to {to}.";
        }
        catch (Exception ex) { return Failure(ex); }
    }

    [McpServerTool(Name = "move_file", ReadOnly = false), Description("Move or rename a file. Requires Full on the source (the original is removed) and Write on the destination. Default does not overwrite.")]
    public string MoveFile(
        [Description("Absolute source file path")] string source,
        [Description("Absolute destination path")] string destination,
        [Description("True to replace an existing destination; default false")] bool overwrite = false)
    {
        if (!settings.EnableWrites) return "ERROR: EnableWrites=false.";
        try
        {
            string from = paths.Check(source, access: AccessLevel.Full);
            if (!File.Exists(from)) return "ERROR: Source is not a regular file.";
            string to = paths.Check(destination, requireExists: false, access: AccessLevel.Write);
            if (!Directory.Exists(Path.GetDirectoryName(to))) return "ERROR: Destination folder does not exist.";
            File.Move(from, to, overwrite);
            audit.Record($"move_file {from} -> {to}");
            return $"Moved to {to}.";
        }
        catch (Exception ex) { return Failure(ex); }
    }

    [McpServerTool(Name = "hash_file", ReadOnly = true), Description("Compute the SHA-256 hash of an allowed file, as lowercase hex. Streams the file; no size limit.")]
    public async Task<string> HashFile([Description("Absolute file path")] string path)
    {
        try
        {
            string full = paths.Check(path);
            if (!File.Exists(full)) return "ERROR: Not a regular file.";
            await using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var sha = System.Security.Cryptography.SHA256.Create();
            byte[] hash = await sha.ComputeHashAsync(fs);
            return Json(new { file = full, sha256 = Convert.ToHexString(hash).ToLowerInvariant(), bytes = new FileInfo(full).Length });
        }
        catch (Exception ex) { return Failure(ex); }
    }

    [McpServerTool(Name = "system_info", ReadOnly = true), Description("Return Windows OS information, CPU count, local drives and disk capacity.")]
    public string SystemInfo()
    {
        if (!settings.EnableSystemInfo) return "ERROR: System information access is disabled.";
        var drives = DriveInfo.GetDrives().Select(d =>
        {
            try
            {
                return new { name = d.Name, type = d.DriveType.ToString(), ready = d.IsReady,
                    totalBytes = d.IsReady ? (long?)d.TotalSize : null,
                    freeBytes = d.IsReady ? (long?)d.AvailableFreeSpace : null };
            }
            catch { return new { name = d.Name, type = d.DriveType.ToString(), ready = false,
                totalBytes = (long?)null, freeBytes = (long?)null }; }
        }).ToArray();
        return Json(new { machine = Environment.MachineName, os = Environment.OSVersion.ToString(),
            logicalProcessors = Environment.ProcessorCount,
            serviceIdentity = Environment.UserName, drives });
    }

    [McpServerTool(Name = "list_processes", ReadOnly = true), Description("Return the top Windows processes sorted by working set memory usage.")]
    public string ListProcesses([Description("Maximum number of processes, 1-100")] int maxEntries = 30)
    {
        if (!settings.EnableProcesses) return "ERROR: Process listing is disabled.";
        var processes = new List<ProcessEntry>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try { processes.Add(new ProcessEntry(p.ProcessName, p.Id, p.WorkingSet64)); }
                catch { /* Some processes are inaccessible to the service account. */ }
            }
        }
        return Json(processes.OrderByDescending(p => p.workingSetBytes)
            .Take(Math.Clamp(maxEntries, 1, 100)).ToArray());
    }

    [McpServerTool(Name = "service_status", ReadOnly = true), Description("Inspect a Windows service using sc.exe query. Service names must be alphanumeric with . _ or -.")]
    public async Task<string> ServiceStatus([Description("Windows service name, e.g. PlexService")] string name)
    {
        if (!OperatingSystem.IsWindows()) return "ERROR: Windows service tools are unavailable on this platform.";
        if (!settings.EnableServiceStatus) return "ERROR: Service access is disabled.";
        if (!IsValidServiceName(name)) return "ERROR: Invalid service name.";
        return await RunProcess("sc.exe", ["query", name], 10);
    }

    [McpServerTool(Name = "restart_service", ReadOnly = false), Description("Restart a named Windows service. Requires EnableServiceControl=true and service-account rights. This interrupts that service.")]
    public async Task<string> RestartService([Description("Windows service name")] string name)
    {
        if (!settings.EnableServiceControl) return "ERROR: EnableServiceControl=false.";
        if (!OperatingSystem.IsWindows()) return "ERROR: Windows service tools are unavailable on this platform.";
        if (!settings.EnableServiceStatus) return "ERROR: Service access is disabled.";
        if (!IsValidServiceName(name)) return "ERROR: Invalid service name.";
        audit.Record($"restart_service {name}");
        string stop = await RunProcess("sc.exe", ["stop", name], 20);
        await Task.Delay(1500);
        string start = await RunProcess("sc.exe", ["start", name], 20);
        return $"Stop result:\n{stop}\nStart result:\n{start}";
    }

    [McpServerTool(Name = "execute_powershell", ReadOnly = false), Description("Execute an arbitrary PowerShell command on the remote Windows PC. DISABLED by default. When enabled this can access resources OUTSIDE AllowedRoots, limited only by the service account privileges.")]
    public async Task<string> ExecutePowerShell(
        [Description("PowerShell command or script to execute")] string command,
        [Description("Absolute working directory inside AllowedRoots, or empty for the first allowed root")] string? workingDirectory = null)
    {
        if (!OperatingSystem.IsWindows()) return "ERROR: This PowerShell tool is currently Windows-only.";
        if (!settings.EnableShell) return "ERROR: EnableShell=false. Explicitly turn it on in agent.json to permit arbitrary PowerShell.";
        if (string.IsNullOrWhiteSpace(command)) return "ERROR: Empty command.";
        if (command.Length > 16000) return "ERROR: Command too long.";
        try
        {
            string directory = paths.Check(workingDirectory ?? settings.AllowedRoots[0]);
            if (!Directory.Exists(directory)) return "ERROR: Working directory is not a directory.";
            audit.Record($"execute_powershell (length={command.Length}) in {directory}");
            return await RunProcess("powershell.exe", ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", command],
                settings.ShellTimeoutSeconds, directory);
        }
        catch (Exception ex) { return Failure(ex); }
    }

    [McpServerTool(Name = "agent_status", ReadOnly = true), Description("Report which advanced-agent CLIs (Claude Code, Codex) are installed on this machine, and whether a local agent is configured. Requires the Advanced agents capability. Sign-in (OAuth) is done once in the Overreach app and cannot be performed remotely.")]
    public async Task<string> AgentStatus()
    {
        if (!settings.EnableAgents) return "ERROR: Advanced agents are disabled for this connection.";
        if (!OperatingSystem.IsWindows()) return "ERROR: Advanced agents are Windows-only in this build.";
        // One probe: which prerequisites and CLIs resolve on PATH.
        string probe = await RunProcess("powershell.exe",
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command",
             "$r=[ordered]@{}; foreach($c in 'winget','node','npm','claude','codex'){$r[$c]=[bool](Get-Command $c -ErrorAction SilentlyContinue)}; $r|ConvertTo-Json -Compress"], 25);
        bool Has(string k) => probe.Contains($"\"{k}\":true", StringComparison.OrdinalIgnoreCase);
        return Json(new
        {
            winget = Has("winget"), node = Has("node"), npm = Has("npm"),
            claude = Has("claude"), codex = Has("codex"),
            localConfigured = !string.IsNullOrWhiteSpace(settings.LocalAgentCommand),
            note = "npm installs need Node.js (winget install -e --id OpenJS.NodeJS.LTS). Claude Code also has a native Windows installer that needs no Node; Codex needs Node. Login status is not probed — OAuth sign-in is done once in the Overreach app and cannot be done remotely."
        });
    }

    [McpServerTool(Name = "install_agent", ReadOnly = false), Description("Install a supported agent CLI (claude or codex) via npm, as a background job. Requires the Install tools capability. Returns a jobId to poll with await_job.")]
    public string InstallAgent([Description("Which agent to install: claude or codex")] string agent)
    {
        if (!settings.EnableInstall) return "ERROR: Install tools is disabled for this connection.";
        if (!OperatingSystem.IsWindows()) return "ERROR: Windows-only in this build.";
        string? pkg = agent.Trim().ToLowerInvariant() switch { "claude" => "@anthropic-ai/claude-code", "codex" => "@openai/codex", _ => null };
        if (pkg == null) return "ERROR: Unknown agent. Use 'claude' or 'codex'.";
        try
        {
            var job = jobs.Start(audit.ConnectionId, $"install {agent}", $"npm install -g {pkg}", null, Environment.SystemDirectory, settings.JobTimeoutSeconds, settings.MaxConcurrentJobs);
            return Json(new { jobId = job.Id, message = $"Installing {pkg}. Poll with await_job or job_status." });
        }
        catch (Exception ex) { return Failure(ex); }
    }

    [McpServerTool(Name = "start_agent", ReadOnly = false), Description("Start an advanced-agent CLI (claude, codex, or local) on a task, as a background job. Returns a jobId. Requires the Advanced agents capability, a writable shared folder, and that the agent is installed and signed in.")]
    public string StartAgent(
        [Description("Which agent: claude, codex, or local")] string agent,
        [Description("The task/prompt for the agent")] string prompt,
        [Description("Absolute working directory inside a writable shared folder; empty uses the first writable folder")] string? workingDirectory = null)
    {
        if (!settings.EnableAgents) return "ERROR: Advanced agents are disabled for this connection.";
        if (!OperatingSystem.IsWindows()) return "ERROR: Advanced agents are Windows-only in this build.";
        if (string.IsNullOrWhiteSpace(prompt)) return "ERROR: Empty prompt.";
        if (prompt.Length > 16000) return "ERROR: Prompt too long.";
        string command;
        switch (agent.Trim().ToLowerInvariant())
        {
            case "claude": command = "& claude -p $env:OVERREACH_PROMPT"; break;
            case "codex": command = "& codex exec $env:OVERREACH_PROMPT"; break;
            case "local":
                if (string.IsNullOrWhiteSpace(settings.LocalAgentCommand)) return "ERROR: No local agent command is configured in the Overreach app.";
                command = settings.LocalAgentCommand!; break;
            default: return "ERROR: Unknown agent. Use 'claude', 'codex', or 'local'.";
        }
        try
        {
            string chosen = workingDirectory is { Length: > 0 } wd ? wd : (settings.Folders.FirstOrDefault(f => f.Access >= AccessLevel.Write)?.Path ?? "");
            if (string.IsNullOrEmpty(chosen)) return "ERROR: No writable shared folder is available for this connection.";
            string dir = paths.Check(chosen, access: AccessLevel.Write);
            if (!Directory.Exists(dir)) return "ERROR: Working directory is not a directory.";
            var job = jobs.Start(audit.ConnectionId, $"agent {agent}", command, prompt, dir, settings.JobTimeoutSeconds, settings.MaxConcurrentJobs);
            return Json(new { jobId = job.Id, agent, message = "Agent started. Use await_job to wait for completion, or job_output for progress." });
        }
        catch (Exception ex) { return Failure(ex); }
    }

    [McpServerTool(Name = "await_job", ReadOnly = true), Description("Long-poll: wait up to maxWaitSeconds for one of your jobs to finish. Returns its result if it finishes in time, otherwise a still-running reply to call again.")]
    public async Task<string> AwaitJob([Description("Job id from start_agent/install_agent")] string jobId, [Description("Seconds to wait, 1-50; default 30")] int maxWaitSeconds = 30)
    {
        if (!JobsAllowed) return "ERROR: Jobs are disabled for this connection.";
        var job = jobs.Get(audit.ConnectionId, jobId);
        if (job == null) return "ERROR: No such job for this connection.";
        await Task.WhenAny(job.Completion.Task, Task.Delay(TimeSpan.FromSeconds(Math.Clamp(maxWaitSeconds, 1, 50))));
        return JobReport(job);
    }

    [McpServerTool(Name = "job_status", ReadOnly = true), Description("Status of a background job you started (no output).")]
    public string JobStatus([Description("Job id")] string jobId)
    {
        if (!JobsAllowed) return "ERROR: Jobs are disabled for this connection.";
        var job = jobs.Get(audit.ConnectionId, jobId);
        return job == null ? "ERROR: No such job for this connection." : JobReport(job, includeOutput: false);
    }

    [McpServerTool(Name = "job_output", ReadOnly = true), Description("Output from a background job you started. Pass afterChars to get only new output past that character offset (use the nextOffset from a previous call).")]
    public string JobOutput([Description("Job id")] string jobId, [Description("Return only output after this character offset; default 0 (all)")] int afterChars = 0)
    {
        if (!JobsAllowed) return "ERROR: Jobs are disabled for this connection.";
        var job = jobs.Get(audit.ConnectionId, jobId);
        if (job == null) return "ERROR: No such job for this connection.";
        return Json(new { jobId = job.Id, state = job.State.ToString(), nextOffset = jobs.OutputLength(job), output = jobs.Output(job, Math.Max(0, afterChars)) });
    }

    [McpServerTool(Name = "cancel_job", ReadOnly = false), Description("Stop (kill) a background job you started.")]
    public string CancelJob([Description("Job id")] string jobId)
    {
        if (!JobsAllowed) return "ERROR: Jobs are disabled for this connection.";
        return jobs.Cancel(audit.ConnectionId, jobId) ? $"Canceled {jobId}." : "ERROR: No such job for this connection.";
    }

    [McpServerTool(Name = "list_jobs", ReadOnly = true), Description("List background jobs you started in this server session.")]
    public string ListJobs()
    {
        if (!JobsAllowed) return "ERROR: Jobs are disabled for this connection.";
        return Json(jobs.List(audit.ConnectionId).Select(j => new { jobId = j.Id, label = j.Label, state = j.State.ToString(), startedUtc = j.StartedUtc, exitCode = j.ExitCode }).ToArray());
    }

    private static bool IsValidServiceName(string s) => s.Length is >= 1 and <= 100 &&
        s.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static async Task<string> RunProcess(string executable, IEnumerable<string> args, int timeoutSeconds, string? directory = null)
    {
        try
        {
            using var process = new Process { StartInfo = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = directory ?? Environment.SystemDirectory
            } };
            foreach (string arg in args) process.StartInfo.ArgumentList.Add(arg);
            if (!process.Start()) return "ERROR: Could not start process.";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            // Read stdout and stderr concurrently to prevent deadlock. Cap returned text, not consumed stream.
            Task<string> stdout = ReadBounded(process.StandardOutput, 32768);
            Task<string> stderr = ReadBounded(process.StandardError, 16384);
            try { await process.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                return "ERROR: Timed out; process terminated.\n" + await stdout + "\n" + await stderr;
            }
            return $"Exit code: {process.ExitCode}\nSTDOUT:\n{await stdout}\nSTDERR:\n{await stderr}";
        }
        catch (Exception ex) { return Failure(ex); }
    }

    private static async Task<string> ReadBounded(StreamReader reader, int maxChars)
    {
        var output = new StringBuilder();
        char[] buffer = new char[2048];
        bool truncated = false;
        int count;
        while ((count = await reader.ReadAsync(buffer)) != 0)
        {
            if (output.Length < maxChars)
                output.Append(buffer, 0, Math.Min(count, maxChars - output.Length));
            if (output.Length >= maxChars) truncated = true;
        }
        if (truncated) output.Append("\n[Output truncated]");
        return output.ToString();
    }
}


