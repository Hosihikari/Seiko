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

        HoconDocument? document = null;
        try
        {
            document = HoconText.ParseDocument(text);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException) { }

        return LoadParsed(rawRoot, path, requireSources, document);
    }

    internal static SeikoConfig LoadParsed(
        HoconRoot rawRoot,
        string path,
        bool requireSources = true,
        HoconDocument? document = null
    )
    {
        ValidateTopLevelAliases(rawRoot, path);

        var schemaText = HoconConfig.ReadScalar(HoconConfig.FindTopLevel(rawRoot, "schemaVersion"));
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
        foreach (var rawSource in ReadRawSources(rawRoot, document))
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
            if (value is null || value.Type != HoconType.Array || !value.TryGetArray(out var items))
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

    private static void AccumulateEntries(HoconValue value, Dictionary<string, SectionEntry> byKey)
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

        static bool IsNullValue(HoconValue candidate) =>
            candidate.Children.Any(child => child is HoconNull);

        if (value.Type == HoconType.Array && value.TryGetArray(out var items))
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i].Type == HoconType.Empty || IsNullValue(items[i]))
                {
                    continue;
                }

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
                // HOCON null overrides an earlier object member; it removes the
                // source entry rather than producing an empty declaration. An
                // unresolved optional substitution is empty in the same sense;
                // explicit empty objects, strings and arrays remain invalid
                // source entries.
                if (
                    pair.Value.Value.Type == HoconType.Empty
                    || IsNullValue(pair.Value.Value)
                )
                {
                    continue;
                }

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
            .Values.OrderBy(entry => entry.Key, Comparer<string>.Create(HoconConfig.CompareKeys))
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

    private sealed record KeyedScalar(string Key, string? Value);

    private static List<KeyedScalar> ReadKeyedScalars(
        HoconValue? value,
        string path,
        string? context
    )
    {
        var entries = new List<KeyedScalar>();
        if (value is null)
        {
            return entries;
        }

        if (value.Type == HoconType.Array && value.TryGetArray(out var items))
        {
            for (var i = 0; i < items.Count; i++)
            {
                entries.Add(
                    new KeyedScalar(
                        i.ToString(CultureInfo.InvariantCulture),
                        HoconConfig.ReadScalar(items[i])
                    )
                );
            }
        }
        else if (value.Type == HoconType.Object && value.TryGetObject(out var fields))
        {
            var unique = HoconConfig.UniqueFields(fields, path, context);
            foreach (
                var pair in unique.OrderBy(
                    pair => pair.Key,
                    Comparer<string>.Create(CompareConfigKeys)
                )
            )
            {
                entries.Add(new KeyedScalar(pair.Key, HoconConfig.ReadScalar(pair.Value)));
            }
        }
        else
        {
            throw new SeikoException($"{path}: {context} must be an array or object", "config");
        }

        return entries;
    }

    private static List<(string Key, SectionEntry Entry)> ReadKeyedSelectors(
        HoconValue? value,
        string path,
        string originName,
        Dictionary<string, SectionEntry> byKey
    )
    {
        SectionEntry Entry(string key)
        {
            if (!byKey.TryGetValue(key, out var existing))
            {
                existing = new SectionEntry(key);
                byKey[key] = existing;
            }

            return existing;
        }

        if (value is not null)
        {
            if (value.Type == HoconType.Array && value.TryGetArray(out var items))
            {
                for (var i = 0; i < items.Count; i++)
                {
                    var key = i.ToString(CultureInfo.InvariantCulture);
                    if (items[i].Type != HoconType.Object || !items[i].TryGetObject(out var item))
                    {
                        throw InvalidSelector(path, originName, key);
                    }

                    Entry(key).Fields.Merge(item);
                }
            }
            else if (value.Type == HoconType.Object && value.TryGetObject(out var fields))
            {
                foreach (var pair in fields)
                {
                    if (
                        pair.Value.Value.Type != HoconType.Object
                        || !pair.Value.Value.TryGetObject(out var item)
                    )
                    {
                        throw InvalidSelector(path, originName, pair.Key);
                    }

                    Entry(pair.Key).Fields.Merge(item);
                }
            }
            else
            {
                throw new SeikoException(
                    $"{path}: origin '{originName}' selectors must be an array or object",
                    "config"
                );
            }
        }

        return OrderEntries(byKey).Select(entry => (entry.Key, entry)).ToList();
    }

    private static void ReadKeyedPrerequisites(
        HoconValue? value,
        string path,
        string originName,
        Dictionary<string, SectionEntry> byKey
    )
    {
        if (value is null)
        {
            return;
        }

        if (value.Type == HoconType.Array && value.TryGetArray(out var items))
        {
            for (var i = 0; i < items.Count; i++)
            {
                var key = i.ToString(CultureInfo.InvariantCulture);
                if (items[i].Type != HoconType.Object || !items[i].TryGetObject(out var item))
                {
                    throw InvalidPrerequisite(path, originName, key);
                }

                SectionEntryFor(byKey, key).Fields.Merge(item);
            }

            return;
        }

        if (value.Type == HoconType.Object && value.TryGetObject(out var fields))
        {
            foreach (var pair in fields)
            {
                if (
                    pair.Value.Value.Type != HoconType.Object
                    || !pair.Value.Value.TryGetObject(out var item)
                )
                {
                    throw InvalidPrerequisite(path, originName, pair.Key);
                }

                SectionEntryFor(byKey, pair.Key).Fields.Merge(item);
            }

            return;
        }

        throw new SeikoException(
            $"{path}: origin '{originName}' prerequisites must be an array or object",
            "config"
        );
    }

    private static SectionEntry SectionEntryFor(Dictionary<string, SectionEntry> byKey, string key)
    {
        if (!byKey.TryGetValue(key, out var entry))
        {
            entry = new SectionEntry(key);
            byKey[key] = entry;
        }

        return entry;
    }

    // The configuration view treats keys such as `1` and `01` as equal, but
    // they remain distinct HOCON keys. Origin paths and selectors are paired by
    // key identity, with an ordinal tie-break so their output order does not
    // depend on declaration order.
    private static int CompareConfigKeys(string? x, string? y)
    {
        var result = HoconConfig.CompareKeys(x, y);
        return result != 0 ? result : StringComparer.Ordinal.Compare(x, y);
    }

    private static SeikoException InvalidPrerequisite(string path, string originName, string key) =>
        new($"{path}: origin '{originName}' prerequisite '{key}' must be an object", "config");

    private static SeikoException InvalidSelector(string path, string originName, string key) =>
        new($"{path}: origin '{originName}' selector '{key}' must be an object", "config");

    // HOCON keys keep their spelling, while the configuration contract matches
    // them case-insensitively. Every `sources` spelling is merged by array
    // index or object key, and all source fields are read from the merged
    // entry so identity, mirrors and token hosts can never drift apart.
    internal static List<RawSource> ReadRawSources(
        HoconRoot root,
        HoconDocument? document = null
    )
    {
        var pending = document is null
            ? null
            : HoconSourceText.PendingOptionalEntryKeys(document, root);
        return ReadSection(root, "sources")
            .Where(entry =>
                entry.Fields.Items.Count > 0
                || pending is null
                || !pending.Contains(entry.Key)
            )
            .Select(entry => new RawSource(entry.Key, entry.Fields))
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
        foreach (var entry in ReadSection(root, "origin"))
        {
            entry.Fields.EnsureUnique(path, $"origin entry '{entry.Key}'");
            var name = entry.Fields.String("name");
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new SeikoException($"{path}: each origin entry needs a name", "config");
            }

            var pathEntries = ReadKeyedScalars(
                entry.Fields.Find("paths"),
                path,
                $"origin '{name}' paths"
            );
            var paths = new List<string>();
            foreach (var pathEntry in pathEntries)
            {
                var stored = pathEntry.Value?.Trim();
                if (string.IsNullOrWhiteSpace(stored))
                {
                    throw new SeikoException(
                        $"{path}: origin '{name}' path '{pathEntry.Key}' must not be empty",
                        "config"
                    );
                }

                // The stored form is always relative to the install root, so a
                // committed lock survives a move; absolute paths and file: URLs
                // are not accepted (ADR-0044).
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

                paths.Add(stored);
            }

            if (paths.Count == 0)
            {
                throw new SeikoException(
                    $"{path}: origin '{name}' needs at least one path",
                    "config"
                );
            }

            var selectorsByKey = new Dictionary<string, SectionEntry>(
                StringComparer.OrdinalIgnoreCase
            );
            var selectorEntries = ReadKeyedSelectors(
                entry.Fields.Find("selectors"),
                path,
                name,
                selectorsByKey
            );
            if (selectorEntries.Count != pathEntries.Count)
            {
                throw new SeikoException(
                    $"{path}: origin '{name}' has {paths.Count} path(s) but {selectorEntries.Count} selector(s)",
                    "config"
                );
            }

            if (pathEntries.Any(pathEntry => !selectorsByKey.ContainsKey(pathEntry.Key)))
            {
                throw new SeikoException(
                    $"{path}: origin '{name}' paths and selectors must use matching keys",
                    "config"
                );
            }

            var selectors = pathEntries
                .Select(pathEntry => ReadSelector(selectorsByKey[pathEntry.Key], name, path))
                .ToList();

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

    private static OriginSelector ReadSelector(SectionEntry entry, string originName, string path)
    {
        entry.Fields.EnsureUnique(path, $"origin '{originName}' selector '{entry.Key}'");
        var prerequisiteByKey = new Dictionary<string, SectionEntry>(
            StringComparer.OrdinalIgnoreCase
        );
        ReadKeyedPrerequisites(
            entry.Fields.Find("prerequisites"),
            path,
            originName,
            prerequisiteByKey
        );
        var prerequisites = OrderEntries(prerequisiteByKey)
            .Select(item =>
            {
                item.Fields.EnsureUnique(path, $"origin '{originName}' prerequisite '{item.Key}'");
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
            Rid = ReadSelectorRid(entry, originName, path),
            Prerequisites = prerequisites,
        };
    }

    private static string? ReadSelectorRid(SectionEntry entry, string originName, string path)
    {
        var value = entry.Fields.Find("rid");
        if (value is null)
        {
            return null;
        }

        if (value.Type is HoconType.Number or HoconType.Boolean)
        {
            return value.Raw;
        }

        if (value.Type == HoconType.String && value.TryGetString(out var text) && text is not null)
        {
            return text;
        }

        throw new SeikoException(
            $"{path}: origin '{originName}' selector '{entry.Key}': rid must be a scalar",
            "config"
        );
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
