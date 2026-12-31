using System.Text;
using System.Text.Json;

namespace Seiko;

public static class LockFile
{
    public static SeikoLock? Read(string path) => Read(path, preferredRid: null);

    // Full v3 document without projecting to the configured RID. Returns null
    // for a missing file or a legacy lock so callers can keep the compat path.
    internal static Seiko.LockV3.SeikoLock? ReadV3(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SeikoException($"cannot read lock file: {path} ({ex.Message})", "io", ex);
        }

        var json = Seiko.LockV3.LockFile.NormalizeBytes(bytes);
        return ReadSchemaVersion(json) == Seiko.LockV3.SeikoLock.CurrentSchemaVersion
            ? Seiko.LockV3.LockFile.Parse(json, path)
            : null;
    }

    internal static SeikoLock? Read(string path, string? preferredRid)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SeikoException($"cannot read lock file: {path} ({ex.Message})", "io", ex);
        }

        var json = Seiko.LockV3.LockFile.NormalizeBytes(bytes);
        var schemaVersion = ReadSchemaVersion(json);
        if (schemaVersion == Seiko.LockV3.SeikoLock.CurrentSchemaVersion)
        {
            var value = Seiko.LockV3.LockFile.Parse(json, path);
            var rid = preferredRid ?? InferRid(path);
            return LockV3Projection.ToLegacy(value, rid);
        }

        SeikoLock? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(json.Span, SeikoJsonContext.Default.SeikoLock);
        }
        catch (JsonException ex)
        {
            throw new SeikoException($"invalid lock file: {path} ({ex.Message})", "lock", ex);
        }

        var legacy = parsed ?? throw new SeikoException($"invalid lock file: {path}", "lock");

        // Older locks are not migrated in v0; ADR-0031 maps that to `io`,
        // while a structurally broken current lock stays `lock`.
        if (legacy.SchemaVersion != SeikoLock.CurrentSchemaVersion)
        {
            throw new SeikoException(
                $"unsupported lock schemaVersion {legacy.SchemaVersion}",
                "io"
            );
        }

        return ValidateLegacy(legacy, path);
    }

    private static SeikoLock ValidateLegacy(SeikoLock value, string path)
    {

        if (value.Target is null || value.Sources is null || value.Sei is null)
        {
            throw new SeikoException($"invalid lock file: {path}", "lock");
        }

        if (value.Sources.Any(source => source is null))
        {
            throw new SeikoException($"invalid lock file: {path}", "lock");
        }

        foreach (var entry in value.Sei)
        {
            if (
                entry is null
                || entry.Artifact is null
                || entry.Dependencies is null
                || entry.Prerequisites is null
                || entry.OptionalPeers is null
                || entry.Conflicts is null
                || entry.Artifact.Dependencies is null
                || entry.Artifact.Prerequisites is null
                || entry.Artifact.OptionalPeers is null
                || entry.Artifact.Conflicts is null
            )
            {
                throw new SeikoException($"invalid lock file: {path}", "lock");
            }

            // A locked store path is always relative to the install root, so a
            // committed lock survives a move (ADR-0044).
            if (entry.OriginPath is not null)
            {
                OriginPaths.EnsureStored(entry.OriginPath, $"{entry.Name} originPath");
            }

            if (entry.Artifact.Group is < 0)
            {
                throw new SeikoException($"invalid lock file: {path}", "lock");
            }

            // Relation elements are read directly by replay; a JSON `null`
            // would otherwise surface as an internal NRE.
            if (
                entry
                    .Dependencies.Concat(entry.Prerequisites)
                    .Concat(entry.OptionalPeers)
                    .Concat(entry.Conflicts)
                    .Any(relation => relation is null)
                || entry
                    .Artifact.Dependencies.Concat(entry.Artifact.Prerequisites)
                    .Concat(entry.Artifact.OptionalPeers)
                    .Concat(entry.Artifact.Conflicts)
                    .Any(relation => relation is null)
            )
            {
                throw new SeikoException($"invalid lock file: {path}", "lock");
            }
        }

        return value;
    }

    public static void Write(string path, SeikoLock value)
    {
        Seiko.LockV3.LockFile.Write(path, LockV3Projection.FromLegacy(value));
    }

    private static int? ReadSchemaVersion(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (
                document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("schemaVersion", out var property)
                && property.ValueKind == JsonValueKind.Number
                && property.TryGetInt32(out var version)
            )
            {
                return version;
            }
        }
        catch (JsonException)
        {
            // The legacy decoder reports malformed JSON with the historical
            // message shape.
        }

        return null;
    }

    private static string? InferRid(string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (directory is null)
        {
            return null;
        }

        var configPath = Path.Combine(directory, "seiko.conf");
        if (!File.Exists(configPath))
        {
            return null;
        }

        try
        {
            return SeikoClient.TargetRid(ConfigLoader.LoadPath(configPath, requireSources: false));
        }
        catch (SeikoException)
        {
            return null;
        }
    }

    public static SeikoLock FromResolution(
        string rid,
        IReadOnlyList<ISeiSource> sources,
        IReadOnlyList<ResolvedSei> sei
    )
    {
        return new SeikoLock
        {
            Target = new PlatformInfo { Rid = rid },
            Sources = sources.Select(s => s.Id).ToList(),
            Sei = sei.OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(p => new LockedSei
                {
                    Name = p.Name,
                    Version = p.Version,
                    Source = p.Source.Id,
                    OriginPath = SourceInterop.IsOrigin(p.Source) ? p.Artifact.OriginPath : null,
                    Direct = p.Direct,
                    Artifact = new LockedArtifact
                    {
                        Sha256 = (p.Artifact.Source.Sha256 ?? "").ToLowerInvariant(),
                        Rid = p.Artifact.Rid,
                        // The artifact scope records what actually applied:
                        // the common relations merged with the selected group.
                        Group = p.GroupIndex,
                        Dependencies = SortRelations(
                            DependencyGroups.Dependencies(p.Artifact, p.GroupIndex)
                        ),
                        Prerequisites = SortRelations(
                            DependencyGroups.Prerequisites(p.Artifact, p.GroupIndex)
                        ),
                        OptionalPeers = SortRelations(
                            DependencyGroups.OptionalPeers(p.Artifact, p.GroupIndex)
                        ),
                        Conflicts = SortRelations(
                            DependencyGroups.Conflicts(p.Artifact, p.GroupIndex)
                        ),
                    },
                    Dependencies = SortRelations(p.Entry.Dependencies),
                    Prerequisites = SortRelations(p.Entry.Prerequisites),
                    OptionalPeers = SortRelations(p.Entry.OptionalPeers),
                    Conflicts = SortRelations(p.Entry.Conflicts),
                })
                .ToList(),
        };
    }

    private static List<SeiDependency> SortRelations(IEnumerable<SeiDependency>? relations) =>
        (relations ?? [])
            .OrderBy(relation => relation.Name, StringComparer.Ordinal)
            .ThenBy(relation => relation.Version ?? "", StringComparer.Ordinal)
            .Select(relation => new SeiDependency
            {
                Name = relation.Name,
                Version = relation.Version,
            })
            .ToList();
}
