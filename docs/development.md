# Development workflow

Practical notes for humans and AI agents working on this repository. Rules and conventions: [../AGENTS.md](../AGENTS.md).

## Build and test

```bash
dotnet restore MKITS.SupportSuite.slnx
dotnet build   MKITS.SupportSuite.slnx -c Release
dotnet test    MKITS.SupportSuite.slnx -c Release
dotnet format  MKITS.SupportSuite.slnx --verify-no-changes
```

Run the server locally: `dotnet run --project src/Server/MKITS.SupportSuite.Server` → http://localhost:5080. Data (SQLite database, keys) goes to `src/Server/MKITS.SupportSuite.Server/data/` in development – delete the folder to start fresh.

## IDE

- **Visual Studio 2026**: open `MKITS.SupportSuite.slnx`. The `.vsconfig` file prompts for the required workload (*ASP.NET and web development*). Start profile *Server* (http://localhost:5080). Hot Reload works for Blazor components.
- Rider / VS Code (C# Dev Kit) work as well; `dotnet watch --project src/Server/MKITS.SupportSuite.Server` gives hot reload on the command line.
- Keep the project IDE-neutral: no `.sln`/`.suo`/user files in the repository, settings belong in `.editorconfig` and `Directory.Build.props`.

## First login in development

Start the server, then look for the line `Open /setup and enter this one-time setup token: XXXXX-…` in the console output and open http://localhost:5080/setup. Delete `src/Server/MKITS.SupportSuite.Server/data/` to start from scratch.

## Branches and pull requests

- `main` is protected: changes only via pull request, CI checks must pass, review threads must be resolved.
- Branch names: `feat/…`, `fix/…`, `docs/…`, `chore/…`. One topic per PR; large phases are split into several PRs.
- Stacked PRs are fine (base = the previous feature branch); GitHub retargets them to `main` when the base is merged.

## Database migrations (EF Core)

The schema lives in [`MkitsDbContext`](../src/Server/MKITS.SupportSuite.Server/Infrastructure/Data/MkitsDbContext.cs) and is changed **only** through migrations in `Infrastructure/Data/Migrations/`. The server applies pending migrations automatically at startup.

**With NuGet access (normal development machine):**

```bash
dotnet tool install --global dotnet-ef
dotnet ef migrations add <PascalCaseName> \
  --project src/Server/MKITS.SupportSuite.Server \
  --output-dir Infrastructure/Data/Migrations
```

(Do not pass `--namespace`: EF would then place the model snapshot in a folder derived from the namespace.)

**Without NuGet access (e.g. sandboxed AI agents):** change the model, commit and push to your feature branch with the marker `[ef-migration:<PascalCaseName>]` in the commit message. The workflow [`ef-migration.yml`](../.github/workflows/ef-migration.yml) generates the migration and commits it back to the branch. Then `git pull`.

Rules:
- Never edit a migration that has been merged to `main` – add a new one.
- Generated migration files are marked as generated code in `.editorconfig` (style rules do not apply); the workflow adds the license header.
- SQLite cannot alter columns in place; EF Core rebuilds tables for such changes – check the generated migration for data loss.

## Diagnosing CI failures without log access

Some environments cannot download GitHub Actions logs or artifacts. The CI therefore reports problems as **check annotations**, which are available through the API:

```bash
gh api repos/MK-ITS/MKITS-SupportSuite/commits/<sha>/check-runs --jq '.check_runs[] | "\(.id) \(.name) \(.conclusion)"'
gh api repos/MK-ITS/MKITS-SupportSuite/check-runs/<id>/annotations --jq '.[] | "\(.path):\(.start_line) \(.message)"'
gh api repos/MK-ITS/MKITS-SupportSuite/actions/jobs/<id> --jq '.steps[] | "\(.name) \(.conclusion)"'
```

- Compiler errors and analyzer findings appear as annotations automatically.
- Failed tests are turned into annotations by the step *Report failed tests as annotations* (parses the TRX files).

## Tests that fail now and then

Do not run a job again until it is green: every such failure so far had a reason, and about half of them were bugs that
users with a slow computer would have seen. The workflow **Stress** (*Actions → Stress → Run workflow*, any branch) runs
the .NET and browser viewer tests (not the Android ones) several times on overloaded machines and lists what failed, how
often and why.

- A time limit in a test only matters when something is broken: make it generous (60 s), and wait for the event itself,
  never for a fixed time.
- .NET compiles code when it runs for the first time. Under load that can take longer than what the test wants to measure.
- On Windows a virus scanner may hold a program that was just written: delete test folders with `TestFolders.Delete`.

## Test helpers

| Helper | Use |
|---|---|
| `MkitsWebApplicationFactory` | full server in memory with a temporary data directory; header `X-Test-Remote-Ip` sets the client IP |
| `TestDatabase` | real SQLite database in a temp file, migrated; implements `IDbContextFactory<MkitsDbContext>` |
| `ManualTimeProvider` | deterministic clock (`Advance(...)`) for time-dependent logic |

## Agent update release key (ADR-0023)

Agents only install updates signed with the release key. One-time setup by a maintainer, **on your own computer** (never
commit or paste the private key anywhere else):

```bash
# 1. Create the key pair (ECDSA P-256)
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out agent-update.key.pem
# 2. Store the private key as repository secret (Settings → Secrets and variables → Actions)
gh secret set AGENT_UPDATE_SIGNING_KEY --repo MK-ITS/MKITS-SupportSuite < agent-update.key.pem
# 3. Commit the public key (base64 SubjectPublicKeyInfo, one line)
openssl pkey -in agent-update.key.pem -pubout -outform DER | base64 -w0 > deploy/keys/agent-update.pub
# 4. Keep agent-update.key.pem offline (password manager / safe); delete other copies
```

From then on the *Publish server image* workflow signs every agent build (`MKITS-Support.exe.manifest.json/.sig` in the
image), and release tags work ([releasing.md](releasing.md)). Agents built before step 3 have no key and must be updated once by hand (Windows: `MKITS-Agent.exe --install`, Linux: `sudo apt install ./mkits-agent_amd64.deb`).

