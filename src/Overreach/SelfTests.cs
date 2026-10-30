using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
namespace Overreach;
public static class SelfTests
{
    public static async Task Run()
    {
        var results = new List<string>();
        void Assert(bool condition, string name) { if (!condition) throw new Exception("FAILED: " + name); results.Add("PASS: " + name); }
        var root = Path.Combine(Program.DataDirectory, "suite-" + Guid.NewGuid().ToString("N"));
        var files = Path.Combine(root, "files"); var nested = Path.Combine(files, "restricted"); var other = Path.Combine(root, "other");
        Directory.CreateDirectory(nested); Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(files, "hello.txt"), "Hello from Overreach");
        File.WriteAllText(Path.Combine(nested, "private.txt"), "read only child");
        File.WriteAllText(Path.Combine(other, "other.txt"), "other connection");
        var store = new AppStore(Path.Combine(root, "settings"));
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); int port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        store.Edit(s => {
            s.Settings.Port = port; s.Settings.Folders = [new(files, AccessLevel.Full), new(nested, AccessLevel.Read), new(other, AccessLevel.Full)];
            s.Connections.Add(new Connection { Id = "amber-otter-123abc", Folders = [new(files, AccessLevel.Full)] });
            s.Connections.Add(new Connection { Id = "cedar-fox-456def", Folders = [new(other, AccessLevel.Read)], EnableSystemInfo = false });
        });
        using var host = new ServerHost(store, loopbackOnly: true); await host.StartAsync();
        using var publicCert = X509CertificateLoader.LoadCertificateFromFile(store.CertificatePath);
        using var handler = new HttpClientHandler();
        handler.ServerCertificateCustomValidationCallback = (_, cert, _, errors) => {
            if (cert == null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) || errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable)) return false;
            using var chain = new X509Chain(); chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(publicCert); chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            return chain.Build(cert) && cert.GetCertHashString() == publicCert.GetCertHashString();
        };
        using var client = new HttpClient(handler) { BaseAddress = new Uri($"https://localhost:{port}"), Timeout = TimeSpan.FromSeconds(20) };
        async Task<HttpResponseMessage> Post(string path, object value, string? token = null, string? origin = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (origin != null) request.Headers.Add("Origin", origin);
            return await client.SendAsync(request);
        }
        async Task<JsonElement> Rpc(string token, string method, object parameters)
        {
            using var response = await Post("/mcp", new { jsonrpc = "2.0", id = 1, method, @params = parameters }, token);
            response.EnsureSuccessStatusCode();
            string text = await response.Content.ReadAsStringAsync();
            if (text.StartsWith("event:") || text.StartsWith("data:")) text = string.Join("\n", text.Split('\n').Where(l => l.StartsWith("data:")).Select(l => l[5..].Trim()));
            using var json = JsonDocument.Parse(text);
            if (json.RootElement.TryGetProperty("error", out var error)) throw new Exception(error.ToString());
            return json.RootElement.GetProperty("result").Clone();
        }
        async Task<string> Tool(string token, string name, object arguments)
        {
            var result = await Rpc(token, "tools/call", new { name, arguments });
            return string.Join("\n", result.GetProperty("content").EnumerateArray().Select(c => c.GetProperty("text").GetString()));
        }
        try
        {
            Assert((await client.GetAsync("/connect")).IsSuccessStatusCode, "HTTPS pairing page is accessible without bearer credentials");
            Assert((await client.GetAsync("/health")).StatusCode == HttpStatusCode.Unauthorized, "MCP and health require authentication");
            Assert((await Post("/pair/identify", new { id = "amber-otter-123abc" }, origin: "https://evil.example")).StatusCode == HttpStatusCode.Forbidden, "Cross-origin pairing requests are rejected");
            Assert((await Post("/pair/identify", new { id = "amber-otter-123abc" })).IsSuccessStatusCode, "Existing connection ID can proceed");
            var first = store.GenerateCode("amber-otter-123abc", 30);
            for (int i = 0; i < 5; i++) Assert(store.Redeem("amber-otter-123abc", first.Code == "000000" ? "000001" : "000000") == null, "Incorrect code rejected " + (i + 1));
            Assert(store.Redeem("amber-otter-123abc", first.Code) == null, "Five wrong attempts lock the code");
            var codeA = store.GenerateCode("amber-otter-123abc", 60);
            using var paired = await Post("/pair/redeem", new { id = "amber-otter-123abc", code = codeA.Code }); paired.EnsureSuccessStatusCode();
            using var pairJson = JsonDocument.Parse(await paired.Content.ReadAsStringAsync());
            string tokenA = pairJson.RootElement.GetProperty("token").GetString()!;
            Assert(store.Redeem("amber-otter-123abc", codeA.Code) == null, "Pairing code is single use");
            var codeB = store.GenerateCode("cedar-fox-456def", 60); string tokenB = store.Redeem("cedar-fox-456def", codeB.Code)!;
            Assert(tokenA != tokenB && tokenA.Length == 64, "Connections receive unique 256-bit bearer tokens");
            Assert(!File.ReadAllText(Path.Combine(store.DirectoryPath, "settings.json")).Contains(tokenA), "Only token hashes are persisted");
            var init = await Rpc(tokenA, "initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "Overreach self-test", version = "1" } });
            Assert(init.TryGetProperty("serverInfo", out _), "MCP initialization succeeds");
            var tools = await Rpc(tokenA, "tools/list", new { }); Assert(tools.GetProperty("tools").GetArrayLength() == 26, "All 26 tools are discoverable");
            Assert((await Tool(tokenA, "read_text_file", new { path = Path.Combine(files, "hello.txt") })).Contains("Hello from Overreach"), "Approved file read succeeds");
            Assert((await Tool(tokenB, "read_text_file", new { path = Path.Combine(files, "hello.txt") })).StartsWith("ERROR:"), "Connection B cannot read connection A's folder");
            Assert((await Tool(tokenA, "read_text_file", new { path = Path.Combine(files, "..", "other", "other.txt") })).StartsWith("ERROR:"), "Path traversal is denied");
            Assert((await Tool(tokenA, "read_text_file", new { path = Path.Combine(store.DirectoryPath, "server.pfx") })).StartsWith("ERROR:"), "Private certificate directory is denied");
            Assert((await Tool(tokenA, "write_text_file", new { path = Path.Combine(files, "new.txt"), content = "written" })).StartsWith("Wrote"), "Write permission allows file creation");
            Assert((await Tool(tokenA, "write_text_file", new { path = Path.Combine(nested, "private.txt"), content = "overwrite", overwrite = true })).StartsWith("ERROR:"), "Restrictive server child rule overrides broad client grant");
            Assert((await Tool(tokenA, "delete_file", new { path = Path.Combine(files, "new.txt") })).StartsWith("Deleted"), "Full permission allows deleting a file");
            Assert((await Tool(tokenA, "read_text_file", new { path = Path.Combine(files, "hello.txt"), offset = 6, maxBytes = 4 })) == "from", "Ranged read_text_file returns the requested window");
            Assert((await Tool(tokenA, "copy_file", new { source = Path.Combine(files, "hello.txt"), destination = Path.Combine(files, "copy.txt") })).StartsWith("Copied"), "copy_file copies within an allowed folder");
            Assert((await Tool(tokenA, "copy_file", new { source = Path.Combine(files, "hello.txt"), destination = Path.Combine(nested, "blocked.txt") })).StartsWith("ERROR:"), "copy_file honors the restrictive child folder rule");
            Assert((await Tool(tokenA, "append_text_file", new { path = Path.Combine(files, "copy.txt"), content = "!" })).StartsWith("Appended"), "append_text_file appends to an existing file");
            Assert((await Tool(tokenA, "hash_file", new { path = Path.Combine(files, "copy.txt") })).Contains("sha256"), "hash_file returns a SHA-256 digest");
            Assert((await Tool(tokenA, "move_file", new { source = Path.Combine(files, "copy.txt"), destination = Path.Combine(files, "moved.txt") })).StartsWith("Moved"), "move_file renames a file");
            Assert(File.Exists(Path.Combine(store.DirectoryPath, "audit.log")), "Mutating actions are written to the persistent audit log");
            store.Edit(s => s.Connections[0].Folders = [new(files, AccessLevel.Write)]);
            Assert((await Tool(tokenA, "move_file", new { source = Path.Combine(files, "moved.txt"), destination = Path.Combine(files, "moved2.txt") })).StartsWith("ERROR:"), "move_file requires Full on the source");
            Assert((await Tool(tokenA, "start_agent", new { agent = "local", prompt = "x" })).StartsWith("ERROR:"), "Advanced agents are disabled by default");
            store.Edit(s => { s.Settings.EnableAgents = true; s.Settings.LocalAgentCommand = "Write-Output \"ran: $env:OVERREACH_PROMPT\""; s.Connections[0].EnableAgents = true; });
            string startAgent = await Tool(tokenA, "start_agent", new { agent = "local", prompt = "hello-overreach", workingDirectory = files });
            string jobId = JsonDocument.Parse(startAgent).RootElement.GetProperty("jobId").GetString()!;
            string awaited = "";
            for (int i = 0; i < 20; i++) { awaited = await Tool(tokenA, "await_job", new { jobId, maxWaitSeconds = 2 }); if (JsonDocument.Parse(awaited).RootElement.GetProperty("done").GetBoolean()) break; }
            Assert(awaited.Contains("ran: hello-overreach"), "Local agent job runs and returns output via await_job (long-poll)");
            store.Edit(s => s.Connections[1].EnableAgents = true);
            Assert((await Tool(tokenB, "await_job", new { jobId })).StartsWith("ERROR:"), "A connection cannot see another connection's job");
            store.Edit(s => s.Settings.LocalAgentCommand = "Start-Sleep -Seconds 20");
            string slow = await Tool(tokenA, "start_agent", new { agent = "local", prompt = "x", workingDirectory = files });
            string slowId = JsonDocument.Parse(slow).RootElement.GetProperty("jobId").GetString()!;
            Assert((await Tool(tokenA, "cancel_job", new { jobId = slowId })).StartsWith("Canceled"), "cancel_job stops a running agent job");
            Assert((await Tool(tokenA, "delete_file", new { path = Path.Combine(files, "hello.txt") })).StartsWith("ERROR:"), "Write permission cannot delete; live permission edits take effect");
            Assert((await Tool(tokenB, "system_info", new { })).StartsWith("ERROR:"), "Per-connection system information toggle is enforced");
            Assert((await Tool(tokenA, "execute_powershell", new { command = "Write-Output test" })).StartsWith("ERROR:"), "Shell is disabled by default");
            store.Edit(s => s.Settings.EnableProcesses = false);
            Assert((await Tool(tokenA, "list_processes", new { })).StartsWith("ERROR:"), "Server capability ceiling is enforced");
            var replacement = store.GenerateCode("amber-otter-123abc", 60); var tokenNew = store.Redeem("amber-otter-123abc", replacement.Code)!;
            Assert(store.Authenticate(tokenA) == null && store.Authenticate(tokenNew) != null, "Pairing again invalidates the old token");
            store.Revoke("amber-otter-123abc");
            Assert(store.Authenticate(tokenNew) == null && store.Authenticate(tokenB) != null, "Revoking a connection leaves other clients unaffected");
            for (int i = 0; i < 12; i++) Assert(store.AllowAttempt("test-rate-limit"), "Rate limiter allows request " + (i + 1));
            Assert(!store.AllowAttempt("test-rate-limit"), "Pairing attempts are rate limited");
            var durable = new AppStore(store.DirectoryPath); Assert(durable.Authenticate(tokenB) != null, "Pairing survives app restart");
            var cancel = store.GenerateCode("cedar-fox-456def", 30); store.CancelCode("cedar-fox-456def"); Assert(store.Redeem("cedar-fox-456def", cancel.Code) == null, "Canceled codes are invalid");
            var timed = store.GenerateCode("cedar-fox-456def", 30);
            await Task.Delay(TimeSpan.FromSeconds(31));
            Assert(store.Redeem("cedar-fox-456def", timed.Code) == null, "Authorization codes expire after the selected duration");
            var raced = store.GenerateCode("cedar-fox-456def", 60);
            var redemptions = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => store.Redeem("cedar-fox-456def", raced.Code))));
            Assert(redemptions.Count(t => t != null) == 1, "Concurrent redemption issues exactly one token");
        }
        finally { await host.StopAsync(); await File.WriteAllLinesAsync(Path.Combine(Program.DataDirectory, "test-results.txt"), results); }
        results.Add("COMPLETE: " + results.Count + " checks passed.");
        await File.WriteAllLinesAsync(Path.Combine(Program.DataDirectory, "test-results.txt"), results);
    }
}
