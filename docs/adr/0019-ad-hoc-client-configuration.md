# ADR-0019: Ad-hoc client receives server address and code via file name

- **Status:** Accepted
- **Date:** 2026-10-17

## Context

The ad-hoc client must know which server to contact and which session code to use. It is downloaded from the portal by non-technical users. Binaries will be code-signed (ADR-0009), so they cannot be modified per download. MKITS is self-hosted, so the server address differs per operator.

## Options considered

1. **Embed data in the signed binary** (Authenticode unauthenticated attributes, as some commercial tools do) – no user interaction, but complex and fragile.
2. **Encode server host and code in the download file name** – simple, works with a signed generic binary; file names can be altered by users or browsers.
3. **User types server address and code** – always works, error-prone.

## Decision

Option 2 with option 3 as fallback: `MKITS-Support_<host>_<code>.exe`. The client tolerates browser suffixes such as ` (1)`, validates host (DNS name, optional port) and code format, and falls back to asking. The consent dialog always shows the server host and operator name.

Option 1 may be added later as an improvement without changing the protocol.

## Consequences

- One generic signed binary per platform, published with each release.
- A renamed file (or a shortcut with `--server`) could point a signed client at another server. Correction (2026-12-24):
  that is a new risk after all – an attacker's own binary is unsigned, while a renamed genuine one carries the
  publisher's signature and name, which is exactly what made similar tools popular for phishing. Mitigations:
  - the consent dialog always shows the server host and operator name;
  - every client accepts only https (plain http just for `localhost`), also with `--server`;
  - **builds for one support provider** can be made with `MkitsAllowedServers` (MSBuild property, environment
    variable or `docker build --build-arg MKITS_ALLOWED_SERVERS=support.example.com`): the allowed hosts are assembly
    metadata of the signed executable, so ad-hoc clients and installed agents refuse every other server (file name,
    `--server`, connect dialog, `--install --server`). The generic public build keeps accepting any host – a provider
    who signs their clients should build them this way.
