using V3 = Seiko.LockV3;

namespace Seiko;

public sealed partial class SeikoClient
{
    // The configured RID when the config can be read, otherwise the host
    // default. Read-only queries that do not otherwise need the config must
    // still work on a root whose config is absent or broken.
    private static string QueryRid(string root)
    {
        try
        {
            return TargetRid(ConfigLoader.Load(root));
        }
        catch (SeikoException)
        {
            return DefaultRid();
        }
    }

    internal static V3.SeikoLock? ReadLockV3(string root) =>
        V3.LockFile.Read(Path.Combine(Path.GetFullPath(root), "seiko.lock"));

    private static Dictionary<string, string>? Selectors(string? artifactRid) =>
        string.IsNullOrWhiteSpace(artifactRid) || RidIdentity.IsWildcard(artifactRid)
            ? null
            : new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["rid"] = PlatformViews.NormalizeRid(artifactRid),
            };

    private static bool SameDeployment(
        V3.LockSlicePackage left,
        V3.LockSlicePackage right
    ) =>
        VersionIdentity.Equivalent(left.Version, right.Version)
        && string.Equals(left.Source, right.Source, StringComparison.Ordinal)
        && string.Equals(
            left.Artifact.Sha256,
            right.Artifact.Sha256,
            StringComparison.OrdinalIgnoreCase
        )
        && left.Artifact.Group == right.Artifact.Group;

    public ListResult List(string root, bool installed = false, bool locked = false)
    {
        root = Path.GetFullPath(root);
        var showInstalled = installed || !locked;
        var showLocked = locked || !installed;
        var lockFile = ReadLockV3(root);
        var rid = QueryRid(root);
        var snapshot = PlatformViews.ReadInstalledSnapshot(root);
        var diagnostics = new List<QueryDiagnostic>();
        var context = PlatformViews.SingleContext(lockFile, rid, snapshot.Rid);

        V3.LockSlice? lockedSlice = null;
        var lockExists = lockFile is not null;
        if (lockFile is not null)
        {
            lockedSlice = PlatformViews.TrySliceConcrete(lockFile, rid);
            if (lockedSlice is null)
            {
                diagnostics.Add(
                    new QueryDiagnostic(
                        "platform-uncovered",
                        $"platform '{PlatformViews.NormalizeRid(rid)}' is outside lock target (target.rids: {string.Join(", ", lockFile.Target!.Rids)})"
                    )
                );
            }
            else if (!lockedSlice.Supported)
            {
                diagnostics.Add(
                    new QueryDiagnostic(
                        "platform-unsupported",
                        $"the lock has no solution for platform '{PlatformViews.NormalizeRid(rid)}'"
                    )
                );
            }
        }
        else if (showLocked)
        {
            diagnostics.Add(new QueryDiagnostic("lock-missing", "no lock; run `sk sync`"));
        }

        if (showInstalled && !snapshot.Available)
        {
            diagnostics.Add(
                new QueryDiagnostic(
                    "installed-unavailable",
                    snapshot.Reason ?? "installed result is unavailable"
                )
            );
        }

        var packages = new List<ListPackage>();
        if (showInstalled && !showLocked)
        {
            if (snapshot.Available && snapshot.Slice is { Supported: true })
            {
                var direct = new HashSet<string>(
                    snapshot.Lock?.Direct ?? [],
                    StringComparer.Ordinal
                );
                foreach (var package in snapshot.Slice.Packages)
                {
                    packages.Add(
                        new ListPackage(
                            package.Name,
                            package.Version,
                            null,
                            "installed",
                            package.Source,
                            direct.Contains(package.Name),
                            Selectors(package.Artifact.Rid)
                        )
                    );
                }
            }

            return new ListResult(context, packages, diagnostics);
        }

        if (showLocked && !showInstalled)
        {
            if (lockedSlice is { Supported: true })
            {
                var direct = new HashSet<string>(lockFile!.Direct ?? [], StringComparer.Ordinal);
                foreach (var package in lockedSlice.Packages)
                {
                    packages.Add(
                        new ListPackage(
                            package.Name,
                            null,
                            package.Version,
                            "locked",
                            package.Source,
                            direct.Contains(package.Name),
                            Selectors(package.Artifact.Rid)
                        )
                    );
                }
            }

            return new ListResult(context, packages, diagnostics);
        }

        // Default view: actual installed result and locked result side by side.
        var installedByName =
            snapshot.Available && snapshot.Slice is { Supported: true }
                ? snapshot.Packages.ToDictionary(package => package.Name, StringComparer.Ordinal)
                : new Dictionary<string, V3.LockSlicePackage>(StringComparer.Ordinal);
        var lockedByName =
            lockedSlice is { Supported: true }
                ? lockedSlice.Packages.ToDictionary(
                    package => package.Name,
                    StringComparer.Ordinal
                )
                : new Dictionary<string, V3.LockSlicePackage>(StringComparer.Ordinal);
        var installedDirect = new HashSet<string>(
            snapshot.Lock?.Direct ?? [],
            StringComparer.Ordinal
        );
        var lockedDirect = new HashSet<string>(lockFile?.Direct ?? [], StringComparer.Ordinal);
        foreach (
            var name in installedByName
                .Keys.Union(lockedByName.Keys)
                .OrderBy(value => value, StringComparer.Ordinal)
        )
        {
            installedByName.TryGetValue(name, out var installedPackage);
            lockedByName.TryGetValue(name, out var lockedPackage);
            string status;
            if (!snapshot.Available)
            {
                status = "unavailable";
            }
            else if (installedPackage is not null && lockedPackage is not null)
            {
                status = SameDeployment(installedPackage, lockedPackage) ? "ok" : "update";
            }
            else if (installedPackage is not null)
            {
                status = lockExists ? "removed" : "installed";
            }
            else
            {
                status = "pending";
            }

            var source = lockedPackage?.Source ?? installedPackage?.Source;
            var direct =
                lockedPackage is not null
                    ? lockedDirect.Contains(name)
                    : installedDirect.Contains(name);
            var selectors = Selectors(
                lockedPackage?.Artifact.Rid ?? installedPackage?.Artifact.Rid
            );
            packages.Add(
                new ListPackage(
                    name,
                    installedPackage?.Version,
                    lockedPackage?.Version,
                    status,
                    source,
                    direct,
                    selectors
                )
            );
        }

        return new ListResult(context, packages, diagnostics);
    }

    public ListAllResult ListAllPlatforms(
        string root,
        bool installed = false,
        bool locked = false
    )
    {
        root = Path.GetFullPath(root);
        var installedOnly = installed && !locked;
        var lockedOnly = locked && !installed;
        var lockFile = ReadLockV3(root);
        var snapshot = PlatformViews.ReadInstalledSnapshot(root);
        var diagnostics = new List<QueryDiagnostic>();
        var context = PlatformViews.AllContext(lockFile);
        var targets = new List<ListTarget>();
        var other = new ListOther([]);

        List<ListPackage> InstalledRows()
        {
            var direct = new HashSet<string>(
                snapshot.Lock?.Direct ?? [],
                StringComparer.Ordinal
            );
            return snapshot
                .Packages.Select(package => new ListPackage(
                    package.Name,
                    package.Version,
                    null,
                    "installed",
                    package.Source,
                    direct.Contains(package.Name),
                    Selectors(package.Artifact.Rid)
                ))
                .ToList();
        }

        if (installedOnly)
        {
            if (!snapshot.Available)
            {
                diagnostics.Add(
                    new QueryDiagnostic(
                        "installed-unavailable",
                        snapshot.Reason ?? "installed result is unavailable"
                    )
                );
            }
            else if (snapshot.Rid is not null && snapshot.Slice is { Supported: true })
            {
                targets.Add(
                    new ListTarget(PlatformViews.NormalizeRid(snapshot.Rid), InstalledRows())
                );
            }

            return new ListAllResult(context, targets, other, diagnostics);
        }

        if (lockFile is null)
        {
            diagnostics.Add(new QueryDiagnostic("lock-missing", "no lock; run `sk sync`"));
            if (!lockedOnly && !snapshot.Available)
            {
                diagnostics.Add(
                    new QueryDiagnostic(
                        "installed-unavailable",
                        snapshot.Reason ?? "installed result is unavailable"
                    )
                );
            }
            else if (
                !lockedOnly
                && snapshot.Available
                && snapshot.Rid is not null
                && snapshot.Slice is { Supported: true }
            )
            {
                targets.Add(
                    new ListTarget(PlatformViews.NormalizeRid(snapshot.Rid), InstalledRows())
                );
            }

            return new ListAllResult(context, targets, other, diagnostics);
        }

        if (!lockedOnly && !snapshot.Available)
        {
            diagnostics.Add(
                new QueryDiagnostic(
                    "installed-unavailable",
                    snapshot.Reason ?? "installed result is unavailable"
                )
            );
        }

        var lockedDirect = new HashSet<string>(lockFile.Direct ?? [], StringComparer.Ordinal);
        var installedDirect = new HashSet<string>(
            snapshot.Lock?.Direct ?? [],
            StringComparer.Ordinal
        );
        var installedRid = snapshot.Rid is null
            ? null
            : PlatformViews.NormalizeRid(snapshot.Rid);
        var classes = PlatformViews.Classes(lockFile);
        var concreteRids = classes
            .Where(platform => !platform.Target.IsOther)
            .Select(platform => platform.Label)
            .ToHashSet(StringComparer.Ordinal);
        var installedInConcreteClass =
            installedRid is not null && concreteRids.Contains(installedRid);
        var installedRepresented =
            installedInConcreteClass
            || classes.Any(platform => platform.Target.IsOther);
        if (!lockedOnly && installedRid is not null && !installedRepresented)
        {
            // The current lock has no concrete class or Other class carrying
            // the actual deployment platform (explicit target outside the
            // installed RID, or closed coverage omitting it). Keep a category
            // for the actual installation RID so the default all-platforms view
            // still shows it alongside the project lock.
            var installedTarget = V3.ResolutionTarget.Concrete(installedRid);
            classes.Add(
                new LockPlatformClass(
                    installedTarget,
                    new V3.LockSlice { Target = installedTarget }
                )
            );
        }

        var installedByName =
            snapshot.Available && snapshot.Slice is { Supported: true }
                ? snapshot.Packages.ToDictionary(package => package.Name, StringComparer.Ordinal)
                : new Dictionary<string, V3.LockSlicePackage>(StringComparer.Ordinal);
        foreach (var platform in classes)
        {
            var packages = new List<ListPackage>();
            if (lockedOnly)
            {
                if (platform.Supported)
                {
                    foreach (var package in platform.Slice.Packages)
                    {
                        packages.Add(
                            new ListPackage(
                                package.Name,
                                null,
                                package.Version,
                                "locked",
                                package.Source,
                                lockedDirect.Contains(package.Name),
                                Selectors(package.Artifact.Rid)
                            )
                        );
                    }
                }
            }
            else if (
                installedRid is not null
                && (
                    (
                        !platform.Target.IsOther
                        && string.Equals(platform.Label, installedRid, StringComparison.Ordinal)
                    )
                    // A universal lock or a coverage lock with Other=true covers
                    // an installed RID that has no concrete class of its own.
                    || (platform.Target.IsOther && !installedInConcreteClass)
                )
            )
            {
                var lockedByName = platform.Supported
                    ? platform.Slice.Packages.ToDictionary(
                        package => package.Name,
                        StringComparer.Ordinal
                    )
                    : new Dictionary<string, V3.LockSlicePackage>(StringComparer.Ordinal);
                foreach (
                    var name in installedByName
                        .Keys.Union(lockedByName.Keys)
                        .OrderBy(value => value, StringComparer.Ordinal)
                )
                {
                    installedByName.TryGetValue(name, out var installedPackage);
                    lockedByName.TryGetValue(name, out var lockedPackage);
                    string status;
                    if (!snapshot.Available)
                    {
                        status = "unavailable";
                    }
                    else if (installedPackage is not null && lockedPackage is not null)
                    {
                        status = SameDeployment(installedPackage, lockedPackage) ? "ok" : "update";
                    }
                    else if (installedPackage is not null)
                    {
                        status = "removed";
                    }
                    else
                    {
                        status = "pending";
                    }

                    packages.Add(
                        new ListPackage(
                            name,
                            installedPackage?.Version,
                            lockedPackage?.Version,
                            status,
                            lockedPackage?.Source ?? installedPackage?.Source,
                            lockedPackage is not null
                                ? lockedDirect.Contains(name)
                                : installedDirect.Contains(name),
                            Selectors(
                                lockedPackage?.Artifact.Rid ?? installedPackage?.Artifact.Rid
                            )
                        )
                    );
                }
            }
            else if (platform.Supported)
            {
                foreach (var package in platform.Slice.Packages)
                {
                    // Default view: a locked package with no installed result on
                    // this platform is pending, matching single-platform list.
                    packages.Add(
                        new ListPackage(
                            package.Name,
                            null,
                            package.Version,
                            "pending",
                            package.Source,
                            lockedDirect.Contains(package.Name),
                            Selectors(package.Artifact.Rid)
                        )
                    );
                }
            }

            if (platform.Target.IsOther)
            {
                other = new ListOther(packages);
            }
            else
            {
                targets.Add(new ListTarget(platform.Label, packages));
            }
        }

        return new ListAllResult(context, targets, other, diagnostics);
    }
}
