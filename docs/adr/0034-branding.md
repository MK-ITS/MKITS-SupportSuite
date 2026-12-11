# ADR-0034: Branding – name, logo, accent color and portal text from the configuration

- **Status:** Accepted
- **Date:** 2026-12-12

## Context

Q20 (WORKPLAN) left the branding open; its default was "placeholder branding, configurable in the admin UI". The web
UI always showed the product name, and customers on the portal could not see whose support they were dealing with.
Constraints: the strict Content Security Policy (no inline styles or scripts, ADR-0020), no new upload surface on a
remote-support server, AGPL attribution kept.

## Decision

- **Configuration, not an upload form.** Like every other server setting (SMTP, recordings, rate limits) the branding
  comes from `Mkits:Branding` (environment variables `Mkits__Branding__*`); the admin settings page shows it. A change
  needs a restart. This deviates from the "admin UI" default of Q20 in one point – editing – and avoids a file upload
  endpoint, its validation and its storage.
- **Settings:** `OrganizationName` (≤ 80 characters, no control characters) for the header, page titles and the portal
  ("Remote support by …"); `LogoFile` – a plain file name in `<data>/branding/`, PNG, JPEG or WebP recognized by its
  first bytes, at most 512 KB, **no SVG** (it can carry scripts); `AccentColor` (`#RRGGBB`); `PortalText` (≤ 1,000
  characters of plain text for customers, e.g. how to reach the team). Everything is validated at startup.
- **Delivery within the CSP:** the logo is served from `/branding/logo` with the content type of its actual format, the
  colors as a small stylesheet `/branding.css` that overrides the theme variables (a lighter variant for dark mode, a
  readable button text computed from the WCAG luminance). Texts are rendered encoded, never as markup.
- **Attribution stays:** the footer keeps the product name, version and the source code link (AGPL-3.0 §13).
- **Not branded:** the clients (Windows, Linux, Android) – they show the server address the customer connects to,
  which matters more for trust than a logo, and would need the branding in the protocol.

## Consequences

- Operators can brand the web UI and the portal without code changes; the config file or the Compose environment is
  the single source, so branding is versioned with the deployment.
- Changing the branding means a restart (seconds); there is no editing in the admin UI.
- Logo files are trusted from the data directory, which only the server's administrator can write.
