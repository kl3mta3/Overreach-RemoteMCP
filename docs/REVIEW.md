# Overreach — takeover review

Assessment of the code inherited from the Codex build, 2026-10-29. Covers security,
performance, missing tools, and the UI. File references point at `src/Overreach/`.

**Bottom line:** the core is genuinely good. The security model is thoughtful — two-layer
permissions, hashed tokens, fixed-time comparison, reparse-point blocking, CSP, origin
checks, rate limiting. Nothing here is a "stop the
presses" hole for the stated threat model (a LAN tool you pair by hand). The items below are
hardening, correctness polish, and gaps, ranked by priority.

## Implemented in the second pass (2026-10-29)

Now done in the code (suite is at 57 checks):

- **PFX encrypted at rest** with DPAPI (current-user) on Windows, ACL-only fallback elsewhere, and
  automatic migration of a pre-existing plaintext key — `AppStore.Protect/Unprotect`.
- **ID-enumeration leak closed** — `/pair/identify` now always returns `{found:true}`.
- **Persistent audit log** — writes, deletes, moves, copies, appends, service restarts, and
  PowerShell runs are appended to `audit.log` (never contents or tokens) — `AppStore.Audit`.
- **New tools:** `move_file`, `copy_file`, `append_text_file`, `hash_file`, and a **ranged**
  `read_text_file` (offset/maxBytes).
- **Certificate renewal** — a "Renew certificate" button in Server controls (`AppStore.RenewCertificate`).
- **Dark UI** across the desktop app and the pairing page; marketing copy replaced with plain
  labels; "Start sharing" → "Start server".

Still open / deliberately deferred: the hard-link TOCTOU note (inherent, documented below), an
optional 8-digit code, and an in-GUI server reachability test.

---

## Security

### Worth fixing

1. **Private key (`server.pfx`) sits on disk unencrypted.**
   `AppStore.CreateCertificate` ([AppStore.cs:67](../src/Overreach/AppStore.cs)) writes the PFX with
   a null password. It is protected only by the NTFS ACL on `%LOCALAPPDATA%\Overreach`.
   That is reasonable, but anything running as your user (or SYSTEM/admin) can lift the key and
   impersonate the server. **Fix:** wrap the PFX bytes with DPAPI
   (`ProtectedData.Protect(..., DataProtectionScope.CurrentUser)`) before writing, unprotect on
   load. Cheap, Windows-native, meaningfully raises the bar. (Cross-platform builds would need a
   fallback.)

2. **Connection-ID enumeration via `/pair/identify`.**
   The endpoint returns 404 for an unknown ID and 200 for a known one
   ([ServerHost.cs:77](../src/Overreach/ServerHost.cs)), so a LAN attacker can confirm valid IDs. The ID
   is not the secret (the 6-digit code is), and the IP rate limiter caps this at 12/min, so impact
   is low — but there is no reason to leak it. **Fix:** return `{found:true}` unconditionally and
   let `/pair/redeem` be the only gate, or fold identify into redeem entirely.

3. **No persistent audit log.**
   Activity is in-memory, capped at 150 entries, gone on restart
   ([AppStore.cs:95](../src/Overreach/AppStore.cs)). For a tool that can delete files and run PowerShell,
   an append-only on-disk log of writes/deletes/shell/service actions (connection ID, tool, path,
   result, timestamp — never contents or tokens) is worth having. Today, if something unexpected
   happens you have no record after a restart.

4. **6-digit code = ~20 bits, 5 attempts per code + 12/min per IP.**
   Fine for a code that lives 30–300s. Just noting it is the weakest secret in the chain by
   design. The locking + expiry + IP limit make brute force impractical; leave as is unless you
   want 8 digits (you mentioned 6–8 originally — 6 is fine given the limits).

### Acknowledged / acceptable for the threat model

- **Hard-link / TOCTOU on the filesystem.** `PathGuard` blocks symlinks, junctions and reparse
  points ([PathGuard.cs:50](../src/Overreach/PathGuard.cs)) but cannot stop a *local* malicious user from
  hard-linking an outside file into an allowed folder, or racing a path check. This is documented
  in the README and is inherent without an OS sandbox. Acceptable because the machine owner is
  trusted; the remote AI is the untrusted party and it cannot create hard links.
- **PowerShell escapes folder rules by design.** Off by default, per-connection, loudly labeled
  ([AgentTools.cs:284](../src/Overreach/AgentTools.cs), [MainWindow.cs:209](../src/Overreach/MainWindow.cs)). Correct.
- **`ListenAnyIP` binds all interfaces.** Expected for a LAN tool; the Windows firewall prompt is
  the gate and the README warns against port-forwarding. Fine.
- **Token hashing is plain SHA-256, not a slow KDF.** Correct choice *here* — the token is a full
  256-bit random value, so there is nothing to brute-force and a KDF would add nothing.
- **`/health` requires auth.** Slightly unusual (health checks are usually open) but harmless, and
  it keeps the server from confirming its existence to unauthenticated probes.

---

## Performance

Scale here is "a few connections, occasional calls," so none of this is urgent. For correctness
and good habits:

1. **`Snapshot()` deep-copies the whole state via JSON serialize+deserialize on every call**
   ([AppStore.cs:69-70](../src/Overreach/AppStore.cs)), and `EffectiveSettings` runs per MCP request. At
   personal scale it is microseconds; just know it is there before this ever faces real traffic.
   `Address`/`Hostname` also call `Dns.GetHostName()` on each access — cache it.

2. **`PathGuard.Check` re-walks every ancestor from the drive root on every path**
   ([PathGuard.cs:43-58](../src/Overreach/PathGuard.cs)), and `list_directory`/`find_files` call it once
   per entry ([AgentTools.cs:38](../src/Overreach/AgentTools.cs), [AgentTools.cs:84](../src/Overreach/AgentTools.cs)).
   That is O(entries × depth) stat calls. Capped (500 entries, 20k scan) so it is bounded, but a
   large deep listing does a lot of syscalls. Low priority.

3. **130 MB single-file exe.** Self-contained ASP.NET + Avalonia. This is the right trade for
   "double-click, nothing to install," but it is big. `PublishTrimmed` is off (safe default —
   trimming + reflection-heavy MCP/Avalonia is risky). Leave it unless size becomes a complaint.

---

## Missing tools & features

Original MCP surface (14 tools): `allowed_locations`, `list_directory`, `find_files`,
`read_binary_chunk`, `file_info`, `read_text_file`, `write_text_file`, `create_directory`,
`delete_file`, `system_info`, `list_processes`, `service_status`, `restart_service`,
`execute_powershell`.

Gaps I'd consider, roughly in order of usefulness:

- **`move_file` / `rename` and `copy_file`** — common and currently impossible without PowerShell.
  `move`/`rename` fits under Write; `copy` under Write; both need source+dest permission checks.
- **Ranged `read_text_file`** (offset/length or line range). Today a text file must fit entirely
  under `MaxReadBytes` or it is unreadable — there is no paging for text, though binary has it.
- **`append_text_file`** — useful for logs/notes without read-modify-write.
- **`hash_file`** (SHA-256) — verify a transferred file matches without downloading it whole.
- **Certificate renewal / rotation.** Certs expire in 2 years ([AppStore.cs:66](../src/Overreach/AppStore.cs))
  with no in-app renew path; today you'd delete the PFX and re-pair everyone. A "renew certificate"
  button (regenerate, keep connections, prompt re-trust) closes this.
- **In-GUI diagnostics** — a "test this server" action (bind check, fingerprint, reachability)
  beside the connection list, so you can confirm health without the PowerShell helper.
- **`delete_directory`** — deliberately omitted; leave it omitted unless you truly want it.

Deliberately *not* recommending a media/streaming tool: MCP is the wrong transport for large
files, and `read_binary_chunk` already covers "fetch me this image/clip in pieces."

---

## UI

The current palette is a warm editorial look: deep green sidebar `#263B34`, cream paper
`#F5F2EB`, terracotta accent `#B56C46`, gold logo mark `#D6B18D`, Georgia serif headings
([MainWindow.cs:28](../src/Overreach/MainWindow.cs), [Web/connect.css:1](../src/Overreach/Web/connect.css)). It is
coherent, but the green + terracotta + cream combination reads a little muddy / "organic tea
brand" and the serif-everywhere can feel dated for a utility.

The colors live in exactly two places, so a reskin is low-risk:
- `MainWindow.cs:28` — the `Ink / Muted / Paper / Line / Accent` brushes plus a handful of inline
  hex values (`#D6B18D`, `#3B5146`, `#465F51`, `#ECE9E1`, `#ADBBB0`…).
- `Web/connect.css:1` — the `:root` custom properties (`--ink --muted --paper --line --accent`).
- `DesktopApp.cs:16` — the Fluent accent `#476A56`.

See the proposed directions in the handoff message. Keeping both surfaces (desktop + pairing page)
on one shared token set is the main thing to preserve.
