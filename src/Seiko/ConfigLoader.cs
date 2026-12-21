using System.Globalization;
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
        var sourceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawSource in ReadRawSources(rawRoot))
        {
            var id = rawSource.String("id");
            var index = rawSource.String("index");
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

            var tokenHosts = rawSource.StringList("tokenHosts");
            var (declaredMirrors, mirrors) = rawSource.ReadMirrors(path, id);
            var source = new SourceConfig
            {
                Id = id,
                Index = index,
                Mirrors = declaredMirrors ? mirrors : null,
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

    private sealed class RawSource
    {
        public Dictionary<string, HoconValue> Fields { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public void Merge(HoconObject source)
        {
            foreach (var pair in source)
            {
                Fields[pair.Key] = pair.Value.Value;
            }
        }

        public string? String(string name) =>
            Fields.TryGetValue(name, out var value) ? ReadScalar(value) : null;

        public List<string> StringList(string name)
        {
            if (
                !Fields.TryGetValue(name, out var value)
                || value.Type != HoconType.Array
                || !value.TryGetArray(out var items)
            )
            {
                return [];
            }

            return items
                .Select(item =>
                    item.Type == HoconType.String && item.TryGetString(out var text)
                        ? text.Trim()
                        : null
                )
                .Where(text => !string.IsNullOrWhiteSpace(text))
                .Select(text => text!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public (bool Declared, List<string> Values) ReadMirrors(string path, string id)
        {
            if (!Fields.TryGetValue("mirrors", out var value))
            {
                return (false, []);
            }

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

            return (true, mirrors);
        }
    }

    private static string? ReadScalar(HoconValue value)
    {
        if (value.Type == HoconType.String && value.TryGetString(out var text))
        {
            return text;
        }

        return value.Type == HoconType.Number && value.TryGetInt(out var number)
            ? number.ToString(CultureInfo.InvariantCulture)
            : null;
    }

    // HOCON keys keep their spelling, while the configuration view matches
    // them case-insensitively. Merge every `sources` spelling by array index
    // or object key, and read all source fields from the merged raw entry so
    // identity, mirrors and token hosts can never drift apart.
    private static List<RawSource> ReadRawSources(HoconRoot root)
    {
        var entries = new List<RawSource>();
        var byKey = new Dictionary<string, RawSource>(StringComparer.OrdinalIgnoreCase);

        RawSource Entry(string key)
        {
            if (!byKey.TryGetValue(key, out var entry))
            {
                entry = new RawSource();
                byKey[key] = entry;
                entries.Add(entry);
            }

            return entry;
        }

        foreach (var pair in root.AsEnumerable())
        {
            if (!string.Equals(pair.Key, "sources", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = pair.Value.Value;
            if (value.Type == HoconType.Array && value.TryGetArray(out var items))
            {
                for (var i = 0; i < items.Count; i++)
                {
                    var entry = Entry(i.ToString(CultureInfo.InvariantCulture));
                    if (items[i].Type == HoconType.Object && items[i].TryGetObject(out var source))
                    {
                        entry.Merge(source);
                    }
                }
            }
            else if (value.Type == HoconType.Object && value.TryGetObject(out var sourceMap))
            {
                foreach (var field in sourceMap)
                {
                    var entry = Entry(field.Key);
                    if (
                        field.Value.Value.Type == HoconType.Object
                        && field.Value.Value.TryGetObject(out var source)
                    )
                    {
                        entry.Merge(source);
                    }
                }
            }
        }

        return entries;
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
            throw OriginPaths.ReservedSourceIdError(path);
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
