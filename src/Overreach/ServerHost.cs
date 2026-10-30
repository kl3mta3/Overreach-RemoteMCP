using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;
namespace Overreach;

public sealed class ServerHost(AppStore store, bool loopbackOnly = false) : IDisposable
{
    public WebApplication? Application { get; private set; }
    private X509Certificate2? certificate;
    public bool Running => Application != null;
    public JobRunner Jobs { get; } = new JobRunner(store);
    private static string Resource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Overreach.Web." + name)!;
        using var reader = new StreamReader(stream); return reader.ReadToEnd();
    }
    public async Task StartAsync()
    {
        if (Running) return;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], ContentRootPath = store.DirectoryPath });
        builder.Logging.ClearProviders();
        certificate = store.LoadServerCertificate();
        builder.WebHost.ConfigureKestrel(server => {
            server.Limits.MaxRequestBodySize = 12 * 1024 * 1024;
            if (loopbackOnly) server.ListenLocalhost(store.Snapshot().Settings.Port, listen => listen.UseHttps(certificate));
            else server.ListenAnyIP(store.Snapshot().Settings.Port, listen => listen.UseHttps(certificate));
        });
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(Jobs);
        builder.Services.AddScoped<AgentSettings>(sp => store.EffectiveSettings((string)(sp.GetRequiredService<IHttpContextAccessor>().HttpContext?.Items["connection"] ?? throw new UnauthorizedAccessException())));
        builder.Services.AddScoped<AuditLog>(sp => new AuditLog(store, (string)(sp.GetRequiredService<IHttpContextAccessor>().HttpContext?.Items["connection"] ?? "unknown")));
        builder.Services.AddScoped<PathGuard>(sp => new(sp.GetRequiredService<AgentSettings>(), store.DirectoryPath));
        builder.Services.AddMcpServer().WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless).WithTools<AgentTools>();
        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            ctx.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            var path = ctx.Request.Path.Value ?? "";
            bool browser = path == "/" || path.StartsWith("/connect", StringComparison.Ordinal) || path.StartsWith("/pair/", StringComparison.Ordinal);
            if (browser)
            {
                if (ctx.Request.Headers.TryGetValue("Origin", out var origin) && origin != $"https://{ctx.Request.Host}") { ctx.Response.StatusCode = 403; return; }
                if (path.StartsWith("/pair/", StringComparison.Ordinal) && !store.AllowAttempt(ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown"))
                { ctx.Response.StatusCode = 429; await ctx.Response.WriteAsJsonAsync(new { error = "Too many attempts. Wait one minute before trying again." }); return; }
                await next(ctx); return;
            }
            if (ctx.Request.Headers.ContainsKey("Origin")) { ctx.Response.StatusCode = 403; return; }
            string auth = ctx.Request.Headers.Authorization.ToString();
            string? id = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && auth.Length < 160 ? store.Authenticate(auth[7..].Trim()) : null;
            if (id == null) { ctx.Response.Headers.WWWAuthenticate = "Bearer"; ctx.Response.StatusCode = 401; return; }
            ctx.Items["connection"] = id;
            string operation = ctx.Request.Path;
            if (ctx.Request.Path == "/mcp" && ctx.Request.Method == "POST" && ctx.Request.ContentLength is > 0 and <= 12582912)
            {
                ctx.Request.EnableBuffering();
                try {
                    using var json = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
                    if (json.RootElement.TryGetProperty("method", out var method)) operation = method.GetString() ?? "/mcp";
                    if (operation == "tools/call" && json.RootElement.TryGetProperty("params", out var args) && args.TryGetProperty("name", out var tool)) operation = "tool " + tool.GetString();
                    operation = new string(operation.Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '/' or ' ').Take(80).ToArray());
                } catch (JsonException) { } finally { ctx.Request.Body.Position = 0; }
            }
            await next(ctx);
            store.Log($"{id} · {operation} · HTTP {ctx.Response.StatusCode}");
        });
        app.MapGet("/", () => Results.Redirect("/connect"));
        app.MapGet("/connect", () => Results.Content(Resource("connect.html"), "text/html"));
        app.MapGet("/connect.js", () => Results.Content(Resource("connect.js"), "application/javascript"));
        app.MapGet("/connect.css", () => Results.Content(Resource("connect.css"), "text/css"));
        app.MapGet("/connect/check", () => Results.Ok(new { https = true, message = "HTTPS request succeeded. A browser exception can also allow this; verify certificate installation in your client." }));
        app.MapPost("/pair/identify", async (HttpContext ctx) =>
        {
            var body = await ReadPairBody(ctx);
            if (body == null) return Results.BadRequest(new { error = "Enter a valid connection ID." });
            // Do not reveal whether the ID exists — redeeming the code is the only gate.
            return Results.Ok(new { found = true });
        });
        app.MapPost("/pair/redeem", async (HttpContext ctx) =>
        {
            var body = await ReadPairBody(ctx);
            if (body == null || body.Code.Length != 6 || !body.Code.All(char.IsAsciiDigit)) return Results.BadRequest(new { error = "Enter a six-digit code." });
            var token = store.Redeem(body.Id, body.Code);
            if (token == null) return Results.BadRequest(new { error = "Invalid, expired, used, or locked code. Generate a new code in the server app." });
            return Results.Ok(new { id = body.Id, token, endpoint = store.Address + "/mcp", fingerprint = store.Fingerprint, certificate = Convert.ToBase64String(File.ReadAllBytes(store.CertificatePath)) });
        });
        app.MapGet("/health", () => Results.Ok(new { status = "ok", machine = store.Hostname, version = "0.2.0" }));
        app.MapMcp("/mcp");
        try { await app.StartAsync(); Application = app; store.Log($"Sharing started at {store.Address}."); }
        catch { await app.DisposeAsync(); certificate.Dispose(); certificate = null; throw; }
    }
    private static async Task<PairRequest?> ReadPairBody(HttpContext ctx)
    {
        if (!ctx.Request.HasJsonContentType() || ctx.Request.ContentLength is null or > 1024) return null;
        try {
            var body = await ctx.Request.ReadFromJsonAsync<PairRequest>();
            return body != null && body.Id is { Length: >= 6 and <= 48 } && body.Code is { Length: <= 6 } ? body : null;
        } catch (JsonException) { return null; }
    }
    public async Task StopAsync()
    {
        if (Application is not { } app) return;
        Application = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await app.StopAsync(timeout.Token); } finally { await app.DisposeAsync(); certificate?.Dispose(); certificate = null; }
        store.Log("Sharing stopped.");
    }
    public void Dispose() => StopAsync().GetAwaiter().GetResult();
    private sealed record PairRequest(string Id, string Code = "");
}
