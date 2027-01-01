using System.Runtime.ExceptionServices;
using V3 = Seiko.LockV3;

namespace Seiko;

public sealed partial class SeikoClient
{
    // Dependency operations with --no-sync still solve the complete coverage
    // and atomically replace the declaration and lock, but skip artifact
    // download, deployment, state and generations. The current device platform
    // does not need a solution.
    private SyncResult SyncWithoutDeploy(
        SeikoConfig config,
        string root,
        string storePath,
        string? proxy,
        DownloadSession session,
        bool allowPrerelease,
        IReadOnlySet<string>? updateNames,
        bool latestInstallable,
        bool allowCritical,
        bool offline,
        DeploymentTransaction transaction,
        IReadOnlySet<string>? removedNames = null,
        IReadOnlySet<string>? authorizedNames = null,
        SourceScope? preloaded = null
    )
    {
        var solved = SolveWithoutDeploy(
            config,
            root,
            storePath,
            proxy,
            session,
            allowPrerelease,
            updateNames,
            latestInstallable,
            allowCritical,
            offline,
            forbidRemoteMetadata: offline,
            removedNames,
            authorizedNames,
            preloaded
        );
        var resolution = solved.Resolution;
        V3.LockFile.Write(Path.Combine(root, "seiko.lock"), resolution.Lock);
        transaction.Commit();
        var projectedRid = LockV3Projection.ProjectedRid(resolution.Lock, solved.Rid);
        var lockFile = LockV3Projection.ToLegacy(resolution.Lock, solved.Rid);
        var installed = PlatformViews.ReadInstalledSnapshot(root);
        return new SyncResult
        {
            Lock = lockFile,
            LockV3 = resolution.Lock,
            FilesDeployed = 0,
            Warnings = resolution.Warnings,
            // The returned package list is the projected slice, whose RID can
            // differ from the configured platform when the lock falls back.
            Platform = PlatformViews.SingleContext(
                resolution.Lock,
                projectedRid,
                installed.Rid
            ),
        };
    }

    // The full solve and the lock-safety checks shared by --no-sync and its
    // --dry-run preview. The preview only skips the write and deployment plan;
    // it must not be a different solver or skip a coverage check.
    private static NoDeploySolve SolveWithoutDeploy(
        SeikoConfig config,
        string root,
        string storePath,
        string? proxy,
        DownloadSession session,
        bool allowPrerelease,
        IReadOnlySet<string>? updateNames,
        bool latestInstallable,
        bool allowCritical,
        bool offline,
        bool forbidRemoteMetadata,
        IReadOnlySet<string>? removedNames,
        IReadOnlySet<string>? authorizedNames,
        SourceScope? preloaded = null
    )
    {
        var rid = TargetRid(config);
        var lockPath = Path.Combine(root, "seiko.lock");
        var existingV3 = V3.LockFile.Read(lockPath);
        using var sources = LockSourceSet.Open(
            config,
            root,
            proxy,
            session,
            storePath,
            offline,
            forbidRemoteMetadata,
            preloaded
        );
        try
        {
            var resolution = ResolveAllPlatforms(
                sources,
                config.Sei,
                allowPrerelease,
                updateNames,
                latestInstallable,
                allowCritical,
                existingV3,
                existingV3?.Target?.Rids,
                false
            );
            EnsureRemoveKeepsSelections(existingV3, resolution, removedNames, authorizedNames);
            EnsureOriginDigestsUnchanged(existingV3, root, resolution);
            if (existingV3 is not null)
            {
                LockDiff.EnsureNoCoverageLoss(existingV3, resolution.Lock, resolution);
            }

            return new NoDeploySolve(rid, existingV3, resolution);
        }
        catch (SeikoException ex) when (offline && !forbidRemoteMetadata)
        {
            throw OfflineCacheBasedFailure(ex);
        }
    }

    private sealed record NoDeploySolve(
        string Rid,
        V3.SeikoLock? ExistingV3,
        V3.MultiPlatformResolution Resolution
    );

    private SyncResult PreviewNoSyncWithoutWriting(
        string root,
        string storePath,
        IReadOnlyList<SeiSpec> specs,
        bool allowPrerelease,
        int jobs,
        string? proxy,
        IProgress<SyncProgress>? progress,
        Action<string>? log,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? updateNames,
        bool latestInstallable,
        bool allowCritical,
        bool offline,
        bool resetPreserved,
        SourceScope? preloaded,
        IReadOnlyList<OriginSpec>? origins,
        IReadOnlySet<string>? removedNames,
        IReadOnlySet<string>? authorizedNames
    )
    {
        var config = ConfigLoader.Load(root);
        config.Sei = specs.ToList();
        if (origins is not null)
        {
            config.Origin = [.. origins];
        }

        DownloadSession? ownSession = null;
        try
        {
            DownloadSession session;
            if (preloaded?.Session is { } existingSession)
            {
                session = existingSession;
                session.Progress = progress;
                session.Log = log;
            }
            else
            {
                session = ownSession = new DownloadSession(jobs, cancellationToken)
                {
                    Progress = progress,
                    Log = log,
                };
            }

            var solved = SolveWithoutDeploy(
                config,
                root,
                storePath,
                proxy,
                session,
                allowPrerelease,
                updateNames,
                latestInstallable,
                allowCritical,
                offline,
                // --dry-run --offline previews from the cache; the lock is not
                // being generated, so remote cached metadata stays readable.
                forbidRemoteMetadata: false,
                removedNames,
                authorizedNames,
                preloaded
            );
            var rid = solved.Rid;
            var lockFileV3 = solved.Resolution.Lock;
            var lockFile = LockV3Projection.ToLegacy(lockFileV3, rid);
            var existingV3 = solved.ExistingV3;
            var existingLock =
                existingV3 is null ? null : LockV3Projection.ToLegacy(existingV3, rid);
            var pendingTransaction = File.Exists(
                Path.Combine(root, ".seiko", "transaction.json")
            );
            var warnings = solved.Resolution.Warnings.ToList();
            if (offline)
            {
                // The preview was solved from cached remote metadata; mark it
                // like the other offline validation results.
                warnings.Add(OfflineCacheWarning);
            }

            if (pendingTransaction)
            {
                warnings.Add(PendingTransactionWarning);
            }
            var resolved = PreviewResolution(solved.Resolution, rid);
            var installed = PlatformViews.ReadInstalledSnapshot(root);
            // --no-sync touches no deployed files, so its preview must not
            // require a readable deployment state either. Deployment-owned
            // file and preserve records are unknown here; the installed
            // snapshot is the same tolerant read the real run uses.
            IReadOnlyDictionary<string, DeployedFile> state = new Dictionary<string, DeployedFile>(
                StringComparer.Ordinal
            );
            return new SyncResult
            {
                Lock = lockFile,
                LockV3 = lockFileV3,
                FilesDeployed = 0,
                Warnings = warnings,
                Preview = Preview(
                    existingLock,
                    lockFile,
                    existingV3,
                    lockFileV3,
                    rid,
                    resolved,
                    SyncMode.Normal,
                    warnings,
                    resetPreserved,
                    state,
                    installed,
                    noDeployment: true
                ),
            };
        }
        finally
        {
            ownSession?.Dispose();
        }
    }

    private static IReadOnlyList<ResolvedSei> PreviewResolution(
        V3.MultiPlatformResolution full,
        string rid
    )
    {
        var (resolved, supported) = CurrentResolution(full, rid);
        if (supported || resolved.Count > 0)
        {
            return resolved;
        }

        // An explicit-target lock can exclude the current device platform;
        // --no-sync still solves and previews that target, so use its first
        // supported platform for the legacy per-package view instead of
        // pretending the preview has no plan at all.
        return full.Platforms.FirstOrDefault(platform => platform.Supported)?.Resolved ?? [];
    }

    private static SyncResult WriteSpecsAndLockNoSync(
        string root,
        IReadOnlyList<SeiSpec> specs,
        IReadOnlyList<OriginSpec> origins,
        bool writeConfig,
        Func<DeploymentTransaction, SyncResult> sync,
        Action<DeploymentTransaction>? afterConfigWrite = null
    )
    {
        var stateDirectory = Path.Combine(root, ".seiko");
        DeploymentTransaction? transaction = null;
        try
        {
            transaction = DeploymentTransaction.Begin(root, stateDirectory);
            if (writeConfig)
            {
                transaction.WillChange("seiko.conf");
            }

            transaction.WillChange("seiko.lock");
            transaction.WriteJournal();
            if (writeConfig)
            {
                ConfigWriter.WriteDeclarations(root, "sei", specs, origins);
                afterConfigWrite?.Invoke(transaction);
            }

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
}
