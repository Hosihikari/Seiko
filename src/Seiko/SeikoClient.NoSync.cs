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
        IReadOnlySet<string>? authorizedNames = null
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
            offline
        );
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
        EnsureOriginDigestsUnchanged(existingV3, resolution);
        if (existingV3 is not null)
        {
            LockDiff.EnsureNoCoverageLoss(existingV3, resolution.Lock, resolution);
        }

        V3.LockFile.Write(lockPath, resolution.Lock);
        transaction.Commit();
        return new SyncResult
        {
            Lock = LockV3Projection.ToLegacy(resolution.Lock, rid),
            LockV3 = resolution.Lock,
            FilesDeployed = 0,
            Warnings = resolution.Warnings,
            Platform = PlatformViews.SingleContext(
                resolution.Lock,
                rid,
                PlatformViews.ReadInstalledSnapshot(root).Rid
            ),
        };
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
