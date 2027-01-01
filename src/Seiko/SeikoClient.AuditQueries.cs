using System.Text.Json;
using NuGet.Versioning;
using V3 = Seiko.LockV3;

namespace Seiko;

public sealed partial class SeikoClient
{
    public AuditQueryResult AuditQuery(
        string root,
        string? proxy = null,
        bool offline = false,
        string? storeRoot = null,
        bool securityOnly = false,
        string? rid = null,
        bool installed = false
    )
    {
        if (rid is not null && installed)
        {
            throw new SeikoException("--rid and --installed are mutually exclusive", "usage");
        }

        root = Path.GetFullPath(root);
        var config = ConfigLoader.Load(root);
        var lockFile = ReadLockV3(root);
        var snapshot = PlatformViews.ReadInstalledSnapshot(root);
        var diagnostics = new List<QueryDiagnostic>();
        var groups = new List<AuditPackageGroup>();
        PlatformContext context;

        if (installed)
        {
            var platform = snapshot.Rid ?? TargetRid(config);
            context = PlatformViews.SingleContext(lockFile, platform, snapshot.Rid);
            if (
                !snapshot.Available
                || snapshot.Rid is null
                || snapshot.Slice is not { Supported: true }
            )
            {
                diagnostics.Add(
                    new QueryDiagnostic(
                        "installed-unavailable",
                        snapshot.Reason ?? "installed result is unavailable"
                    )
                );
            }
            else
            {
                foreach (var package in snapshot.Packages)
                {
                    AddAuditGroup(
                        groups,
                        package.Source,
                        package.Name,
                        package.Version,
                        PlatformViews.NormalizeRid(snapshot.Rid)
                    );
                }
            }
        }
        else if (rid is not null)
        {
            if (lockFile is null)
            {
                throw new SeikoException("no lock; run `sk sync`", "lock");
            }

            var platformRid = NormalizeQueryRid(rid);
            context = PlatformViews.SingleContext(lockFile, platformRid, snapshot.Rid);
            if (PlatformViews.IsOutsideTarget(lockFile, platformRid))
            {
                diagnostics.Add(
                    new QueryDiagnostic(
                        "platform-uncovered",
                        $"platform '{platformRid}' is outside lock target (target.rids: {string.Join(", ", lockFile.Target!.Rids)})"
                    )
                );
            }
            else
            {
                var slice = lockFile.Slice(V3.ResolutionTarget.Concrete(platformRid));
                if (!slice.Supported)
                {
                    diagnostics.Add(
                        new QueryDiagnostic(
                            "platform-unsupported",
                            $"the lock has no solution for platform '{platformRid}'"
                        )
                    );
                }
                else
                {
                    foreach (var package in slice.Packages)
                    {
                        AddAuditGroup(
                            groups,
                            package.Source,
                            package.Name,
                            package.Version,
                            platformRid
                        );
                    }
                }
            }
        }
        else
        {
            if (lockFile is null)
            {
                throw new SeikoException("no lock; run `sk sync`", "lock");
            }

            context = new PlatformContext(PlatformViews.Mode(lockFile));
            foreach (var platform in PlatformViews.Classes(lockFile))
            {
                if (!platform.Supported)
                {
                    continue;
                }

                foreach (var package in platform.Slice.Packages)
                {
                    AddAuditGroup(
                        groups,
                        package.Source,
                        package.Name,
                        package.Version,
                        platform.Label
                    );
                }
            }
        }

        var storePath = Path.GetFullPath(storeRoot ?? DefaultStorePath());
        using var session = new DownloadSession(
            DownloadSession.DefaultJobs,
            CancellationToken.None
        );
        var sources = new List<ISeiSource>();
        foreach (var sourceConfig in config.Sources)
        {
            try
            {
                sources.Add(CreateSource(sourceConfig, root, proxy, session, storePath, offline));
            }
            catch (Exception ex) when (ex is SeikoException or JsonException)
            {
                // One unavailable source must not abort the whole audit.
            }
        }

        using var sourceScope = new SourceScope(sources);
        var sourcesById = sources.ToDictionary(source => source.Id, StringComparer.Ordinal);
        var findings = new List<AuditFindingView>();
        var unknown = new List<AuditUnknownView>();
        foreach (
            var group in groups
                .OrderBy(group => group.Name, StringComparer.Ordinal)
                .ThenBy(group => group.Version, StringComparer.Ordinal)
                .ThenBy(group => group.Source, StringComparer.Ordinal)
        )
        {
            AuditGroupResult audited;
            try
            {
                audited = AuditGroup(sourcesById, group, securityOnly);
            }
            catch (Exception ex) when (ex is SeikoException or JsonException)
            {
                audited = AuditGroupResult.UnknownResult;
            }

            if (audited.IsUnknown)
            {
                unknown.Add(
                    new AuditUnknownView(
                        group.Name,
                        group.Version,
                        group.Source,
                        SortedPlatforms(group.Platforms)
                    )
                );
                continue;
            }

            foreach (var finding in audited.Findings)
            {
                findings.Add(
                    new AuditFindingView(
                        group.Name,
                        group.Version,
                        group.Source,
                        finding.Kind,
                        finding.Severity,
                        finding.Url,
                        finding.Fix,
                        SortedPlatforms(group.Platforms)
                    )
                );
            }
        }

        return new AuditQueryResult(context, findings, unknown, diagnostics);
    }

    private sealed class AuditPackageGroup
    {
        public required string Source { get; init; }
        public required string Name { get; init; }
        public required string Version { get; init; }
        public List<string> Platforms { get; } = [];
    }

    private sealed record AuditGroupResult(
        bool IsUnknown,
        IReadOnlyList<AuditFinding> Findings
    )
    {
        public static AuditGroupResult UnknownResult { get; } = new(true, []);
    }

    private static void AddAuditGroup(
        List<AuditPackageGroup> groups,
        string source,
        string name,
        string version,
        string platform
    )
    {
        var key = source + "\0" + name + "\0" + V3.LockText.VersionKey(version);
        var group = groups.FirstOrDefault(item =>
            string.Equals(
                item.Source + "\0" + item.Name + "\0" + V3.LockText.VersionKey(item.Version),
                key,
                StringComparison.Ordinal
            )
        );
        if (group is null)
        {
            group = new AuditPackageGroup
            {
                Source = source,
                Name = name,
                Version = version,
            };
            groups.Add(group);
        }

        if (!group.Platforms.Contains(platform, StringComparer.Ordinal))
        {
            group.Platforms.Add(platform);
        }
    }

    private static AuditGroupResult AuditGroup(
        IReadOnlyDictionary<string, ISeiSource> sourcesById,
        AuditPackageGroup group,
        bool securityOnly
    )
    {
        if (!sourcesById.TryGetValue(group.Source, out var source))
        {
            return AuditGroupResult.UnknownResult;
        }

        var index = source.GetSei(group.Name);
        if (index is null || index.Versions is null || index.Versions.Any(item => item is null))
        {
            return AuditGroupResult.UnknownResult;
        }

        if (!VersionIdentity.TryParse(group.Version, out var installedVersion))
        {
            return AuditGroupResult.UnknownResult;
        }

        var entry = index.Versions.FirstOrDefault(item =>
            VersionIdentity.Equivalent(item.Version, installedVersion)
        );
        if (entry is null)
        {
            return AuditGroupResult.UnknownResult;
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
        var findings = new List<AuditFinding>();
        if (entry.Advisory is { } advisory)
        {
            findings.Add(
                new AuditFinding(
                    group.Name,
                    group.Version,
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
                    new AuditFinding(group.Name, group.Version, "yanked", null, null, fix)
                );
            }

            if (!string.IsNullOrWhiteSpace(entry.Deprecated))
            {
                findings.Add(
                    new AuditFinding(group.Name, group.Version, "deprecated", null, null, fix)
                );
            }
        }

        return new AuditGroupResult(false, findings);
    }

    private static List<string> SortedPlatforms(IEnumerable<string> platforms) =>
        platforms
            .OrderBy(
                platform =>
                    string.Equals(platform, PlatformViews.OtherLabel, StringComparison.Ordinal)
                        ? 1
                        : 0
            )
            .ThenBy(platform => platform, StringComparer.Ordinal)
            .ToList();
}
