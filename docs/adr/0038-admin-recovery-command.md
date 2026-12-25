# ADR-0038: Admin recovery – a command on the server, not a web page

- **Status:** Accepted
- **Date:** 2026-12-25

## Context

Admins must use two-factor authentication. Another Admin can reset a colleague's password or second factor in the web
interface, but nobody can help the **last** Admin who lost the password, the authenticator and the recovery codes, or
whose account is locked or disabled. The only way back was editing the SQLite database by hand, which is risky and
undocumented. A small installation often has a single Admin.

## Decision

- The server has a command: `dotnet MKITS.SupportSuite.Server.dll recover-admin <user name>`. In the container:
  `docker compose exec server dotnet MKITS.SupportSuite.Server.dll recover-admin <user name>`. It runs next to the server
  on the same database and exits; the web server is not started.
- It only works for accounts that are already Admins. The account:
  - gets a new generated password, printed once;
  - is unlocked and enabled;
  - has its two-factor authentication removed, so the Admin must set it up again at the next login;
  - has its security stamp renewed, which ends its other logins.
- The account changes are made in one transaction, the new password last. A failure leaves the account as it was;
  once the password is changed, it is always printed, even if the audit entry or the e-mail fails afterwards (that
  is printed as a warning).
- It is audited as `user.recovered` (actor: system), and **every Admin is told by e-mail**. A recovery nobody asked for
  therefore points to someone with access to the server.
- There is deliberately **no web route**. Running the command needs a shell on the server or in the container. That is
  the same trust as reading the first-run setup token from the log (security concept §4), and whoever has it can already
  read and change the database.
- Audit entries are appended in a write transaction, so that two processes cannot break the hash chain.

## Consequences

- A lost Admin account is recovered in one documented step, without touching the database.
- No new attack surface on the network. An attacker with a shell on the server gains nothing they did not have already,
  and the e-mail to all Admins makes the recovery visible.
- Recovering a non-Admin account stays a task for an Admin in the web interface.
