using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using NuGet.Versioning;
using V3 = Seiko.LockV3;

namespace Seiko;

public sealed class SyncResult
{
    public required SeikoLock Lock { get; init; }
    public Seiko.LockV3.SeikoLock? LockV3 { get; init; }
    public required int FilesDeployed { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public int SeiInstalled => Lock.Sei.Count;
    public PreviewResult? Preview { get; init; }
    public PlatformContext? Platform { get; init; }
    public IReadOnlyList<PreviewDiagnostic> Diagnostics { get; init; } = [];
    public int ExternalItems { get; init; }
    public IReadOnlyList<string> ExternalHosts { get; init; } = [];
}

public sealed class RollbackResult
{
    public required int Generation { get; init; }
    public required int SeiInstalled { get; init; }
    public required int FilesDeployed { get; init; }
    public PlatformContext? Platform { get; init; }
}

public sealed record OutdatedSei(
    string Name,
    string Current,
    string? LatestInRange,
    string Latest,
    string? LatestInstallable,
    IReadOnlyList<OutdatedBlocker> Blockers
);

public sealed record OutdatedBlocker(string Relation, string Target, string? Range, string Source);

public sealed record CacheStatusInfo(
    int Artifacts,
    long Bytes,
    int PartialItems,
    int StagingItems,
    long StagingBytes,
    int Origins = 0,
    long OriginBytes = 0
);

public sealed record CacheFinding(string Severity, string Code, string Message, string? Path);

public sealed record CacheCleanResult(int Removed, long Bytes);

public sealed partial class SeikoClient
{
    internal const string PendingTransactionWarning =
        "an interrupted deployment transaction exists; run `sk sync` without --dry-run to recover it";

    public SyncResult Sync(
        string root,
        string? storeRoot = null,
        bool allowPrerelease = false,
        SyncMode mode = SyncMode.Normal,
        int jobs = DownloadSession.DefaultJobs,
        string? proxy = null,
        IProgress<SyncProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken cancellationToken = default,
        IReadOnlySet<string>? updateNames = null,
        bool latestInstallable = false,
        bool allowCritical = false,
        bool dryRun = false,
        bool adopt = false,
        bool force = false,
        bool offline = false,
        bool resetPreserved = false
    )
    {
        root = Path.GetFullPath(root);
        cancellationToken.ThrowIfCancellationRequested();
        if (mode == SyncMode.Frozen && latestInstallable)
        {
            throw new SeikoException(
                "--frozen and --latest-installable are mutually exclusive",
                "usage"
            );
        }

        var storePath = Path.GetFullPath(storeRoot ?? DefaultStorePath());
        // A preview reads; it does not take the root lock or register the root
        // for cache cleanup, because both leave files behind and the preview
        // promises none (ADR-0029). `rollback --dry-run` already does the same.
        using var rootLock = dryRun ? null : EnterRoot(storePath, root);
        return SyncLocked(
            root,
            storePath,
            allowPrerelease,
            mode,
            jobs,
            proxy,
            progress,
            log,
            cancellationToken,
            updateNames,
            latestInstallable,
            allowCritical,
            dryRun: dryRun,
            adopt: adopt,
            force: force,
            offline: offline,
            resetPreserved: resetPreserved
        );
    }

    private SyncResult SyncLocked(
        string root,
        string storePath,
        bool allowPrerelease,
        SyncMode mode,
        int jobs,
        string? proxy,
        IProgress<SyncProgress>? progress,
        Action<string>? log,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? updateNames,
        bool latestInstallable,
        bool allowCritical,
        DeploymentTransaction? transaction = null,
        bool dryRun = false,
        IReadOnlyList<SeiSpec>? specsOverride = null,
        IReadOnlyList<OriginSpec>? originsOverride = null,
        bool originsOverrideAllowed = false,
        bool adopt = false,
        bool force = false,
        bool offline = false,
        bool resetPreserved = false,
        SourceScope? preloaded = null,
        IReadOnlySet<string>? removedNames = null,
        IReadOnlySet<string>? authorizedNames = null,
        bool deferOfflineUnsolvable = false
    )
    {
        // A declaration-changing command resolves from local sources or
        // origins; `OfflineMetadata.Verify` below still reports every
        // dependency it cannot get from local metadata or cache.
        if (offline && mode == SyncMode.Normal && !dryRun && !originsOverrideAllowed)
        {
            throw new SeikoException(
                "offline: sync needs --locked or --frozen",
                "source"
            );
        }

        using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ownSession = preloaded?.Session is null
            ? new DownloadSession(jobs, downloadCts.Token)
            : null;
        var session = preloaded?.Session ?? ownSession!;
        session.Progress = progress;
        session.Log = log;

        // From here on the session exists; everything below runs under the
        // scope's ownership so no early failure can leak it.
        SourceScope? scope = null;
        try
        {
            return SyncLockedScoped(
                scope = new SourceScope([], ownSession),
                session,
                downloadCts,
                root,
                storePath,
                allowPrerelease,
                mode,
                jobs,
                proxy,
                progress,
                log,
                cancellationToken,
                updateNames,
                latestInstallable,
                allowCritical,
                transaction,
                dryRun,
                specsOverride,
                originsOverride,
                originsOverrideAllowed,
                adopt,
                force,
                offline,
                resetPreserved,
                preloaded,
                removedNames,
                authorizedNames,
                deferOfflineUnsolvable
            );
        }
        finally
        {
            scope?.Dispose();
        }
    }

    private SyncResult SyncLockedScoped(
        SourceScope scope,
        DownloadSession session,
        CancellationTokenSource downloadCts,
        string root,
        string storePath,
        bool allowPrerelease,
        SyncMode mode,
        int jobs,
        string? proxy,
        IProgress<SyncProgress>? progress,
        Action<string>? log,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? updateNames,
        bool latestInstallable,
        bool allowCritical,
        DeploymentTransaction? transaction,
        bool dryRun,
        IReadOnlyList<SeiSpec>? specsOverride,
        IReadOnlyList<OriginSpec>? originsOverride,
        bool originsOverrideAllowed,
        bool adopt,
        bool force,
        bool offline,
        bool resetPreserved,
        SourceScope? preloaded,
        IReadOnlySet<string>? removedNames,
        IReadOnlySet<string>? authorizedNames,
        bool deferOfflineUnsolvable = false
    )
    {
        var pendingTransaction = false;
        if (transaction is null)
        {
            var recoveryDirectory = Path.Combine(root, ".seiko");
            if (dryRun)
            {
                // Recovery writes config/lock/deployment; a preview must not
                // (ADR-0029). Detect it and let the real sync recover.
                pendingTransaction = File.Exists(
                    Path.Combine(recoveryDirectory, "transaction.json")
                );
            }
            else
            {
                Deployer.Recover(root, recoveryDirectory);
            }
        }

        // Recovery may restore or rewrite seiko.conf. Load the declaration
        // afterwards so this run resolves, locks and deploys what is on disk.
        var config = ConfigLoader.Load(root);
        var rid = TargetRid(config);
        var lockPath = Path.Combine(root, "seiko.lock");
        var existingV3 = V3.LockFile.Read(lockPath);
        var existingLock =
            existingV3 is null ? null : LockV3Projection.ToLegacy(existingV3, rid);
        var specs = specsOverride ?? config.Sei;
        if (originsOverride is not null)
        {
            config.Origin = [.. originsOverride];
        }

        if (mode is SyncMode.Frozen or SyncMode.Locked && existingV3 is null)
        {
            throw new SeikoException(
                mode == SyncMode.Frozen
                    ? "--frozen requires seiko.lock"
                    : "--locked requires seiko.lock",
                "lock"
            );
        }

        if (existingV3?.Target is { } explicitTarget)
        {
            var targetsRid = explicitTarget.Rids.Any(candidate =>
                V3.LockText.RidEquivalent(candidate, rid)
            );
            if (!targetsRid)
            {
                if (mode == SyncMode.Frozen)
                {
                    throw new SeikoException(
                        $"--frozen: lock targets rid '{string.Join(", ", explicitTarget.Rids)}', but the config selects '{rid}'; generate a lock for this platform first",
                        "lock"
                    );
                }

                var prefix = mode == SyncMode.Locked ? "--locked: " : "";
                throw new SeikoException(
                    $"{prefix}platform '{rid}' is outside lock target (target.rids: {string.Join(", ", explicitTarget.Rids)})",
                    "lock"
                );
            }
        }

        using var ownedOfflineScope =
            offline && preloaded is null
                ? BuildOperationScope(
                    config,
                    root,
                    proxy,
                    session,
                    storePath,
                    offline,
                    tolerateSourceFailures: true,
                    existingLock: existingV3,
                    ownsSession: false
                )
                : null;
        var effectivePreloaded = preloaded ?? ownedOfflineScope;

        if (offline)
        {
            // Collect every missing cached entry before resolving; the
            // pre-check shares the operation's source view and budget with the
            // formal run below. Only `--frozen` replays; every other mode
            // resolves with the options below. The proposed set, not the
            // on-disk one: an `add` has not written its declarations yet, so
            // the file would still name the old set.
            try
            {
                var operation = effectivePreloaded?.Operation;
                var verified = OfflineMetadata.Verify(
                    config,
                    storePath,
                    root,
                    specs,
                    // Only `--frozen` reads no resolver; `--locked` resolves like a
                    // normal run and then compares against the lock.
                    frozenGraph: mode == SyncMode.Frozen ? existingLock : null,
                    allowPrerelease: allowPrerelease,
                    allowCritical: allowCritical,
                    // The probe must resolve what this run will: same lock (for
                    // yanked versions it may keep), same platform and options.
                    existing: existingLock,
                    rid: rid,
                    updateNames: updateNames,
                    latestInstallable: latestInstallable,
                    originFiles: operation?.OriginFiles,
                    operation: operation,
                    sharedSources:
                        effectivePreloaded is null
                            ? null
                            : ConfiguredSources(effectivePreloaded),
                    existingV3: existingV3
                );
                if (
                    !(
                        deferOfflineUnsolvable
                        && verified.Missing.Count == 0
                        && verified.Failure is { IsUnsolvable: true }
                    )
                )
                {
                    verified.ThrowIfAny();
                }
            }
            catch (SeikoException ex) when (mode is SyncMode.Frozen or SyncMode.Locked)
            {
                throw OfflineIncomplete(ex);
            }
            catch (SeikoException ex) when (offline && dryRun)
            {
                throw OfflineCacheBasedFailure(ex);
            }
        }

        using var lockSources =
            mode == SyncMode.Frozen
                ? null
                : LockSourceSet.Open(
                    config,
                    root,
                    proxy,
                    session,
                    storePath,
                    offline,
                    mode == SyncMode.Normal && offline && !dryRun,
                    effectivePreloaded
                );

        IReadOnlyList<ResolvedSei> resolved;
        V3.SeikoLock lockFileV3;
        SeikoLock lockFile;
        IReadOnlyList<string> warnings;
        var lockChanged = false;
        var writeLock = false;

        if (mode == SyncMode.Frozen)
        {
            try
            {
                var sources =
                    effectivePreloaded is not null
                        ? (
                            effectivePreloaded.Operation ?? new V3.ResolutionOperation()
                        ).WrapAll(effectivePreloaded.Sources)
                        : LoadSources(config, root, proxy, session, storePath, offline);
                if (effectivePreloaded is null)
                {
                    scope.Sources = sources;
                }

                RequireCurrentPlatformSupported(
                    rid,
                    existingV3!.Slice(V3.ResolutionTarget.Concrete(rid)).Supported
                );
                var replayLock = LockV3Replay.SliceLock(existingV3!, rid);
                EnsureFrozenOriginIdentity(replayLock, config);
                BindLockedOrigins(sources, replayLock);
                resolved = LockReplay.Resolve(sources, replayLock, specs);
                lockFileV3 = existingV3!;
                lockFile = replayLock;
                warnings = Retirement.Warnings(resolved);
                if (offline)
                {
                    warnings = warnings.Concat([OfflineCacheWarning]).ToList();
                }
            }
            catch (SeikoException ex) when (offline)
            {
                throw OfflineCacheBasedFailure(ex);
            }
        }
        else if (mode == SyncMode.Locked)
        {
            try
            {
                var target = V3.ResolutionTarget.Concrete(rid);
                var current = ResolveTargetPlatform(
                    lockSources!,
                    specs,
                    target,
                    existingV3,
                    allowPrerelease,
                    updateNames,
                    latestInstallable,
                    allowCritical
                );
                var difference = LockV3Replay.ComparePlatform(existingV3!, target, current, specs);
                if (difference is not null)
                {
                    throw new SeikoException(
                        $"--locked: lock is out of date ({difference})",
                        "lock"
                    );
                }

                resolved = RequireCurrentPlatform(rid, current);
                lockFileV3 = existingV3!;
                lockFile = LockV3Replay.SliceLock(existingV3!, rid);
                warnings = current.Warnings;
                if (offline)
                {
                    warnings = warnings.Concat([OfflineCacheWarning]).ToList();
                }
            }
            catch (SeikoException ex) when (offline)
            {
                throw OfflineCacheBasedFailure(ex);
            }
        }
        else
        {
            try
            {
                if (existingV3 is null)
                {
                    var full = ResolveAllPlatforms(
                        lockSources!,
                        specs,
                        allowPrerelease,
                        updateNames,
                        latestInstallable,
                        allowCritical,
                        null,
                        null,
                        false
                    );
                    resolved = RequireCurrentPlatform(rid, CurrentPlatform(full, rid));
                    lockFileV3 = full.Lock;
                    lockFile = LockV3Replay.SliceLock(lockFileV3, rid);
                    warnings = full.Warnings;
                    lockChanged = true;
                    writeLock = true;
                }
                else if (!LockV3Replay.DirectDeclarationsSatisfied(existingV3, specs))
                {
                    var full = ResolveAllPlatforms(
                        lockSources!,
                        specs,
                        allowPrerelease,
                        updateNames,
                        latestInstallable,
                        allowCritical,
                        existingV3,
                        existingV3.Target?.Rids,
                        false
                    );
                    EnsureRemoveKeepsSelections(
                        existingV3,
                        full,
                        removedNames,
                        authorizedNames
                    );
                    EnsureOriginDigestsUnchanged(existingV3, root, full);
                    LockDiff.EnsureNoCoverageLoss(existingV3, full.Lock, full);
                    resolved = RequireCurrentPlatform(rid, CurrentPlatform(full, rid));
                    lockChanged = !string.Equals(
                        V3.LockFile.Serialize(existingV3),
                        V3.LockFile.Serialize(full.Lock),
                        StringComparison.Ordinal
                    );
                    lockFileV3 = lockChanged ? full.Lock : existingV3;
                    lockFile = LockV3Replay.SliceLock(lockFileV3, rid);
                    warnings = full.Warnings;
                    writeLock = lockChanged;
                }
                else
                {
                    var target = V3.ResolutionTarget.Concrete(rid);
                    var current = ResolveTargetPlatform(
                        lockSources!,
                        specs,
                        target,
                        existingV3,
                        allowPrerelease,
                        updateNames,
                        latestInstallable,
                        allowCritical
                    );
                    var difference = LockV3Replay.ComparePlatform(
                        existingV3,
                        target,
                        current,
                        specs
                    );
                    // A plain sync may reuse an unchanged current-platform
                    // selection, but an explicit update must solve the full
                    // coverage: another platform can move even when this one
                    // stays put.
                    if (difference is null && updateNames is null)
                    {
                        resolved = RequireCurrentPlatform(rid, current);
                        if (existingV3 is not null && resolved.Count > 0)
                        {
                            EnsureOriginDigestsUnchanged(existingV3, root, resolved);
                        }

                        lockFileV3 = existingV3!;
                        lockFile = LockV3Replay.SliceLock(existingV3!, rid);
                        warnings = current.Warnings;
                        writeLock = false;
                    }
                    else
                    {
                        var full = ResolveAllPlatforms(
                            lockSources!,
                            specs,
                            allowPrerelease,
                            updateNames,
                            latestInstallable,
                            allowCritical,
                            existingV3,
                            existingV3.Target?.Rids,
                            false
                        );
                        EnsureRemoveKeepsSelections(
                            existingV3,
                            full,
                            removedNames,
                            authorizedNames
                        );
                        EnsureOriginDigestsUnchanged(existingV3, root, full);
                        LockDiff.EnsureNoCoverageLoss(existingV3, full.Lock, full);
                        resolved = RequireCurrentPlatform(rid, CurrentPlatform(full, rid));
                        lockChanged = !string.Equals(
                            V3.LockFile.Serialize(existingV3),
                            V3.LockFile.Serialize(full.Lock),
                            StringComparison.Ordinal
                        );
                        lockFileV3 = lockChanged ? full.Lock : existingV3;
                        lockFile = LockV3Replay.SliceLock(lockFileV3, rid);
                        warnings = full.Warnings;
                        writeLock = lockChanged;
                    }
                }
            }
            catch (SeikoException ex) when (offline && dryRun)
            {
                throw OfflineCacheBasedFailure(ex);
            }
        }

        var totalBytes = 0L;
        foreach (var sei in resolved)
        {
            // Per-artifact sizes are checked against MaxEntryBytes by the
            // verifier, but the sum of many valid artifacts can still leave the
            // range; the figure only drives progress (ADR-0017).
            totalBytes = ExternalFiles.SaturatingAdd(
                totalBytes,
                Math.Max(0L, sei.Artifact.Source.Size)
            );
        }

        session.SeiTotal = resolved.Count;
        session.TotalBytes = totalBytes;
        progress?.Report(
            new SyncProgress(SyncPhase.Resolved, null, 0, totalBytes, 0, resolved.Count)
        );

        // An offline preview checks that HTTP artifacts are cached; constructing
        // or reading the store must not create its directory or lock files.
        Store? store = null;
        if (offline)
        {
            try
            {
                store = new Store(storePath);
                OfflineMetadata.EnsureArtifacts(store, resolved);
            }
            catch (SeikoException ex) when (dryRun || mode is SyncMode.Frozen or SyncMode.Locked)
            {
                throw OfflineCacheBasedFailure(ex);
            }
        }

        if (dryRun)
        {
            var previewWarnings = pendingTransaction
                ? warnings.Concat([PendingTransactionWarning]).ToList()
                : warnings;
            return new SyncResult
            {
                Lock = lockFile,
                LockV3 = lockFileV3,
                FilesDeployed = 0,
                Warnings = previewWarnings,
                Preview = Preview(
                    existingLock,
                    lockFile,
                    existingV3,
                    lockFileV3,
                    rid,
                    resolved,
                    mode,
                    previewWarnings,
                    resetPreserved,
                    ReadStateRecords(root),
                    PlatformViews.ReadInstalledSnapshot(root)
                ),
            };
        }

        // Report conflicts before downloading anything; a later deploy still
        // re-checks against the on-disk state.
        store ??= new Store(storePath);
        var stored = DownloadAll(store, resolved, session, downloadCts);
        cancellationToken.ThrowIfCancellationRequested();

        // The bytes were just verified; snapshotting them now keeps the
        // granted generation reproducible even for a version that was picked
        // up by a plain sync rather than an `add` (ADR-0044).
        if (mode == SyncMode.Normal)
        {
            CaptureOrigins(storePath, resolved);
        }

        progress?.Report(
            new SyncProgress(
                SyncPhase.Deploying,
                null,
                totalBytes,
                totalBytes,
                resolved.Count,
                resolved.Count
            )
        );
        var deployedSei = stored
            .Select(item => new DeployedSei(
                item.Sei.Name,
                item.Sei.Version,
                item.Stored.Directory,
                item.Stored.Manifest,
                item.Stored.Digests
            ))
            .ToList();
        var stateDirectory = Path.Combine(root, ".seiko");
        var deployment = transaction is null
            ? Deployer.Deploy(
                root,
                deployedSei,
                stateDirectory,
                lockFile,
                writeLock: writeLock,
                adopt: adopt,
                force: force,
                resetPreserved: resetPreserved,
                lockV3: lockFileV3,
                deployedRid: rid
            )
            : Deployer.DeployInTransaction(
                root,
                deployedSei,
                stateDirectory,
                lockFile,
                transaction,
                writeLock: writeLock,
                adopt: adopt,
                force: force,
                resetPreserved: resetPreserved,
                lockV3: lockFileV3,
                deployedRid: rid
            );

        var described = new List<PreviewDiagnostic>();
        foreach (var sei in resolved.OrderBy(sei => sei.Name, StringComparer.Ordinal))
        {
            Describe(sei, described);
        }

        // The real sync reports the materialized manifests, not the index's
        // derived summary: the manifest is the authority (ADR-0037). A summary
        // that disagrees is surfaced as a warning, not a block.
        var resultWarnings = warnings;
        var externalWarnings = new List<string>();
        foreach (var (sei, storedSei) in stored)
        {
            var entry = IndexArtifactFor(sei);
            if (
                entry.External is { } declared
                && !ExternalSummaryMatches(declared, storedSei.Manifest.Artifact)
            )
            {
                externalWarnings.Add(
                    $"{sei.Name}: index external summary does not match sei.json; using the manifest"
                );
            }
        }

        if (externalWarnings.Count > 0)
        {
            resultWarnings = warnings.Concat(externalWarnings).ToList();
        }

        var external = SummarizeExternal(stored.Select(item => item.Stored.Manifest));
        return new SyncResult
        {
            Lock = lockFile,
            LockV3 = lockFileV3,
            FilesDeployed = deployment.FileCount,
            Warnings = resultWarnings,
            Diagnostics = described,
            ExternalItems = external.Items,
            ExternalHosts = external.Hosts,
            Platform = PlatformViews.SingleContext(lockFileV3, rid, rid),
        };
    }

    private static (int Items, IReadOnlyList<string> Hosts) SummarizeExternal(
        IEnumerable<SeiManifest> manifests
    )
    {
        var hosts = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = 0;
        foreach (var manifest in manifests)
        {
            items += ExternalFiles.Count(manifest.Artifact);
            foreach (var host in ExternalFiles.Hosts(manifest.Artifact))
            {
                hosts.Add(host);
            }
        }

        return (items, hosts.ToList());
    }

    private static void Describe(ResolvedSei sei, List<PreviewDiagnostic> diagnostics)
    {
        var rid = sei.Artifact.Rid ?? "*";
        // Local files are not cross-checked against an index entry, so the
        // preview says so rather than implying the usual verification.
        // Only a real origin artifact is unverified; an indexed artifact may
        // carry the same field purely as display data.
        var origin =
            SourceInterop.IsOrigin(sei.Source) && sei.Artifact.OriginPath is { } path
                ? $"; from origin {path}, not index-verified"
                : "";
        diagnostics.Add(
            new PreviewDiagnostic(
                sei.Name,
                "artifact",
                $"selected {sei.Artifact.Source.Sha256} from source '{sei.Source.Id}' (rid {rid}){origin}"
            )
        );

        if (sei.GroupIndex is { } groupIndex)
        {
            diagnostics.Add(
                new PreviewDiagnostic(
                    sei.Name,
                    "artifact-group",
                    $"selected dependency group #{groupIndex}"
                )
            );
        }

        foreach (var dependency in sei.Entry.Dependencies)
        {
            diagnostics.Add(
                new PreviewDiagnostic(
                    sei.Name,
                    "dependency",
                    $"requires {dependency.Name} {dependency.Version ?? "*"} (version scope)"
                )
            );
        }

        foreach (var prerequisite in sei.Entry.Prerequisites)
        {
            diagnostics.Add(
                new PreviewDiagnostic(
                    sei.Name,
                    "prerequisite",
                    $"needs {prerequisite.Name} {prerequisite.Version ?? "*"} (version scope)"
                )
            );
        }

        foreach (var peer in sei.Entry.OptionalPeers)
        {
            diagnostics.Add(
                new PreviewDiagnostic(
                    sei.Name,
                    "optional-peer",
                    $"constrains {peer.Name} {peer.Version ?? "*"} when present (version scope)"
                )
            );
        }

        foreach (var dependency in sei.Artifact.Dependencies ?? [])
        {
            diagnostics.Add(
                new PreviewDiagnostic(
                    sei.Name,
                    "artifact-dependency",
                    $"requires {dependency.Name} {dependency.Version ?? "*"} (artifact scope)"
                )
            );
        }

        foreach (var prerequisite in sei.Artifact.Prerequisites ?? [])
        {
            diagnostics.Add(
                new PreviewDiagnostic(
                    sei.Name,
                    "artifact-prerequisite",
                    $"needs {prerequisite.Name} {prerequisite.Version ?? "*"} to match this artifact"
                )
            );
        }

        foreach (var peer in sei.Artifact.OptionalPeers ?? [])
        {
            diagnostics.Add(
                new PreviewDiagnostic(
                    sei.Name,
                    "artifact-optional-peer",
                    $"constrains {peer.Name} {peer.Version ?? "*"} when present (artifact scope)"
                )
            );
        }

        foreach (var conflict in sei.Entry.Conflicts)
        {
            diagnostics.Add(
                new PreviewDiagnostic(
                    sei.Name,
                    "conflict",
                    $"excludes {conflict.Name} {conflict.Version ?? "*"}"
                )
            );
        }

        foreach (var conflict in sei.Artifact.Conflicts ?? [])
        {
            diagnostics.Add(
                new PreviewDiagnostic(
                    sei.Name,
                    "artifact-conflict",
                    $"excludes {conflict.Name} {conflict.Version ?? "*"} for this artifact"
                )
            );
        }

        if (DependencyGroups.At(sei.Artifact, sei.GroupIndex) is { } group)
        {
            foreach (var dependency in group.Dependencies ?? [])
            {
                diagnostics.Add(
                    new PreviewDiagnostic(
                        sei.Name,
                        "group-dependency",
                        $"requires {dependency.Name} {dependency.Version ?? "*"} (group scope)"
                    )
                );
            }

            foreach (var prerequisite in group.Prerequisites ?? [])
            {
                diagnostics.Add(
                    new PreviewDiagnostic(
                        sei.Name,
                        "group-prerequisite",
                        $"needs {prerequisite.Name} {prerequisite.Version ?? "*"} to match this group"
                    )
                );
            }

            foreach (var peer in group.OptionalPeers ?? [])
            {
                diagnostics.Add(
                    new PreviewDiagnostic(
                        sei.Name,
                        "group-optional-peer",
                        $"constrains {peer.Name} {peer.Version ?? "*"} when present (group scope)"
                    )
                );
            }

            foreach (var conflict in group.Conflicts ?? [])
            {
                diagnostics.Add(
                    new PreviewDiagnostic(
                        sei.Name,
                        "group-conflict",
                        $"excludes {conflict.Name} {conflict.Version ?? "*"} for this group"
                    )
                );
            }
        }
    }

    private static PreviewResult Preview(
        SeikoLock? existing,
        SeikoLock proposed,
        V3.SeikoLock? existingV3,
        V3.SeikoLock proposedV3,
        string rid,
        IReadOnlyList<ResolvedSei> resolved,
        SyncMode mode,
        IReadOnlyList<string> warnings,
        bool resetPreserved,
        IReadOnlyDictionary<string, DeployedFile> state,
        InstalledSnapshot installed,
        bool noDeployment = false
    )
    {
        var previous = existing?.Sei.ToDictionary(sei => sei.Name, StringComparer.Ordinal)
            ?? new Dictionary<string, LockedSei>(StringComparer.Ordinal);
        var current = proposed.Sei.ToDictionary(sei => sei.Name, StringComparer.Ordinal);
        var changes = new List<PlannedChange>();

        foreach (var sei in resolved.OrderBy(sei => sei.Name, StringComparer.Ordinal))
        {
            previous.TryGetValue(sei.Name, out var old);
            // Same bytes under a different group is not a keep: the group
            // decides which relations the install carries, and `remove`
            // already refuses to switch it silently. The preview has to show
            // the same switch, or the plan hides work the run will do.
            var groupChanged = old is not null && old.Artifact.Group != sei.GroupIndex;
            var action =
                old is null ? "add"
                : VersionIdentity.Equivalent(old.Version, sei.Version)
                && string.Equals(
                    old.Artifact.Sha256,
                    sei.Artifact.Source.Sha256,
                    StringComparison.OrdinalIgnoreCase
                )
                && !groupChanged
                    ? "keep"
                : "update";
            if (action == "keep" && mode != SyncMode.Normal)
            {
                action = "replay";
            }

            changes.Add(
                new PlannedChange(
                    action,
                    sei.Name,
                    old?.Version,
                    sei.Version,
                    sei.Source.Id,
                    sei.Artifact.Source.Sha256,
                    !SourceInterop.IsOrigin(sei.Source)
                )
            );
        }

        foreach (
            var removed in previous
                .Keys.Where(name => !current.ContainsKey(name))
                .OrderBy(name => name, StringComparer.Ordinal)
        )
        {
            changes.Add(
                new PlannedChange("remove", removed, previous[removed].Version, null, null, null)
            );
        }

        var blocked = new List<PreviewBlock>();
        foreach (var sei in resolved.OrderBy(sei => sei.Name, StringComparer.Ordinal))
        {
            var index = sei.Source.GetSei(sei.Name);
            if (index is null)
            {
                continue;
            }

            var highest = index
                .Versions.Select(entry =>
                    (
                        Entry: entry,
                        Version: NuGetVersion.TryParse(entry.Version, out var parsed)
                            ? parsed
                            : null
                    )
                )
                .Where(item => item.Version is not null && !item.Entry.Yanked)
                .OrderByDescending(item => item.Version)
                .FirstOrDefault();
            if (highest.Version is null || highest.Version <= sei.ParsedVersion)
            {
                continue;
            }

            blocked.Add(
                new PreviewBlock(
                    "newer-version",
                    $"{sei.Name} {highest.Version.ToNormalizedString()} is available; the graph keeps {sei.Version}"
                )
            );
        }

        var diagnostics = new List<PreviewDiagnostic>();
        foreach (var sei in resolved.OrderBy(sei => sei.Name, StringComparer.Ordinal))
        {
            Describe(sei, diagnostics);
        }

        // Preserve paths are mirrored by the index, so the plan can name them
        // without opening an artifact. This list is human-readable output
        // only; changes[] keeps its per-sei shape (ADR-0016). Two things mean
        // the path is *not* left alone after all: --reset-preserved replaces
        // it and manages it, and a record carrying the reset mark is still
        // managed even without the flag. A path that is in the state without
        // the mark was managed by an older version and is about to leave
        // management; it is already a change, but the line still explains it.
        // A state record may itself be null (the deployment reports that as a
        // missing record), so the mark is read defensively.
        var preserved = resolved
            .OrderBy(sei => sei.Name, StringComparer.Ordinal)
            .SelectMany(sei =>
                (IndexArtifactFor(sei).Preserve ?? [])
                    .Where(path =>
                        !resetPreserved
                        && !(
                            state.TryGetValue(path, out var record) && record is { Preserved: true }
                        )
                    )
                    .Select(path => new PreviewPreserve(sei.Name, path))
            )
            .ToList();

        // External payload comes from index summaries when present, or from
        // the entry's own declarations; nothing is downloaded for the plan.
        // With neither, the index cannot tell us and zero would be a lie.
        var externalHosts = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var externalUnknown = new List<string>();
        var externalItems = 0;
        var externalBytes = 0L;
        foreach (var sei in resolved)
        {
            var artifact = IndexArtifactFor(sei);
            // Declarations are the source of truth; the summary is only a
            // stand-in for indexes that never mirrored them (ADR-0037).
            if (artifact.ExternalFiles is not null || artifact.ExternalArchives is not null)
            {
                var manifest = new ArtifactManifest
                {
                    ExternalFiles = artifact.ExternalFiles,
                    ExternalArchives = artifact.ExternalArchives,
                };
                var external = ExternalFiles.Summarize(manifest);
                externalItems = ExternalFiles.SaturatingAdd(
                    externalItems,
                    ExternalFiles.Count(manifest)
                );
                externalBytes = ExternalFiles.SaturatingAdd(externalBytes, external.Size);
                foreach (var host in external.Hosts)
                {
                    externalHosts.Add(host);
                }

                continue;
            }

            if (artifact.External is { } summary)
            {
                externalItems = ExternalFiles.SaturatingAdd(
                    externalItems,
                    ExternalFiles.SaturatingAdd(summary.Files, summary.Archives)
                );
                externalBytes = ExternalFiles.SaturatingAdd(externalBytes, summary.Size);
                foreach (var host in summary.Hosts)
                {
                    externalHosts.Add(host);
                }

                continue;
            }

            externalUnknown.Add(sei.Name);
        }

        return new PreviewResult
        {
            Changes = changes,
            LockChanges = LockPreview.DiffLock(existingV3, proposedV3),
            DeploymentChanges =
                noDeployment
                    ? []
                    : LockPreview.DiffDeployment(installed, proposedV3, rid),
            Platform = PlatformViews.SingleContext(proposedV3, rid, installed.Rid),
            DeploymentPlatform = PlatformViews.NormalizeRid(rid),
            Blocked = blocked,
            Diagnostics = diagnostics,
            Warnings = warnings,
            Preserved = preserved,
            ExternalItems = externalItems,
            ExternalBytes = externalBytes,
            ExternalHosts = externalHosts.ToList(),
            ExternalUnknown = externalUnknown,
        };
    }

    private static ArtifactEntry IndexArtifactFor(ResolvedSei sei) =>
        sei.Entry.Artifacts?.FirstOrDefault(artifact =>
            artifact is not null
            && string.Equals(
                artifact.Source?.Sha256,
                sei.Artifact.Source.Sha256,
                StringComparison.OrdinalIgnoreCase
            )
        )
        ?? sei.Artifact;

    // The generation number out of a state the strict reader rejects, so list
    // can still say which generation is current. Null when even that fails.
    private static LocalState? LenientState(string statePath)
    {
        try
        {
            return JsonSerializer.Deserialize(
                File.ReadAllBytes(statePath),
                SeikoJsonContext.Default.LocalState
            );
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The deployed records a preview needs to describe the plan honestly. A
    // missing state means "nothing was deployed yet". A present but unreadable
    // one is an error rather than an empty set: the real run fails on the same
    // bytes, and silence would make the plan claim a clean slate.
    private static IReadOnlyDictionary<string, DeployedFile> ReadStateRecords(string root)
    {
        var state = ReadCurrentState(root);
        return state is null
            ? new Dictionary<string, DeployedFile>(StringComparer.Ordinal)
            : state.Files;
    }

    // Reads the current state under the deployment's own rules: the same
    // schema gate and the same two shape checks. Every preview and list uses
    // this, so none of them can be greener than the run they describe
    // (ADR-0029, ADR-0040). Null when the root was never deployed.
    private static LocalState? ReadCurrentState(string root)
    {
        var path = Path.Combine(root, ".seiko", "state.json");
        if (!File.Exists(path))
        {
            return null;
        }

        LocalState? state;
        try
        {
            state = JsonSerializer.Deserialize(
                File.ReadAllBytes(path),
                SeikoJsonContext.Default.LocalState
            );
        }
        catch (JsonException ex)
        {
            throw new SeikoException($"invalid deployment state ({ex.Message})", "io", ex);
        }

        if (state is null)
        {
            throw new SeikoException("invalid deployment state", "io");
        }

        if (!DeploymentState.IsReadableSchema(state.SchemaVersion))
        {
            throw new SeikoException(
                $"unsupported deployment state schemaVersion {state.SchemaVersion}",
                "io"
            );
        }

        if (state.Files is null)
        {
            // The deployment rejects a state without a file list, so a reader
            // cannot treat it as "nothing deployed".
            throw new SeikoException("deployment state has no file list", "io");
        }

        foreach (var (relative, record) in state.Files)
        {
            if (record is null)
            {
                throw new SeikoException($"deployment state has no record for {relative}", "io");
            }
        }

        DeploymentState.RequireRecordedRid(state, "deployment state");
        return state;
    }

    private static bool ExternalSummaryMatches(
        ExternalSummary declared,
        ArtifactManifest? manifest
    ) => ExternalFiles.SummaryMatches(declared, manifest);

    private static List<(ResolvedSei Sei, StoredSei Stored)> DownloadAll(
        Store store,
        IReadOnlyList<ResolvedSei> resolved,
        DownloadSession session,
        CancellationTokenSource downloadCts
    )
    {
        Exception? firstError = null;
        // Starting every EnsureAsync at once opens one artifact lock per
        // package before any HTTP slot is taken, so the handle peak would grow
        // with the graph regardless of --jobs (ADR-0017 bounds requests, not
        // handles). Admit only as many ensures as there are jobs; the rest
        // enter as earlier ones finish.
        var bound = Math.Max(1, session.Jobs);
        using var slots = new SemaphoreSlim(bound, bound);
        var tasks = resolved
            .Select(async sei =>
            {
                await slots.WaitAsync(downloadCts.Token).ConfigureAwait(false);
                try
                {
                    return (
                        Sei: sei,
                        Stored: await store
                            .EnsureCountedAsync(sei, session, downloadCts.Token)
                            .ConfigureAwait(false)
                    );
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref firstError, ex, null);
                    downloadCts.Cancel();
                    throw;
                }
                finally
                {
                    slots.Release();
                }
            })
            .ToArray();

        try
        {
            Task.WhenAll(tasks).GetAwaiter().GetResult();
        }
        catch
        {
            downloadCts.Cancel();
            try
            {
                Task.WhenAll(tasks).GetAwaiter().GetResult();
            }
            catch
            {
                // Preserve the first failure below.
            }

            if (firstError is not null)
            {
                ExceptionDispatchInfo.Capture(firstError).Throw();
            }

            throw;
        }

        return tasks.Select(task => task.Result).ToList();
    }

    public SyncResult Add(
        string root,
        string specification,
        string? storeRoot = null,
        bool allowPrerelease = false,
        int jobs = DownloadSession.DefaultJobs,
        string? proxy = null,
        IProgress<SyncProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken cancellationToken = default,
        bool latestInstallable = false,
        bool allowCritical = false,
        bool dryRun = false,
        bool adopt = false,
        bool force = false,
        bool offline = false,
        bool resetPreserved = false,
        bool noSync = false
    ) =>
        AddMany(
            root,
            [specification],
            remove: null,
            storeRoot,
            allowPrerelease,
            jobs,
            proxy,
            progress,
            log,
            cancellationToken,
            latestInstallable,
            allowCritical,
            dryRun,
            adopt,
            force,
            offline,
            resetPreserved,
            noSync
        );

    public SyncResult AddMany(
        string root,
        IReadOnlyList<string> specifications,
        IReadOnlyList<string>? remove = null,
        string? storeRoot = null,
        bool allowPrerelease = false,
        int jobs = DownloadSession.DefaultJobs,
        string? proxy = null,
        IProgress<SyncProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken cancellationToken = default,
        bool latestInstallable = false,
        bool allowCritical = false,
        bool dryRun = false,
        bool adopt = false,
        bool force = false,
        bool offline = false,
        bool resetPreserved = false,
        bool noSync = false
    )
    {
        root = Path.GetFullPath(root);
        var storePath = Path.GetFullPath(storeRoot ?? DefaultStorePath());
        var workingDirectory = Directory.GetCurrentDirectory();
        var additions = specifications
            .Select(specification =>
                ParseAddSpecification(specification, root, workingDirectory, storePath)
            )
            .ToList();
        var removals = (remove ?? [])
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (additions.Count == 0 && removals.Count == 0)
        {
            throw new SeikoException("add requires at least one sei or --remove", "usage");
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var rootLock = dryRun ? null : EnterRoot(storePath, root);
        RecoverUnlessPreview(root, dryRun);

        var config = ConfigLoader.Load(root);
        var removedNames = removals.ToHashSet(StringComparer.Ordinal);
        var preexistingNames = config
            .Sei.Select(spec => spec.Name)
            .ToHashSet(StringComparer.Ordinal);
        var originTargets = new List<OriginSpec>();

        // Only bare tokens can be ambiguous, and only against a configured
        // source: the entry's own origin declaration is not a second meaning.
        // Identity comes first, so a known package is never re-guessed from
        // the file name (ADR-0044).
        var bare = additions
            .Where(addition =>
                addition.Path is not null
                && !addition.Raw.Contains('/', StringComparison.Ordinal)
                && !addition.Raw.Contains('\\', StringComparison.Ordinal)
            )
            .ToList();

        // Paths are read before anything is written: the manifest supplies the
        // name the declaration is filed under, and it must be the only one
        // giving that name (ADR-0044).
        foreach (var addition in additions.Where(addition => addition.Path is not null))
        {
            var full = OriginPaths.Resolve(addition.Path!, root);
            var declaredName = DeclaredOriginName(config, root, full);
            var manifest = OriginSource.ReadName(full, root, storePath, declaredName);
            var existingOrigin = config.Origin.FirstOrDefault(origin =>
                string.Equals(origin.Name, manifest, StringComparison.Ordinal)
            );
            var declared = config.Sei.FirstOrDefault(spec =>
                string.Equals(spec.Name, manifest, StringComparison.Ordinal)
            );
            if (existingOrigin is not null && originTargets.Contains(existingOrigin))
            {
                throw new SeikoException(
                    $"{manifest} is already given by origin entries twice in one add",
                    "usage"
                );
            }

            if (declared is null)
            {
                config.Sei.Add(new SeiSpec { Name = manifest });
            }
            else
            {
                // Declared by name so far: the path takes over, clearing the
                // range the declaration used to carry.
                declared.Version = null;
            }

            originTargets.Add(existingOrigin ?? AddOrigin(config, manifest));
            if (
                !originTargets[^1].Paths.Any(existing => OriginPaths.SameFile(existing, full, root))
            )
            {
                // Re-adding a path refreshes its condition slot but must not
                // duplicate the declaration.
                originTargets[^1].Paths.Add(addition.Path!);
            }
        }

        var addNames = new HashSet<string>(
            additions.Select(addition => addition.Name).OfType<string>(),
            StringComparer.Ordinal
        );
        addNames.UnionWith(originTargets.Select(origin => origin.Name));

        foreach (var addition in additions.Where(addition => addition.Name is not null))
        {
            var existing = config.Sei.FirstOrDefault(spec =>
                string.Equals(spec.Name, addition.Name, StringComparison.Ordinal)
            );
            if (existing is null)
            {
                config.Sei.Add(new SeiSpec { Name = addition.Name!, Version = addition.Version });
            }
            else if (addition.Version is not null)
            {
                existing.Version = addition.Version;
            }

            // `add <name>` without a range means "get it from a source again".
            if (addition.Version is null)
            {
                config.Origin.RemoveAll(origin =>
                    string.Equals(origin.Name, addition.Name, StringComparison.Ordinal)
                );
            }
        }

        foreach (var name in removedNames)
        {
            if (addNames.Contains(name))
            {
                throw new SeikoException(
                    $"cannot add and remove {name} in the same operation",
                    "usage"
                );
            }

            if (
                config.Sei.RemoveAll(spec =>
                    string.Equals(spec.Name, name, StringComparison.Ordinal)
                ) == 0
            )
            {
                throw new SeikoException($"{name} is not a direct dependency", "resolve");
            }

            config.Origin.RemoveAll(origin =>
                string.Equals(origin.Name, name, StringComparison.Ordinal)
            );
        }

        foreach (
            var origin in config.Origin.Where(origin => origin.Selectors.Count < origin.Paths.Count)
        )
        {
            while (origin.Selectors.Count < origin.Paths.Count)
            {
                origin.Selectors.Add(new OriginSelector());
            }
        }

        // Only declarations first created by a bare name in this batch need a
        // default range. An explicit @range for the same name (in either
        // order) or a pre-existing declaration keeps its own range; a
        // declaration still served by an origin path pins its single artifact
        // without a range.
        var bareNames = additions
            .Where(addition => addition.Name is not null && addition.Version is null)
            .Select(addition => addition.Name!)
            .ToHashSet(StringComparer.Ordinal);
        var defaultRangeTargets = config
            .Sei.Where(spec =>
                !preexistingNames.Contains(spec.Name)
                && bareNames.Contains(spec.Name)
                && spec.Version is null
                && !config.Origin.Any(origin =>
                    string.Equals(origin.Name, spec.Name, StringComparison.Ordinal)
                )
            )
            .ToList();

        // A snapshot makes the granted generation survive a deleted or rebuilt
        // original (ADR-0044). Only the paths this run touches are read: an
        // untouched entry whose original is gone must not fail the command.
        // A preview writes nothing, so it does not capture (ADR-0029).
        if (!dryRun)
        {
            foreach (var origin in originTargets)
            {
                foreach (var stored in origin.Paths)
                {
                    var full = OriginPaths.Resolve(stored, root);
                    if (File.Exists(full))
                    {
                        ArchiveLimits.EnsureInputSize(new FileInfo(full).Length);
                        OriginSnapshot.Capture(
                            storePath,
                            origin.Name,
                            full,
                            Hashing.Sha256File(full)
                        );
                    }
                }
            }
        }

        var existingLock = LockFile.Read(Path.Combine(root, "seiko.lock"));

        SourceScope? preloaded = null;
        var preSession = new DownloadSession(jobs, cancellationToken);
        try
        {
            V3.SeikoLock? existingV3 = null;
            if (offline && noSync)
            {
                // A no-deploy run solves the lock's target scope, not the
                // configured device platform. Explicit targets precheck each
                // of their own slices; automatic coverage uses the same
                // discovery the full solve runs.
                existingV3 = LockFile.ReadV3(Path.Combine(root, "seiko.lock"));
            }

            if (
                offline
                || defaultRangeTargets.Count > 0
                || (existingLock is not null && removedNames.Count > 0)
                || (bare.Count > 0 && config.Sources.Count > 0)
            )
            {
                // The scope owns the session from here, so a failing source
                // constructor still disposes everything already built. The
                // operation is initialized once for the pre-check, pre-pass
                // and sync alike.
                preloaded = BuildOperationScope(
                    config,
                    root,
                    proxy,
                    preSession,
                    storePath,
                    offline,
                    tolerateSourceFailures: offline,
                    existingLock: existingV3
                );
            }

            // The pre-resolution below reads metadata before SyncLocked's own
            // pre-check would, so it has to be pre-checked too — otherwise it
            // fails on the first gap with nothing summarised. Same proposed set,
            // origin and options as the run, minus what the run adds itself.
            if (offline)
            {
                try
                {
                    PrecheckOfflineProposed(
                        config,
                        root,
                        storePath,
                        existingLock,
                        existingV3,
                        allowPrerelease,
                        allowCritical,
                        latestInstallable,
                        noSync,
                        preloaded!,
                        bare
                    );
                }
                catch (SeikoException ex) when (offline && dryRun)
                {
                    throw OfflineCacheBasedFailure(ex);
                }
            }

            if (bare.Count > 0 && config.Sources.Count > 0)
            {
                // The entry's own origin declaration is not a second meaning;
                // only a configured index source can make the token ambiguous.
                EnsureUnambiguousPaths(
                    bare,
                    config,
                    preloaded!
                        .Operation!.WrapAll(
                            preloaded.Sources.Where(source => !SourceInterop.IsOrigin(source))
                        ),
                    root,
                    storePath
                );
            }

            if (
                preloaded is not null
                && (
                    defaultRangeTargets.Count > 0
                    || (existingLock is not null && removedNames.Count > 0)
                )
            )
            {
                var rid = TargetRid(config);
                var resolved = ResolveDependencyPrePass(
                    preloaded.Sources,
                    preloaded.Operation!,
                    config,
                    root,
                    storePath,
                    existingLock,
                    rid,
                    allowPrerelease,
                    latestInstallable,
                    allowCritical,
                    defaultRangeTargets.Count > 0,
                    out var prePass
                );

                foreach (var target in defaultRangeTargets)
                {
                    var selectedVersions =
                        prePass is not null
                            ? prePass.VersionsFor(target.Name)
                            : resolved
                                .Where(sei =>
                                    string.Equals(
                                        sei.Name,
                                        target.Name,
                                        StringComparison.Ordinal
                                    )
                                )
                                .Select(sei => (Platform: rid, Version: sei.ParsedVersion))
                                .ToList();
                    target.Version = DefaultAddRangeAcrossTargets(
                        target.Name,
                        selectedVersions
                    );
                }

                if (existingLock is not null && removedNames.Count > 0)
                {
                    if (prePass?.Existing is not null)
                    {
                        EnsureRemoveKeepsSelections(
                            prePass.Existing,
                            prePass.Full,
                            removedNames,
                            addNames
                        );
                    }
                    else if (ProjectionTargetsPlatform(existingLock, rid))
                    {
                        EnsureRemoveKeepsSelections(
                            existingLock,
                            resolved,
                            removedNames,
                            addNames
                        );
                    }
                }
            }

            if (dryRun)
            {
                return PreviewWithoutWriting(
                    root,
                    storePath,
                    config.Sei,
                    allowPrerelease,
                    mode: SyncMode.Normal,
                    jobs,
                    proxy,
                    progress,
                    log,
                    cancellationToken,
                    updateNames: null,
                    latestInstallable,
                    allowCritical,
                    adopt,
                    force,
                    offline,
                    resetPreserved,
                    preloaded,
                    config.Origin,
                    removedNames: removedNames,
                    authorizedNames: addNames,
                    noSync: noSync
                );
            }

            if (noSync)
            {
                using var noSyncCts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken
                );
                using var noSyncSession = new DownloadSession(jobs, noSyncCts.Token)
                {
                    Progress = progress,
                    Log = log,
                };
                return WriteSpecsAndLockNoSync(
                    root,
                    config.Sei,
                    config.Origin,
                    writeConfig: true,
                    transaction =>
                        SyncWithoutDeploy(
                            config,
                            root,
                            storePath,
                            proxy,
                            noSyncSession,
                            allowPrerelease,
                            updateNames: null,
                            latestInstallable,
                            allowCritical,
                            offline,
                            transaction,
                            removedNames: removedNames,
                            authorizedNames: addNames,
                            preloaded: preloaded
                        )
                );
            }

            return WriteSpecsAndSync(root, config.Sei, config.Origin, transaction =>
                SyncLocked(
                    root,
                    storePath,
                    allowPrerelease,
                    SyncMode.Normal,
                    jobs,
                    proxy,
                    progress,
                    log,
                    cancellationToken,
                    updateNames: null,
                    latestInstallable,
                    allowCritical,
                    transaction,
                    adopt: adopt,
                    force: force,
                    offline: offline,
                    resetPreserved: resetPreserved,
                    preloaded: preloaded,
                    originsOverrideAllowed: true,
                    removedNames: removedNames,
                    authorizedNames: addNames
                )
            );
        }
        catch (SeikoException ex) when (offline && dryRun)
        {
            throw OfflineCacheBasedFailure(ex);
        }
        finally
        {
            // The scope owns the session once it exists; before that (a
            // source constructor failing) only the session itself does.
            if (preloaded is null)
            {
                preSession.Dispose();
            }
            else
            {
                preloaded.Dispose();
            }
        }
    }

    // A preview must not recover a pending transaction (ADR-0029); a real
    // mutation must, before it reads the config (ADR-0019). Every mutation
    // entry uses this so a change to the policy stays in one place.
    // Registering the root and holding its lock are both persistent effects:
    // the registry file is how `cache clean` learns the root exists, and the
    // lock file is never deleted. A mutation wants both; a preview does not.
    private static ProcessLock? EnterRoot(string storePath, string root)
    {
        RootRegistry.Register(storePath, root);
        return ProcessLock.Acquire(
            Path.Combine(root, ".seiko", "install.lock"),
            $"install root {root}"
        );
    }

    private static void RecoverUnlessPreview(string root, bool dryRun)
    {
        if (!dryRun)
        {
            Deployer.Recover(root, Path.Combine(root, ".seiko"));
        }
    }

    private SyncResult PreviewWithoutWriting(
        string root,
        string storePath,
        IReadOnlyList<SeiSpec> specs,
        bool allowPrerelease,
        SyncMode mode,
        int jobs,
        string? proxy,
        IProgress<SyncProgress>? progress,
        Action<string>? log,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? updateNames,
        bool latestInstallable,
        bool allowCritical,
        bool adopt = false,
        bool force = false,
        bool offline = false,
        bool resetPreserved = false,
        SourceScope? preloaded = null,
        IReadOnlyList<OriginSpec>? origins = null,
        IReadOnlySet<string>? removedNames = null,
        IReadOnlySet<string>? authorizedNames = null,
        bool noSync = false,
        bool deferOfflineUnsolvable = false
    ) =>
        noSync
            ? PreviewNoSyncWithoutWriting(
                root,
                storePath,
                specs,
                allowPrerelease,
                jobs,
                proxy,
                progress,
                log,
                cancellationToken,
                updateNames,
                latestInstallable,
                allowCritical,
                offline,
                resetPreserved,
                preloaded,
                origins,
                removedNames,
                authorizedNames
            )
            : SyncLocked(
                root,
                storePath,
                allowPrerelease,
                mode,
                jobs,
                proxy,
                progress,
                log,
                cancellationToken,
                updateNames,
                latestInstallable,
                allowCritical,
                transaction: null,
                dryRun: true,
                specs,
                origins,
                originsOverrideAllowed: true,
                adopt,
                force,
                offline,
                resetPreserved,
                preloaded,
                removedNames,
                authorizedNames,
                deferOfflineUnsolvable
            );

    private static SyncResult WriteSpecsAndSync(
        string root,
        IReadOnlyList<SeiSpec> specs,
        IReadOnlyList<OriginSpec> origins,
        Func<DeploymentTransaction, SyncResult> sync,
        Action<DeploymentTransaction>? afterConfigWrite = null
    )
    {
        var stateDirectory = Path.Combine(root, ".seiko");
        DeploymentTransaction? transaction = null;
        try
        {
            transaction = DeploymentTransaction.Begin(root, stateDirectory);
            transaction.WillChange("seiko.conf");
            transaction.WriteJournal();
            ConfigWriter.WriteDeclarations(root, "sei", specs, origins);
            afterConfigWrite?.Invoke(transaction);
            return sync(transaction);
        }
        catch (Exception ex)
        {
            try
            {
                DeploymentTransaction.Recover(root, stateDirectory);
            }
            catch (Exception restore)
            {
                throw new SeikoException(
                    $"failed to restore the environment after a failed change: {restore.Message}",
                    "config",
                    ex
                );
            }

            ExceptionDispatchInfo.Capture(ex).Throw();
            throw;
        }
    }

    private static string DefaultAddRange(NuGetVersion version)
    {
        var lower = version.ToNormalizedString();
        return version.Major == 0
            ? $"[{lower},0.{version.Minor + 1}.0)"
            : $"[{lower},{version.Major + 1}.0.0)";
    }

    // A new bare declaration's default range is shared by every target
    // platform. Each platform independently picks its latest installable
    // version (lock-format-v3 §10.4), so the range must contain all of those
    // selections under the one default family ADR-0004 allows: next major for
    // stable versions, next minor for 0.x. A fork across families cannot be
    // expressed by one default range and fails explicitly instead of letting
    // RID ordering choose one platform's version.
    private static string DefaultAddRangeAcrossTargets(
        string name,
        IReadOnlyList<(string Platform, NuGetVersion Version)> selected
    )
    {
        if (selected.Count == 0)
        {
            throw new SeikoException($"no resolved version for {name}", "resolve");
        }

        var lowest = selected[0].Version;
        foreach (var item in selected)
        {
            if (!SameDefaultRangeFamily(lowest, item.Version))
            {
                var listed = string.Join(
                    ", ",
                    selected.Select(selection =>
                        $"{selection.Version.ToNormalizedString()} on {selection.Platform}"
                    )
                );
                throw new SeikoException(
                    $"{name}: target platforms selected incompatible versions ({listed}); "
                        + $"no single default range covers them; declare {name} with an explicit range",
                    "resolve"
                );
            }

            if (item.Version.CompareTo(lowest) < 0)
            {
                lowest = item.Version;
            }
        }

        return DefaultAddRange(lowest);
    }

    private static bool SameDefaultRangeFamily(NuGetVersion left, NuGetVersion right) =>
        left.Major == right.Major && (left.Major != 0 || left.Minor == right.Minor);

    // Declaration identity cannot switch between an index source and a local
    // origin entry under a frozen replay: the current declaration must name
    // the same source kind the lock recorded (ADR-0044, lock-format-v3 §8.4).
    private static void EnsureFrozenOriginIdentity(SeikoLock replayLock, SeikoConfig config)
    {
        var declaredOrigin = config
            .Origin.Select(origin => origin.Name)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var locked in replayLock.Sei)
        {
            var lockedOrigin = string.Equals(
                locked.Source,
                OriginPaths.SourceId,
                StringComparison.Ordinal
            );
            if (lockedOrigin == declaredOrigin.Contains(locked.Name))
            {
                continue;
            }

            throw new SeikoException(
                lockedOrigin
                    ? $"--frozen: {locked.Name} is locked from origin but the declaration no longer has an origin entry"
                    : $"--frozen: {locked.Name} is locked from source '{locked.Source}' but the declaration now declares it as origin",
                "lock"
            );
        }
    }

    // A replay must read the locked bytes, not whatever the file holds now, so
    // the path and digest come from the lock and a missing file falls back to
    // the snapshot with that digest. Frozen and rollback both go through here
    // (ADR-0044); only rollback opts into snapshot-on-mismatch because it
    // restores an authorized old generation whose path may now be newer.
    internal static void BindLockedOrigins(
        IReadOnlyList<ISeiSource> sources,
        SeikoLock lockFile,
        bool snapshotOnMismatch = false
    ) => LockReplay.Bind(sources, lockFile, snapshotOnMismatch);

    // Records the bytes a run actually resolved, so a later replay or rollback
    // still has them after the original is deleted or rebuilt. Only origin
    // entries have a stored original; everything else already lives in the
    // content-addressed store.
    private static void CaptureOrigins(string storePath, IReadOnlyList<ResolvedSei> resolved)
    {
        foreach (var sei in resolved)
        {
            // Only a real origin artifact is a local file; the index may mirror
            // the field on an ordinary artifact too, where it is display data.
            var source = SourceInterop.Unwrap(sei.Source);
            if (source is not OriginSource origin || sei.Artifact.OriginPath is not { } stored)
            {
                continue;
            }

            // When the bytes came from a snapshot there is nothing to capture;
            // the path is the original only when the file still exists.
            var full = OriginPaths.Resolve(stored, origin.Root);
            if (
                File.Exists(full)
                && string.Equals(
                    Path.GetFullPath(sei.Artifact.Source.Url),
                    Path.GetFullPath(full),
                    StringComparison.Ordinal
                )
            )
            {
                OriginSnapshot.Capture(storePath, sei.Name, full, sei.Artifact.Source.Sha256);
            }
        }
    }

    // The single-platform pre-pass resolves on the configured platform only
    // while that platform is inside the old lock's actual target. An explicit
    // target or closed coverage can exclude it; solving the target scope
    // directly keeps uncovered origin files out of the pre-pass and picks
    // default ranges from versions the covered platforms can install
    // (lock-format-v3 §2.3, §11.4). A new bare declaration also needs the
    // target scope even when the configured platform is covered, because its
    // shared default range must hold every target platform's selection
    // (lock-format-v3 §10.4). The full-platform solve that follows still
    // decides the real outcome, so only an unsolvable current platform falls
    // back after the single-platform attempt.
    private static IReadOnlyList<ResolvedSei> ResolveDependencyPrePass(
        IReadOnlyList<ISeiSource> sources,
        V3.ResolutionOperation operation,
        SeikoConfig config,
        string root,
        string storePath,
        SeikoLock? existingLock,
        string rid,
        bool allowPrerelease,
        bool latestInstallable,
        bool allowCritical,
        bool defaultRange,
        out PrePassResolution? prePass
    )
    {
        prePass = null;
        if (
            defaultRange
            || (existingLock is not null && !ProjectionTargetsPlatform(existingLock, rid))
        )
        {
            prePass = ResolvePrePassAcrossPlatforms(
                sources,
                operation,
                config,
                root,
                storePath,
                allowPrerelease,
                latestInstallable,
                allowCritical
            );
            return prePass.Flattened;
        }

        try
        {
            var target = RidIdentity.IsWildcard(rid)
                ? V3.ResolutionTarget.Other
                : V3.ResolutionTarget.Concrete(rid);
            return new Resolver(
                operation.WrapAll(sources),
                existingLock,
                target,
                allowPrerelease,
                updateNames: null,
                latestInstallable,
                allowCritical,
                globalBudget: operation.Budget
            ).Resolve(config.Sei);
        }
        catch (SeikoException ex) when (ex.Code == "resolve")
        {
            // The current platform may have no solution while another
            // covered platform does; the full-platform run that follows
            // still decides the real outcome. This pre-pass only picks
            // default ranges and checks an authorized removal.
            prePass = ResolvePrePassAcrossPlatforms(
                sources,
                operation,
                config,
                root,
                storePath,
                allowPrerelease,
                latestInstallable,
                allowCritical
            );
            return prePass.Flattened;
        }
    }

    // The pre-pass before a dependency operation still resolves on the
    // current platform when it can, because most checks are platform-local.
    // When that platform is unsupported but another covered platform solves,
    // use the full-platform result for the proposed declarations instead of
    // failing before the real full-platform solve runs.
    private static PrePassResolution ResolvePrePassAcrossPlatforms(
        IReadOnlyList<ISeiSource> sources,
        V3.ResolutionOperation operation,
        SeikoConfig config,
        string root,
        string storePath,
        bool allowPrerelease,
        bool latestInstallable,
        bool allowCritical
    )
    {
        V3.SeikoLock? existing = null;
        try
        {
            existing = V3.LockFile.Read(Path.Combine(root, "seiko.lock"));
        }
        catch (SeikoException)
        {
            // A legacy or broken lock still fails the real run in its own way.
        }

        var baseSources = sources
            .Where(source => !SourceInterop.IsOrigin(source))
            .ToList();
        using var resolver = new Seiko.LockV3.MultiPlatformResolver(
            baseSources,
            config.Origin,
            root,
            storePath,
            operation
        );
        var full = resolver.Resolve(
            config.Sei,
            existing,
            existing?.Target?.Rids,
            allowPrerelease,
            updateNames: null,
            latestInstallable,
            allowCritical,
            regenerate: false
        );
        var flattened = full
            .Platforms.Where(platform => platform.Supported)
            .SelectMany(platform => platform.Resolved)
            .GroupBy(sei => sei.Name, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();
        return new PrePassResolution(existing, full, flattened);
    }

    private sealed record PrePassResolution(
        V3.SeikoLock? Existing,
        V3.MultiPlatformResolution Full,
        IReadOnlyList<ResolvedSei> Flattened
    )
    {
        // Every supported target platform's selected version for one package.
        // A shared default range has to hold all of them, so the RID ordering
        // of the resolution platforms must not decide the declaration alone.
        public IReadOnlyList<(string Platform, NuGetVersion Version)> VersionsFor(string name) =>
            Full
                .Platforms.Where(platform => platform.Supported)
                .SelectMany(platform =>
                    platform
                        .Resolved.Where(sei =>
                            string.Equals(sei.Name, name, StringComparison.Ordinal)
                        )
                        .Select(sei => (
                            Platform: platform.Target.IsOther
                                ? "Other"
                                : platform.Target.Rid ?? "Other",
                            Version: sei.ParsedVersion
                        ))
                )
                .ToList();
    }

    // Mirrors the automatic-coverage discovery of the full no-deploy solve:
    // the old lock, the current declarations, origin selectors/manifests and
    // candidate metadata decide which concrete platforms the solve will
    // evaluate. Offline probes turn a missing cache into "unknown" instead of
    // failing, and the names discovery asked for that are missing are added to
    // the same gap list. The universal Other category is always solved, so it
    // is prechecked too.
    private static (
        IReadOnlyList<string> Rids,
        SortedSet<string> Missing,
        SeikoException? Failure
    ) AutoPrecheckRids(
        SeikoConfig config,
        string storePath,
        string root,
        V3.SeikoLock? existingV3,
        bool allowPrerelease,
        bool allowCritical,
        V3.ResolutionOperation operation,
        IReadOnlyList<ISeiSource> configuredSources
    )
    {
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        var rids = new SortedSet<string>(StringComparer.Ordinal);
        SeikoException? discoveryFailure = null;
        var sources = new List<ISeiSource>();
        foreach (var source in configuredSources)
        {
            sources.Add(
                new PrecheckDiscoverySource(operation.Wrap(source), missing)
            );
        }

        try
        {
            rids.UnionWith(
                V3.PlatformDiscovery.DiscoverRids(
                    config.Sei,
                    existingV3,
                    regenerate: false,
                    sources,
                    config.Origin,
                    root,
                    storePath,
                    operation.Budget,
                    operation.OriginFiles,
                    allowPrerelease,
                    updateNames: null,
                    allowCritical
                )
            );
        }
        catch (SeikoException ex)
        {
            // Keep a real discovery failure alongside the per-platform
            // results: it must not depend on which platform happens to be
            // checked next, and some candidate metadata is never reached
            // by the per-platform probes.
            discoveryFailure = ex;
        }

        if (existingV3 is not null)
        {
            V3.PlatformDiscovery.SeedLockRids(
                existingV3,
                rid =>
                {
                    if (!string.IsNullOrWhiteSpace(rid) && !RidIdentity.IsWildcard(rid))
                    {
                        rids.Add(rid.Trim().ToLowerInvariant());
                    }
                }
            );
        }

        foreach (var origin in config.Origin)
        {
            foreach (var selector in origin.Selectors)
            {
                if (selector is not null && !RidIdentity.IsWildcard(selector.Rid))
                {
                    var normalized = selector.Rid!.Trim().ToLowerInvariant();
                    if (normalized.Length > 0)
                    {
                        rids.Add(normalized);
                    }
                }
            }
        }

        var ordered = rids.ToList();
        ordered.Add("*");
        return (ordered, missing, discoveryFailure);
    }

    // An offline index source whose unread cache entry is recorded before the
    // discovery walk moves on; known 404s stay answers, not gaps.
    private sealed class PrecheckDiscoverySource : ISeiSource
    {
        private readonly ISeiSource _inner;
        private readonly SortedSet<string> _missing;

        public PrecheckDiscoverySource(ISeiSource inner, SortedSet<string> missing)
        {
            _inner = inner;
            _missing = missing;
        }

        public string Id => _inner.Id;
        public IndexRoot Index => _inner.Index;
        public SeiCatalog? Catalog => _inner.Catalog;

        public SeiIndex? GetSei(string name)
        {
            V3.OfflineProbeRead read;
            if (_inner is V3.SharedMetadataSource shared)
            {
                read = shared.GetSeiForProbe(name);
            }
            else
            {
                var index = _inner.GetSei(name);
                read = new V3.OfflineProbeRead(index, false);
            }

            if (read.Index is null && read.CacheUnknown)
            {
                _missing.Add($"sei/{name}.json from source '{_inner.Id}'");
            }

            return read.Index;
        }

        public string ResolveArtifact(ArtifactLocation source) =>
            _inner.ResolveArtifact(source);

        public Task DownloadAsync(
            string name,
            ArtifactLocation source,
            string directory,
            DownloadSession session,
            CancellationToken cancellationToken
        ) => _inner.DownloadAsync(name, source, directory, session, cancellationToken);
    }

    // A no-deploy offline precheck must read the same platform scope the full
    // solve will use. Explicit target RIDs each get the source selection
    // context of their own slice, so origin files outside the target are not
    // read; missing metadata and checksum/source failures inside the target
    // stay summarized and still fail before the run.
    private static OfflineMetadata.VerifyResult VerifyOfflinePreCheck(
        SeikoConfig config,
        string storePath,
        string root,
        IReadOnlyList<string> rids,
        SeikoLock? existingLock,
        V3.SeikoLock? existingV3,
        bool allowPrerelease,
        bool allowCritical,
        bool latestInstallable,
        V3.ResolutionOperation operation,
        IReadOnlyList<ISeiSource> configuredSources,
        SeikoException? discoveryFailure,
        IReadOnlySet<string>? updateNames = null,
        bool annotateUnsolvable = false,
        List<(string Rid, SeikoException Failure)>? unsolvableFailures = null
    )
    {
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        var failures = new List<SeikoException>();
        if (discoveryFailure is not null)
        {
            failures.Add(discoveryFailure);
        }
        var incomplete = false;
        // Every RID keeps its own selector context; the shared operation holds
        // one immutable source view, manifest/digest cache and cumulative
        // budget for discovery, the precheck and the formal run.
        foreach (var rid in rids)
        {
            var existing = PrecheckExistingLock(existingLock, existingV3, rid);
            var result = OfflineMetadata.Verify(
                config,
                storePath,
                root,
                config.Sei,
                allowPrerelease: allowPrerelease,
                allowCritical: allowCritical,
                existing: existing,
                rid: rid,
                updateNames: updateNames,
                latestInstallable: latestInstallable,
                originFiles: operation.OriginFiles,
                operation: operation,
                sharedSources: configuredSources,
                existingV3: existingV3
            );
            missing.UnionWith(result.Missing);
            incomplete |= result.Incomplete;
            if (result.Failure is not null)
            {
                var failure =
                    annotateUnsolvable && result.Failure.IsUnsolvable
                        ? WithBlockingPlatform(result.Failure, rid, existingV3)
                        : result.Failure;
                failures.Add(failure);
                if (annotateUnsolvable && result.Failure.IsUnsolvable)
                {
                    unsolvableFailures?.Add((rid, failure));
                }
            }
        }

        return new OfflineMetadata.VerifyResult(
            missing,
            CombinePrecheckFailures(failures),
            incomplete
        );
    }

    // The offline pre-check shared by the dependency operations: discovery
    // and every platform probe read through the operation's source view and
    // budget, and the same operation continues into the formal run.
    private static void PrecheckOfflineProposed(
        SeikoConfig config,
        string root,
        string storePath,
        SeikoLock? existingLock,
        V3.SeikoLock? existingV3,
        bool allowPrerelease,
        bool allowCritical,
        bool latestInstallable,
        bool noSync,
        SourceScope scope,
        IReadOnlyList<AddSpecification>? bare = null,
        IReadOnlySet<string>? updateNames = null,
        LatestProbeReport? latestProbe = null,
        bool deferUnsolvableToSolve = false
    )
    {
        var operation =
            scope.Operation
            ?? throw new InvalidOperationException("offline precheck requires an operation scope");
        var configuredSources = ConfiguredSources(scope);
        IReadOnlyList<string> precheckRids = [TargetRid(config)];
        SortedSet<string>? discoveryMissing = null;
        SeikoException? discoveryFailure = null;
        if (noSync)
        {
            // A no-deploy run solves the lock's target scope, not the
            // configured device platform. Explicit targets precheck each of
            // their own slices; automatic coverage uses the same discovery
            // the full solve runs.
            if (existingV3?.Target is { Rids.Count: > 0 } explicitTarget)
            {
                precheckRids = explicitTarget.Rids;
            }
            else
            {
                (precheckRids, discoveryMissing, discoveryFailure) = AutoPrecheckRids(
                    config,
                    storePath,
                    root,
                    existingV3,
                    allowPrerelease,
                    allowCritical,
                    operation,
                    configuredSources
                );
            }
        }

        var unsolvableFailures = new List<(string Rid, SeikoException Failure)>();
        var precheck = VerifyOfflinePreCheck(
            config,
            storePath,
            root,
            precheckRids,
            existingLock,
            existingV3,
            allowPrerelease,
            allowCritical,
            latestInstallable,
            operation,
            configuredSources,
            discoveryFailure,
            updateNames,
            annotateUnsolvable: deferUnsolvableToSolve,
            unsolvableFailures: unsolvableFailures
        );
        if (discoveryMissing is not null)
        {
            precheck.Missing.UnionWith(discoveryMissing);
        }

        if (latestProbe is not null)
        {
            // Keep what the latest preselection already observed: later probes
            // may stop at another target before reading these sources again.
            precheck.Missing.UnionWith(latestProbe.Missing);
            if (latestProbe.Failures.Count > 0)
            {
                var failures = new List<SeikoException>();
                if (precheck.Failure is not null)
                {
                    failures.Add(precheck.Failure);
                }

                failures.AddRange(latestProbe.Failures);
                precheck = precheck with { Failure = CombinePrecheckFailures(failures) };
            }
        }

        if (bare is { Count: > 0 } && config.Sources.Count > 0)
        {
            var touchedBeforeNames = UnavailableSource
                .TouchedFailures(configuredSources)
                .ToHashSet<SeikoException>(ReferenceEqualityComparer.Instance);
            OfflineMetadata.VerifyNames(
                precheck.Missing,
                config,
                storePath,
                root,
                bare.Select(addition =>
                    OriginSource.ReadName(
                        addition.Path!,
                        root,
                        storePath,
                        DeclaredOriginName(
                            config,
                            root,
                            OriginPaths.Resolve(addition.Path!, root)
                        )
                    )
                ),
                operation,
                configuredSources
            );
            var newlyTouched = UnavailableSource
                .TouchedFailures(configuredSources)
                .Where(failure => !touchedBeforeNames.Contains(failure))
                .ToList();
            if (newlyTouched.Count > 0)
            {
                var failures = new List<SeikoException>(newlyTouched);
                if (precheck.Failure is not null)
                {
                    failures.Add(precheck.Failure);
                }

                precheck = precheck with { Failure = CombinePrecheckFailures(failures) };
            }
        }

        var unsolvable = precheck.Failure is { IsUnsolvable: true };
        if (noSync && unsolvable)
        {
            // A no-deploy run does not require an unprotected device platform
            // to have a solution, so let the full solve decide. When gaps are
            // already known, though, keep every protected platform that is
            // known unsolvable so its blocking reason rides with the gaps.
            IReadOnlyList<SeikoException> retained =
                deferUnsolvableToSolve && precheck.Missing.Count > 0
                    ? unsolvableFailures
                        .Where(item => IsProtectedPlatform(item.Rid, existingV3))
                        .Select(item => item.Failure)
                        .ToList()
                    : [];
            precheck = precheck with { Failure = CombinePrecheckFailures(retained) };
        }
        else if (
            deferUnsolvableToSolve
            && precheck.Missing.Count == 0
            && unsolvable
        )
        {
            // Latest preselection can make the proposed declaration normally
            // unsolvable before the full solve runs. Let that solve name every
            // blocking platform and reason; gaps still fail here with the
            // platform-tagged failure above.
            precheck = precheck with { Failure = null };
        }

        precheck.ThrowIfAny();
    }

    // Automatic coverage allows a platform to be normally unsolvable, while
    // a real operation failure (missing origin, checksum, source, budget) is
    // not a platform verdict. When both are present, the real failure owns
    // the code, hint and inner exception regardless of the order platforms
    // were checked; its message still summarizes the other failures and the
    // caller still merges in every cache gap.
    private static SeikoException? CombinePrecheckFailures(
        IReadOnlyList<SeikoException> failures
    )
    {
        if (failures.Count == 0)
        {
            return null;
        }

        var primary =
            failures.FirstOrDefault(failure => !failure.IsUnsolvable) ?? failures[0];
        if (failures.Count == 1)
        {
            return primary;
        }

        var distinct = new List<SeikoException> { primary };
        var seen = new HashSet<(string? Code, string Message)>
        {
            (primary.Code, primary.Message),
        };
        foreach (var failure in failures)
        {
            if (ReferenceEquals(failure, primary))
            {
                continue;
            }

            if (seen.Add((failure.Code, failure.Message)))
            {
                distinct.Add(failure);
            }
        }

        if (distinct.Count == 1)
        {
            return primary;
        }

        var code =
            primary.Code
            ?? failures
                .FirstOrDefault(failure => !failure.IsUnsolvable && failure.Code is not null)
                ?.Code
            ?? failures.FirstOrDefault(failure => failure.Code is not null)?.Code
            ?? "source";
        return new SeikoException(
            string.Join("; also: ", distinct.Select(failure => failure.Message)),
            code,
            primary
        )
        {
            Hint = primary.Hint,
            HintKey = primary.HintKey,
            IsUnsolvable = primary.IsUnsolvable,
        };
    }

    // Keep the solver's original reason, hint and cause while naming the
    // platform that blocked a precheck. Explicit target wording matches the
    // formal multi-platform solve's own diagnosis.
    private static SeikoException WithBlockingPlatform(
        SeikoException failure,
        string rid,
        V3.SeikoLock? existingV3
    )
    {
        var explicitTarget =
            existingV3?.Target is { Rids.Count: > 0 } target
            && target.Rids.Any(candidate => V3.LockText.RidEquivalent(candidate, rid));
        var prefix = explicitTarget
            ? $"explicit target platform '{rid}' has no solution"
            : RidIdentity.IsWildcard(rid)
                ? "Other has no solution"
                : $"current platform '{rid}' has no solution";
        return new SeikoException($"{prefix}: {failure.Message}", "resolve", failure)
        {
            Hint = failure.Hint,
            HintKey = failure.HintKey,
            IsUnsolvable = true,
        };
    }

    // Platforms the old lock promised a solution for. Explicit targets protect
    // every RID they name; automatic coverage protects supported RIDs and
    // Other when it was supported; omitted coverage protects the universal
    // shared solution.
    private static bool IsProtectedPlatform(string rid, V3.SeikoLock? existingV3)
    {
        if (existingV3 is null)
        {
            return false;
        }

        if (existingV3.Target is { } explicitTarget)
        {
            return !RidIdentity.IsWildcard(rid)
                && explicitTarget.Rids.Any(candidate =>
                    V3.LockText.RidEquivalent(candidate, rid)
                );
        }

        if (existingV3.Coverage is not { } coverage)
        {
            return true;
        }

        if (RidIdentity.IsWildcard(rid))
        {
            return coverage.Other;
        }

        if (
            coverage.Supported.Any(candidate =>
                V3.LockText.RidEquivalent(candidate, rid)
            )
        )
        {
            return true;
        }

        if (
            coverage.Unsupported.Any(candidate =>
                V3.LockText.RidEquivalent(candidate, rid)
            )
        )
        {
            return false;
        }

        return coverage.Other;
    }

    // The old slice is a per-platform preference, exactly as the full solve's
    // PreferenceLock reads it: an unsupported, uncovered concrete platform and
    // an unsupported Other have no preference, and neither inherits another
    // platform's slice through projection fallback.
    private static SeikoLock? PrecheckExistingLock(
        SeikoLock? existingLock,
        V3.SeikoLock? existingV3,
        string rid
    )
    {
        if (existingV3 is null)
        {
            return existingLock;
        }

        var target = RidIdentity.IsWildcard(rid)
            ? V3.ResolutionTarget.Other
            : V3.ResolutionTarget.Concrete(rid);
        var slice = existingV3.Slice(target);
        return slice.Supported ? LockV3Projection.FromSlice(existingV3, slice, rid) : null;
    }

    private static AddSpecification ParseAddSpecification(
        string specification,
        string root,
        string workingDirectory,
        string storePath
    )
    {
        // A path wins on shape alone, so `hello.sei` can never be a nice
        // accident. Once it looks like a path, `@range` is not accepted: one
        // artifact is pinned by its digest (ADR-0044).
        if (OriginPaths.IsPathLike(specification, workingDirectory))
        {
            if (specification.Contains('@', StringComparison.Ordinal))
            {
                throw new SeikoException(
                    $"'{specification}' is a local file; drop the @range",
                    "usage"
                );
            }

            var full = OriginPaths.Normalize(specification, root, workingDirectory);
            if (!File.Exists(OriginPaths.Resolve(full, root)) && !HasSnapshotFor(storePath, full))
            {
                throw new SeikoException($"origin file not found: {full}", "usage");
            }

            return new AddSpecification(null, null, full, specification);
        }

        var at = specification.LastIndexOf('@');
        var name = (at > 0 ? specification[..at] : specification).Trim();
        var version = at > 0 ? specification[(at + 1)..].Trim() : null;
        if (string.IsNullOrWhiteSpace(name) || (at == specification.Length - 1))
        {
            throw new SeikoException("add requires a sei name and optional @range", "usage");
        }

        if (!SeiName.IsValid(name))
        {
            throw new SeikoException($"invalid sei name '{name}'", "usage");
        }

        return new AddSpecification(name, version, null, specification);
    }

    // A bare token only reaches the path branch because a file of that exact
    // name exists; if a source also answers the stripped name, the user meant
    // one of them and has to say which (ADR-0044).
    private static void EnsureUnambiguousPaths(
        IReadOnlyList<AddSpecification> additions,
        SeikoConfig config,
        IReadOnlyList<ISeiSource> sources,
        string root,
        string storePath
    )
    {
        foreach (var addition in additions)
        {
            // A bare token was normalized against the working directory, so it
            // may be the copy in cwd rather than the declared location; the
            // declaration is matched on the resolved path, not the file name
            // (ADR-0044).
            var declared = DeclaredOriginName(config, root, addition.Path!);
            var name = OriginSource.ReadName(addition.Path!, root, storePath, declared);
            if (sources.Any(source => source.GetSei(name) is not null))
            {
                throw new SeikoException(
                    $"'{addition.Raw}' is both a local file and a sei in a source; "
                        + $"write './{addition.Raw}' for the file or '{name}' for the source",
                    "usage"
                );
            }
        }
    }

    private static OriginSpec AddOrigin(SeikoConfig config, string name)
    {
        var origin = new OriginSpec { Name = name };
        config.Origin.Add(origin);
        return origin;
    }

    // The origin entry that already declares this exact path, if any. Its name
    // is the identity, so nothing has to be inferred from the file name; a
    // deleted original stays recognisable through its declaration.
    private static string? DeclaredOriginName(SeikoConfig config, string root, string storedPath)
    {
        return config
            .Origin.FirstOrDefault(origin =>
                origin.Paths.Any(candidate => OriginPaths.SameFile(candidate, storedPath, root))
            )
            ?.Name;
    }

    // The file itself is gone; a snapshot can only be a best guess from the
    // file name, since no declaration names this path yet.
    private static bool HasSnapshotFor(string storePath, string storedPath)
    {
        var folder = OriginSnapshot.Folder(storePath);
        return Directory.Exists(folder)
            && Directory
                .EnumerateFiles(folder, "*.sei")
                .Any(snapshot =>
                    OriginPaths.StemMatches(storedPath, OriginSnapshot.NameOf(snapshot))
                );
    }

    private sealed record AddSpecification(string? Name, string? Version, string? Path, string Raw);

    public SyncResult Remove(
        string root,
        string name,
        string? storeRoot = null,
        bool allowPrerelease = false,
        int jobs = DownloadSession.DefaultJobs,
        string? proxy = null,
        IProgress<SyncProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken cancellationToken = default,
        bool latestInstallable = false,
        bool allowCritical = false,
        bool dryRun = false,
        bool purge = false,
        bool adopt = false,
        bool force = false,
        bool offline = false,
        bool resetPreserved = false,
        bool noSync = false
    )
    {
        root = Path.GetFullPath(root);
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new SeikoException("remove requires a sei name", "usage");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var storePath = Path.GetFullPath(storeRoot ?? DefaultStorePath());
        using var rootLock = dryRun ? null : EnterRoot(storePath, root);
        RecoverUnlessPreview(root, dryRun);

        var config = ConfigLoader.Load(root);
        var removedSei =
            config.Sei.RemoveAll(spec => string.Equals(spec.Name, name, StringComparison.Ordinal))
            > 0;
        if (!removedSei)
        {
            throw new SeikoException($"{name} is not a direct dependency", "resolve");
        }

        // The origin entry is only the address of the bytes; it goes with the
        // declaration, or the next load sees an origin without a sei (ADR-0044).
        config.Origin.RemoveAll(origin =>
            string.Equals(origin.Name, name, StringComparison.Ordinal)
        );

        var removedNames = new HashSet<string>(StringComparer.Ordinal) { name };
        var lockPath = Path.Combine(root, "seiko.lock");
        var existingLock = LockFile.Read(lockPath);
        SourceScope? preloaded = null;
        var preSession = new DownloadSession(jobs, cancellationToken);
        try
        {
            V3.SeikoLock? existingV3 = null;
            if (offline && noSync)
            {
                existingV3 = LockFile.ReadV3(lockPath);
            }

            if (offline || existingLock is not null)
            {
                preloaded = BuildOperationScope(
                    config,
                    root,
                    proxy,
                    preSession,
                    storePath,
                    offline,
                    tolerateSourceFailures: offline,
                    existingLock: existingV3
                );
            }

            if (offline)
            {
                PrecheckOfflineProposed(
                    config,
                    root,
                    storePath,
                    existingLock,
                    existingV3,
                    allowPrerelease,
                    allowCritical,
                    latestInstallable,
                    noSync,
                    preloaded!
                );
            }

            if (preloaded is not null)
            {
                var rid = TargetRid(config);
                var resolved = ResolveDependencyPrePass(
                    preloaded.Sources,
                    preloaded.Operation!,
                    config,
                    root,
                    storePath,
                    existingLock,
                    rid,
                    allowPrerelease,
                    latestInstallable,
                    allowCritical,
                    defaultRange: false,
                    out var prePass
                );

                if (prePass?.Existing is not null)
                {
                    EnsureRemoveKeepsSelections(
                        prePass.Existing,
                        prePass.Full,
                        removedNames,
                        authorized: null
                    );
                }
                else if (
                    existingLock is not null
                    && ProjectionTargetsPlatform(existingLock, rid)
                )
                {
                    EnsureRemoveKeepsSelections(
                        existingLock,
                        resolved,
                        removedNames,
                        authorized: null
                    );
                }
            }

            if (dryRun)
            {
                return PreviewWithoutWriting(
                    root,
                    storePath,
                    config.Sei,
                    allowPrerelease,
                    mode: SyncMode.Normal,
                    jobs,
                    proxy,
                    progress,
                    log,
                    cancellationToken,
                    updateNames: null,
                    latestInstallable,
                    allowCritical,
                    adopt,
                    force,
                    offline,
                    resetPreserved,
                    preloaded,
                    config.Origin,
                    removedNames: removedNames,
                    noSync: noSync
                );
            }

            if (noSync)
            {
                using var noSyncCts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken
                );
                using var noSyncSession = new DownloadSession(jobs, noSyncCts.Token)
                {
                    Progress = progress,
                    Log = log,
                };
                return WriteSpecsAndLockNoSync(
                    root,
                    config.Sei,
                    config.Origin,
                    writeConfig: true,
                    transaction =>
                        SyncWithoutDeploy(
                            config,
                            root,
                            storePath,
                            proxy,
                            noSyncSession,
                            allowPrerelease,
                            updateNames: null,
                            latestInstallable,
                            allowCritical,
                            offline,
                            transaction,
                            removedNames: removedNames,
                            preloaded: preloaded
                        ),
                    purge
                        ? transaction =>
                        {
                            transaction.MoveToTrash(PurgeConfigPath(name));
                            transaction.MoveToTrash(PurgeDataPath(name));
                        }
                        : null
                );
            }

            return WriteSpecsAndSync(
                root,
                config.Sei,
                config.Origin,
                transaction =>
                    SyncLocked(
                        root,
                        storePath,
                        allowPrerelease,
                        SyncMode.Normal,
                        jobs,
                        proxy,
                        progress,
                        log,
                        cancellationToken,
                        updateNames: null,
                        latestInstallable,
                        allowCritical,
                        transaction,
                        adopt: adopt,
                        force: force,
                        offline: offline,
                        resetPreserved: resetPreserved,
                        preloaded: preloaded,
                        removedNames: removedNames,
                        originsOverrideAllowed: true
                    ),
                purge
                    ? transaction =>
                    {
                        transaction.MoveToTrash(PurgeConfigPath(name));
                        transaction.MoveToTrash(PurgeDataPath(name));
                    }
            : null
            );
        }
        catch (SeikoException ex) when (offline && dryRun)
        {
            throw OfflineCacheBasedFailure(ex);
        }
        finally
        {
            // The scope owns the session once it exists; before that only the
            // session itself does.
            if (preloaded is null)
            {
                preSession.Dispose();
            }
            else
            {
                preloaded.Dispose();
            }
        }
    }

    internal static string PurgeConfigPath(string name) => $"config/seiko/{name}.conf";

    internal static string PurgeDataPath(string name) => $"data/seiko/{name}";

    public SyncResult Update(
        string root,
        string? name = null,
        bool latest = false,
        string? storeRoot = null,
        bool allowPrerelease = false,
        int jobs = DownloadSession.DefaultJobs,
        string? proxy = null,
        IProgress<SyncProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken cancellationToken = default,
        bool latestInstallable = false,
        bool allowCritical = false,
        bool dryRun = false,
        bool adopt = false,
        bool force = false,
        bool offline = false,
        bool resetPreserved = false,
        bool noSync = false
    )
    {
        root = Path.GetFullPath(root);
        if (latest && latestInstallable)
        {
            throw new SeikoException(
                "--latest and --latest-installable are mutually exclusive",
                "usage"
            );
        }

        cancellationToken.ThrowIfCancellationRequested();
        var storePath = Path.GetFullPath(storeRoot ?? DefaultStorePath());
        using var rootLock = dryRun ? null : EnterRoot(storePath, root);
        RecoverUnlessPreview(root, dryRun);

        var config = ConfigLoader.Load(root);
        var targets = new List<SeiSpec>();
        if (string.IsNullOrWhiteSpace(name))
        {
            targets.AddRange(config.Sei);
        }
        else
        {
            var sei = config.Sei.FirstOrDefault(spec =>
                string.Equals(spec.Name, name, StringComparison.Ordinal)
            );
            if (sei is null)
            {
                throw new SeikoException($"{name} is not a direct dependency", "resolve");
            }

            targets.Add(sei);
        }

        var writeConfig = latest && targets.Count > 0;
        var updateNames = targets.Select(spec => spec.Name).ToHashSet(StringComparer.Ordinal);
        SourceScope? preloaded = null;
        var preSession = new DownloadSession(jobs, cancellationToken);
        try
        {
            SeikoLock? existingLock = null;
            V3.SeikoLock? existingV3 = null;
            if (offline)
            {
                var lockPath = Path.Combine(root, "seiko.lock");
                existingLock = LockFile.Read(lockPath);
                if (noSync)
                {
                    existingV3 = LockFile.ReadV3(lockPath);
                }
            }

            if (offline || writeConfig || (dryRun && targets.Count > 0))
            {
                // The pre-check, pre-resolve and sync/preview below share one
                // source cache, metadata view and operation budget.
                preloaded = BuildOperationScope(
                    config,
                    root,
                    proxy,
                    preSession,
                    storePath,
                    offline,
                    tolerateSourceFailures: offline,
                    existingLock: existingV3
                );
            }

            LatestProbeReport? latestProbe = null;
            if (offline && writeConfig)
            {
                // Precheck the declaration `--latest` is about to write, not
                // the old ranges it replaces: an old version's own missing
                // dependency must not reject an update that drops it. Probe
                // reads keep an offline cache gap summarized by the precheck;
                // a target that cannot be selected keeps its range here and is
                // still reported by the normal selection below.
                latestProbe = new LatestProbeReport();
                var probeRids = V3.LockFile.Read(Path.Combine(root, "seiko.lock"))
                    ?.Target?.Rids;
                foreach (var target in targets)
                {
                    try
                    {
                        var version = FindLatestTargetVersion(
                            config,
                            target,
                            root,
                            storePath,
                            probeRids,
                            allowPrerelease,
                            allowCritical,
                            preloaded!,
                            existingV3,
                            offlineProbe: true,
                            latestProbe
                        );
                        if (version is not null)
                        {
                            target.Version = $"[{version}]";
                        }
                    }
                    catch (SeikoException failure)
                    {
                        // Retain the failure for the unified precheck report;
                        // a later target may stop before reading this source.
                        latestProbe.Failures.Add(failure);
                    }
                }
            }

            if (offline)
            {
                PrecheckOfflineProposed(
                    config,
                    root,
                    storePath,
                    existingLock,
                    existingV3,
                    allowPrerelease,
                    allowCritical,
                    latestInstallable,
                    noSync,
                    preloaded!,
                    updateNames: updateNames,
                    latestProbe: latestProbe,
                    deferUnsolvableToSolve: writeConfig
                );
            }

            if (writeConfig)
            {
                var targetRids = V3.LockFile.Read(Path.Combine(root, "seiko.lock"))
                    ?.Target?.Rids;
                foreach (var target in targets)
                {
                    var version =
                        FindLatestTargetVersion(
                            config,
                            target,
                            root,
                            storePath,
                            targetRids,
                            allowPrerelease,
                            allowCritical,
                            preloaded!,
                            existingV3,
                            offlineProbe: false
                        )
                        ?? throw new SeikoException(
                            $"no version of {target.Name} found in any source",
                            "source"
                        )
                        {
                            Hint =
                                "check the name, run `sk source status`, or allow pre-releases with --pre",
                            HintKey = "hint.source",
                        };
                    target.Version = $"[{version}]";
                }
            }

            SyncResult Sync(DeploymentTransaction? transaction) =>
                SyncLocked(
                    root,
                    storePath,
                    allowPrerelease,
                    SyncMode.Normal,
                    jobs,
                    proxy,
                    progress,
                    log,
                    cancellationToken,
                    updateNames,
                    latestInstallable,
                    allowCritical,
                    transaction,
                    adopt: adopt,
                    force: force,
                    offline: offline,
                    resetPreserved: resetPreserved,
                    preloaded: preloaded,
                    originsOverrideAllowed: true,
                    deferOfflineUnsolvable: writeConfig
                );

            if (dryRun)
            {
                return PreviewWithoutWriting(
                    root,
                    storePath,
                    config.Sei,
                    allowPrerelease,
                    mode: SyncMode.Normal,
                    jobs,
                    proxy,
                    progress,
                    log,
                    cancellationToken,
                    updateNames,
                    latestInstallable,
                    allowCritical,
                    adopt,
                    force,
                    offline,
                    resetPreserved,
                    preloaded,
                    noSync: noSync,
                    deferOfflineUnsolvable: writeConfig
                );
            }

            if (noSync)
            {
                using var noSyncCts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken
                );
                using var noSyncSession = new DownloadSession(jobs, noSyncCts.Token)
                {
                    Progress = progress,
                    Log = log,
                };
                return WriteSpecsAndLockNoSync(
                    root,
                    config.Sei,
                    config.Origin,
                    writeConfig,
                    transaction =>
                        SyncWithoutDeploy(
                            config,
                            root,
                            storePath,
                            proxy,
                            noSyncSession,
                            allowPrerelease,
                            updateNames,
                            latestInstallable,
                            allowCritical,
                            offline,
                            transaction,
                            preloaded: preloaded
                        )
                );
            }

            return writeConfig
                ? WriteSpecsAndSync(root, config.Sei, config.Origin, transaction =>
                    Sync(transaction)
                )
                : Sync(null);
        }
        catch (SeikoException ex) when (offline && dryRun)
        {
            throw OfflineCacheBasedFailure(ex);
        }
        finally
        {
            // The scope owns the session once it exists; before that only the
            // session itself does.
            if (preloaded is null)
            {
                preSession.Dispose();
            }
            else
            {
                preloaded.Dispose();
            }
        }
    }

    private sealed class LatestProbeReport
    {
        public SortedSet<string> Missing { get; } = new(StringComparer.Ordinal);
        public List<SeikoException> Failures { get; } = [];
    }

    private static string? FindLatestTargetVersion(
        SeikoConfig config,
        SeiSpec target,
        string root,
        string storePath,
        IReadOnlyList<string>? targetRids,
        bool allowPrerelease,
        bool allowCritical,
        SourceScope scope,
        V3.SeikoLock? existingLock,
        bool offlineProbe,
        LatestProbeReport? report = null
    )
    {
        var originDeclared = config.Origin.Any(origin =>
            string.Equals(origin.Name, target.Name, StringComparison.Ordinal)
        );
        return originDeclared
            ? FindLatestOriginVersion(
                config,
                target.Name,
                root,
                storePath,
                targetRids,
                allowPrerelease,
                allowCritical,
                scope.Operation!,
                existingLock,
                offlineProbe,
                report
            )
            : FindLatestVersion(
                scope.Sources,
                target.Name,
                allowPrerelease,
                allowCritical,
                scope.Operation!,
                offlineProbe,
                report
            );
    }

    private static string? FindLatestVersion(
        IReadOnlyList<ISeiSource> sources,
        string name,
        bool allowPrerelease,
        bool allowCritical,
        V3.ResolutionOperation operation,
        bool offlineProbe = false,
        LatestProbeReport? report = null
    )
    {
        foreach (var source in operation.WrapAll(sources))
        {
            SeiIndex? index;
            if (offlineProbe && source is V3.SharedMetadataSource shared)
            {
                var read = shared.GetSeiForProbe(name);
                if (read.Index is null && read.CacheUnknown)
                {
                    report?.Missing.Add($"sei/{name}.json from source '{source.Id}'");
                }

                index = read.Index;
            }
            else
            {
                index = source.GetSei(name);
            }

            if (index is null)
            {
                continue;
            }

            // The resolver takes every version of a name from the first source
            // that has it, so latest must be chosen from that source too.
            return LatestCandidate(index, allowPrerelease, allowCritical)?.ToNormalizedString();
        }

        return null;
    }

    // `update --latest` pins an exact version before the full solve. Origin
    // files are selected per target, so the preselection has to read them
    // under the same target range as the final solve: the lock's explicit
    // target RIDs when it has one, otherwise every concrete selector plus
    // Other for wildcard selectors. Using only the configured platform would
    // reject valid origin files selected by another platform.
    private static string? FindLatestOriginVersion(
        SeikoConfig config,
        string name,
        string root,
        string? storePath,
        IReadOnlyList<string>? targetRids,
        bool allowPrerelease,
        bool allowCritical,
        V3.ResolutionOperation operation,
        V3.SeikoLock? existingLock = null,
        bool offlineProbe = false,
        LatestProbeReport? report = null
    )
    {
        var spec = config.Origin.FirstOrDefault(origin =>
            string.Equals(origin.Name, name, StringComparison.Ordinal)
        );
        if (spec is null)
        {
            return null;
        }

        var targets = new List<V3.ResolutionTarget>();
        if (targetRids is not null)
        {
            foreach (var rid in targetRids)
            {
                targets.Add(V3.ResolutionTarget.Concrete(rid));
            }
        }
        else
        {
            foreach (var selector in spec.Selectors)
            {
                targets.Add(
                    RidIdentity.IsWildcard(selector.Rid)
                        ? V3.ResolutionTarget.Other
                        : V3.ResolutionTarget.Concrete(selector.Rid!)
                );
            }
        }

        NuGetVersion? best = null;
        foreach (var target in targets.Distinct())
        {
            var source = operation.Origin(
                config.Origin,
                root,
                target,
                storePath,
                existingLock
            );
            SeiIndex? index;
            if (offlineProbe && source is V3.SharedMetadataSource shared)
            {
                var read = shared.GetSeiForProbe(name);
                if (read.Index is null && read.CacheUnknown)
                {
                    report?.Missing.Add($"sei/{name}.json from source '{source.Id}'");
                }

                index = read.Index;
            }
            else
            {
                index = source.GetSei(name);
            }

            if (index is null)
            {
                continue;
            }

            var version = LatestCandidate(index, allowPrerelease, allowCritical);
            if (version is not null && (best is null || version > best))
            {
                best = version;
            }
        }

        return best?.ToNormalizedString();
    }

    private static NuGetVersion? LatestCandidate(
        SeiIndex index,
        bool allowPrerelease,
        bool allowCritical
    )
    {
        NuGetVersion? best = null;
        foreach (var entry in index.Versions)
        {
            if (
                entry.Yanked
                || (Retirement.IsCritical(entry) && !allowCritical)
                || !NuGetVersion.TryParse(entry.Version, out var version)
            )
            {
                continue;
            }

            if (!allowPrerelease && version.IsPrerelease)
            {
                continue;
            }

            if (best is null || version > best)
            {
                best = version;
            }
        }

        return best;
    }

    // Online diagnostics only; doctor stays local. A missing catalog is a
    // warning, an unreachable or invalid index is an error.
    public IReadOnlyList<SourceStatus> SourceStatus(
        string root,
        string? id = null,
        string? proxy = null,
        bool offline = false,
        string? storeRoot = null
    )
    {
        root = Path.GetFullPath(root);
        var config = ConfigLoader.Load(root, requireSources: false);
        var storePath = Path.GetFullPath(storeRoot ?? DefaultStorePath());
        var result = new List<SourceStatus>();
        using var session = new DownloadSession(
            DownloadSession.DefaultJobs,
            CancellationToken.None
        );
        foreach (var source in config.Sources)
        {
            if (id is not null && !string.Equals(source.Id, id, StringComparison.Ordinal))
            {
                continue;
            }

            result.Add(SourceStatusProbe.Probe(source, root, proxy, offline, session, storePath));
        }

        if (id is not null && result.Count == 0)
        {
            throw new SeikoException($"source '{id}' is not configured", "config");
        }

        return result;
    }

    public IReadOnlyList<SourceConfig> ListSources(string root)
    {
        root = Path.GetFullPath(root);
        return ConfigLoader.Load(root, requireSources: false).Sources;
    }

    public IReadOnlyList<SourceConfig> SourceAdd(
        string root,
        string id,
        string index,
        IReadOnlyList<string>? tokenHosts = null,
        IReadOnlyList<string>? mirrors = null,
        bool dryRun = false
    )
    {
        root = Path.GetFullPath(root);
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(index))
        {
            throw new SeikoException("source add requires id and index", "usage");
        }

        OriginPaths.EnsureNotReservedSourceId(id);

        using var rootLock = dryRun
            ? null
            : ProcessLock.Acquire(
                Path.Combine(root, ".seiko", "install.lock"),
                $"install root {root}"
            );
        // A pending transaction holds an older config backup; editing first
        // would let the next recovery silently undo this command (ADR-0019).
        RecoverUnlessPreview(root, dryRun);
        var config = ConfigLoader.Load(root, requireSources: false);
        if (config.Sources.Any(source => string.Equals(source.Id, id, StringComparison.Ordinal)))
        {
            throw new SeikoException($"source '{id}' already exists", "config");
        }

        var hosts = (tokenHosts ?? [])
            .Select(host => host.Trim())
            .Where(host => host.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        // An omitted array option arrives as an empty collection. Normalize it
        // before validation so local sources treat it like an omitted mirrors
        // list instead of rejecting a declared-but-empty list.
        var mirrorList =
            mirrors is null || mirrors.Count == 0
                ? null
                : mirrors.Select(mirror => mirror.Trim()).ToList();
        var added = new SourceConfig
        {
            Id = id,
            Index = index,
            Mirrors = mirrorList,
            TokenHosts = hosts.Count > 0 ? hosts : null,
        };
        SourceUrls.Validate(added);

        // A local index that does not exist would only fail at the next load,
        // after the config was rewritten. Check it now; an http(s) index is
        // not probed, so `source add` stays offline.
        if (!SourceUrls.IsHttp(index))
        {
            var indexPath = LocalSource.ResolvePath(index, root);
            if (!File.Exists(indexPath))
            {
                throw new SeikoException($"source '{id}': index not found: {indexPath}", "source")
                {
                    Hint = "pass the index file or the directory that holds it",
                    HintKey = "hint.source-path",
                };
            }
        }

        config.Sources.Add(added);
        if (dryRun)
        {
            ConfigWriter.ValidateSources(root, config.Sources);
        }
        else
        {
            ConfigWriter.WriteSources(root, config.Sources);
        }

        return config.Sources;
    }

    public IReadOnlyList<SourceConfig> SourceRemove(string root, string id, bool dryRun = false)
    {
        root = Path.GetFullPath(root);
        using var rootLock = dryRun
            ? null
            : ProcessLock.Acquire(
                Path.Combine(root, ".seiko", "install.lock"),
                $"install root {root}"
            );
        RecoverUnlessPreview(root, dryRun);
        var config = ConfigLoader.Load(root, requireSources: false);
        var removed = config.Sources.RemoveAll(source =>
            string.Equals(source.Id, id, StringComparison.Ordinal)
        );
        if (removed == 0)
        {
            throw new SeikoException($"source '{id}' not found", "source");
        }

        if (config.Sources.Count == 0)
        {
            throw new SeikoException("at least one source is required", "config");
        }

        if (dryRun)
        {
            ConfigWriter.ValidateSources(root, config.Sources);
        }
        else
        {
            ConfigWriter.WriteSources(root, config.Sources);
        }

        return config.Sources;
    }

    public string? ConfigGet(string root, string key)
    {
        root = Path.GetFullPath(root);
        if (!string.Equals(key, "rid", StringComparison.Ordinal))
        {
            throw new SeikoException($"unsupported config key: {key}", "config");
        }

        return ConfigLoader.Load(root, requireSources: false).Rid;
    }

    public string? ConfigSet(string root, string key, string? value, bool dryRun = false)
    {
        root = Path.GetFullPath(root);
        if (!string.Equals(key, "rid", StringComparison.Ordinal))
        {
            throw new SeikoException($"unsupported config key: {key}", "config");
        }

        using var rootLock = dryRun
            ? null
            : ProcessLock.Acquire(
                Path.Combine(root, ".seiko", "install.lock"),
                $"install root {root}"
            );
        RecoverUnlessPreview(root, dryRun);
        if (dryRun)
        {
            ConfigWriter.ValidateRid(root, value);
        }
        else
        {
            ConfigWriter.WriteRid(root, value);
        }

        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    public CacheStatusInfo CacheStatus(string? storeRoot = null)
    {
        var storePath = Path.GetFullPath(storeRoot ?? DefaultStorePath());
        if (!Directory.Exists(storePath))
        {
            return new CacheStatusInfo(0, 0, 0, 0, 0);
        }

        var artifacts = 0;
        long bytes = 0;
        foreach (var directory in ArtifactDirectories(storePath))
        {
            artifacts++;
            bytes += DirectorySize(directory);
        }

        var staging = StoreStaging.Enumerate(storePath).ToList();
        var stagingBytes = staging.Sum(DirectorySize);
        var partialRoot = Path.Combine(storePath, ".partial");
        var partials = Directory.Exists(partialRoot)
            ? Directory.EnumerateFileSystemEntries(partialRoot).Count()
            : 0;

        // Origin snapshots are stored bytes like any other; they are counted
        // separately because they are not content-addressed and take part in
        // clean, not in verify (ADR-0044).
        var originFiles = OriginFiles(storePath);
        return new CacheStatusInfo(
            artifacts,
            bytes,
            partials,
            staging.Count,
            stagingBytes,
            originFiles.Count,
            originFiles.Sum(file => new FileInfo(file).Length)
        );
    }

    public IReadOnlyList<CacheFinding> CacheVerify(string? storeRoot = null)
    {
        var storePath = Path.GetFullPath(storeRoot ?? DefaultStorePath());
        var findings = new List<CacheFinding>();
        if (!Directory.Exists(storePath))
        {
            return findings;
        }

        // Origin snapshots are the last fallback of a replay; a damaged one
        // has to be visible here or the gap only shows up at rollback time.
        var snapshotFolder = OriginSnapshot.Folder(storePath);
        if (Directory.Exists(snapshotFolder))
        {
            foreach (var snapshot in Directory.EnumerateFiles(snapshotFolder, "*.sei"))
            {
                var name = Path.GetFileName(snapshot);
                var dash = name.LastIndexOf('-');
                var expected = Path.GetFileNameWithoutExtension(name[(dash + 1)..]);
                var actual = Hashing.Sha256File(snapshot);
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    findings.Add(
                        new CacheFinding(
                            "error",
                            "cache-origin-corrupt",
                            "origin snapshot content does not match its digest",
                            snapshot
                        )
                    );
                }
            }
        }

        foreach (var directory in ArtifactDirectories(storePath))
        {
            var artifact = Path.GetFileName(directory);
            using var artifactLock = ProcessLock.TryAcquireExisting(
                Path.Combine(storePath, ".locks", artifact + ".lock"),
                out var busy
            );
            if (busy)
            {
                findings.Add(
                    new CacheFinding(
                        "warning",
                        "cache-busy",
                        "artifact is busy; skipped",
                        directory
                    )
                );
                continue;
            }

            var manifestPath = Path.Combine(directory, "sei.json");
            if (!File.Exists(manifestPath))
            {
                findings.Add(
                    new CacheFinding(
                        "error",
                        "cache-missing",
                        "artifact has no sei.json",
                        directory
                    )
                );
                continue;
            }

            try
            {
                if (new FileInfo(manifestPath).Length > ArchiveLimits.MaxManifestBytes)
                {
                    findings.Add(
                        new CacheFinding(
                            "error",
                            "cache-manifest",
                            $"sei.json exceeds the {ArchiveLimits.MaxManifestBytes}-byte limit",
                            manifestPath
                        )
                    );
                    VerifyArtifactFiles(storePath, artifact, directory, findings);
                    continue;
                }

                var manifest = JsonSerializer.Deserialize(
                    File.ReadAllBytes(manifestPath),
                    SeikoJsonContext.Default.SeiManifest
                );
                if (
                    manifest is null
                    || manifest.SchemaVersion is < 2 or > SeiManifest.CurrentSchemaVersion
                    || string.IsNullOrWhiteSpace(manifest.Name)
                )
                {
                    findings.Add(
                        new CacheFinding("error", "cache-manifest", "invalid sei.json", directory)
                    );
                }
            }
            catch (Exception ex)
            {
                findings.Add(new CacheFinding("error", "cache-manifest", ex.Message, directory));
            }

            VerifyArtifactFiles(storePath, artifact, directory, findings);
        }

        foreach (var staging in StoreStaging.Enumerate(storePath))
        {
            if (!StoreStaging.IsStagingName(Path.GetFileName(staging), out var artifact))
            {
                continue;
            }

            using var artifactLock = StoreStaging.TryLockExisting(
                storePath,
                artifact,
                out var busy
            );
            if (busy)
            {
                findings.Add(
                    new CacheFinding("warning", "cache-busy", "artifact is busy; skipped", staging)
                );
                continue;
            }

            findings.Add(
                new CacheFinding(
                    "warning",
                    "cache-staging",
                    "incomplete extraction; run `sk cache clean`",
                    staging
                )
            );
        }

        return findings;
    }

    private static void VerifyArtifactFiles(
        string storePath,
        string artifact,
        string directory,
        List<CacheFinding> findings
    )
    {
        if (PathSafety.IsLink(directory))
        {
            findings.Add(
                new CacheFinding(
                    "error",
                    "cache-corrupt",
                    "artifact directory is a link",
                    directory
                )
            );
            return;
        }

        var files = new HashSet<string>(StringComparer.Ordinal);
        var links = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            List<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(current).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                findings.Add(new CacheFinding("error", "io", ex.Message, current));
                continue;
            }

            foreach (var entry in entries)
            {
                var relative = Path.GetRelativePath(directory, entry).Replace('\\', '/');
                if (PathSafety.IsLink(entry))
                {
                    links.Add(relative);
                    findings.Add(
                        new CacheFinding(
                            "error",
                            "cache-corrupt",
                            $"artifact path {relative} is a link",
                            entry
                        )
                    );
                    continue;
                }

                try
                {
                    if ((File.GetAttributes(entry) & FileAttributes.Directory) != 0)
                    {
                        pending.Push(entry);
                    }
                    else
                    {
                        files.Add(relative);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    findings.Add(new CacheFinding("error", "io", ex.Message, entry));
                }
            }
        }

        var state = StoreDigests.TryRead(storePath, artifact);
        if (state is null)
        {
            findings.Add(
                new CacheFinding(
                    "warning",
                    "cache-meta",
                    "artifact has no valid digest record; run `sk sync` to repair it",
                    directory
                )
            );
            return;
        }

        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in state.Files ?? [])
        {
            listed.Add(file.Path);
            if (links.Contains(file.Path))
            {
                continue;
            }

            var path = Path.Combine(directory, file.Path.Replace('/', Path.DirectorySeparatorChar));
            if (!files.Contains(file.Path))
            {
                findings.Add(
                    new CacheFinding(
                        "error",
                        "cache-missing-file",
                        $"artifact file {file.Path} is missing",
                        directory
                    )
                );
                continue;
            }

            try
            {
                var actual = Hashing.Sha256File(path);
                if (!actual.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    findings.Add(
                        new CacheFinding(
                            "error",
                            "cache-corrupt",
                            $"artifact file {file.Path} has changed",
                            path
                        )
                    );
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                findings.Add(new CacheFinding("error", "io", ex.Message, path));
            }
        }

        foreach (var file in files)
        {
            if (!listed.Contains(file))
            {
                findings.Add(
                    new CacheFinding(
                        "warning",
                        "cache-unlisted",
                        $"artifact file {file} is not in the digest record",
                        Path.Combine(directory, file.Replace('/', Path.DirectorySeparatorChar))
                    )
                );
            }
        }
    }

    public CacheCleanResult CacheClean(string root, string? storeRoot = null, bool dryRun = false)
    {
        root = RootRegistry.Resolve(root);
        var storePath = Path.GetFullPath(storeRoot ?? DefaultStorePath());
        var comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        // Hold the registry lock so no new root registers during the sweep,
        // and every registered root's install lock so none of them can sync or
        // publish a new lock between reading references and deleting. A preview
        // leaves no lock files behind, matching the other dry-run paths.
        using var registryLock = dryRun
            ? null
            : ProcessLock.Acquire(Path.Combine(storePath, "roots.lock"), "store root registry");
        var roots = RootRegistry
            .Read(storePath)
            .Append(root)
            .Distinct(comparer)
            .Where(Directory.Exists)
            .OrderBy(path => path, comparer)
            .ToList();
        var rootLocks = new List<ProcessLock>();
        try
        {
            if (!dryRun)
            {
                foreach (var registered in roots)
                {
                    if (!Directory.Exists(registered))
                    {
                        continue;
                    }

                    rootLocks.Add(
                        ProcessLock.Acquire(
                            Path.Combine(registered, ".seiko", "install.lock"),
                            $"install root {registered}"
                        )
                    );
                }
            }

            var referenced = new HashSet<string>(StringComparer.Ordinal);
            foreach (var registered in roots)
            {
                foreach (var lockPath in RootLockPaths(registered))
                {
                    // Cache references come from the complete v3 document:
                    // every platform's artifact and origin snapshot is still
                    // referenced even when the configured RID uses another
                    // slice.
                    var fullLock = LockFile.ReadV3(lockPath);
                    if (fullLock is not null)
                    {
                        foreach (var sei in fullLock.Sei)
                        {
                            foreach (var artifact in sei.Artifacts)
                            {
                                var digest = artifact.Sha256?.ToLowerInvariant();
                                if (Hashing.IsSha256(digest))
                                {
                                    referenced.Add(digest!);
                                }
                            }
                        }

                        continue;
                    }

                    var lockFile = LockFile.Read(lockPath);
                    if (lockFile is null)
                    {
                        continue;
                    }

                    foreach (var sei in lockFile.Sei)
                    {
                        var digest = sei.Artifact.Sha256?.ToLowerInvariant();
                        if (Hashing.IsSha256(digest))
                        {
                            referenced.Add(digest!);
                        }
                    }
                }
            }

            if (
                referenced.Count == 0
                && LockFile.Read(Path.Combine(root, "seiko.lock")) is null
            )
            {
                throw new SeikoException("no lock; run `sk sync`", "lock");
            }

            var removed = 0;
            long bytes = 0;
            if (!Directory.Exists(storePath))
            {
                return new CacheCleanResult(0, 0);
            }

            foreach (var directory in ArtifactDirectories(storePath))
            {
                var name = Path.GetFileName(directory);
                if (referenced.Contains(name))
                {
                    continue;
                }

                // Store readers hold the artifact lock; deleting without it can
                // pull a directory out from under TryGet/EnsureAsync. Busy
                // artifacts are skipped and picked up by the next clean (ADR-0024).
                ProcessLock? artifactLock = null;
                if (dryRun)
                {
                    if (!ProcessLock.IsFree(Path.Combine(storePath, ".locks", name + ".lock")))
                    {
                        continue;
                    }
                }
                else
                {
                    artifactLock = ProcessLock.TryAcquire(
                        Path.Combine(storePath, ".locks", name + ".lock")
                    );
                    if (artifactLock is null)
                    {
                        continue;
                    }
                }

                using (artifactLock)
                {
                    try
                    {
                        bytes += DirectorySize(directory);
                        if (!dryRun)
                        {
                            Directory.Delete(directory, recursive: true);
                            StoreDigests.TryDelete(storePath, name);
                        }

                        removed++;
                    }
                    catch (IOException ex)
                    {
                        throw new SeikoException(
                            $"could not remove {directory}: {ex.Message}",
                            "io",
                            ex
                        );
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        throw new SeikoException(
                            $"could not remove {directory}: {ex.Message}",
                            "io",
                            ex
                        );
                    }
                }
            }

            // Origin snapshots are referenced by the locked digest like any
            // artifact; the file name carries name and digest (ADR-0044).
            var snapshotDirectory = OriginSnapshot.Folder(storePath);
            if (Directory.Exists(snapshotDirectory))
            {
                // A killed capture leaves a temp file behind; it is never
                // referenced, so a stale one always goes (ADR-0044). A formal
                // snapshot whose name contains `.tmp-` is not a temp file.
                foreach (var leftover in Directory.EnumerateFiles(snapshotDirectory))
                {
                    if (
                        !OriginSnapshot.IsTempName(Path.GetFileName(leftover), out _)
                        || OriginSnapshot.IsCaptureInProgress(leftover)
                    )
                    {
                        continue;
                    }

                    try
                    {
                        bytes += new FileInfo(leftover).Length;
                        if (!dryRun)
                        {
                            File.Delete(leftover);
                        }

                        removed++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw new SeikoException(
                            $"could not remove {leftover}: {ex.Message}",
                            "io",
                            ex
                        );
                    }
                }

                foreach (var snapshot in Directory.EnumerateFiles(snapshotDirectory, "*.sei"))
                {
                    var file = Path.GetFileName(snapshot);
                    var dash = file.LastIndexOf('-');
                    var digest =
                        dash < 0 ? "" : Path.GetFileNameWithoutExtension(file[(dash + 1)..]);
                    if (referenced.Contains(digest))
                    {
                        continue;
                    }

                    try
                    {
                        bytes += new FileInfo(snapshot).Length;
                        if (!dryRun)
                        {
                            File.Delete(snapshot);
                        }

                        removed++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw new SeikoException(
                            $"could not remove {snapshot}: {ex.Message}",
                            "io",
                            ex
                        );
                    }
                }
            }

            foreach (var staging in StoreStaging.Enumerate(storePath))
            {
                var size = DirectorySize(staging);
                try
                {
                    var removable = dryRun
                        ? StoreStaging.CanDelete(storePath, staging)
                        : StoreStaging.TryDelete(storePath, staging);
                    if (removable)
                    {
                        bytes += size;
                        removed++;
                    }
                }
                catch (IOException ex)
                {
                    throw new SeikoException($"could not remove {staging}: {ex.Message}", "io", ex);
                }
                catch (UnauthorizedAccessException ex)
                {
                    throw new SeikoException($"could not remove {staging}: {ex.Message}", "io", ex);
                }
            }

            if (!dryRun)
            {
                StoreDigests.CleanOrphans(storePath);
            }

            return new CacheCleanResult(removed, bytes);
        }
        finally
        {
            for (var index = rootLocks.Count - 1; index >= 0; index--)
            {
                rootLocks[index].Dispose();
            }
        }
    }

    private static IEnumerable<string> RootLockPaths(string root)
    {
        yield return Path.Combine(root, "seiko.lock");
        var generations = Path.Combine(root, ".seiko", "generations");
        if (!Directory.Exists(generations))
        {
            yield break;
        }

        foreach (var directory in Directory.EnumerateDirectories(generations))
        {
            yield return Path.Combine(directory, "lock.json");
        }
    }

    private static List<string> OriginFiles(string storePath)
    {
        var folder = OriginSnapshot.Folder(storePath);
        return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.sei").ToList() : [];
    }

    private static IEnumerable<string> ArtifactDirectories(string storePath) =>
        Directory
            .EnumerateDirectories(storePath)
            .Where(path =>
            {
                var name = Path.GetFileName(path);
                return name.Length == 64 && name.All(Uri.IsHexDigit);
            })
            .OrderBy(path => path, StringComparer.Ordinal);

    private static long DirectorySize(string path)
    {
        long size = 0;
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            try
            {
                size += new FileInfo(file).Length;
            }
            catch (IOException) { }
        }

        return size;
    }

    public RollbackResult Rollback(
        string root,
        string? storeRoot = null,
        int? toGeneration = null,
        string? proxy = null,
        bool offline = false,
        bool allowRidChange = false
    )
    {
        root = Path.GetFullPath(root);
        var storePath = Path.GetFullPath(storeRoot ?? DefaultStorePath());
        RootRegistry.Register(storePath, root);
        using var rootLock = ProcessLock.Acquire(
            Path.Combine(root, ".seiko", "install.lock"),
            $"install root {root}"
        );
        var stateDirectory = Path.Combine(root, ".seiko");
        Deployer.Recover(root, stateDirectory);
        var statePath = Path.Combine(stateDirectory, "state.json");
        if (!File.Exists(statePath))
        {
            throw new SeikoException("no local state; run `sk sync` first", "lock");
        }

        var state = JsonSerializer.Deserialize(
            File.ReadAllBytes(statePath),
            SeikoJsonContext.Default.LocalState
        ) ?? throw new SeikoException("invalid local state", "lock");
        if (!DeploymentState.IsReadableSchema(state.SchemaVersion))
        {
            throw new SeikoException(
                $"unsupported deployment state schemaVersion {state.SchemaVersion}",
                "io"
            );
        }

        DeploymentState.RequireRecordedRid(state, "deployment state");

        var target = toGeneration ?? state.Generation - 1;
        if (target < 1)
        {
            throw new SeikoException("no previous generation to roll back to", "lock");
        }

        var targetSnapshot = ReadGenerationTarget(root, stateDirectory, target);
        EnsureRollbackRid(state, targetSnapshot, target, allowRidChange);
        var snapshotLock = targetSnapshot.Lock;
        var snapshotConfig = targetSnapshot.ConfigBytes;
        var snapshotConfigInfo = targetSnapshot.Config;
        var snapshotState = targetSnapshot.State;
        var adoptedSnapshots = targetSnapshot.AdoptedSnapshots;

        var store = new Store(storePath);
        var sei = new List<DeployedSei>();
        var needsFetch = false;
        foreach (var locked in snapshotLock.Sei)
        {
            StoredSei? stored;
            try
            {
                stored = store.TryGet(locked.Artifact.Sha256);
            }
            catch (SeikoException ex) when (ex.Code == "cache-repair")
            {
                needsFetch = true;
                break;
            }

            if (stored is null)
            {
                needsFetch = true;
                break;
            }

            if (
                !string.Equals(stored.Manifest.Name, locked.Name, StringComparison.Ordinal)
                || !NuGetVersion.TryParse(stored.Manifest.Version, out var storedVersion)
                || !NuGetVersion.TryParse(locked.Version, out var lockedVersion)
                || !storedVersion.Equals(lockedVersion)
            )
            {
                throw new SeikoException(
                    $"rollback: stored manifest mismatch for {locked.Name} {locked.Version}",
                    "io"
                );
            }

            sei.Add(
                new DeployedSei(
                    locked.Name,
                    locked.Version,
                    stored.Directory,
                    stored.Manifest,
                    stored.Digests
                )
            );
        }

        if (needsFetch)
        {
            using var session = new DownloadSession(
                DownloadSession.DefaultJobs,
                CancellationToken.None
            );
            var sources = LoadSources(snapshotConfigInfo, root, proxy, session, storePath, offline);
            using var sourceScope = new SourceScope(sources);
            var specs = snapshotLock
                .Sei.Where(item => item.Direct)
                .Select(item => new SeiSpec { Name = item.Name, Version = $"[{item.Version}]" })
                .ToList();
            IReadOnlyList<ResolvedSei> resolved;
            try
            {
                BindLockedOrigins(sources, snapshotLock, snapshotOnMismatch: true);
                resolved = LockReplay.Resolve(sources, snapshotLock, specs);
                if (offline)
                {
                    OfflineMetadata.EnsureArtifacts(store, resolved);
                }
            }
            catch (SeikoException ex) when (offline)
            {
                throw OfflineCacheBasedFailure(ex);
            }

            sei = resolved
                .Select(item =>
                {
                    var stored = store.Ensure(item, session, CancellationToken.None);
                    return new DeployedSei(
                        item.Name,
                        item.Version,
                        stored.Directory,
                        stored.Manifest,
                        stored.Digests
                    );
                })
                .ToList();
        }

        var deployment = Deployer.Deploy(
            root,
            sei,
            stateDirectory,
            snapshotLock,
            generationOverride: target,
            writeLock: true,
            restoreConfig: snapshotConfig,
            adoptedSnapshots: adoptedSnapshots,
            // The target generation's own file records decide what it
            // managed; the current state says nothing about it.
            targetFiles: snapshotState.Files,
            lockV3: targetSnapshot.LockV3,
            deployedRid: targetSnapshot.Rid
        );

        return new RollbackResult
        {
            Generation = target,
            SeiInstalled = snapshotLock.Sei.Count,
            FilesDeployed = deployment.FileCount,
            Platform = PlatformViews.SingleContext(
                targetSnapshot.LockV3,
                targetSnapshot.Rid,
                targetSnapshot.Rid
            ),
        };
    }

    // A preview only reads local state and the store, so it is already
    // offline; the flag is accepted so callers pass the same mode as Rollback.
    public RollbackPreview PreviewRollback(
        string root,
        int? toGeneration = null,
        string? storeRoot = null,
        bool offline = false,
        bool allowRidChange = false
    )
    {
        root = Path.GetFullPath(root);
        var storePath = Path.GetFullPath(storeRoot ?? DefaultStorePath());
        var stateDirectory = Path.Combine(root, ".seiko");

        // The same reader the sync preview uses: the plan may not pass a state
        // the run would reject (ADR-0040).
        var state = ReadCurrentState(root)
            ?? throw new SeikoException("no local state; run `sk sync` first", "lock");

        var target = toGeneration ?? state.Generation - 1;
        if (target < 1)
        {
            throw new SeikoException("no previous generation to roll back to", "lock");
        }

        // The same target validation as list and the real rollback; a preview
        // cannot be greener than the operation it describes (ADR-0040).
        var targetSnapshot = ReadGenerationTarget(root, stateDirectory, target);
        EnsureRollbackRid(state, targetSnapshot, target, allowRidChange);
        var snapshotLock = targetSnapshot.Lock;
        var snapshotState = targetSnapshot.State;

        var currentConfig = File.Exists(Path.Combine(root, "seiko.conf"))
            ? File.ReadAllText(Path.Combine(root, "seiko.conf"))
            : "";
        var configChanges = DiffLines(currentConfig, targetSnapshot.ConfigText, "config");

        var currentLock = V3.LockFile.Read(Path.Combine(root, "seiko.lock"))
            ?? throw new SeikoException("no lock; run `sk sync`", "lock");
        var lockChanges = LockDiff.DescribeChanges(currentLock, targetSnapshot.LockV3).ToList();

        var currentFiles = state.Files;
        var targetFiles = snapshotState.Files;
        var added = new List<string>();
        var removed = new List<string>();
        var replaced = new List<string>();
        var adopted = new List<string>();
        var missing = new List<string>();

        var store = new Store(storePath);
        // A real rollback ensures every artifact in the target lock, not the
        // deployed file hashes: those are content digests inside the artifact,
        // never store directory names. Map missing artifacts back to the files
        // they own so the preview names the same downloads (ADR-0040).
        var missingArtifacts = snapshotLock
            .Sei.Where(sei => !StoreHas(store, sei.Artifact.Sha256))
            .Select(sei => sei.Name)
            .ToHashSet(StringComparer.Ordinal);
        foreach (
            var (path, record) in targetFiles.OrderBy(item => item.Key, StringComparer.Ordinal)
        )
        {
            if (record.Adopted)
            {
                adopted.Add(path);
                continue;
            }

            var existed = currentFiles.TryGetValue(path, out var current);
            if (!existed)
            {
                added.Add(path);
            }
            else if (!string.Equals(current!.Sha256, record.Sha256, StringComparison.Ordinal))
            {
                replaced.Add(path);
            }

            if (record.Owners.Any(missingArtifacts.Contains))
            {
                missing.Add(path);
            }
        }

        foreach (var path in currentFiles.Keys.OrderBy(item => item, StringComparer.Ordinal))
        {
            if (targetFiles.ContainsKey(path))
            {
                continue;
            }

            // A path the target generation still deploys as a preserve target
            // is not deleted by the rollback: its content stays and only the
            // ownership record goes. Listing it under "removed" says the file
            // disappears, which is exactly what does not happen.
            switch (PreservedInTargetLock(store, snapshotLock, path))
            {
                case PreserveQuestion.Yes:
                    continue;
                case PreserveQuestion.Unknown:
                    // The manifest could not be read. The online rollback
                    // fetches it and may keep the path, so "removed" would be
                    // a guess; the path is named as a needed download instead.
                    missing.Add(path);
                    continue;
            }

            removed.Add(path);
        }

        var currentInstalled = PlatformViews.ReadInstalledSnapshot(root);
        var targetRid = targetSnapshot.Rid;
        return new RollbackPreview(
            state.Generation,
            target,
            configChanges,
            lockChanges,
            added,
            removed,
            replaced,
            adopted,
            missing.Distinct(StringComparer.Ordinal).ToList(),
            PlatformViews.SingleContext(targetSnapshot.LockV3, targetRid, state.Rid),
            LockPreview.DiffLock(currentLock, targetSnapshot.LockV3),
            LockPreview.DiffDeployment(currentInstalled, targetSnapshot.LockV3, targetRid),
            PlatformViews.NormalizeRid(targetRid)
        );
    }

    // Whether any sei in the target lock declares `path` as a preserve target.
    // The lock carries no preserve list, so the stored manifest is read. When
    // an artifact is missing from the store its manifest cannot be read at
    // all, and the online rollback fetches it and may well keep the path — so
    // the answer is "unknown", not "no".
    private static PreserveQuestion PreservedInTargetLock(
        Store store,
        SeikoLock snapshotLock,
        string path
    )
    {
        var unknown = false;
        foreach (var locked in snapshotLock.Sei)
        {
            StoredSei? stored;
            try
            {
                stored = store.TryGet(locked.Artifact.Sha256);
            }
            catch (SeikoException)
            {
                stored = null;
            }

            if (stored is null)
            {
                unknown = true;
                continue;
            }

            if (stored.Manifest.Artifact?.Preserve?.Contains(path, StringComparer.Ordinal) ?? false)
            {
                return PreserveQuestion.Yes;
            }
        }

        return unknown ? PreserveQuestion.Unknown : PreserveQuestion.No;
    }

    private enum PreserveQuestion
    {
        No,
        Yes,
        Unknown,
    }

    private static bool StoreHas(Store store, string sha256)
    {
        try
        {
            return store.TryGet(sha256) is not null;
        }
        catch (SeikoException)
        {
            return false;
        }
    }

    private static void EnsureRollbackRid(
        LocalState current,
        GenerationTarget target,
        int targetGeneration,
        bool allowRidChange
    )
    {
        var currentRid = DeploymentState.TryNormalizeRid(current.Rid);
        if (!allowRidChange && !RidIdentity.TargetEquivalent(currentRid, target.Rid))
        {
            throw new SeikoException(
                $"rollback to generation {targetGeneration} would change rid from '{currentRid ?? "unknown"}' to '{target.Rid}'; pass --allow-rid-change",
                "lock"
            );
        }
    }

    private static List<string> DiffLines(string current, string target, string label)
    {
        var before = current.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        var after = target.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        var changes = new List<string>();
        foreach (var line in after.Except(before, StringComparer.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                changes.Add($"+ {label}: {line}");
            }
        }

        foreach (var line in before.Except(after, StringComparer.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                changes.Add($"- {label}: {line}");
            }
        }

        return changes;
    }

    public IReadOnlyList<GenerationInfo> Generations(string root, string? storeRoot = null)
    {
        root = Path.GetFullPath(root);
        var stateDirectory = Path.Combine(root, ".seiko");
        var statePath = Path.Combine(stateDirectory, "state.json");
        LocalState? state;
        var stateReadable = true;
        if (!File.Exists(statePath))
        {
            state = null;
        }
        else
        {
            try
            {
                state = ReadCurrentState(root);
            }
            catch (SeikoException)
            {
                // List keeps going on a broken input and marks the entry
                // invalid (ADR-0040). The generation number is still wanted,
                // so the raw document is read leniently for that one field.
                state = LenientState(statePath);
                stateReadable = false;
            }
        }

        var current = state?.Generation ?? 0;
        var files = state?.Files ?? new Dictionary<string, DeployedFile>(StringComparer.Ordinal);
        var generations = new List<GenerationInfo>();
        var directory = Path.Combine(stateDirectory, "generations");
        if (!Directory.Exists(directory))
        {
            return generations;
        }

        foreach (var path in Directory.EnumerateDirectories(directory))
        {
            if (!int.TryParse(Path.GetFileName(path), out var number))
            {
                continue;
            }

            var createdAt = ReadGenerationMeta(path);
            var valid = TryReadGenerationTarget(root, stateDirectory, number, out var snapshot);

            // The file count of the current generation comes from live state;
            // older ones from their own snapshot.
            var fileCount = number == current ? files.Count : snapshot?.State.Files?.Count ?? 0;
            generations.Add(
                new GenerationInfo(
                    number,
                    createdAt,
                    number == current,
                    snapshot?.Lock.Sei.Count ?? 0,
                    fileCount,
                    valid && (number != current || stateReadable)
                )
            );
        }

        return generations.OrderByDescending(item => item.Generation).ToList();
    }

    // The read-only half of a rollback target, shared by `generation list`,
    // `rollback --dry-run` and the real rollback so the three cannot drift
    // (ADR-0040). Store presence is deliberately not checked: a missing
    // artifact can be downloaded, so it does not make a snapshot invalid.
    private sealed record GenerationTarget(
        V3.SeikoLock LockV3,
        SeikoLock Lock,
        string Rid,
        LocalState State,
        byte[] ConfigBytes,
        string ConfigText,
        SeikoConfig Config,
        IReadOnlyDictionary<string, string> AdoptedSnapshots
    );

    private static GenerationTarget ReadGenerationTarget(
        string root,
        string stateDirectory,
        int target
    )
    {
        var directory = Path.Combine(stateDirectory, "generations", target.ToString());
        var lockPath = Path.Combine(directory, "lock.json");
        if (!File.Exists(lockPath))
        {
            throw new SeikoException($"generation {target} not found", "lock");
        }

        var lockV3 =
            V3.LockFile.Read(lockPath)
            ?? throw new SeikoException($"generation {target} has no lock", "lock");

        var configPath = Path.Combine(directory, "seiko.conf");
        PathSafety.EnsureNoLinks(root, Path.GetRelativePath(root, configPath).Replace('\\', '/'));
        if (!File.Exists(configPath))
        {
            throw new SeikoException($"generation {target} has no config", "io");
        }

        var configBytes = File.ReadAllBytes(configPath);
        var configText = File.ReadAllText(configPath);
        var config = ConfigLoader.LoadPath(configPath);

        // The target generation's own state is what defines its deployment,
        // so a generation without one cannot be restored faithfully.
        var statePath = Path.Combine(directory, "state.json");
        if (!File.Exists(statePath))
        {
            throw new SeikoException($"generation {target} has no state", "io");
        }

        LocalState? state;
        try
        {
            state = JsonSerializer.Deserialize(
                File.ReadAllBytes(statePath),
                SeikoJsonContext.Default.LocalState
            );
        }
        catch (JsonException ex)
        {
            // Same classification as the current state's read: a broken file
            // is a runtime input error, not an internal failure (ADR-0029).
            throw new SeikoException(
                $"generation {target} has an invalid state ({ex.Message})",
                "io",
                ex
            );
        }

        if (state is null)
        {
            throw new SeikoException($"generation {target} has no state", "io");
        }
        if (state.SchemaVersion != LocalState.CurrentSchemaVersion)
        {
            throw new SeikoException(
                $"generation {target} has unsupported state schemaVersion {state.SchemaVersion}",
                "io"
            );
        }

        if (state.Files is null)
        {
            throw new SeikoException($"generation {target} has no deployment state", "io");
        }

        var rid =
            DeploymentState.TryNormalizeRid(state.Rid)
            ?? throw new SeikoException($"generation {target} has no rid", "io");
        SeikoLock sliceLock;
        try
        {
            sliceLock = LockV3Replay.SliceLock(lockV3, rid);
        }
        catch (SeikoException ex) when (ex.Code == "lock")
        {
            throw new SeikoException(
                $"generation {target} lock has no slice for rid '{rid}' ({ex.Message})",
                "lock",
                ex
            );
        }

        var adoptedSnapshots = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (relative, record) in state.Files)
        {
            if (record is null)
            {
                throw new SeikoException($"generation {target} has no record for {relative}", "io");
            }

            if (!record.Adopted)
            {
                continue;
            }

            var snapshot = Path.Combine(directory, "adopted", relative);
            if (!File.Exists(snapshot))
            {
                throw new SeikoException(
                    $"generation {target} is missing the adopted snapshot of {relative}",
                    "io"
                );
            }

            // A damaged snapshot must not silently redefine the generation:
            // the recorded digest is the authority, not today's bytes.
            if (
                !string.Equals(
                    Hashing.Sha256File(snapshot),
                    record.Sha256,
                    StringComparison.Ordinal
                )
            )
            {
                throw new SeikoException(
                    $"generation {target} snapshot of adopted file {relative} is corrupted",
                    "checksum"
                );
            }

            adoptedSnapshots[relative] = snapshot;
        }

        return new GenerationTarget(
            lockV3,
            sliceLock,
            rid,
            state,
            configBytes,
            configText,
            config,
            adoptedSnapshots
        );
    }

    private static bool TryReadGenerationTarget(
        string root,
        string stateDirectory,
        int target,
        out GenerationTarget? value
    )
    {
        try
        {
            value = ReadGenerationTarget(root, stateDirectory, target);
            return true;
        }
        catch (SeikoException) { }
        catch (JsonException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        value = null;
        return false;
    }

    private static DateTimeOffset? ReadGenerationMeta(string directory)
    {
        var path = Path.Combine(directory, "meta.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer
                .Deserialize(File.ReadAllBytes(path), SeikoJsonContext.Default.GenerationMeta)
                ?.CreatedAt;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public IReadOnlyList<SeiSummary> Search(
        string root,
        string term,
        string? proxy = null,
        bool offline = false,
        string? storeRoot = null,
        string? tag = null,
        string? license = null,
        int? limit = null
    )
    {
        root = Path.GetFullPath(root);
        var config = ConfigLoader.Load(root);
        var storePath = Path.GetFullPath(storeRoot ?? DefaultStorePath());
        if (offline)
        {
            // Search visits each source's own list; keep that association so a
            // source that never lists a name is not required to cache it.
            OfflineMetadata.VerifySearch(config, storePath, root);
        }

        using var session = new DownloadSession(
            DownloadSession.DefaultJobs,
            CancellationToken.None
        );
        var sources = LoadSources(config, root, proxy, session, storePath, offline);
        using var sourceScope = new SourceScope(sources);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<(int Rank, SeiSummary Summary)>();

        foreach (var source in sources)
        {
            // One catalog read replaces one request per name. When the source
            // has none, the per-name path below still runs unchanged.
            var catalog = source.Catalog;
            var catalogued = catalog?.Sei.ToDictionary(entry => entry.Name, StringComparer.Ordinal);
            foreach (var name in source.Index.Sei ?? new List<string>())
            {
                if (seen.Contains(name))
                {
                    continue;
                }

                if (catalogued is not null && catalogued.TryGetValue(name, out var cached))
                {
                    seen.Add(name);
                    if (cached.Unlisted || cached.Version is null)
                    {
                        continue;
                    }

                    if (!Matches(term, name, cached.Description, cached.Tags, out var cachedRank))
                    {
                        continue;
                    }

                    if (
                        tag is not null
                        && !(cached.Tags ?? []).Contains(tag, StringComparer.OrdinalIgnoreCase)
                    )
                    {
                        continue;
                    }

                    if (
                        license is not null
                        && !string.Equals(
                            cached.License,
                            license,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    {
                        continue;
                    }

                    results.Add(
                        (
                            cachedRank,
                            new SeiSummary(
                                name,
                                cached.Version,
                                source.Id,
                                cached.Description,
                                cached.Tags,
                                cached.License,
                                cached.Deprecated,
                                cached.Advisory
                            )
                        )
                    );
                    continue;
                }

                var sei = source.GetSei(name);
                if (sei is null)
                {
                    continue;
                }

                // The first source that has the sei file owns the name, even
                // when every version is filtered out by retirement rules.
                seen.Add(name);
                if (sei.Unlisted)
                {
                    continue;
                }

                var latest = LatestVersion(sei);
                if (latest is null)
                {
                    continue;
                }

                if (!Matches(term, name, sei.Project, out var rank))
                {
                    continue;
                }

                if (
                    tag is not null
                    && !(sei.Project?.Tags ?? []).Contains(tag, StringComparer.OrdinalIgnoreCase)
                )
                {
                    continue;
                }

                if (
                    license is not null
                    && !string.Equals(
                        sei.Project?.License,
                        license,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                {
                    continue;
                }

                results.Add(
                    (
                        rank,
                        new SeiSummary(
                            name,
                            latest.Version,
                            source.Id,
                            sei.Project?.Description,
                            sei.Project?.Tags,
                            sei.Project?.License,
                            sei.Deprecated,
                            // Package-wide, matching the catalog, not just the latest
                            // version; otherwise a derived file changes the answer.
                            CatalogFile.MostSevere(sei.Versions)
                        )
                    )
                );
            }
        }

        // Exact name beats a prefix, a prefix beats a substring, and project
        // text is the weakest signal; ties stay alphabetical.
        var ordered = results
            .OrderBy(item => item.Rank)
            .ThenBy(item => item.Summary.Name, StringComparer.Ordinal)
            .Select(item => item.Summary);
        return (limit is > 0 ? ordered.Take(limit.Value) : ordered).ToList();
    }

    private static bool Matches(string term, string name, ProjectMetadata? project, out int rank) =>
        Matches(term, name, project?.Description, project?.Tags, out rank);

    private static bool Matches(
        string term,
        string name,
        string? description,
        IReadOnlyList<string>? tags,
        out int rank
    )
    {
        if (string.Equals(name, term, StringComparison.OrdinalIgnoreCase))
        {
            rank = 0;
            return true;
        }

        if (name.StartsWith(term, StringComparison.OrdinalIgnoreCase))
        {
            rank = 1;
            return true;
        }

        if (name.Contains(term, StringComparison.OrdinalIgnoreCase))
        {
            rank = 2;
            return true;
        }

        if ((tags ?? []).Any(tag => string.Equals(tag, term, StringComparison.OrdinalIgnoreCase)))
        {
            rank = 3;
            return true;
        }

        if ((description ?? "").Contains(term, StringComparison.OrdinalIgnoreCase))
        {
            rank = 4;
            return true;
        }

        rank = int.MaxValue;
        return false;
    }

    public SeiInfo Info(
        string root,
        string name,
        string? proxy = null,
        bool offline = false,
        string? storeRoot = null
    )
    {
        root = Path.GetFullPath(root);
        var config = ConfigLoader.Load(root);
        var storePath = Path.GetFullPath(storeRoot ?? DefaultStorePath());
        if (offline)
        {
            // `info` only reads the name, in source order, and stops at the
            // first hit; resolving the graph first would demand more cache
            // than the command uses.
            OfflineMetadata.VerifyInfo(config, storePath, root, name);
        }

        using var session = new DownloadSession(
            DownloadSession.DefaultJobs,
            CancellationToken.None
        );
        var sources = LoadSources(config, root, proxy, session, storePath, offline);
        using var sourceScope = new SourceScope(sources);

        foreach (var source in sources)
        {
            var sei = source.GetSei(name);
            if (sei is null)
            {
                continue;
            }

            var versions = sei
                .Versions.OrderByDescending(entry =>
                    NuGetVersion.TryParse(entry.Version, out var parsed)
                        ? parsed
                        : new NuGetVersion(0, 0, 0)
                )
                .Select(entry => new SeiVersionInfo(
                    entry.Version,
                    entry.Yanked,
                    entry.Deprecated,
                    entry.Advisory,
                    entry.Dependencies,
                    entry.Prerequisites,
                    entry.OptionalPeers,
                    entry.Conflicts,
                    (entry.Artifacts ?? [])
                        .Where(artifact => artifact is not null)
                        .Select(artifact => new SeiArtifactInfo(
                            artifact.Rid,
                            artifact.Dependencies ?? [],
                            artifact.Prerequisites ?? [],
                            artifact.OptionalPeers ?? [],
                            artifact.Conflicts ?? [],
                            artifact.ExternalFiles is not null
                            || artifact.ExternalArchives is not null
                                ? ExternalFiles.Count(
                                    new ArtifactManifest
                                    {
                                        ExternalFiles = artifact.ExternalFiles,
                                        ExternalArchives = artifact.ExternalArchives,
                                    }
                                )
                                : artifact.External?.Files + artifact.External?.Archives ?? 0,
                            artifact.ExternalFiles is not null
                            || artifact.ExternalArchives is not null
                                ? ExternalFiles
                                    .Hosts(
                                        new ArtifactManifest
                                        {
                                            ExternalFiles = artifact.ExternalFiles,
                                            ExternalArchives = artifact.ExternalArchives,
                                        }
                                    )
                                    .ToList()
                                : artifact.External?.Hosts ?? [],
                            artifact.External is not null
                                || artifact.ExternalFiles is not null
                                || artifact.ExternalArchives is not null,
                            artifact.DependencyGroups
                        ))
                        .ToList(),
                    IndexOverlay.IsSourceOrigin(entry)
                ))
                .ToList();
            return new SeiInfo(
                name,
                source.Id,
                sei.Unlisted,
                sei.Deprecated,
                versions,
                sei.Project,
                sei.Upstream is null
                || !Uri.TryCreate(sei.Upstream.Url, UriKind.Absolute, out var upstream)
                    ? null
                    : upstream.Host,
                sei.Upstream is not null,
                IndexVerified: !string.Equals(
                    source.Id,
                    OriginPaths.SourceId,
                    StringComparison.Ordinal
                ),
                OriginPaths: sei.OriginPaths
            );
        }

        throw new SeikoException($"sei '{name}' not found in any source", "source")
        {
            Hint = "check the spelling, run `sk search <term>`, or add a source that carries it",
            HintKey = "hint.source",
        };
    }

    public IReadOnlyList<IReadOnlyList<string>> Why(string root, string name) =>
        WhyDetailed(root, name)
            .Select(chain => (IReadOnlyList<string>)chain.Select(link => link.Name).ToList())
            .ToList();

    // A chain link records how the edge was declared: direct declarations,
    // plain dependencies, prerequisites and optional peers all keep a target
    // present or explain why it is required.
    public IReadOnlyList<IReadOnlyList<WhyLink>> WhyDetailed(string root, string name)
    {
        root = Path.GetFullPath(root);
        var lockFile = LockFile.Read(Path.Combine(root, "seiko.lock"))
            ?? throw new SeikoException("no lock; run `sk sync`", "lock");
        var byName = lockFile.Sei.ToDictionary(sei => sei.Name, StringComparer.Ordinal);
        if (!byName.ContainsKey(name))
        {
            throw new SeikoException($"sei '{name}' is not in the lock", "resolve");
        }

        var chains = new List<IReadOnlyList<WhyLink>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (
            var direct in lockFile
                .Sei.Where(sei => sei.Direct)
                .OrderBy(sei => sei.Name, StringComparer.Ordinal)
        )
        {
            var path = new List<WhyLink>();
            var pending = new Stack<WhyFrame>();
            pending.Push(new WhyFrame(direct.Name, "direct"));
            while (pending.Count > 0)
            {
                var frame = pending.Peek();
                if (!frame.Entered)
                {
                    frame.Entered = true;
                    if (
                        path.Any(link =>
                            string.Equals(link.Name, frame.Name, StringComparison.Ordinal)
                        )
                    )
                    {
                        pending.Pop();
                        continue;
                    }

                    path.Add(new WhyLink(frame.Name, frame.Kind));
                    if (string.Equals(frame.Name, name, StringComparison.Ordinal))
                    {
                        var key = string.Join(
                            "\0",
                            path.Select(link => $"{link.Kind}:{link.Name}")
                        );
                        if (seen.Add(key))
                        {
                            chains.Add(path.ToList());
                        }

                        path.RemoveAt(path.Count - 1);
                        pending.Pop();
                        continue;
                    }

                    if (!byName.TryGetValue(frame.Name, out var locked))
                    {
                        path.RemoveAt(path.Count - 1);
                        pending.Pop();
                        continue;
                    }

                    frame.Edges = Edges(locked);
                }

                if (frame.Edges is not null && frame.Index < frame.Edges.Count)
                {
                    var (dependency, kind) = frame.Edges[frame.Index++];
                    pending.Push(new WhyFrame(dependency.Name, kind));
                    continue;
                }

                path.RemoveAt(path.Count - 1);
                pending.Pop();
            }
        }

        if (chains.Count == 0)
        {
            throw new SeikoException($"no dependency path to {name}", "resolve");
        }

        return chains;
    }

    // Dependencies first (they are the only kind that adds a target), then the
    // kinds that merely constrain an already present one.
    private static List<(SeiDependency Edge, string Kind)> Edges(LockedSei locked) =>
        locked
            .Dependencies.Select(edge => (edge, "dependency"))
            .Concat(locked.Artifact.Dependencies.Select(edge => (edge, "artifact dependency")))
            .Concat(locked.Prerequisites.Select(edge => (edge, "prerequisite")))
            .Concat(locked.Artifact.Prerequisites.Select(edge => (edge, "artifact prerequisite")))
            .Concat(locked.OptionalPeers.Select(edge => (edge, "optional peer")))
            .Concat(locked.Artifact.OptionalPeers.Select(edge => (edge, "artifact optional peer")))
            .ToList();

    private sealed class WhyFrame
    {
        public WhyFrame(string name, string kind)
        {
            Name = name;
            Kind = kind;
        }

        public string Name { get; }
        public string Kind { get; }
        public List<(SeiDependency Edge, string Kind)>? Edges { get; set; }
        public int Index { get; set; }
        public bool Entered { get; set; }
    }

    // Audit reads the per-version mirror entries, not the catalog: only a
    // version entry knows whether the installed version is affected. A source
    // that cannot answer makes the package `unknown`, never "clean".
    public AuditResult Audit(
        string root,
        string? proxy = null,
        bool offline = false,
        string? storeRoot = null,
        bool securityOnly = false
    )
    {
        root = Path.GetFullPath(root);
        var lockFile = LockFile.Read(Path.Combine(root, "seiko.lock"))
            ?? throw new SeikoException("no lock; run `sk sync`", "lock");
        var config = ConfigLoader.Load(root);
        var storePath = Path.GetFullPath(storeRoot ?? DefaultStorePath());
        using var session = new DownloadSession(
            DownloadSession.DefaultJobs,
            CancellationToken.None
        );
        // One unavailable source must not abort the whole audit: a locked
        // package whose source cannot be opened is `unknown`, and sources that
        // no lock entry uses are irrelevant (ADR-0039).
        var sources = new List<ISeiSource>();
        foreach (var sourceConfig in config.Sources)
        {
            try
            {
                sources.Add(CreateSource(sourceConfig, root, proxy, session, storePath, offline));
            }
            catch (Exception ex) when (ex is SeikoException or JsonException)
            {
                // A malformed index is as unusable as an unreachable one.
            }
        }

        using var sourceScope = new SourceScope(sources);
        var sourcesById = sources.ToDictionary(source => source.Id, StringComparer.Ordinal);

        var findings = new List<AuditFinding>();
        var unknown = new List<string>();
        foreach (var locked in lockFile.Sei.OrderBy(sei => sei.Name, StringComparer.Ordinal))
        {
            // The lock records which source supplied the installed version.
            // Auditing another source that happens to carry the same name and
            // version would hide an advisory the locked source already has.
            SeiIndex? index;
            try
            {
                if (!sourcesById.TryGetValue(locked.Source, out var source))
                {
                    unknown.Add(locked.Name);
                    continue;
                }

                index = source.GetSei(locked.Name);
            }
            catch (Exception ex) when (ex is SeikoException or JsonException)
            {
                unknown.Add(locked.Name);
                continue;
            }

            // A syntactically valid but structurally broken mirror (null
            // version list or null entries) cannot answer the audit; treat it
            // as unknown rather than letting it throw outside the boundary.
            if (index is null || index.Versions is null || index.Versions.Any(item => item is null))
            {
                unknown.Add(locked.Name);
                continue;
            }

            if (!VersionIdentity.TryParse(locked.Version, out var installedVersion))
            {
                unknown.Add(locked.Name);
                continue;
            }

            var entry = index.Versions.FirstOrDefault(item =>
                VersionIdentity.Equivalent(item.Version, installedVersion)
            );
            if (entry is null)
            {
                unknown.Add(locked.Name);
                continue;
            }

            var fix = index
                .Versions.Where(item =>
                    !item.Yanked
                    && item.Advisory is null
                    && VersionIdentity.TryParse(item.Version, out var parsed)
                    && parsed.CompareTo(installedVersion) > 0
                )
                .OrderByDescending(item => NuGetVersion.Parse(item.Version))
                .Select(item => item.Version)
                .FirstOrDefault();

            if (entry.Advisory is { } advisory)
            {
                findings.Add(
                    new AuditFinding(
                        locked.Name,
                        locked.Version,
                        "advisory",
                        advisory.Severity,
                        advisory.Url,
                        fix
                    )
                );
            }

            if (!securityOnly)
            {
                if (entry.Yanked)
                {
                    findings.Add(
                        new AuditFinding(locked.Name, locked.Version, "yanked", null, null, fix)
                    );
                }

                if (!string.IsNullOrWhiteSpace(entry.Deprecated))
                {
                    findings.Add(
                        new AuditFinding(locked.Name, locked.Version, "deprecated", null, null, fix)
                    );
                }
            }
        }

        return new AuditResult(findings, unknown);
    }

    public IReadOnlyList<OutdatedSei> Outdated(
        string root,
        string? proxy = null,
        bool allowPrerelease = false,
        bool offline = false,
        string? storeRoot = null
    )
    {
        root = Path.GetFullPath(root);
        var lockFile = LockFile.Read(Path.Combine(root, "seiko.lock"));
        if (lockFile is null)
        {
            return [];
        }

        var config = ConfigLoader.Load(root);
        var rid = TargetRid(config);
        var storePath = Path.GetFullPath(storeRoot ?? DefaultStorePath());
        using var session = new DownloadSession(
            DownloadSession.DefaultJobs,
            CancellationToken.None
        );
        var sources = LoadSources(config, root, proxy, session, storePath, offline);
        using var sourceScope = new SourceScope(sources);
        var rangeTexts = config
            .Sei.GroupBy(spec => spec.Name, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Select(spec => spec.Version).ToList(),
                StringComparer.Ordinal
            );
        var relations =
            new List<(LockedSei Owner, SeiDependency Edge, string Relation, bool Exclusion)>();
        foreach (var owner in lockFile.Sei)
        {
            foreach (var (edge, relation, exclusion) in LockedRelations(owner))
            {
                relations.Add((owner, edge, relation, exclusion));
            }
        }
        var result = new List<OutdatedSei>();

        foreach (var locked in lockFile.Sei.OrderBy(sei => sei.Name, StringComparer.Ordinal))
        {
            SeiIndex? index = null;
            foreach (var source in sources)
            {
                index = source.GetSei(locked.Name);
                if (index is not null)
                {
                    break;
                }
            }

            if (index is null)
            {
                continue;
            }

            var targetRelations = relations
                .Where(relation =>
                    string.Equals(relation.Edge.Name, locked.Name, StringComparison.Ordinal)
                )
                .ToList();
            var pendingRanges = new List<VersionRange>();
            var positiveRanges = new List<VersionRange>();
            var exclusions = new List<VersionRange>();
            if (rangeTexts.TryGetValue(locked.Name, out var texts))
            {
                AddRanges(pendingRanges, texts, locked.Name);
                positiveRanges.AddRange(pendingRanges);
            }

            foreach (var relation in targetRelations)
            {
                if (relation.Exclusion)
                {
                    AddRanges(
                        exclusions,
                        [relation.Edge.Version],
                        locked.Name,
                        wildcardMatchesAll: true
                    );
                    continue;
                }

                var parsed = new List<VersionRange>();
                AddRanges(parsed, [relation.Edge.Version], locked.Name);
                positiveRanges.AddRange(parsed);
                if (relation.Relation == "dependency")
                {
                    pendingRanges.AddRange(parsed);
                }
            }

            var range =
                positiveRanges.Count > 0
                    ? VersionRange.CommonSubSet(positiveRanges)
                    : VersionRange.All;

            NuGetVersion? latest = null;
            NuGetVersion? latestInRange = null;
            // A range that names a prerelease admits them, exactly as the
            // resolver decides; requiring --pre too would hide updates on a
            // prerelease line the user already chose (ADR-0004). Only direct
            // declarations and dependencies enter the resolver's pending
            // requirements, so only those authorize a prerelease; the decision
            // reads the original constraints because intersecting them drops
            // the explicit prerelease endpoint.
            var allowPrereleaseHere =
                allowPrerelease || pendingRanges.Any(Resolver.RangeAllowsPrerelease);
            var candidates = new List<NuGetVersion>();
            foreach (var entry in index.Versions)
            {
                if (
                    entry.Yanked
                    || Retirement.IsCritical(entry)
                    || !NuGetVersion.TryParse(entry.Version, out var version)
                )
                {
                    continue;
                }

                if (!allowPrereleaseHere && version.IsPrerelease)
                {
                    continue;
                }

                if (latest is null || version > latest)
                {
                    latest = version;
                }

                if (
                    range.Satisfies(version)
                    && !exclusions.Any(exclusion => exclusion.Satisfies(version))
                )
                {
                    candidates.Add(version);
                    if (latestInRange is null || version > latestInRange)
                    {
                        latestInRange = version;
                    }
                }
            }

            NuGetVersion? latestInstallable = null;
            foreach (var version in candidates.OrderByDescending(candidate => candidate))
            {
                if (
                    IsInstallable(
                        config,
                        sources,
                        lockFile,
                        locked.Name,
                        version,
                        rid,
                        allowPrereleaseHere
                    )
                )
                {
                    latestInstallable = version;
                    break;
                }
            }

            if (
                latest is null
                || !NuGetVersion.TryParse(locked.Version, out var current)
                || (latestInRange is not null && latestInRange > current)
                || latest > current
            )
            {
                if (latest is not null)
                {
                    // Blockers describe constraints on this sei, not the ones
                    // it declares: the direct range, every locked version or
                    // artifact relation that targets it (dependencies,
                    // prerequisites, optional peers, conflicts), and platform
                    // limits on the latest candidate.
                    var blockers = new List<OutdatedBlocker>();
                    foreach (var text in rangeTexts.GetValueOrDefault(locked.Name) ?? [])
                    {
                        blockers.Add(
                            new OutdatedBlocker("declaration", locked.Name, text, locked.Source)
                        );
                    }

                    foreach (var relation in targetRelations)
                    {
                        blockers.Add(
                            new OutdatedBlocker(
                                relation.Relation,
                                relation.Owner.Name,
                                relation.Edge.Version,
                                relation.Owner.Source
                            )
                        );
                    }

                    var latestEntry = index.Versions.FirstOrDefault(entry =>
                        NuGetVersion.TryParse(entry.Version, out var parsed)
                        && parsed.Equals(latest)
                    );
                    if (
                        latestEntry is not null
                        && latestEntry.Artifacts.All(artifact =>
                            !RidIdentity.Matches(artifact.Rid, rid)
                        )
                    )
                    {
                        blockers.Add(new OutdatedBlocker("rid", rid, null, locked.Source));
                    }

                    result.Add(
                        new OutdatedSei(
                            locked.Name,
                            locked.Version,
                            latestInRange?.ToNormalizedString(),
                            latest.ToNormalizedString(),
                            latestInstallable?.ToNormalizedString(),
                            blockers
                        )
                    );
                }
            }
        }

        return result;
    }

    // The single-platform pre-pass solved for the configured RID, but the
    // lock projection read without a preferred RID falls back to the first
    // target RID when the configured platform is outside an explicit target
    // or a closed coverage. Only compare old and new selections on the same
    // platform; otherwise the final full-platform check owns the covered
    // platforms.
    private static bool ProjectionTargetsPlatform(SeikoLock existing, string rid) =>
        RidIdentity.TargetEquivalent(existing.Target?.Rid, rid);

    private static void EnsureRemoveKeepsSelections(
        SeikoLock existing,
        IReadOnlyList<ResolvedSei> resolved,
        IReadOnlySet<string> removed,
        IReadOnlySet<string>? authorized,
        string? platform = null
    )
    {
        var byName = resolved.ToDictionary(sei => sei.Name, StringComparer.Ordinal);
        foreach (var locked in existing.Sei)
        {
            if (
                removed.Contains(locked.Name)
                || (authorized?.Contains(locked.Name) ?? false)
                || !byName.TryGetValue(locked.Name, out var current)
            )
            {
                continue;
            }

            // The group is part of the candidate: two selections can share
            // version, digest and rid and still install different sei.
            if (
                VersionIdentity.Equivalent(locked.Version, current.Version)
                && string.Equals(
                    locked.Artifact.Sha256,
                    current.Artifact.Source.Sha256,
                    StringComparison.OrdinalIgnoreCase
                )
                && RidIdentity.Equivalent(locked.Artifact.Rid, current.Artifact.Rid)
                && locked.Artifact.Group == current.GroupIndex
            )
            {
                continue;
            }

            var removedText = string.Join(
                ", ",
                removed.OrderBy(name => name, StringComparer.Ordinal)
            );
            var platformText = platform is null ? "" : $" on '{platform}'";
            throw new SeikoException(
                $"remove {removedText} would change {locked.Name}{platformText} from {locked.Version}/{locked.Artifact.Sha256} to {current.Version}/{current.Artifact.Source.Sha256}; use `add {locked.Name} --remove {removedText}` to authorize re-resolution, or `add P --remove {removedText}` to keep the current artifact",
                "resolve"
            );
        }
    }

    // Removal authorization is a per-platform promise (ADR-0007): a package
    // selected for each covered platform must keep the same version, artifact,
    // original rid and group unless named by an authorized re-resolution. A
    // full-platform solve must check each platform's own old/new pair;
    // flattening by package name loses which selection belongs to which
    // platform.
    private static void EnsureRemoveKeepsSelections(
        V3.SeikoLock? existing,
        V3.MultiPlatformResolution resolution,
        IReadOnlySet<string>? removed,
        IReadOnlySet<string>? authorized
    )
    {
        if (existing is null || removed is null || removed.Count == 0)
        {
            return;
        }

        foreach (var platform in resolution.Platforms)
        {
            if (!platform.Supported)
            {
                continue;
            }

            V3.LockSlice slice;
            try
            {
                slice = existing.Slice(platform.Target);
            }
            catch (SeikoException ex) when (ex.Code == "lock")
            {
                // A platform outside the old explicit target had no old
                // selection to preserve.
                continue;
            }

            if (!slice.Supported)
            {
                continue;
            }

            var rid = platform.Target.IsOther ? "*" : platform.Target.Rid!;
            var legacy = LockV3Projection.FromSlice(existing, slice, rid);
            EnsureRemoveKeepsSelections(
                legacy,
                platform.Resolved,
                removed,
                authorized,
                rid
            );
        }
    }

    // The resolver enforces version-level and artifact-level relations
    // together, including the selected group's merged artifact scope. Every
    // relation kind that constrains a target is listed here so outdated's
    // ranges and blockers stay aligned with resolution and replay (ADR-0027,
    // ADR-0045).
    private static IEnumerable<(
        SeiDependency Edge,
        string Relation,
        bool Exclusion
    )> LockedRelations(LockedSei owner)
    {
        foreach (var edge in owner.Dependencies.Concat(owner.Artifact.Dependencies))
        {
            yield return (edge, "dependency", false);
        }

        foreach (var edge in owner.Prerequisites.Concat(owner.Artifact.Prerequisites))
        {
            yield return (edge, "prerequisite", false);
        }

        foreach (var edge in owner.OptionalPeers.Concat(owner.Artifact.OptionalPeers))
        {
            yield return (edge, "optional-peer", false);
        }

        foreach (var edge in owner.Conflicts.Concat(owner.Artifact.Conflicts))
        {
            yield return (edge, "conflict", true);
        }
    }

    private static bool IsInstallable(
        SeikoConfig config,
        IReadOnlyList<ISeiSource> sources,
        SeikoLock lockFile,
        string name,
        NuGetVersion version,
        string rid,
        bool allowPrerelease
    )
    {
        var specs = config
            .Sei.Select(spec => new SeiSpec { Name = spec.Name, Version = spec.Version })
            .ToList();
        var direct = specs
            .Where(spec => string.Equals(spec.Name, name, StringComparison.Ordinal))
            .ToList();
        if (direct.Count == 0)
        {
            specs.Add(new SeiSpec { Name = name, Version = $"[{version}]" });
        }
        else
        {
            foreach (var spec in direct)
            {
                spec.Version = $"[{version}]";
            }
        }

        try
        {
            var resolver = new Resolver(
                sources,
                lockFile,
                rid,
                allowPrerelease,
                updateNames: new HashSet<string>(StringComparer.Ordinal) { name },
                latestInstallable: true
            );
            resolver.Resolve(specs);
            return true;
        }
        catch (SeikoException ex) when (ex.Code == "resolve")
        {
            return false;
        }
    }

    private static void AddRanges(
        List<VersionRange> parsed,
        IEnumerable<string?> texts,
        string name,
        bool wildcardMatchesAll = false
    )
    {
        foreach (var rangeText in texts)
        {
            if (string.IsNullOrWhiteSpace(rangeText) || rangeText.Trim() == "*")
            {
                if (wildcardMatchesAll)
                {
                    parsed.Add(VersionRange.All);
                }

                continue;
            }

            if (!VersionRange.TryParse(rangeText, out var one))
            {
                throw new SeikoException(
                    $"invalid version range '{rangeText}' for {name}",
                    "config"
                );
            }

            parsed.Add(one);
        }
    }

    // The one "latest" rule shared by search (with or without a catalog) and
    // the catalog generator: stable wins over a numerically higher prerelease
    // (ADR-0004).
    internal static SeiVersionEntry? LatestVersion(SeiIndex sei)
    {
        var candidates = (sei.Versions ?? [])
            .Where(entry => entry is not null)
            .Select(entry => new
            {
                Entry = entry,
                Version = NuGetVersion.TryParse(entry.Version, out var parsed) ? parsed : null,
            })
            .Where(item =>
                item.Version is not null && !item.Entry.Yanked && !Retirement.IsCritical(item.Entry)
            )
            .ToList();

        var stable = candidates
            .Where(item => !item.Version!.IsPrerelease)
            .OrderByDescending(item => item.Version)
            .FirstOrDefault();

        return (
            stable ?? candidates.OrderByDescending(item => item.Version).FirstOrDefault()
        )?.Entry;
    }

    private static List<ISeiSource> LoadSources(
        SeikoConfig config,
        string root,
        string? proxy,
        DownloadSession session,
        string? storePath = null,
        bool offline = false,
        string? rid = null,
        V3.ResolutionOperation? operation = null,
        bool tolerateSourceFailures = false,
        V3.SeikoLock? existingLock = null
    )
    {
        // Origin entries answer before any configured source (ADR-0044).
        var sources = new List<ISeiSource>(config.Origin.Count + config.Sources.Count);
        try
        {
            if (config.Origin.Count > 0)
            {
                var originRid = rid ?? TargetRid(config);
                if (operation is null)
                {
                    sources.Add(new OriginSource(config.Origin, root, originRid, storePath));
                }
                else
                {
                    sources.Add(
                        operation.Origin(
                            config.Origin,
                            root,
                            RidIdentity.IsWildcard(originRid)
                                ? V3.ResolutionTarget.Other
                                : V3.ResolutionTarget.Concrete(originRid),
                            storePath,
                            existingLock
                        )
                    );
                }
            }

            foreach (var source in config.Sources)
            {
                if (!tolerateSourceFailures)
                {
                    sources.Add(CreateSource(source, root, proxy, session, storePath, offline));
                    continue;
                }

                try
                {
                    sources.Add(CreateSource(source, root, proxy, session, storePath, offline));
                }
                catch (Exception ex)
                    when (ex is SeikoException or System.Text.Json.JsonException)
                {
                    // Keep the configured position: a solve or required
                    // cross-source read that reaches this source still fails
                    // with its own error, while an unused one stays silent.
                    sources.Add(
                        new UnavailableSource(source, UnavailableSource.Convert(source, ex))
                    );
                }
            }
        }
        catch
        {
            // No SourceScope owns the list yet, so a later source failing
            // has to hand back the ones already built here.
            foreach (var source in sources)
            {
                (source as IDisposable)?.Dispose();
            }

            throw;
        }

        return sources;
    }

    private static SourceScope BuildOperationScope(
        SeikoConfig config,
        string root,
        string? proxy,
        DownloadSession session,
        string? storePath,
        bool offline,
        bool tolerateSourceFailures,
        V3.SeikoLock? existingLock = null,
        bool ownsSession = true
    )
    {
        var operation = new V3.ResolutionOperation();
        var sources = LoadSources(
            config,
            root,
            proxy,
            session,
            storePath,
            offline,
            operation: operation,
            tolerateSourceFailures: tolerateSourceFailures,
            existingLock: existingLock
        );
        return new SourceScope(sources, ownsSession ? session : null, operation);
    }

    private static List<ISeiSource> ConfiguredSources(SourceScope scope) =>
        scope.Sources.Where(source => !SourceInterop.IsOrigin(source)).ToList();

    internal static ISeiSource CreateSource(
        SourceConfig source,
        string root,
        string? proxy,
        DownloadSession session,
        string? storePath = null,
        bool offline = false
    )
    {
        if (SourceUrls.IsHttp(source.Index))
        {
            return new HttpSource(source, proxy, session, storePath, offline);
        }

        SourceUrls.Validate(source);
        return new LocalSource(source, root);
    }

    public SeikoLock? ReadLock(string root) =>
        LockFile.Read(Path.Combine(Path.GetFullPath(root), "seiko.lock"));

    // The configured rid selects the target platform; an absent or blank
    // override follows the host. Every command resolves, checks, and reports
    // against this target, while a lock's own target records the platform it
    // was generated for.
    internal static string TargetRid(SeikoConfig config) =>
        string.IsNullOrWhiteSpace(config.Rid) ? DefaultRid() : config.Rid;

    public static string DefaultRid() =>
        DefaultRidFor(
            OperatingSystem.IsWindows() ? "win"
                : OperatingSystem.IsLinux() ? "linux"
                : OperatingSystem.IsMacOS() ? "osx"
                : "unknown",
            RuntimeInformation.ProcessArchitecture
        );

    internal static string DefaultRidFor(string os, Architecture architecture)
    {
        var value = architecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            _ => "unknown",
        };
        return $"{os}-{value}";
    }

    public static string CanonicalizePath(string path) => RootRegistry.Resolve(path);

    public static string DefaultStorePath()
    {
        var configured = Environment.GetEnvironmentVariable("SEIKO_STORE");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "seiko",
                "store"
            );
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".cache",
            "seiko"
        );
    }
}
