# ADR-0036: Update health check – the new build must connect, or the previous one returns

- **Status:** Accepted
- **Date:** 2026-12-22
- **Supersedes:** ADR-0023 (rollback rule) and ADR-0025 ("no automatic rollback" on Linux) in these points

## Context

An automatic update (ADR-0023) replaces the agent on every installed device. The rollback so far:

- Windows restored the previous EXE only if the service did not reach *Running* (or stopped within ten seconds);
- Linux had none – "a broken build is fixed by the next update" (ADR-0025).

A build that starts but cannot connect to the server (a protocol, TLS or configuration bug) passed both. Such a device
is offline for good: it never sees the next update either, and someone has to visit it. Owner's decision (2026-12-22):
fix this on both platforms.

## Decision

- **Health = connected.** After its first successful connection to the server, the agent writes its build number to a
  marker in the protected update folder (`DeviceAgentOptions.UpdateHealthMarker`, `UpdateHealth.MarkConnected`).
- **The updater waits for it** for `UpdateHealth.ConnectTimeout` (three minutes) after installing:
  - Windows: the `--apply-update` process (the new build, started from the verified copy) deletes the marker, replaces
    the EXE, starts the service and polls the marker. Otherwise it stops the service and restores `MKITS-Agent.exe.previous`.
  - Linux: the transient systemd unit runs a small script (`AgentUpdater.InstallScript`): copy `/opt/mkits-agent`,
    `apt-get install` the package, poll the marker; otherwise stop the service, restore the copy, start it again.
- **A build that failed is skipped for a day** (`failed-build`: build and UTC time). Without that, every six-hour check
  would install and roll it back again; after a day it is tried once more (a network outage during the update must not
  block a good build for ever). A newer build is installed right away.
- On Linux only an installed build that did not connect is recorded as failed. A failed `apt-get` (e.g. the dpkg lock
  was held) restores the copy and is simply tried again at the next check.

## Consequences

- A broken build costs a device at most three minutes per day instead of its connection.
- After a Linux rollback, dpkg still lists the new version while the old files run; the next update or a manual
  install puts that right. `journalctl -u mkits-agent-update-<build>` shows what happened.
- A device that cannot reach the server during those three minutes (or is disabled or awaiting approval) also rolls
  back and retries the next day.
- The check proves the connection, not every feature; a build that connects but breaks a feature still needs a fixed
  release – which then reaches the device.
