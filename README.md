# Seiko

[English](README.md) | [简体中文](README.zh_hans.md)

[![CI](https://github.com/Hosihikari/Seiko/actions/workflows/ci.yml/badge.svg)](https://github.com/Hosihikari/Seiko/actions/workflows/ci.yml)

Seiko is a package-based environment manager under Hosihikari: any project can use it to distribute sei. It deploys files declaratively: Seiko never runs package code — there are no install scripts or lifecycle hooks — and `sk` does not modify `PATH`, shell configuration, or system services. **Seiko** is the product name; `sei` (星) is the unit name — one package is a sei, and the English plural is also `sei`. The CLI command is `sk`, short for Seiko.

## Install

Linux and macOS (`install.sh`):

```bash
curl -fsSL https://github.com/Hosihikari/Seiko/releases/latest/download/install.sh | sh
```

Pass `install.sh` options after `sh -s --`, for example:

```bash
curl -fsSL https://github.com/Hosihikari/Seiko/releases/latest/download/install.sh \
  | sh -s -- --version vX.Y.Z --dir /path/to/bin --modify-path --dry-run
```

Windows PowerShell (`install.ps1`):

```powershell
irm https://github.com/Hosihikari/Seiko/releases/latest/download/install.ps1 | iex
```

`install.ps1` uses PowerShell parameters: `-Version vX.Y.Z`, `-Dir <path>`, `-ModifyPath`, and `-DryRun`. To pass them, invoke the script as a script block:

```powershell
$installer = irm https://github.com/Hosihikari/Seiko/releases/latest/download/install.ps1
& ([scriptblock]::Create($installer)) -Version vX.Y.Z -Dir C:\Tools\Seiko\bin -ModifyPath -DryRun
```

The installer selects the latest stable release, verifies it against `SHA256SUMS`, and installs `sk` and `seiko-mcp` to `~/.local/bin` on Unix or `%LOCALAPPDATA%\Seiko\bin` on Windows. It does not modify `PATH` unless `--modify-path` (Unix) or `-ModifyPath` (PowerShell) is passed. `--version <tag>` / `-Version <tag>` pins a release, `--dir <path>` / `-Dir <path>` chooses another directory, and `--dry-run` / `-DryRun` prints the resolved release, target paths, and checksum without downloading the archive or installing. Both scripts also accept `--base-url <url>` / `-BaseUrl <url>` (advanced; requires a pinned version).

Supported targets are `win-x64`, `win-arm64`, `win-x86`, `linux-x64`, `linux-arm64`, `linux-arm`, `linux-musl-x64`, `linux-musl-arm64`, `osx-x64`, and `osx-arm64`. The `win-x86`, `linux-arm`, and `osx-x64` builds are best-effort: a release may omit them if those build jobs fail. The glibc builds require Ubuntu 22.04 or newer; musl builds are published for x64 and arm64. The binaries are not code-signed, so a browser download may trigger Gatekeeper or SmartScreen warnings; the installer uses the release assets directly.

Verify a downloaded archive:

```bash
gh attestation verify 'sk-<version>-linux-x64.tar.gz' --repo Hosihikari/Seiko
sha256sum -c SHA256SUMS --ignore-missing
```

Upgrade by re-running the installer; uninstall by deleting `sk` and `seiko-mcp` (or `sk.exe` and `seiko-mcp.exe`) and removing the install directory from `PATH` if it was added.

## Quick start

```bash
sk init            # write seiko.conf with the default source
sk add <name>      # add a direct declaration and sync
sk list            # compare installed and locked packages
```

## Commands

### Project and deployment

| Command                                         | Description                                                                                                                                                                                                                                                                             |
| ----------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `sk init`                                       | Atomically writes a minimal `seiko.conf` with the required `schemaVersion` and the default source `official`; keep, remove, or replace it, or configure multiple sources alongside it (including self-hosted ones).                                                                     |
| `sk sync [--frozen \| --locked]`                | Reads `seiko.conf`, resolves sei from configured static indexes (local or HTTPS), selects an artifact by `rid` and artifact prerequisites, verifies SHA-256, deploys files into the install root, and writes `seiko.lock`. The resolved root is printed. `sk install` is an alias. |
| `sk add <name>[@range]... [--remove <name>]...` | Edits direct declarations and syncs in one transaction. Adding without a range records `[version, next-major)` (or the next minor for `0.y.z`); repeating `add A` re-resolves A within its range.                                                                                       |
| `sk add <path>`                                 | Installs a local `.sei` file instead; see [Local `.sei` files](#local-sei-files).                                                                                                                                                                                                       |
| `sk remove <name> [--purge]`                    | Removes a direct declaration and syncs. `--purge` moves `config/seiko/<name>.conf` and `data/seiko/<name>/` into the transaction trash and deletes them on commit; config/data are kept by default.                                                                                     |
| `sk update [name] [--latest]`                   | Updates direct declarations and syncs in one transaction; `--no-sync` updates declarations and the lock without deploying.                                                                                                                                                               |
| `sk lock [--rid <rid>]... [--universal] [--regenerate]` | Resolves the full coverage scope and writes `seiko.lock` without deploying or creating a generation; `--check` verifies without writing and `--dry-run` previews lock changes.                                                                                               |
| `sk rollback [--to <n>] [--allow-rid-change]`   | Restores a generation's config, full v3 lock, actual deployed RID, and deployment from the store; cross-RID rollback requires `--allow-rid-change`; missing target artifacts are downloaded again.                                                                                       |

### Inspect

| Command              | Description                                                                                                                                                                           |
| -------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `sk list`            | Compares the actual installed result with the project lock (`--installed`, `--locked`, or `--all-platforms` to query every platform slice).                                          |
| `sk info <name>`     | Shows versions, dependencies, and artifact counts.                                                                                                                                    |
| `sk why <name>`      | Shows dependency chains for the current platform slice (`--rid <rid>` or `--all-platforms`; identical graphs merge, diverging graphs stay separate).                                  |
| `sk tree`            | Shows the dependency graph for the current platform slice (`--rid <rid>` or `--all-platforms`; never unions dependencies across platforms).                                           |
| `sk search <term>`   | Searches sei names in the configured indexes.                                                                                                                                         |
| `sk outdated`        | Shows newer in-range, overall, and latest installable versions for the current platform (`--rid <rid>` or `--all-platforms`; installability is evaluated per platform).                |
| `sk audit [--rid <rid> \| --installed]` | Audits all locked platforms by default and merges identical source/name/version findings with their affected platform range; reports packages with unavailable security data as unknown. |

### Sources and config

| Command                       | Description                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| ----------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `sk source add\|remove\|list` | Manages sources. `add` accepts repeatable `--token-host` and repeatable `--mirror <url>` (mirrors only when creating a source); a local index path is checked to exist before the config is written, while http(s) indexes are not probed so `add` stays offline. `remove` deletes the whole source with its mirrors; edit an existing source's mirrors in `seiko.conf` or remove and add it again. `list --json` includes `mirrors`; human output is `ID\tINDEX\tMIRRORS\tTOKEN HOSTS`. |
| `sk source status [id]`       | Probes every location of the source and reports `selected` plus per-location results; a source with any usable location exits 0.                                                                                                                                                                                                                                                                                                                                                         |
| `sk config get\|set rid`      | Reads or writes the platform override.                                                                                                                                                                                                                                                                                                                                                                                                                                                   |

### Index, cache, and health

| Command                                                 | Description                                                                                                                                                                                                                                                                                                                                 |
| ------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `sk index verify [path] [--check-artifacts] [--strict]` | Validates an index directory: schema, names, versions, artifact URLs, and SHA-256. `--check-artifacts` also downloads artifact bytes and verifies the embedded `sei.json`; with `--offline` local artifacts are still verified and remote artifacts are reported as offline gaps without network access; `--strict` also fails on warnings. |
| `sk cache status\|verify\|clean`                        | Inspects the store, verifies artifacts, or removes artifacts not referenced by any registered root's current lock or its retained rollback generations. Sync and rollback re-download artifacts whose digest metadata or payload is missing or corrupt.                                                                                     |
| `sk doctor [--clean] [--strict]`                        | Checks the whole v3 lock, the current generation snapshot, managed files, direct declarations, coverage, actual deployed vs configured RID, store, and residual downloads; reports `lock updated but not deployed` and `lock generated but never deployed` as info. Only errors fail by default; `--strict` also fails on warnings. `sk check` is its read-only form. |
| `sk completion bash\|zsh\|fish\|powershell`             | Prints a completion script that calls `sk "[suggest]"`.                                                                                                                                                                                                                                                                                     |

## Behavior

### Local `.sei` files

A token passed to `sk add` is read as a path when it has a path separator, ends in `.sei`, or names an existing file (write `./x.sei` when a source also has `x`). The file may be a tar or zip artifact, detected by its bytes.

The path is stored relative to the install root (`./` and `../` allowed; an absolute path or a `file:` URL is rejected), and the file is snapshotted into `<store>/origin/<name>-<sha>.sei`. A plain `sk add <name>` drops the declaration again, and rebuilding bytes under an unchanged version is a `checksum` error. Sync output, `--dry-run`, `sk info`, and the JSON envelopes mark such entries as `origin` and not index-verified, because no index entry was compared. `--offline` accepts a path but not a name.

### Relations and resolution

Relations come in four kinds: `dependencies` (installed and kept alive), `prerequisites` (must exist, not auto-added, used to pick artifacts), `optionalPeers` (must match when present), and `conflicts`. Both version-level and artifact-level scopes are enforced, and resolving backtracks over versions and artifacts together.

Common options and modes:

- `--dry-run` reports structured `lockChanges` (including coverage changes and every lock platform) and `deploymentChanges` for the platform being deployed, plus `blocked` constraints, without downloading payloads or writing config, lock, or deployment.
- `--diagnostics` adds relation and constraint details.
- `--offline` limits work to the lock, store, and cached index metadata.
- `sync`, `add`, and `update` accept `--latest-installable` to skip versions with no artifact for the resolved graph; the default remains the highest version.
- `--adopt` keeps existing or edited files and records them as adopted; `--force` overwrites them. Both work on unmanaged paths and modified managed files; modified managed files are otherwise blocked before deployment.
- The v3 lock describes one complete solution per platform class and slices it for each `rid`/`Other`. `sk sync --frozen` replays the current slice without resolving; the declared direct set must match the lock's direct entries, and the configured `rid` must be covered by the lock. `--locked` re-resolves the current platform and fails if it differs from its locked slice. Neither replay mode rewrites the lock; `sk install` aliases `sk sync`.
- `add`, `remove`, and `update` resolve all covered platforms and deploy the configured platform atomically; `--no-sync` updates declarations and the full lock only, without downloading deployment payloads or creating a generation.
- `sk lock` solves and writes the full lock only. The lock it writes may be ahead of the deployment until the next sync.

### Sources and authentication

A source may be a local path or an http(s) index; a local source may name its directory, which then supplies `index.json`. The default index is `https://raw.githubusercontent.com/Hosihikari/SeiIndex/main/index.json` — a convenience default written by `sk init`, not the only source; multiple sources can be configured and are read in declaration order. Any static HTTPS index or local directory with the same layout works, including self-hosted and private sources. HTTP(S) sources may also define same-origin `mirrors`: each command tries the primary index and mirrors in order, sticks with the first location that provides a valid root `index.json`, and resolves relative artifact URLs against that location. `--offline` likewise picks the first location with a valid cached root. Each location uses its own host token.

Private sources use host-keyed bearer tokens: set `SEIKO_TOKEN_<HOST>` where ASCII letters and digits are uppercased and every other UTF-8 byte is written as `_XX`, for example `SEIKO_TOKEN_PACKAGES_2EEXAMPLE_2ECOM` for `packages.example.com`. Tokens are only sent over HTTPS to the index host or to hosts listed in the source's `tokenHosts`; project configuration cannot name an arbitrary environment variable.

### Downloads, cache, and offline

Downloads use a global HTTP request budget (`--jobs`, default 4), retries with backoff, Range chunking for large artifacts, `--proxy`, and cross-process resume from `<store>/.partial`. Index metadata is cached under `<store>/.metadata` for offline use.

Every selected version is cross-checked against other sources for conflicting digests of artifacts with equal conditions — except `origin` entries, whose bytes the user chose, so they carry no index cross-check.

### Store and deployment

- `sk sync` reads each artifact by its bytes as tar (plain, or compressed with deflate, zlib, gzip, or Brotli) or zip (Stored, Deflate, or Deflate64), extracts it into the content-addressed store, and deploys files into the install root.
- Local state (`schemaVersion: 4`) records the generation actually deployed and its actual deployed `rid`; `config.rid` is the platform the next operation targets. The installed result is derived from the current state, actual RID, and that generation's full v3 lock snapshot — never from the project lock, which can be ahead after `sk lock` or `--no-sync`. Queries show both sides side by side (`installedRid` is omitted until something has been deployed).
- Payload files are deployed by reflink when the filesystem supports it (APFS, btrfs, XFS), otherwise by hardlink on the same volume, otherwise by copy. The store records a SHA-256 for every file, so a corrupt cached artifact is downloaded again and `sk cache verify` checks the payload too. Hardlinked payload files must not be edited in place; editing them also edits the store.
- Unix modes are limited to `0000–0777`: setuid, setgid, and sticky bits are rejected by deployment and `sk index verify`. Extraction is capped at 100,000 entries, 1 GiB per entry, and 4 GiB total; artifact inputs are also capped at 4 GiB, whether downloaded or copied from an origin file.
- Payload paths must be unique ignoring case and Unicode normalization. A deployment that would write both `A.txt`/`a.txt` or NFC/NFD forms of one name is rejected, so roots stay consistent across case-sensitive, case-insensitive, and Unicode-normalizing volumes.

### No side effects

Seiko manages files in the install root and shared content-addressed store, not the host environment: installing, upgrading, or removing a sei never executes package code — there are no install scripts or lifecycle hooks, and `modes` only sets permission bits — and `sk` does not modify `PATH`, shell configuration, or system services. Seiko's state lives in the install root (declaration, lock, local state, and deployed files) and the store; `sk init` writes only a minimal `seiko.conf`, `--dry-run` downloads no payloads and writes no config, lock, or deployment, and mutations are committed as transactions with preview and rollback.

### Output and diagnostics

- `--json` emits a `{schemaVersion, command, data}` envelope for machine use; errors use the same envelope with an error code. Exit codes are 0 success, 1 domain error, 2 usage error; a dry-run with blockers still exits 0.
- Platform-scoped results carry `platform: {mode, rid, installedRid?}` for a single platform, or `platform: {mode}` for aggregate and all-platform output. `installedRid` appears only when an actual deployment platform exists.
- `list`, `outdated`, and `tree` return `packages` and `diagnostics`; with `--all-platforms` the package arrays move to `targets: [{rid, packages}]` and `other: {packages}`, and `tree` entries are nested nodes with `children`. `why` returns `chains` instead of `packages` (with `--all-platforms`, `targets: [{rid, chains}]` and `other: {chains}`); `audit` returns `findings` and `unknown` (each listing affected `platforms`) plus `diagnostics`. `info` and `search` return package metadata without platform context.
- Dry-run previews (`sync`, `add`, `remove`, and `update` with `--dry-run`) return `platform`, `lockChanges`, `deploymentChanges`, `blocked`, `warnings`, and external fields, with `diagnostics` only when requested and no `packages`; `lock` actions return `written`, `changed`, `lockChanges`, `deploymentChanges`, `platform`, `warnings`, and `offlineCacheBased`; `rollback --dry-run` returns `platform`, `lockChanges`, `deploymentChanges`, and rollback config/file lists. Completed `sync`/`add`/`remove`/`update` results carry `platform`, `packages`, and optional `diagnostics`. MCP tools return the same result fields without the CLI envelope, and the raw `lock` tool returns the complete v3 document.
- `sk doctor`/`sk check` findings use levels: lock/generation/managed-file damage is an error; declaration mismatch, uncovered operation platform, and deployed-vs-operation RID mismatch are warnings; lock updated but not deployed and lock generated but never deployed are info. They never access the network or re-resolve.
- `-v/--verbose` adds debug logs and demystified stack traces; `-q/--quiet` suppresses progress and log output. Progress bars appear only on an interactive stdout.

## MCP server

`seiko-mcp` exposes the same operations over stdio with full CLI parity. It is read-only by default; start it with `--allow-mutations` to register the mutating tools (`sync`, `rollback`, `add`, `remove`, `update`, source/config/cache changes). Mutation tools accept `dryRun` (return the prospective result without writing or deleting) and `offline`; `add`, `remove`, `update`, and `sync` also accept `adopt` and `force`. Every mutating call takes an explicit `root` argument; `--root <path>` sets the default install root and defaults to the current directory. `--allowed-root` and `--allowed-store` optionally restrict mutation paths, and `--audit-log <path>` appends one JSON line per call (tool, root, arguments, outcome, truncated result) without credentials.

Claude Code:

```bash
claude mcp add seiko -- seiko-mcp --root /path/to/project
```

Claude Desktop (`claude_desktop_config.json`):

```json
{
    "mcpServers": {
        "seiko": {
            "command": "seiko-mcp",
            "args": ["--root", "/path/to/project"]
        }
    }
}
```

Add `"--allow-mutations"` to `args` to enable mutation tools. `seiko-mcp --help` lists the options and `seiko-mcp --version` prints the build.

## Upgrading to lock format v3

The root lock file is `seiko.lock` (still JSON). A `seiko.lock.json` left by v0.5.x or earlier is not read, not migrated, and not overwritten; it can stay where it is. The v2 lock format is retired without an automatic migration or downgrade tool; a v3 client rejects v2 schema. Rebuild the lock explicitly:

```bash
sk lock --regenerate
sk sync
```

Existing deployment state (`schemaVersion: 3`) and its file ownership, digests, adopted files, and preserved marks are kept and upgraded to `schemaVersion: 4` by the first successful v3 sync, which also records the actual deployed RID and starts a new rollbackable generation. Generations created before the upgrade are not rollbackable. The content-addressed cache remains valid.

## Default source

The default static index is maintained in [Hosihikari/SeiIndex](https://github.com/Hosihikari/SeiIndex). `sk init` writes it as source `official` by default; this is only a convenience default, neither the only source nor a bar to adding others. Keep, remove, or replace it, or add multiple sources alongside it. Seiko does not depend on this repository: any static HTTPS index or local directory with the same layout works, so self-hosted and custom sources are supported, and private sources use the same mechanism.

## Build and test

```bash
dotnet build Seiko.slnx
dotnet test tests/Seiko.Tests/Seiko.Tests.csproj
dotnet publish src/CommandLine/Seiko.CommandLine.csproj -c Release -r win-x64 -p:PublishAot=true
dotnet publish src/McpServer/Seiko.McpServer.csproj -c Release -r win-x64 -p:PublishAot=true
```

## Layout

- `src/Seiko` — models, config, sources, resolution, store, deployment, lock.
- `src/CommandLine` — command line.
- `src/McpServer` — MCP server over stdio.
- `tests/Seiko.Tests` — fixtures and sync tests.

## License

GPL-3.0-or-later. See [LICENSE.md](LICENSE.md).
