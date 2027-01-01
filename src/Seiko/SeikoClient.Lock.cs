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

        var preview = check || dryRun;
        var storePath = Path.GetFullPath(storeRoot ?? DefaultStorePath());
        using var rootLock = preview ? null : EnterRoot(storePath, root);
        var pendingTransaction =
            preview
            && File.Exists(Path.Combine(root, ".seiko", "transaction.json"));
        // A real lock write owns the root, so it must first settle any
        // interrupted transaction that still owns seiko.conf/seiko.lock;
        // otherwise it resolves half-written declarations and the next
        // recovery would overwrite the lock it just wrote. Read-only modes
        // leave recovery to the next writer and report it as a warning.
        RecoverUnlessPreview(root, preview);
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
        SourceScope? offlineScope = null;
        try
        {
            if (offline)
            {
                offlineScope = BuildOperationScope(
                    config,
                    root,
                    proxy,
                    session,
                    storePath,
                    offline: true,
                    tolerateSourceFailures: true,
                    existingLock: existing
                );
                var existingV3 = regenerate ? null : existing;
                var configuredSources = ConfiguredSources(offlineScope);
                IReadOnlyList<string> precheckRids;
                SortedSet<string>? discoveryMissing = null;
                SeikoException? discoveryFailure = null;
                var autoCoverage = explicitRids is not { Count: > 0 };
                if (autoCoverage)
                {
                    // Automatic coverage prechecks the same discovered platforms
                    // as the full solve, including Other and discovery gaps. The
                    // configured device platform is not privileged: the full
                    // solve decides whether any covered platform has a solution.
                    (
                        precheckRids,
                        discoveryMissing,
                        discoveryFailure
                    ) = AutoPrecheckRids(
                        config,
                        storePath,
                        root,
                        existingV3,
                        allowPrerelease,
                        allowCritical,
                        offlineScope.Operation!,
                        configuredSources
                    );
                }
                else
                {
                    precheckRids = explicitRids!
                        .Select(candidate =>
                            V3.LockText.NormalizeConcreteRid(candidate, "target.rids")
                        )
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                }

                var precheck = VerifyOfflinePreCheck(
                    config,
                    storePath,
                    root,
                    precheckRids,
                    existingLock: null,
                    existingV3: existingV3,
                    allowPrerelease: allowPrerelease,
                    allowCritical: allowCritical,
                    latestInstallable: false,
                    offlineScope.Operation!,
                    configuredSources,
                    offlineScope.SourceFailures,
                    discoveryFailure: discoveryFailure
                );
                if (discoveryMissing is not null)
                {
                    precheck.Missing.UnionWith(discoveryMissing);
                }
                if (autoCoverage && precheck.Failure is { IsUnsolvable: true })
                {
                    // An ordinary unsolvable platform is not a failure for
                    // automatic coverage; real source, budget, checksum and gap
                    // failures still stop before the full solve.
                    precheck = precheck with { Failure = null };
                }
                precheck.ThrowIfAny();
            }

            using var sources = LockSourceSet.Open(
                config,
                root,
                proxy,
                session,
                storePath,
                offline,
                offline && !check && !dryRun,
                offlineScope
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
        catch (SeikoException ex) when (offline && preview)
        {
            throw OfflineCacheBasedFailure(ex);
        }
        finally
        {
            offlineScope?.Dispose();
        }

        var newLock = resolution.Lock;
        var warnings = resolution.Warnings.ToList();
        if (offline && preview)
        {
            warnings.Add(OfflineCacheWarning);
        }

        if (pendingTransaction)
        {
            warnings.Add(PendingTransactionWarning);
        }

        try
        {
            // Ordinary lock updates obey the same origin identity rule as sync and
            // dependency operations: the same version with different bytes is a
            // checksum error, never a silent rewrite of what 1.0.0 means.
            // --regenerate explicitly ignores the old lock and may rebaseline.
            if (!regenerate)
            {
                EnsureOriginDigestsUnchanged(existing, root, resolution);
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
                    OfflineCacheBased = offline && preview,
                };
            }
        }
        catch (SeikoException ex) when (offline && preview)
        {
            throw OfflineCacheBasedFailure(ex);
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
                OfflineCacheBased = offline && preview,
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
            OfflineCacheBased = offline && preview,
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

    private static PlatformResolution? CurrentPlatform(
        MultiPlatformResolution full,
        string rid
    ) =>
        full.Find(ResolutionTarget.Concrete(rid)) ?? full.Find(ResolutionTarget.Other);

    private static (IReadOnlyList<ResolvedSei> Resolved, bool Supported) CurrentResolution(
        MultiPlatformResolution full,
        string rid
    )
    {
        var platform = CurrentPlatform(full, rid);
        return (
            platform is { Supported: true } ? platform.Resolved : [],
            platform?.Supported == true
        );
    }

    // A deployment must have a real solution for the operation RID. An empty
    // supported graph is still deployable; only an unsupported slice is not.
    private static IReadOnlyList<ResolvedSei> RequireCurrentPlatform(
        string rid,
        PlatformResolution? platform
    )
    {
        if (platform is { Supported: true })
        {
            return platform.Resolved;
        }

        throw CurrentPlatformUnsolvable(rid, platform?.Problem);
    }

    private static void RequireCurrentPlatformSupported(
        string rid,
        bool supported,
        string? problem = null
    )
    {
        if (!supported)
        {
            throw CurrentPlatformUnsolvable(rid, problem);
        }
    }

    private static SeikoException CurrentPlatformUnsolvable(string rid, string? problem) =>
        new(
            string.IsNullOrWhiteSpace(problem)
                ? $"current platform '{rid}' has no solution"
                : $"current platform '{rid}' has no solution: {problem}",
            "resolve"
        )
        {
            IsUnsolvable = true,
        };

    // A rebuilt file with the same version is a different artifact under one
    // identity; silently rewriting the lock would make two roots disagree
    // about what 1.0.0 is. A new version is a normal update and passes
    // (ADR-0044). Bind the previous digest across the whole old lock by origin
    // source, package name, equivalent version and declared path so switching
    // to a platform the old lock did not cover still protects the file, while
    // same-version origin files at different paths keep their own digests.
    private static void EnsureOriginDigestsUnchanged(
        V3.SeikoLock? existing,
        string root,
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

            EnsureOriginDigestsUnchanged(existing, root, platform.Resolved);
        }
    }

    private static void EnsureOriginDigestsUnchanged(
        V3.SeikoLock existing,
        string root,
        IReadOnlyList<ResolvedSei> resolved
    )
    {
        foreach (var sei in resolved)
        {
            if (
                !SourceInterop.IsOrigin(sei.Source)
                || string.IsNullOrWhiteSpace(sei.Artifact.OriginPath)
            )
            {
                continue;
            }

            var originPath = sei.Artifact.OriginPath;
            var locked = existing
                .Sei.Where(entry =>
                    string.Equals(entry.Source, OriginPaths.SourceId, StringComparison.Ordinal)
                    && string.Equals(entry.Name, sei.Name, StringComparison.Ordinal)
                    && VersionIdentity.Equivalent(entry.Version, sei.Version)
                )
                .SelectMany(entry => entry.Artifacts)
                .Where(artifact =>
                    artifact.OriginPath is not null
                    && OriginPaths.SameFile(artifact.OriginPath, originPath, root)
                )
                .ToList();
            if (locked.Count == 0)
            {
                continue;
            }

            var readDigest = sei.Artifact.Source.Sha256;
            if (
                locked.Any(artifact =>
                    string.Equals(
                        artifact.Sha256,
                        readDigest,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
            )
            {
                continue;
            }

            var previous = locked[0];
            throw new SeikoException(
                $"{sei.Name} {sei.Version}: the origin file still declares the locked version but its bytes changed "
                    + $"({previous.Sha256} locked, {readDigest} read)",
                "checksum"
            )
            {
                Hint = "rebuild under a new version, or run `sk remove` and add the file again",
                HintKey = "hint.origin-changed",
            };
        }
    }

    // An offline validation that already had everything it needed in the
    // local cache can still fail on its own verdict (a difference, a conflict,
    // a missing artifact). Keep its code, hint and cause, but carry the
    // cache-source note into the message so human and structured error output
    // explain the failure the same way successful offline results do. Gap
    // summaries keep their existing shape so their entries stay parsable.
    private static SeikoException OfflineCacheBasedFailure(SeikoException ex)
    {
        if (
            ex.Message.Contains(OfflineCacheWarning, StringComparison.Ordinal)
            || ex.Message.Contains("missing cached metadata:", StringComparison.Ordinal)
        )
        {
            return ex;
        }

        return new SeikoException(
            $"{ex.Message} ({OfflineCacheWarning})",
            ex.Code ?? "source",
            ex
        )
        {
            Hint = ex.Hint,
            HintKey = ex.HintKey,
            IsUnsolvable = ex.IsUnsolvable,
        };
    }

    // Put the note before the inner message: a combined gap summary ends with
    // its own parenthesis, which callers parse from the tail.
    private static SeikoException OfflineIncomplete(SeikoException ex) =>
        new(
            $"offline: validation incomplete; {OfflineCacheWarning}; {ex.Message}",
            ex.Code ?? "source",
            ex
        )
        {
            Hint = ex.Hint,
            HintKey = ex.HintKey,
            IsUnsolvable = ex.IsUnsolvable,
        };
}
