# Overreach — features

A self-hosted, LAN-only MCP server in a desktop app: it turns a PC you own into a permissioned,
AI-reachable worker — your agents can read/run things on it and offload jobs to agent CLIs — with
no cloud and nothing exposed to the internet. Windows x64 today; the framework is cross-platform.

## Core

- Self-hosted **MCP server over HTTPS** (Kestrel), LAN-only by default.
- Streamable-HTTP MCP transport.
- Ships as a **single self-contained `.exe`** — no .NET runtime, no install, no config files.
- Configurable port; **minimize to tray**, optional **start at sign-in**, optional **auto-start server**.

## Security & trust

- TLS with a **self-signed certificate** generated on first run (RSA-3072, SANs for hostname /
  localhost / local IPs).
- Certificate **private key encrypted at rest** with DPAPI (Windows); data directory ACL-locked to
  you, SYSTEM, and administrators.
- **Export public cert + SHA-256 fingerprint** for out-of-band trust; **renew certificate** in-app.
- **Per-connection bearer tokens** — 256-bit random, stored only as SHA-256 hashes, compared in
  fixed time.
- Strict **Origin checks**, security headers (CSP, nosniff, no-referrer), **no-store** everywhere.
- **IP rate limiting** on pairing; **no trust bootstrap over HTTP**, no cert bypass.
- **Persistent audit log** of every mutating action (writes, deletes, moves, copies, appends,
  service restarts, shell runs, agent jobs) — never file contents or tokens.

## Permissions model

- **Two layers** — the server's maximum permissions ∩ each connection's grants; the most specific
  folder rule wins, then the layers are intersected.
- **Per-folder access**: Read (list/open) · Write (create/overwrite) · Full (also delete).
- **Capability toggles** per connection and server-wide: system info, process list, service status,
  service control, PowerShell, advanced agents, install tools.
- Permission changes apply to **new requests immediately**; revoking a connection clears its token
  and blocks future requests without affecting others.

## Pairing & connections

- **Hand-pairing by a human — no companion app on the client.**
- Human-readable connection IDs (e.g. `amber-otter-a7c92e`), each with its own token, folders,
  capabilities, enable/disable, and last-seen.
- **Browser pairing page** (`/connect`): enter ID → six-digit code → receive credentials, a cert
  download (CER / PEM) with install steps, and a copy-paste connection config.
- **Time-boxed authorization codes** (30s / 60s / 3m / 5m): single-use, lock after five wrong
  attempts, expire on schedule, gone on app exit. Each pairing issues a fresh token.

## Filesystem tools (MCP)

- `allowed_locations`, `list_directory`, `find_files` (wildcard, bounded scan), `file_info`.
- `read_text_file` (whole file **or a ranged window** via offset/maxBytes), `read_binary_chunk`
  (Base64, ≤64 KiB), `hash_file` (SHA-256).
- `write_text_file`, `append_text_file`, `create_directory`, `copy_file`, `move_file`, `delete_file`.
- **Path guard**: blocks symlinks / junctions / reparse points, UNC / device / alternate-stream /
  short-name / traversal paths, and hides the app's own config directory. Read/write size caps.

## System & service tools

- `system_info` (OS, CPU, drives/free space), `list_processes` (by memory).
- `service_status` (sc query), `restart_service`.
- `execute_powershell` — **off by default**, length-capped, timed out; clearly flagged as escaping
  the folder sandbox.

## Advanced agents (offload work to agent CLIs)

- Run **Claude Code / Codex / a local agent** as background jobs on the host, dispatched by a remote
  AI — gated by two off-by-default, double-gated capabilities (**Advanced agents**, **Install tools**).
- `start_agent(agent, prompt, workingDirectory)` — runs in a permitted writable folder; the prompt
  is passed out-of-band via `$env:OVERREACH_PROMPT` (no command-line injection).
- `agent_status` — reports whether winget / Node.js / npm / Claude Code / Codex are present.
- `install_agent` — installs the supported CLIs via npm, as a job.
- **OAuth / subscription auth**: sign in once on the host; Overreach stores **no** provider secret —
  the CLI keeps its own session (optional API-key fallback for headless hosts).
- **Local agent** = your own PowerShell command for a local, OpenAI-compatible model (Ollama, LM
  Studio, …), with the task in `$env:OVERREACH_PROMPT`.

## Jobs — the broker

- The app **owns every process**; the AI drives it indirectly (the "proxied creation" model).
- `start_agent` / `install_agent` → `await_job` (**long-poll**: waits up to ~30s, returns the result
  or a keep-waiting) / `job_status` / `job_output` (incremental, by offset) / `cancel_job` / `list_jobs`.
- Long-poll needs no stateful transport and is cheap (a `TaskCompletionSource`, not a blocked thread).
- **Concurrency cap**, per-job **timeout**, bounded output; jobs are **scoped to the connection that
  started them**; the GUI **kill switch** overrides and stops any job.

## Desktop app

- Avalonia GUI, dark "clay" theme. Pages: **Overview, Shared folders, Connections, Server controls,
  Jobs, Activity.**
- Folder picker, per-folder permission dropdowns, capability toggles, copy buttons for the address /
  fingerprint / MCP URL.
- **Advanced agents setup**: an environment check (✓/✗ winget / Node / npm / Claude / Codex),
  copy-button commands, **Open PowerShell**, per-agent setup modals, and a one-line winget Node
  install.
- Activity view (session) plus the persistent `audit.log`.

## Build & ops

- One-project solution; `scripts/build.ps1` publishes the single-file exe and runs the suite.
- **57-check integration suite** (`--self-test`): certificate-validated HTTPS, pairing, token
  isolation, nested folder limits, live permission changes, every tool, and the agent/job pipeline
  (a real job run through `await_job`, ownership, cancel).
- `scripts/test-connection.ps1` reachability helper; docs in `README.md`, `REVIEW.md`,
  `REMOTE-AGENTS.md`.

## Status & honest caveats

- **Windows x64** is the tested, packaged target. The framework is cross-platform; Windows-only
  features (service control, PowerShell, DPAPI, agents) are guarded, not yet shipped elsewhere.
- The build is **unsigned**; certificates renew manually.
- Advanced agents = **full machine access while a job runs** — that's the point, and why they're
  off by default, double-gated, audited, and kill-switched.
- The real `claude -p` / `codex exec` paths (subscription OAuth, billing to the sub) need a one-time
  manual check on a host with the CLIs installed and signed in; everything else is covered by tests.
