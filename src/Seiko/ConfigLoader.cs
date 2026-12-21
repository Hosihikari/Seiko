using System.Text;
using Hocon;
using Hocon.Extensions.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;

namespace Seiko;

public static class ConfigLoader
{
    public static SeikoConfig Load(string root, bool requireSources = true) =>
        LoadPath(Path.Combine(root, "seiko.conf"), requireSources);

    internal static SeikoConfig LoadPath(string path, bool requireSources = true)
    {
        if (!File.Exists(path))
        {
            throw new SeikoException($"missing {path}; run `sk init` or pass --root", "config");
        }

        IConfiguration configuration;
        HoconRoot rawRoot;
        try
        {
            var text = File.ReadAllText(path);
            rawRoot = HoconParser.Parse(text, null);
            var builder = new ConfigurationBuilder();
            builder.Sources.Add(
                new HoconConfigurationSource
                {
                    Path = "seiko.conf",
                    Optional = false,
                    ReloadOnChange = false,
                    FileProvider = new SnapshotFileProvider(Encoding.UTF8.GetBytes(text)),
                }
            );
            configuration = builder.Build();
        }
        catch (Exception ex)
        {
            throw new SeikoException($"{path}: {ex.Message}", "config", ex);
        }

        var schemaText = configuration["schemaVersion"];
        if (
            !int.TryParse(schemaText, out var schemaVersion)
            || schemaVersion != SeikoConfig.CurrentSchemaVersion
        )
        {
            throw new SeikoException(
                $"{path}: unsupported config schemaVersion '{schemaText ?? "(missing)"}'",
                "config"
            );
        }

        var hasComponents =
            configuration.GetSection("components").Exists()
            || configuration.GetSection("components").GetChildren().Any()
            || rawRoot.TryGetValue("components", out _);
        if (hasComponents)
        {
            throw new SeikoException(
                $"{path}: components is not supported; declare direct dependencies in sei",
                "config"
            );
        }

        var config = new SeikoConfig { Rid = configuration["rid"] };
        var rawSources = ReadRawSources(rawRoot, path);

        var sourceIds = new HashSet<string>(StringComparer.Ordinal);
        var sourceOrdinal = 0;
        foreach (var child in configuration.GetSection("sources").GetChildren())
        {
            var rawSource = rawSources.Find(child, sourceOrdinal);
            sourceOrdinal++;
            var id = child["id"];
            var index = child["index"];
            if (index is not null && SourceUrls.IsHttp(index))
            {
                index = index.Trim();
            }

            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(index))
            {
                throw new SeikoException($"{path}: each source needs id and index", "config");
            }

            if (!sourceIds.Add(id))
            {
                throw new SeikoException($"{path}: duplicate source id '{id}'", "config");
            }

            var tokenHosts = child
                .GetSection("tokenHosts")
                .GetChildren()
                .Select(section => section.Value)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            // Configuration children cannot distinguish `mirrors = []` from an
            // omitted key, and flatten scalars and objects into arrays. Read
            // the field from the raw HOCON source entry, matching field names
            // case-insensitively and supporting both source container shapes.
            var mirrors = rawSource?.Mirrors;
            var source = new SourceConfig
            {
                Id = id,
                Index = index,
                Mirrors = mirrors,
                TokenHosts = tokenHosts.Count > 0 ? tokenHosts : null,
            };
            SourceUrls.Validate(source, path);
            if (source.Mirrors is { Count: 0 })
            {
                source.Mirrors = null;
            }

            config.Sources.Add(source);
        }

        if (requireSources && config.Sources.Count == 0)
        {
            throw new SeikoException($"{path}: at least one source is required", "config");
        }

        ReadSpecs(configuration.GetSection("sei"), config.Sei, path, "sei");
        ReadOrigins(configuration.GetSection("origin"), config, path);
        EnsureUniqueDirect(config, path);
        return config;
    }

    private sealed record RawSource(string? Id, List<string>? Mirrors);

    private sealed class RawSources
    {
        public List<RawSource?> Array { get; } = [];
        public Dictionary<string, RawSource> ByKey { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public RawSource? Find(IConfigurationSection child, int ordinal)
        {
            if (
                int.TryParse(child.Key, out var index)
                && index >= 0
                && index < Array.Count
            )
            {
                return Array[index];
            }

            if (ByKey.TryGetValue(child.Key, out var byKey))
            {
                return byKey;
            }

            return ordinal >= 0 && ordinal < Array.Count ? Array[ordinal] : null;
        }
    }

    private static RawSources ReadRawSources(HoconRoot root, string path)
    {
        var result = new RawSources();
        foreach (var pair in root.AsEnumerable())
        {
            if (!string.Equals(pair.Key, "sources", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = pair.Value.Value;
            if (value.Type == HoconType.Array && value.TryGetArray(out var items))
            {
                foreach (var item in items)
                {
                    result.Array.Add(
                        item.Type == HoconType.Object && item.TryGetObject(out var source)
                            ? ReadRawSource(source, path)
                            : null
                    );
                }
            }
            else if (
                value.Type == HoconType.Object
                && value.TryGetObject(out var sourceMap)
            )
            {
                foreach (var entry in sourceMap)
                {
                    if (
                        entry.Value.Value.Type == HoconType.Object
                        && entry.Value.Value.TryGetObject(out var source)
                    )
                    {
                        result.ByKey[entry.Key] = ReadRawSource(source, path);
                    }
                }
            }
        }

        return result;
    }

    private static RawSource ReadRawSource(HoconObject source, string path)
    {
        string? id = null;
        var mirrorFields = new List<HoconValue>();
        foreach (var pair in source)
        {
            if (string.Equals(pair.Key, "id", StringComparison.OrdinalIgnoreCase))
            {
                if (
                    pair.Value.Value.TryGetString(out var candidate)
                    && !string.IsNullOrWhiteSpace(candidate)
                )
                {
                    id = candidate;
                }
            }
            else if (string.Equals(pair.Key, "mirrors", StringComparison.OrdinalIgnoreCase))
            {
                mirrorFields.Add(pair.Value.Value);
            }
        }

        if (mirrorFields.Count == 0)
        {
            return new RawSource(id, null);
        }

        var mirrors = new List<string>();
        foreach (var field in mirrorFields)
        {
            mirrors.AddRange(ReadMirrorValues(field, path, id ?? "?"));
        }

        return new RawSource(id, mirrors);
    }

    private static List<string> ReadMirrorValues(HoconValue value, string path, string id)
    {
        if (value.Type != HoconType.Array || !value.TryGetArray(out var items))
        {
            throw InvalidMirrors(path, id);
        }

        var mirrors = new List<string>(items.Count);
        foreach (var item in items)
        {
            if (item.Type != HoconType.String || !item.TryGetString(out var mirror))
            {
                throw InvalidMirrors(path, id);
            }

            mirrors.Add(mirror?.Trim() ?? "");
        }

        return mirrors;
    }

    private static SeikoException InvalidMirrors(string path, string id) =>
        new($"{path}: source '{id}': mirrors must be an array of strings", "config");

    private sealed class SnapshotFileProvider(byte[] content) : IFileProvider
    {
        public IFileInfo GetFileInfo(string subpath) => new SnapshotFileInfo(content);

        public IDirectoryContents GetDirectoryContents(string subpath) =>
            NotFoundDirectoryContents.Singleton;

        public IChangeToken Watch(string filter) => NullChangeToken.Singleton;

        private sealed class SnapshotFileInfo(byte[] content) : IFileInfo
        {
            public bool Exists => true;
            public long Length => content.LongLength;
            public string? PhysicalPath => null;
            public string Name => "seiko.conf";
            public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;
            public bool IsDirectory => false;

            public Stream CreateReadStream() => new MemoryStream(content, writable: false);
        }
    }

    // `origin` is a reserved source id: a configured source of that name would
    // make the lock's `source = "origin"` ambiguous (ADR-0044).
    private static void EnsureUniqueDirect(SeikoConfig config, string path)
    {
        if (
            config.Sources.Any(source =>
                string.Equals(source.Id, OriginPaths.SourceId, StringComparison.Ordinal)
            )
        )
        {
            throw new SeikoException(
                $"{path}: source id '{OriginPaths.SourceId}' is reserved for local files",
                "config"
            );
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var spec in config.Sei)
        {
            if (!names.Add(spec.Name))
            {
                throw new SeikoException(
                    $"{path}: duplicate direct declaration '{spec.Name}'",
                    "config"
                );
            }
        }

        // An origin entry pairs with the sei entry of the same name: `sei`
        // declares the direct set, `origin` only pins where the bytes come
        // from, so the name appears in both on purpose (ADR-0044).
        var origins = new HashSet<string>(StringComparer.Ordinal);
        foreach (var origin in config.Origin)
        {
            if (!origins.Add(origin.Name))
            {
                throw new SeikoException(
                    $"{path}: duplicate origin entry '{origin.Name}'",
                    "config"
                );
            }

            if (!names.Contains(origin.Name))
            {
                throw new SeikoException(
                    $"{path}: origin '{origin.Name}' has no matching sei declaration",
                    "config"
                );
            }
        }
    }

    private static void ReadOrigins(IConfigurationSection section, SeikoConfig config, string path)
    {
        foreach (var child in section.GetChildren())
        {
            var name = child["name"];
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new SeikoException($"{path}: each origin entry needs a name", "config");
            }

            var paths = child
                .GetSection("paths")
                .GetChildren()
                .Select(item => item.Value)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!.Trim())
                .ToList();
            if (paths.Count == 0)
            {
                throw new SeikoException(
                    $"{path}: origin '{name}' needs at least one path",
                    "config"
                );
            }

            // The stored form is always relative to the install root, so a
            // committed lock survives a move; absolute paths and file: URLs
            // are not accepted (ADR-0044).
            foreach (var stored in paths)
            {
                if (
                    Path.IsPathRooted(stored)
                    || stored.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                )
                {
                    throw new SeikoException(
                        $"{path}: origin '{name}' path '{stored}' must be relative to the install root",
                        "config"
                    );
                }
            }

            var selectors = child
                .GetSection("selectors")
                .GetChildren()
                .Select(ReadSelector)
                .ToList();
            if (selectors.Count != paths.Count)
            {
                throw new SeikoException(
                    $"{path}: origin '{name}' has {paths.Count} path(s) but {selectors.Count} selector(s)",
                    "config"
                );
            }

            config.Origin.Add(
                new OriginSpec
                {
                    Name = name,
                    Paths = paths,
                    Selectors = selectors,
                }
            );
        }
    }

    private static OriginSelector ReadSelector(IConfigurationSection section)
    {
        var prerequisites = section
            .GetSection("prerequisites")
            .GetChildren()
            .Select(item => new SeiDependency
            {
                Name = item["name"] ?? "",
                Version = item["version"],
            })
            .ToList();
        return new OriginSelector { Rid = section["rid"], Prerequisites = prerequisites };
    }

    private static void ReadSpecs(
        IConfigurationSection section,
        List<SeiSpec> specs,
        string path,
        string sectionName
    )
    {
        foreach (var child in section.GetChildren())
        {
            var name = child["name"];
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new SeikoException(
                    $"{path}: each {sectionName} entry needs a name",
                    "config"
                );
            }

            specs.Add(new SeiSpec { Name = name, Version = child["version"] });
        }
    }
}
