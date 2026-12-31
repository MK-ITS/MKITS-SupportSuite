# ADR-0021: Elevated ad-hoc mode on Windows (temporary service + SYSTEM helper)

- **Status:** Accepted
- **Date:** 2026-10-21

## Context

The portable ad-hoc client runs with the customer's user rights. Windows isolates the secure desktop (UAC prompts,
Ctrl+Alt+Del screen, lock screen) and elevated windows from such processes (UIPI), and Ctrl+Alt+Del can only be
raised by a LocalSystem service (`SendSAS`). Supporters need all of this. ADR-0001 requires access to the physical
console including the secure desktop; docs/architecture.md describes a service + SYSTEM helper process model.

## Decision

*Restart with administrator rights* in the client starts the same EXE through a **UAC prompt answered on the device**
(`--elevate`). The elevated copy

1. verifies that the requesting client process belongs to the account it claims,
2. copies the EXE into `%ProgramData%\MKITS-SupportSuite\adhoc\<id>\` (SYSTEM + Administrators only) with the
   session parameters (pipe name, client PID and start time, user SID – no session secrets),
3. installs and starts a **temporary LocalSystem service** `MKITSSupport-<id>` (`--service`).

The service starts a **privileged helper** (`--helper`) as SYSTEM in the Windows session the client runs in
(the console or a Remote Desktop session; until PR #275 always the console, where somebody else may be logged on). The helper follows
the input desktop (Default ↔ Winlogon) with a thread that must never own a window (hence in COM's multithreaded
apartment – Windows refuses to switch desktops otherwise) and performs capture and input injection; Ctrl+Alt+Del is forwarded to the
service (SYSTEM-only pipe), which calls `SendSAS`.

For ad-hoc sessions the **unprivileged client keeps the server connection, the UI and the end-to-end keys**; it only
forwards capture and input to the helper over a named pipe. The session continues without reconnecting, consent and
security code stay valid. (Permanent agents, Phase 10, run the connection in the service instead; the helper and its
IPC are shared.)

**Pipe protection:** DACL SYSTEM + the customer's SID, network access denied, single instance created with
`FirstPipeInstance`, exactly one connection whose process id must equal the recorded client PID, and that process must have the recorded
start time; the client checks
that the server process is the EXE in the protected folder. All messages are size-limited.

**Lifetime:** the helper exits when the client disconnects (session end, client closed or crashed); the service then
deletes itself and its files (the running EXE at the next reboot). The service also stops if the client process is gone.
The service is registered with **automatic start**: a reboot during the session (supporters often ask for one) or a crash
of the service would otherwise leave it registered for good. At the next boot it starts, finds the client gone and
removes itself, also when its configuration can no longer be read. The client is recognized by process id **and start
time**, because process ids are handed out again after a reboot; a leftover service never takes another process for
its client.

## Consequences

- The customer sees and answers the UAC prompt; nothing is elevated without it (security concept §6).
- While administrator mode is active, malware running **as the same user** could try to inject into the client process
  to use the helper. This is the same trust boundary as with comparable products; the mode is time-limited to the
  session, visible in the client window, announced in the chat, and requires the customer's own UAC approval.
- An elevated shell (SYSTEM / administrator) is not offered yet; the shell keeps the user's rights.
- Code signing (ADR-0009) is needed before production so that the UAC prompt shows a verified publisher.
