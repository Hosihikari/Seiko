using System.Globalization;
using Hocon;

namespace Seiko;

public static class ConfigLoader
{
    private static readonly HashSet<string> s_mergeableSections = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        "sources",
        "sei",
        "origin",
    };

    public static SeikoConfig Load(string root, bool requireSources = true) =>
        LoadPath(Path.Combine(root, "seiko.conf"), requireSources);

    internal static SeikoConfig LoadPath(string path, bool requireSources = true)
    {
        if (!File.Exists(path))
        {
            throw new SeikoException($"missing {path}; run `sk init` or pass --root", "config");
        }

        return LoadText(File.ReadAllText(path), path, requireSources);
    }

    internal static SeikoConfig LoadText(string text, string path, bool requireSources = true)
    {
        HoconRoot rawRoot;
        try
        {
            rawRoot = HoconConfig.Parse(text);
        }
        catch (Exception ex)
        {
            throw new SeikoException($"{path}: {ex.Message}", "config", ex);
        }

        return LoadParsed(rawRoot, path, requireSources);
    }

    internal static SeikoConfig LoadParsed(
        HoconRoot rawRoot,
        string path,
        bool requireSources = true
    )
    {
        ValidateTopLevelAliases(rawRoot, path);

        var schemaText = HoconConfig.ReadScalar(
            HoconConfig.FindTopLevel(rawRoot, "schemaVersion")
        );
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
            Rid = HoconConfig.ReadScalar(HoconConfig.FindTopLevel(rawRoot, "rid")),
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

    private static void ValidateTopLevelAliases(HoconRoot root, string path)
    {
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in root.AsEnumerable())
        {
            if (s_mergeableSections.Contains(pair.Key))
            {
                continue;
            }

            if (seen.TryGetValue(pair.Key, out var existing))
            {
                throw HoconConfig.DuplicateField(path, null, pair.Key, existing);
            }

            seen[pair.Key] = pair.Key;
        }
    }

    internal sealed class RawSource
    {
        private readonly HoconFields _fields;

        public RawSource(string key, HoconFields fields)
        {
            Key = key;
            _fields = fields;
        }

        public string Key { get; }

        public IReadOnlyList<KeyValuePair<string, HoconValue>> Fields => _fields.Items;

        public void EnsureUniqueFields(string path, string? id) =>
            _fields.EnsureUnique(path, $"source '{id ?? "?"}'");

        public string? String(string name) => _fields.String(name);

        public List<string> StringList(string name)
        {
            var value = _fields.Find(name);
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
            var value = _fields.Find("mirrors");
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
    }

    private sealed class SectionEntry(string key)
    {
        public string Key { get; } = key;
        public HoconFields Fields { get; } = new();
    }

    private static void AccumulateEntries(
        HoconValue value,
        Dictionary<string, SectionEntry> byKey
    )
    {
        SectionEntry Entry(string key)
        {
            if (!byKey.TryGetValue(key, out var entry))
            {
                entry = new SectionEntry(key);
                byKey[key] = entry;
            }

            return entry;
        }

        if (value.Type == HoconType.Array && value.TryGetArray(out var items))
        {
            for (var i = 0; i < items.Count; i++)
            {
                var entry = Entry(i.ToString(CultureInfo.InvariantCulture));
                if (items[i].Type == HoconType.Object && items[i].TryGetObject(out var item))
                {
                    entry.Fields.Merge(item);
                }
            }
        }
        else if (value.Type == HoconType.Object && value.TryGetObject(out var fields))
        {
            foreach (var pair in fields)
            {
                var entry = Entry(pair.Key);
                if (
                    pair.Value.Value.Type == HoconType.Object
                    && pair.Value.Value.TryGetObject(out var item)
                )
                {
                    entry.Fields.Merge(item);
                }
            }
        }
    }

    private static List<SectionEntry> OrderEntries(Dictionary<string, SectionEntry> byKey) =>
        byKey
            .Values.OrderBy(
                entry => entry.Key,
                Comparer<string>.Create(HoconConfig.CompareKeys)
            )
            .ToList();

    private static List<SectionEntry> ReadSection(HoconRoot root, string sectionName)
    {
        var byKey = new Dictionary<string, SectionEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in root.AsEnumerable())
        {
            if (string.Equals(pair.Key, sectionName, StringComparison.OrdinalIgnoreCase))
            {
                AccumulateEntries(pair.Value.Value, byKey);
            }
        }

        return OrderEntries(byKey);
    }

    private static List<SectionEntry> ReadEntries(HoconValue? value)
    {
        var byKey = new Dictionary<string, SectionEntry>(StringComparer.OrdinalIgnoreCase);
        if (value is not null)
        {
            AccumulateEntries(value, byKey);
        }

        return OrderEntries(byKey);
    }

    private static List<string> ReadScalarChildren(
        HoconValue? value,
        string path,
        string? context
    )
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
                if (
                    HoconConfig.ReadScalar(item) is { } text
                    && !string.IsNullOrWhiteSpace(text)
                )
                {
                    values.Add(text);
                }
            }
        }
        else if (value.Type == HoconType.Object && value.TryGetObject(out var fields))
        {
            var unique = HoconConfig.UniqueFields(fields, path, context);
            unique.Sort((left, right) => HoconConfig.CompareKeys(left.Key, right.Key));
            foreach (var pair in unique)
            {
                if (
                    HoconConfig.ReadScalar(pair.Value) is { } text
                    && !string.IsNullOrWhiteSpace(text)
                )
                {
                    values.Add(text);
                }
            }
        }

        return values;
    }

    // HOCON keys keep their spelling, while the configuration contract matches
    // them case-insensitively. Every `sources` spelling is merged by array
    // index or object key, and all source fields are read from the merged
    // entry so identity, mirrors and token hosts can never drift apart.
    internal static List<RawSource> ReadRawSources(HoconRoot root) =>
        ReadSection(root, "sources")
            .Select(entry => new RawSource(entry.Key, entry.Fields))
            .ToList();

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
        foreach (var entry in ReadSection(root, "origin"))
        {
            entry.Fields.EnsureUnique(path, $"origin entry '{entry.Key}'");
            var name = entry.Fields.String("name");
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new SeikoException($"{path}: each origin entry needs a name", "config");
            }

            var paths = ReadScalarChildren(
                    entry.Fields.Find("paths"),
                    path,
                    $"origin '{name}' paths"
                )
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

            var selectors = ReadEntries(entry.Fields.Find("selectors"))
                .Select(selector => ReadSelector(selector, name, path))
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

    private static OriginSelector ReadSelector(
        SectionEntry entry,
        string originName,
        string path
    )
    {
        entry.Fields.EnsureUnique(path, $"origin '{originName}' selector '{entry.Key}'");
        var prerequisites = ReadEntries(entry.Fields.Find("prerequisites"))
            .Select(item =>
            {
                item.Fields.EnsureUnique(
                    path,
                    $"origin '{originName}' prerequisite '{item.Key}'"
                );
                var prerequisiteName = item.Fields.String("name");
                if (string.IsNullOrWhiteSpace(prerequisiteName))
                {
                    throw new SeikoException(
                        $"{path}: origin '{originName}' prerequisite '{item.Key}' needs a name",
                        "config"
                    );
                }

                return new SeiDependency
                {
                    Name = prerequisiteName,
                    Version = HoconConfig.ReadVersion(
                        item.Fields,
                        path,
                        $"origin '{originName}' prerequisite '{item.Key}'"
                    ),
                };
            })
            .ToList();
        return new OriginSelector
        {
            Rid = entry.Fields.String("rid"),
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
        foreach (var entry in ReadSection(root, sectionName))
        {
            entry.Fields.EnsureUnique(path, $"{sectionName} entry '{entry.Key}'");
            var name = entry.Fields.String("name");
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
                    Version = HoconConfig.ReadVersion(
                        entry.Fields,
                        path,
                        $"{sectionName} entry '{entry.Key}'"
                    ),
                }
            );
        }
    }
}
