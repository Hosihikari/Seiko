using Seiko.LockV3;
using V3 = Seiko.LockV3;

namespace Seiko;

public sealed class LockResult
{
    public required V3.SeikoLock Lock { get; init; }
    public bool Changed { get; init; }
    public bool Written { get; init; }
    public IReadOnlyList<string> Changes { get; init; } = [];
    public IReadOnlyList<PreviewChange> LockChanges { get; init; } = [];
    public PlatformContext Platform { get; init; } = new(PlatformViews.Universal);
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public bool OfflineCacheBased { get; init; }
}

public sealed partial class SeikoClient
{
    internal const string OfflineCacheWarning =
        "offline: validation is based on local cache";

    public LockResult Lock(
        string root,
        string? storeRoot = null,
        IReadOnlyList<string>? rids = null,
        bool universal = false,
        bool regenerate = false,
        bool check = false,
        bool dryRun = false,
        bool allowPrerelease = false,
        int jobs = DownloadSession.DefaultJobs,
        string? proxy = null,
        IProgress<SyncProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken cancellationToken = default,
        bool allowCritical = false,
        bool offline = false
    )
    {
        root = Path.GetFullPath(root);
        cancellationToken.ThrowIfCancellationRequested();
        if (universal && rids is { Count: > 0 })
        {
            throw new SeikoException("--rid and --universal are mutually exclusive", "usage");
        }

        if (check && dryRun)
        {
            throw new SeikoException("--check and --dry-run are mutually exclusive", "usage");
        }

        var storePath = Path.GetFullPath(storeRoot ?? DefaultStorePath());
        using var rootLock = (check || dryRun) ? null : EnterRoot(storePath, root);
        var config = ConfigLoader.Load(root);
        var lockPath = Path.Combine(root, "seiko.lock");
        V3.SeikoLock? existing;
        if (regenerate)
        {
            try
            {
                existing = V3.LockFile.Read(lockPath);
            }
            catch (SeikoException)
            {
                existing = null;
            }
        }
        else
        {
            existing = V3.LockFile.Read(lockPath);
        }

        if (check && existing is null)
        {
            throw new SeikoException("--check requires seiko.lock", "lock");
        }

        var explicitRids =
            rids is { Count: > 0 }
                ? rids
                : !regenerate && !universal && existing?.Target is { } inherited
                    ? inherited.Rids
                    : null;

        using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var session = new DownloadSession(jobs, downloadCts.Token)
        {
            Progress = progress,
            Log = log,
        };

        MultiPlatformResolution resolution;
        try
        {
            using var sources = LockSourceSet.Open(
                config,
                root,
                proxy,
                session,
                storePath,
                offline,
                offline && !check && !dryRun
            );
            resolution = ResolveAllPlatforms(
                sources,
                config.Sei,
                allowPrerelease,
                updateNames: null,
                latestInstallable: false,
                allowCritical,
                existing,
                explicitRids,
                regenerate
            );
        }
        catch (SeikoException ex) when (offline && check)
        {
            throw OfflineIncomplete(ex);
        }

        var newLock = resolution.Lock;
        var warnings = resolution.Warnings.ToList();
        if (offline && (check || dryRun))
        {
            warnings.Add(OfflineCacheWarning);
        }

        // Ordinary lock updates obey the same origin identity rule as sync and
        // dependency operations: the same version with different bytes is a
        // checksum error, never a silent rewrite of what 1.0.0 means.
        // --regenerate explicitly ignores the old lock and may rebaseline.
        if (!regenerate)
        {
            EnsureOriginDigestsUnchanged(existing, resolution);
        }

        var explicitCoverageChange = regenerate || rids is { Count: > 0 };
        if (!check && !explicitCoverageChange && existing is not null)
        {
            LockDiff.EnsureNoCoverageLoss(existing, newLock, resolution);
        }

        if (check)
        {
            var substantive = LockDiff.SubstantiveChanges(existing!, newLock);
            if (substantive.Count > 0)
            {
                throw new SeikoException(
                    "lock check failed: " + string.Join("; ", substantive),
                    "lock"
                );
            }

            return new LockResult
            {
                Lock = newLock,
                Changed = false,
                Written = false,
                Changes = [],
                LockChanges = [],
                Platform = PlatformViews.SingleContext(
                    newLock,
                    TargetRid(config),
                    PlatformViews.ReadInstalledSnapshot(root).Rid
                ),
                Warnings = warnings,
                OfflineCacheBased = offline,
            };
        }

        var changes = LockDiff.DescribeChanges(existing, newLock);
        var lockChanges = LockPreview.DiffLock(existing, newLock);
        var platform = PlatformViews.SingleContext(
            newLock,
            TargetRid(config),
            PlatformViews.ReadInstalledSnapshot(root).Rid
        );
        var changed =
            existing is null
            || !string.Equals(
                V3.LockFile.Serialize(existing),
                V3.LockFile.Serialize(newLock),
                StringComparison.Ordinal
            );
        if (dryRun)
        {
            return new LockResult
            {
                Lock = newLock,
                Changed = changed,
                Written = false,
                Changes = changes,
                LockChanges = lockChanges,
                Platform = platform,
                Warnings = warnings,
                OfflineCacheBased = offline,
            };
        }

        V3.LockFile.Write(lockPath, newLock);
        return new LockResult
        {
            Lock = newLock,
            Changed = changed,
            Written = true,
            Changes = changes,
            LockChanges = lockChanges,
            Platform = platform,
            Warnings = warnings,
            OfflineCacheBased = offline,
        };
    }

    private static MultiPlatformResolution ResolveAllPlatforms(
        LockSourceSet sources,
        IReadOnlyList<SeiSpec> specs,
        bool allowPrerelease,
        IReadOnlySet<string>? updateNames,
        bool latestInstallable,
        bool allowCritical,
        V3.SeikoLock? existingLock,
        IReadOnlyList<string>? explicitRids,
        bool regenerate
    )
    {
        using var resolver = sources.NewResolver();
        return resolver.Resolve(
            specs,
            existingLock,
            explicitRids,
            allowPrerelease,
            updateNames,
            latestInstallable,
            allowCritical,
            regenerate
        );
    }

    private static PlatformResolution ResolveTargetPlatform(
        LockSourceSet sources,
        IReadOnlyList<SeiSpec> specs,
        ResolutionTarget target,
        V3.SeikoLock? existingLock,
        bool allowPrerelease,
        IReadOnlySet<string>? updateNames,
        bool latestInstallable,
        bool allowCritical
    )
    {
        using var resolver = sources.NewResolver();
        return resolver.ResolvePlatform(
            specs,
            target,
            existingLock,
            allowPrerelease,
            updateNames,
            latestInstallable,
            allowCritical
        );
    }

    private static (IReadOnlyList<ResolvedSei> Resolved, bool Supported) CurrentResolution(
        MultiPlatformResolution full,
        string rid
    )
    {
        var concrete = full.Find(ResolutionTarget.Concrete(rid));
        if (concrete is not null)
        {
            return (concrete.Supported ? concrete.Resolved : [], concrete.Supported);
        }

        var other = full.Find(ResolutionTarget.Other);
        if (other is not null)
        {
            return (other.Supported ? other.Resolved : [], other.Supported);
        }

        return ([], false);
    }

    private static void EnsureOriginDigestsUnchanged(
        V3.SeikoLock? existing,
        MultiPlatformResolution resolution
    )
    {
        if (existing is null)
        {
            return;
        }

        foreach (var platform in resolution.Platforms)
        {
            if (!platform.Supported)
            {
                continue;
            }

            LockSlice slice;
            try
            {
                slice =
                    platform.Target.IsOther
                        ? existing.Slice(ResolutionTarget.Other)
                        : existing.Slice(platform.Target);
            }
            catch (SeikoException ex) when (ex.Code == "lock")
            {
                continue;
            }

            var legacy = LockV3Projection.FromSlice(
                existing,
                slice,
                platform.Target.IsOther ? "*" : platform.Target.Rid!
            );
            EnsureOriginDigestsUnchanged(legacy, platform.Resolved);
        }
    }

    private static SeikoException OfflineIncomplete(SeikoException ex) =>
        new(
            $"offline: validation incomplete; {ex.Message}",
            ex.Code ?? "source",
            ex
        )
        {
            Hint = ex.Hint,
            HintKey = ex.HintKey,
        };
}
