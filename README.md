# Overreach — a Remote Access MCP

A desktop home for a private, LAN-only MCP server. You pick the folders and tools to share,
create a named connection, and pair another computer by hand over HTTPS — no companion app on the
client, no token copying through the terminal. Built with C#/.NET 10 and Avalonia (Windows x64
today; the framework is cross-platform and macOS/Linux builds are a future step).

## Project layout

```
Overreach RemoteMCP/
├─ Overreach.slnx              Solution
├─ src/Overreach/             The app (one project)
│  ├─ Program.cs           Entry point; --serve and --self-test modes
│  ├─ DesktopApp.cs        Avalonia app, tray icon, lifetime
│  ├─ MainWindow.cs        The whole GUI (code-defined, no XAML)
│  ├─ ServerHost.cs        Kestrel + HTTPS + MCP transport + pairing endpoints
│  ├─ AgentTools.cs        The 14 MCP tools
│  ├─ PathGuard.cs         Filesystem boundary enforcement
│  ├─ AppStore.cs          State, certificate, tokens, pairing codes
│  ├─ AgentSettings.cs     Settings / connection / permission model
│  ├─ SelfTests.cs         45-check integration suite (--self-test)
│  ├─ Assets/overreach.ico
│  └─ Web/                 The /connect pairing page (html, css, js)
├─ scripts/
│  ├─ build.ps1            Publish a single-file self-contained .exe
│  └─ test-connection.ps1  Reachability check from a paired client
└─ docs/
   └─ REVIEW.md            Security / performance / missing-tools assessment
```

> `work/` and `outputs/` are the original Codex scratch tree and the old 0.2 release. They are
> kept locally for reference and are git-ignored — the real project is `src/`, `scripts/`, `docs/`.

## Build

Requires the **.NET 10 SDK** on the build machine only (end users install nothing).

```powershell
# Debug build (fast)
dotnet build Overreach.slnx

# Single-file release .exe into dist\win-x64\
.\scripts\build.ps1

# Build and run the isolated integration suite (~35s; one test waits on a code expiry)
.\scripts\build.ps1 -SelfTest
```

## Run

Double-click **Overreach.exe** (or `dotnet run --project src/Overreach`). Then:

1. **Shared folders** — add local folders and set each one's maximum permission
   (Read / Write / Full).
2. **Connections** — create a device name + connection ID; grant it a subset of folders and tools.
   A new connection starts with no access.
3. **Server controls** — export the public certificate and note the SHA-256 fingerprint.
4. **Overview → Start sharing.**

Closing the window minimizes to the tray by default; **Quit Overreach** stops the server.

## Pairing another computer (done by a human, not the AI)

1. Transfer `server.cer` to the client through a trusted channel and install it as a trusted root,
   **after** comparing its SHA-256 fingerprint against the desktop app.
2. On the client, open `https://<server>:8765/connect`, enter the connection ID.
3. In the desktop app, generate a 6-digit code (30s / 60s / 3m / 5m) for that connection.
4. Enter the code in the browser before it expires; copy the resulting MCP URL + `Authorization`
   header into your AI client.

The token is shown once, stored only as a SHA-256 hash, and is unique per connection. Codes are
single-use, expire on schedule, and lock after five wrong attempts. Trust is never bootstrapped
over HTTP.

## Permissions model

Two layers — the server's approved folders/capabilities and the connection's grants — and an
operation must be allowed by **both**. The most specific folder rule wins within each layer, then
the layers are intersected. See [docs/REVIEW.md](docs/REVIEW.md) for the full behavior and the
security notes (notably: **PowerShell, when enabled, runs as your account and is not confined to
approved folders**).

## Security & status

- All 57 integration checks pass (`build.ps1 -SelfTest`).
- Threat model: a trusted LAN, paired by hand. Not hardened for exposure to the public internet;
  do not port-forward it.
- Known hardening items and gaps are tracked in [docs/REVIEW.md](docs/REVIEW.md).
- Optional **advanced agents** (Claude Code / Codex / local) run as background jobs the AI dispatches,
  inspects, and cancels through the app — off by default, double-gated (server + connection), and
  audited. Design and auth model in [docs/REMOTE-AGENTS.md](docs/REMOTE-AGENTS.md).
- The build is unsigned. Certificates expire after two years and are renewed manually today.
