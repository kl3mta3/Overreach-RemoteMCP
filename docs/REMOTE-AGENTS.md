# Remote agents & background jobs — design

Status: **implemented** (desktop app + 57-check suite). Built to this spec from the Oct 2026
discussion. The job runner, long-poll, toggles, gating, audit, and UI are tested; the real-CLI
paths (subscription OAuth, `claude -p` / `codex exec`) still need a manual check on a machine with
the CLIs installed — see the last section. Target: let an approved remote AI offload work to the PC running Overreach
(PC-A) — including driving the Claude Code and Codex CLIs — and get the results back.

## Capabilities and gating

Two new capabilities, each off by default and each enforced at **both** layers (the server's
master toggle AND the connection's toggle must be on — same intersection model as PowerShell):

- **Advanced agents** — dispatch tasks to the configured agent CLIs (Claude Code / Codex / local)
  and manage those background jobs.
- **Install tools** — install/prepare the supported CLIs via `npm` / `winget` (a fixed set of
  known packages, not arbitrary installs).

Background jobs are **scoped to agents and installs**, not arbitrary async shell — so the toggles
mean something. Arbitrary one-shot commands remain the existing synchronous `execute_powershell`
(its own toggle). A job is tagged with the connection that started it; a connection can only see
and cancel its own jobs.

## Authentication — OAuth, set up once on PC-A

**Decision: OAuth (subscription) over API keys.** It lets agent work bill to a Claude / ChatGPT
subscription instead of per-token API costs — important for heavy agent use — and it means
**Overreach stores no provider secret at all**: each CLI holds its own cached session, so there's
nothing to encrypt or leak.

The one hard constraint: **OAuth sign-in is interactive and must happen on PC-A, by a human, once.**
No API can click "approve" in the provider's browser page. So:

- The operator signs in once, at app-setup time, from the Advanced agents section (below).
- After that the CLI reuses its own cached session for every job — silently, no re-login.
- The remote AI **cannot** perform the sign-in. It *can* do everything else (detect, install,
  configure, run, read output). `agent_status` reports "installed / logged in" so the AI knows
  whether it's good to go or is waiting on the operator.
- If PC-A is truly headless (no browser, nobody ever present), an **optional API-key fallback**
  covers it: a key the operator pastes, stored DPAPI-encrypted, injected into job processes only.

## Advanced agents setup UI (desktop app, PC-A)

A card in Server controls with three buttons, each opening a small modal:

- **Claude Code — Set up:** install command (`npm i -g @anthropic-ai/claude-code`), the
  `claude login` OAuth step (uses your Claude subscription), a live **installed / logged-in**
  status, and an **Open PowerShell** button that opens a real PowerShell window at PC-A to run them.
- **Codex — Set up:** same shape (`npm i -g @openai/codex`, `codex login` via ChatGPT, status,
  Open PowerShell).
- **Local — Set up** *(experimental)*: point an agent at a local / self-hosted, OpenAI-compatible
  model (Ollama, LM Studio, vLLM). Captures a base URL + model (+ optional key) and sets the env
  vars the CLI reads. Depends on the CLI supporting a custom base URL.

Plus a **Jobs** page (running jobs + a kill switch) and the two capability toggles in the normal
per-connection / server capability lists.

## MCP tools

Under **Advanced agents**:
- `agent_status()` — which agents are installed and logged in.
- `start_agent(agent, prompt, workingDirectory)` — launch `claude` / `codex` / local
  non-interactively in a permitted writable folder; returns a `jobId`.
- `await_job(jobId, maxWaitSeconds=30)` — **long-poll** (see below).
- `job_status(jobId)` / `job_output(jobId)` / `cancel_job(jobId)` / `list_jobs()`.

Under **Install tools**:
- `install_agent(agent)` — runs the known install command as a job.

## Completion model — long-poll, no transport change

Earlier I wrote that stateless MCP "can't push done." That was imprecise. "Stateless" is only the
MCP *session* mode — it governs protocol-level server→client notifications, not whether a request
can wait. The right pattern is **long-polling inside the tool call**, which is exactly the
"await a reply that's either the result or keep-waiting, then check again" flow:

- `await_job(jobId, maxWaitSeconds)` holds the call open until the job finishes **or** the window
  (capped at ~30s to stay under client/proxy timeouts) elapses.
  - Job done in time → returns status + output immediately.
  - Window elapses → returns `{status:"running", done:false}` and the AI calls `await_job` again.
- Implemented with a `TaskCompletionSource` per job, so a waiting call is **not** a blocked thread —
  it's a cheap awaited task that completes the instant the process exits.

This needs **no** change to the stateless transport and works with every MCP client. True
unsolicited server push (notify with no outstanding request) would require a stateful SSE/streamed
session that not all clients support and that adds open-connection attack surface — not worth it
when long-poll already gives the experience. Statefulness is available if a future feature needs
it, but it isn't required for this and isn't itself a security win.

## Control model — the app is the broker

The app owns every agent process; the AI never touches one directly. The AI expresses intent
through MCP tools and the app carries it out — that's the "proxied creation" idea: the AI didn't
spawn the agent, it asked the app to, so all control flows through the app. That still gives the
AI real, useful control over the agents it started:

- **Report / update:** `job_status`, `job_output` (incremental — returns new output since the last
  offset), `await_job` (long-poll for completion).
- **Stop:** `cancel_job` → the app kills the process tree. (A hard terminate, not a graceful
  "finish the current step" — Windows has no clean signal for that.)
- **Enumerate:** `list_jobs` — only the jobs this connection started.

So "end agent #abc" → the AI calls `cancel_job("abc")` and the app does the killing; "give me an
update" → the AI calls `job_output`/`await_job` and the app reports what the agent has produced.

What "some control, not full" means — because the AI and the agent share no direct channel:

- **No live stdin by default.** Agents run non-interactively (`claude -p "…"`, `codex exec "…"`):
  the task goes in up front, the agent runs to completion, output comes back. It won't block on a
  mid-run "proceed? (y/n)". If you want the AI to answer mid-run prompts, an optional
  `send_input(jobId, text)` tool can pipe a line to the agent's stdin through the app — more
  surface, so off unless enabled. Starting non-interactive is cleaner.
- **Output is pulled, not streamed.** The AI sees output when it asks; long-poll + incremental
  output makes that feel near-live, but it isn't a byte-by-byte tail.
- **Human override outranks the AI.** The GUI kill switch stops any job regardless of which
  connection owns it; the operator at PC-A is always in charge.

## Security

This is, by design, full remote control of PC-A: an agent CLI with shell + install rights is not
confined by the folder sandbox. That's the product. Mitigations: both toggles off by default and
double-gated (server ∩ connection), every job start/cancel/install audited to `audit.log`, a
concurrency cap, per-job timeouts, a GUI kill switch, and jobs visible only to the connection that
started them. OAuth means no provider secret is stored; the optional API-key fallback is
DPAPI-encrypted and injected only into the job process environment.

## Verified vs. needs a real CLI

The job runner, long-poll, toggles, gating, audit, and UI can be built and unit-tested with a
benign dummy command. The end-to-end agent paths (subscription OAuth login, `claude -p` /
`codex exec` billing to the sub rather than the API, custom local base URLs) can only be confirmed
on a machine with the CLIs installed and signed in — a manual check after the framework lands.
