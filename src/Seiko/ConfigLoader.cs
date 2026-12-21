using System.Globalization;
using Hocon;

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

        HoconRoot rawRoot;
        try
        {
            rawRoot = HoconConfig.Parse(File.ReadAllText(path));
        }
        catch (Exception ex)
        {
            throw new SeikoException($"{path}: {ex.Message}", "config", ex);
        }

        var schemaText = ReadScalar(HoconConfig.FindTopLevel(rawRoot, "schemaVersion"));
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

        if (HoconConfig.FindTopLevel(rawRoot, "components") is not null)
        {
            throw new SeikoException(
                $"{path}: components is not supported; declare direct dependencies in sei",
                "config"
            );
        }

        var config = new SeikoConfig
        {
            Rid = ReadScalar(HoconConfig.FindTopLevel(rawRoot, "rid")),
        };
        var sourceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawSource in ReadRawSources(rawRoot))
        {
            var id = rawSource.String("id");
            rawSource.EnsureUniqueFields(path, id);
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

        ReadSpecs(rawRoot, "sei", config.Sei, path);
        ReadOrigins(rawRoot, config, path);
        EnsureUniqueDirect(config, path);
        return config;
    }

    internal sealed class RawSource
    {
        private readonly List<KeyValuePair<string, HoconValue>> _fields = [];

        public IReadOnlyList<KeyValuePair<string, HoconValue>> Fields => _fields;

        public void Merge(HoconObject source)
        {
            foreach (var pair in source)
            {
                _fields.Add(new KeyValuePair<string, HoconValue>(pair.Key, pair.Value.Value));
            }
        }

        public void EnsureUniqueFields(string path, string? id)
        {
            var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in _fields)
            {
                if (seen.TryGetValue(field.Key, out var existing))
                {
                    throw new SeikoException(
                        $"{path}: source '{id ?? "?"}': duplicate field '{field.Key}' conflicts with '{existing}'",
                        "config"
                    );
                }

                seen[field.Key] = field.Key;
            }
        }

        public string? String(string name) => ReadScalar(Value(name));

        public List<string> StringList(string name)
        {
            var value = Value(name);
            if (
                value is null
                || value.Type != HoconType.Array
                || !value.TryGetArray(out var items)
            )
            {
                return [];
            }

            var values = new List<string>();
            foreach (var item in items)
            {
                if (!HoconConfig.TryGetStringItem(item, out var text) || text is null)
                {
                    continue;
                }

                var trimmed = text.Trim();
                if (
                    trimmed.Length > 0
                    && !values.Contains(trimmed, StringComparer.OrdinalIgnoreCase)
                )
                {
                    values.Add(trimmed);
                }
            }

            return values;
        }

        public (bool Declared, List<string> Values) ReadMirrors(string path, string id)
        {
            var value = Value("mirrors");
            if (value is null)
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
                if (!HoconConfig.TryGetStringItem(item, out var mirror))
                {
                    throw InvalidMirrors(path, id);
                }

                mirrors.Add(mirror?.Trim() ?? "");
            }

            return (true, mirrors);
        }

        private HoconValue? Value(string name)
        {
            foreach (var field in _fields)
            {
                if (string.Equals(field.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    return field.Value;
                }
            }

            return null;
        }
    }

    private static string? ReadScalar(HoconValue? value)
    {
        if (value is null)
        {
            return null;
        }

        if (value.Type == HoconType.String && value.TryGetString(out var text))
        {
            return text;
        }

        // Keep the literal spelling of non-string scalars. HOCON numbers such
        // as `version = 1.2` or `1.0` are version constraints, so reparsing
        // them through int or a numeric type would silently change or drop
        // the declared range.
        return value.Type is HoconType.Number or HoconType.Boolean ? value.Raw : null;
    }

    private static List<HoconObject?> ReadSectionEntries(HoconValue? value)
    {
        var entries = new List<HoconObject?>();
        if (value is null)
        {
            return entries;
        }

        if (value.Type == HoconType.Array && value.TryGetArray(out var items))
        {
            foreach (var item in items)
            {
                entries.Add(
                    item.Type == HoconType.Object && item.TryGetObject(out var entry)
                        ? entry
                        : null
                );
            }
        }
        else if (value.Type == HoconType.Object && value.TryGetObject(out var fields))
        {
            foreach (var pair in fields)
            {
                entries.Add(
                    pair.Value.Value.Type == HoconType.Object
                    && pair.Value.Value.TryGetObject(out var entry)
                        ? entry
                        : null
                );
            }
        }

        return entries;
    }

    private static List<string> ReadScalarChildren(HoconValue? value)
    {
        var values = new List<string>();
        if (value is null)
        {
            return values;
        }

        if (value.Type == HoconType.Array && value.TryGetArray(out var items))
        {
            foreach (var item in items)
            {
                if (ReadScalar(item) is { } text && !string.IsNullOrWhiteSpace(text))
                {
                    values.Add(text);
                }
            }
        }
        else if (value.Type == HoconType.Object && value.TryGetObject(out var fields))
        {
            foreach (var pair in fields)
            {
                if (ReadScalar(pair.Value.Value) is { } text && !string.IsNullOrWhiteSpace(text))
                {
                    values.Add(text);
                }
            }
        }

        return values;
    }

    // HOCON keys keep their spelling, while the configuration view matches
    // them case-insensitively. Merge every `sources` spelling by array index
    // or object key, and read all source fields from the merged raw entry so
    // identity, mirrors and token hosts can never drift apart.
    internal static List<RawSource> ReadRawSources(HoconRoot root)
    {
        var byKey = new Dictionary<string, RawSource>(StringComparer.OrdinalIgnoreCase);

        RawSource Entry(string key)
        {
            if (!byKey.TryGetValue(key, out var entry))
            {
                entry = new RawSource();
                byKey[key] = entry;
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

        return byKey
            .OrderBy(pair => pair.Key, Comparer<string>.Create(HoconConfig.CompareKeys))
            .Select(pair => pair.Value)
            .ToList();
    }

    private static SeikoException InvalidMirrors(string path, string id) =>
        new($"{path}: source '{id}': mirrors must be an array of strings", "config");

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

    private static void ReadOrigins(HoconRoot root, SeikoConfig config, string path)
    {
        foreach (var entry in ReadSectionEntries(HoconConfig.FindTopLevel(root, "origin")))
        {
            var name = ReadScalar(entry is null ? null : HoconConfig.FindField(entry, "name"));
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new SeikoException($"{path}: each origin entry needs a name", "config");
            }

            var paths = ReadScalarChildren(entry is null ? null : HoconConfig.FindField(entry, "paths"))
                .Select(value => value.Trim())
                .Where(value => !string.IsNullOrWhiteSpace(value))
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

            var selectors = ReadSectionEntries(
                    entry is null ? null : HoconConfig.FindField(entry, "selectors")
                )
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

    private static OriginSelector ReadSelector(HoconObject? entry)
    {
        var prerequisites = ReadSectionEntries(
                entry is null ? null : HoconConfig.FindField(entry, "prerequisites")
            )
            .Select(item => new SeiDependency
            {
                Name =
                    ReadScalar(item is null ? null : HoconConfig.FindField(item, "name"))
                    ?? "",
                Version = ReadScalar(item is null ? null : HoconConfig.FindField(item, "version")),
            })
            .ToList();
        return new OriginSelector
        {
            Rid = ReadScalar(entry is null ? null : HoconConfig.FindField(entry, "rid")),
            Prerequisites = prerequisites,
        };
    }

    private static void ReadSpecs(
        HoconRoot root,
        string sectionName,
        List<SeiSpec> specs,
        string path
    )
    {
        foreach (var entry in ReadSectionEntries(HoconConfig.FindTopLevel(root, sectionName)))
        {
            var name = ReadScalar(entry is null ? null : HoconConfig.FindField(entry, "name"));
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new SeikoException(
                    $"{path}: each {sectionName} entry needs a name",
                    "config"
                );
            }

            specs.Add(
                new SeiSpec
                {
                    Name = name,
                    Version = ReadScalar(entry is null ? null : HoconConfig.FindField(entry, "version")),
                }
            );
        }
    }
}
