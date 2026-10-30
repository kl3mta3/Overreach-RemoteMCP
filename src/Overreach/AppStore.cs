using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Overreach;
public sealed class SavedState
{
    public AgentSettings Settings { get; set; } = new();
    public List<Connection> Connections { get; set; } = [];
}
public sealed record PairCode(string Hash, DateTimeOffset Expires, int Attempts = 0);
public sealed record Activity(DateTimeOffset Time, string Message);
public sealed class AppStore
{
    private readonly object gate = new();
    private SavedState state;
    private readonly Dictionary<string, PairCode> codes = [];
    private readonly Queue<Activity> activity = new();
    private readonly Dictionary<string, (DateTimeOffset Start, int Count)> attempts = [];
    public string DirectoryPath { get; }
    public string CertificatePath => Path.Combine(DirectoryPath, "server.cer");
    public string PfxPath => Path.Combine(DirectoryPath, "server.pfx");
    private string StatePath => Path.Combine(DirectoryPath, "settings.json");
    private string AuditPath => Path.Combine(DirectoryPath, "audit.log");
    private readonly string hostname = Dns.GetHostName();
    public string Hostname => hostname;
    public string Address => $"https://{hostname}:{Snapshot().Settings.Port}";
    public string Fingerprint { get; private set; } = "";
    public AppStore(string directory)
    {
        DirectoryPath = Path.GetFullPath(directory);
        Directory.CreateDirectory(DirectoryPath);
        if (OperatingSystem.IsWindows())
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            foreach (var sid in new[] { WindowsIdentity.GetCurrent().User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(DirectoryPath).SetAccessControl(security);
        }
        else File.SetUnixFileMode(DirectoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        state = File.Exists(StatePath) ? JsonSerializer.Deserialize<SavedState>(File.ReadAllText(StatePath), AgentSettings.JsonOptions) ?? throw new InvalidDataException("Empty settings file.") : new();
        Validate(state);
        if (!File.Exists(PfxPath)) CreateCertificate();
        RefreshPublicCertificate();
        Save(state);
        Log("Overreach is ready. Start the server when you are ready to share.");
    }
    private void CreateCertificate()
    {
        using var key = RSA.Create(3072);
        var request = new CertificateRequest($"CN={Hostname}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(Hostname); san.AddDnsName("localhost"); san.AddIpAddress(IPAddress.Loopback); san.AddIpAddress(IPAddress.IPv6Loopback);
        try { foreach (var ip in Dns.GetHostAddresses(Hostname).Where(a => a.AddressFamily == AddressFamily.InterNetwork)) san.AddIpAddress(ip); } catch (SocketException) { }
        request.CertificateExtensions.Add(san.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(2));
        File.WriteAllBytes(PfxPath, Protect(certificate.Export(X509ContentType.Pfx)));
    }
    // The PFX holds the server's private key. On Windows it is encrypted at rest with DPAPI
    // (current-user scope) on top of the NTFS ACL. Other platforms fall back to ACL only.
    private static byte[] Protect(byte[] raw) =>
        OperatingSystem.IsWindows() ? ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser) : raw;
    private static byte[] Unprotect(byte[] stored, ref bool legacyPlaintext)
    {
        if (!OperatingSystem.IsWindows()) return stored;
        try { return ProtectedData.Unprotect(stored, null, DataProtectionScope.CurrentUser); }
        catch (CryptographicException) { legacyPlaintext = true; return stored; }
    }
    private void RefreshPublicCertificate()
    {
        bool legacy = false;
        byte[] raw = Unprotect(File.ReadAllBytes(PfxPath), ref legacy);
        using var cert = X509CertificateLoader.LoadPkcs12(raw, null);
        File.WriteAllBytes(CertificatePath, cert.Export(X509ContentType.Cert));
        Fingerprint = Convert.ToHexString(SHA256.HashData(cert.RawData));
        if (legacy) File.WriteAllBytes(PfxPath, Protect(raw)); // migrate a pre-DPAPI plaintext PFX
    }
    public X509Certificate2 LoadServerCertificate()
    {
        bool legacy = false;
        return X509CertificateLoader.LoadPkcs12(Unprotect(File.ReadAllBytes(PfxPath), ref legacy), null, X509KeyStorageFlags.DefaultKeySet);
    }
    public void RenewCertificate()
    {
        lock (gate) { CreateCertificate(); RefreshPublicCertificate(); Log("Certificate renewed. Export and re-trust it on every paired client."); }
    }
    private static T Copy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, AgentSettings.JsonOptions), AgentSettings.JsonOptions)!;
    public SavedState Snapshot() { lock (gate) return Copy(state); }
    public void Edit(Action<SavedState> edit)
    {
        lock (gate)
        {
            var next = Copy(state); edit(next); Validate(next); Save(next); state = next;
        }
    }
    private static void Validate(SavedState data)
    {
        if (data.Settings.Port is < 1024 or > 65535) throw new InvalidDataException("Choose a port between 1024 and 65535.");
        if (data.Settings.MaxReadBytes is < 1 or > 10485760 || data.Settings.MaxWriteBytes is < 1 or > 10485760) throw new InvalidDataException("File limits must be 1 byte to 10 MiB.");
        if (data.Settings.ShellTimeoutSeconds is < 1 or > 120) throw new InvalidDataException("Shell timeout must be 1–120 seconds.");
        if (data.Settings.MaxConcurrentJobs is < 1 or > 64) throw new InvalidDataException("Max concurrent jobs must be 1–64.");
        if (data.Settings.JobTimeoutSeconds is < 10 or > 86400) throw new InvalidDataException("Job timeout must be 10 seconds to 24 hours.");
        if (data.Connections.Select(c => c.Id).Distinct().Count() != data.Connections.Count) throw new InvalidDataException("That connection ID already exists.");
        foreach (var connection in data.Connections)
            if (!Regex.IsMatch(connection.Id, "^[a-z0-9][a-z0-9-]{5,47}$")) throw new InvalidDataException("Use 6–48 lowercase letters, digits, and hyphens for the connection ID.");
        foreach (var folder in data.Settings.Folders.Concat(data.Connections.SelectMany(c => c.Folders)))
            if (!Path.IsPathFullyQualified(folder.Path) || !Enum.IsDefined(folder.Access)) throw new InvalidDataException("Folder paths must be absolute and permissions valid.");
    }
    private void Save(SavedState value)
    {
        var temporary = StatePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value, AgentSettings.JsonOptions));
        File.Move(temporary, StatePath, true);
    }
    public void Log(string message) { lock (gate) { activity.Enqueue(new(DateTimeOffset.Now, message)); while (activity.Count > 150) activity.Dequeue(); } }
    // Append-only, persistent record of mutating tool actions. Never records file contents or tokens.
    public void Audit(string connectionId, string action)
    {
        try { File.AppendAllText(AuditPath, $"{DateTimeOffset.Now:O}\t{connectionId}\t{action}{Environment.NewLine}"); } catch { /* best effort */ }
        Log($"{connectionId} · {action}");
    }
    public Activity[] Activity() { lock (gate) return activity.Reverse().ToArray(); }
    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    public static string NewId()
    {
        string[] colors = ["amber", "cedar", "silver", "moss", "maple", "copper", "indigo", "sage"];
        string[] animals = ["otter", "fox", "heron", "owl", "finch", "lynx", "wren", "hare"];
        return $"{colors[RandomNumberGenerator.GetInt32(colors.Length)]}-{animals[RandomNumberGenerator.GetInt32(animals.Length)]}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}";
    }
    public (string Code, DateTimeOffset Expires) GenerateCode(string id, int seconds)
    {
        if (seconds is not (30 or 60 or 180 or 300)) throw new ArgumentException("Invalid expiration.");
        lock (gate)
        {
            if (!state.Connections.Any(c => c.Id == id && c.Enabled)) throw new InvalidOperationException("Enable this connection first.");
            string code = RandomNumberGenerator.GetInt32(1000000).ToString("D6");
            var expires = DateTimeOffset.UtcNow.AddSeconds(seconds);
            codes[id] = new(Hash(code), expires);
            Log($"Authorization code generated for {id} ({seconds} seconds).");
            return (code, expires);
        }
    }
    public void CancelCode(string id) { lock (gate) codes.Remove(id); }
    public bool HasCode(string id) { lock (gate) return codes.TryGetValue(id, out var c) && c.Expires > DateTimeOffset.UtcNow && c.Attempts < 5; }
    public bool AllowAttempt(string address)
    {
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (attempts.Count >= 1024)
            {
                foreach (var key in attempts.Where(p => now - p.Value.Start > TimeSpan.FromMinutes(1)).Select(p => p.Key).ToArray()) attempts.Remove(key);
                if (attempts.Count >= 1024 && !attempts.ContainsKey(address)) return false;
            }
            var entry = attempts.GetValueOrDefault(address);
            if (now - entry.Start > TimeSpan.FromMinutes(1)) entry = (now, 0);
            attempts[address] = (entry.Start, entry.Count + 1);
            return entry.Count < 12;
        }
    }
    public string? Redeem(string id, string code)
    {
        lock (gate)
        {
            var connection = state.Connections.FirstOrDefault(c => c.Id == id && c.Enabled);
            if (connection == null || !codes.TryGetValue(id, out var pending) || pending.Expires <= DateTimeOffset.UtcNow || pending.Attempts >= 5) return null;
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(pending.Hash), Convert.FromHexString(Hash(code))))
            { codes[id] = pending with { Attempts = pending.Attempts + 1 }; Log($"Incorrect authorization code for {id}."); return null; }
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            Edit(s => s.Connections.Single(c => c.Id == id).TokenHash = Hash(token));
            codes.Remove(id); Log($"Paired {id}. Any previous token for this ID has been replaced.");
            return token;
        }
    }
    public void Revoke(string id)
    {
        lock (gate) { Edit(s => { var c = s.Connections.Single(c => c.Id == id); c.Enabled = false; c.TokenHash = null; }); codes.Remove(id); Log($"Revoked {id}."); }
    }
    public string? Authenticate(string token)
    {
        lock (gate)
        {
            if (token.Length != 64) return null;
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            var c = state.Connections.FirstOrDefault(c => c.Enabled && c.TokenHash != null && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(c.TokenHash), hash));
            if (c == null) return null;
            if (c.LastSeen == null || DateTimeOffset.UtcNow - c.LastSeen > TimeSpan.FromMinutes(1))
            { c.LastSeen = DateTimeOffset.UtcNow; Save(state); }
            return c.Id;
        }
    }
    public AgentSettings EffectiveSettings(string id)
    {
        lock (gate)
        {
            var c = state.Connections.SingleOrDefault(c => c.Id == id && c.Enabled) ?? throw new UnauthorizedAccessException("Connection revoked.");
            var s = Copy(state.Settings);
            // Include every policy boundary, including more restrictive child folders.
            s.Folders = s.Folders.Concat(c.Folders).Select(f => f.Path).Distinct(PathGuard.Comparer)
                .Select(p => new FolderRule(p, (AccessLevel)Math.Min((int)PathGuard.AccessAt(p, state.Settings.Folders), (int)PathGuard.AccessAt(p, c.Folders)))).ToList();
            s.EnableSystemInfo &= c.EnableSystemInfo; s.EnableProcesses &= c.EnableProcesses;
            s.EnableServiceStatus &= c.EnableServiceStatus; s.EnableServiceControl &= c.EnableServiceControl; s.EnableShell &= c.EnableShell;
            s.EnableAgents &= c.EnableAgents; s.EnableInstall &= c.EnableInstall;
            return s;
        }
    }
}
