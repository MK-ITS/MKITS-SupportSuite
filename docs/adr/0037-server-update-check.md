# ADR-0037: Server update check – ask the release feed daily, on by default

- **Status:** Accepted
- **Date:** 2026-12-24

## Context

Installed agents update themselves from the server (ADR-0023), but the server itself is only updated when its operator
pulls a new image. Operators who do not follow the project's releases keep running old versions, security fixes
included. The admin guide had listed an e-mail "server update available" as planned. Finding out needs a request to the
internet, which some operators do not allow.

## Decision

Owner's decision (2026-12-24): built in, **on by default**.

- Once a day (first check ten minutes after the start), the server asks the GitHub API for the latest release
  (`Mkits:Updates:ReleasesUrl`, https only) and e-mails the Admins when it is newer than the running version
  (semantic versioning; pre-releases and drafts are ignored). A development build learns about the release of its
  version.
- Each release is reported **once**: the report is recorded in the audit log (`server.update_available`), so restarts
  do not repeat it. When the history retention (ADR-0035) has deleted that record and the server still runs the older
  version, the e-mail comes again – deliberately, as a reminder (by default every 90 days).
- Redirects are not followed: the feed must answer itself, over https.
- The answer is untrusted: at most 256 KiB, only a plausible version tag is taken from it; the link in the e-mail is
  built from the official repository address, never copied from the answer.
- Sent: a request with the server's version in the User-Agent (and thereby its IP address) – no user, device or session
  data. Errors are logged and retried the next day; they never affect the server.
- Amended 2027-01-02: the answer's `Date` header is compared with the server's clock; a difference of more than a minute is
  logged and e-mailed to the Admins every day until it is gone (authenticator codes are refused then).
- `Mkits:Updates:CheckForServerUpdates=false` turns it off (e.g. without internet access).

## Consequences

- Operators learn about new versions without watching GitHub.
- One outbound request a day to `api.github.com`; documented in the admin guide (configuration, privacy) and the security
  concept.
- Updating stays the operator's step (pull the image, restart); the server never updates itself.
