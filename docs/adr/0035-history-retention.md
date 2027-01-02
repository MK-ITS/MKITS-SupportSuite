# ADR-0035: History retention – audit log, ended sessions, IP bans

- **Status:** Accepted
- **Date:** 2026-12-21

## Context

The server kept every audit entry, every ended session and every expired IP ban forever. These rows hold IP addresses,
machine and user names – personal data under the GDPR, which asks for limited storage – and failed attempts of attackers
(every one is audited) grow the SQLite database without bound. Recordings already had a retention period (ADR-0031).

The audit log is a hash chain (security concept T16): every entry contains the hash of the previous one, and the
integrity check starts from a zero hash. Deleting old entries breaks that start.

## Options considered

1. Keep everything – no change; unbounded growth and no data minimization.
2. Delete old rows and restart the check at the first remaining entry – would also accept an attacker who deletes old
   entries.
3. Delete old rows, record the deletion in the chain (`audit.purged` with the hash of the last deleted entry), and let the
   check start at zero **or** at the hash the newest purge entry names.

## Decision

Option 3, with one setting `Mkits:History:RetentionDays`, **default 90 days** (decided by the owner, 2026-12-21), `0` =
keep forever. An hourly job deletes:

- audit entries older than the period, once a day, after checking the whole chain (also with `0`) – the purge entry is
  written *before* the deletion, so a failed deletion leaves a whole chain and is retried. If the check fails, the job
  logs an error, records `audit.integrity_failed` and e-mails the Admins once per damaged spot (the record is the durable
  start of the hold, so restarts neither repeat nor extend it) and deletes no audit entries for 30 days, so the evidence can
  be exported (amended 2026-12-24 – before, retention could silently erase tampered entries once they were old);
- ended sessions that ended before the period, unless a recording still names them (recordings keep their own period);
- IP bans that expired or were lifted before the period (active and permanent bans stay).

Amended 2027-01-02: nothing is deleted – recordings neither – for a day after the server's date jumped ahead
(`RetentionGuard`): more than a day compared with the time that really passed, or at the start more than 7 days after the
last audit entry. The jump is recorded (`server.clock_jumped`, the durable start of that day) and e-mailed to the Admins. A
server that started with a wrong date used to delete everything within seconds. If the date turns out to be right, or
nobody corrects it, retention goes on after the day. Audit entries from the future, written while the date was wrong, no
longer hold up the deletion of older ones; they go together with the next entry that is old enough.

## Consequences

- The database stays bounded; old personal data disappears without manual work.
- Deleting old entries *without* a purge record is still detected by the integrity check; deleting them together with a
  forged purge entry needs rewriting the chain from there, as before (the chain is tamper-evident, not tamper-proof –
  export the audit log for long-term archiving).
- Admins who must keep evidence longer raise the setting or export the audit log (CSV) regularly.
