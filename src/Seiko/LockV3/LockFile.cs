using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Seiko.LockV3;

// JSON codec for schemaVersion 3. Reading is strict (unknown/duplicate
// properties, exact types, no nulls, full static validation); writing emits
// the canonical field, list and relation order with LF and two-space indent.
public static class LockFile
{
    public static SeikoLock? Read(string path)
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

        return Parse(bytes, path);
    }

    public static SeikoLock Parse(string json, string? sourcePath = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        return Parse(Encoding.UTF8.GetBytes(json), sourcePath);
    }

    internal static SeikoLock Parse(byte[] bytes, string? sourcePath) =>
        Parse(NormalizeBytes(bytes), sourcePath);

    // JSON input normalization shared with the compat reader's schema probe
    // and fallback decoder: a UTF-8 BOM is accepted even though canonical
    // writes omit it (lock-format-v3 §15.1).
    internal static ReadOnlyMemory<byte> NormalizeBytes(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes.AsMemory(3)
            : bytes;

    internal static SeikoLock Parse(ReadOnlyMemory<byte> json, string? sourcePath)
    {
        var label = sourcePath ?? "<memory>";
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new SeikoException(
                $"invalid lock file: {label} ({ex.Message})",
                "lock",
                ex
            );
        }

        using (document)
        {
            try
            {
                var value = ParseDocument(document.RootElement, label);
                try
                {
                    LockValidator.Validate(value);
                }
                catch (SeikoException ex) when (ex.Code == "lock")
                {
                    throw new SeikoException(
                        $"invalid lock file: {label} ({ex.Message})",
                        "lock",
                        ex
                    );
                }

                return value;
            }
            catch (SeikoException ex) when (
                ex.Code == "lock" && !ex.Message.StartsWith("invalid lock file:", StringComparison.Ordinal)
            )
            {
                throw new SeikoException(
                    $"invalid lock file: {label} ({ex.Message})",
                    "lock",
                    ex
                );
            }
        }
    }

    private static SeikoLock ParseDocument(JsonElement root, string label)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw Invalid(label, "root must be an object");
        }

        var raw = CollectProperties(root, label, "lock");
        if (!raw.TryGetValue("schemaVersion", out var versionElement))
        {
            throw Invalid(label, "missing required field 'schemaVersion'");
        }

        var version = ReadInt(versionElement, "schemaVersion", label);
        if (version != SeikoLock.CurrentSchemaVersion)
        {
            throw new SeikoException($"unsupported lock schemaVersion {version}", "io");
        }

        CheckKnownFields(raw, ["schemaVersion", "target", "coverage", "direct", "sei"], label, "lock");
        if (!raw.TryGetValue("direct", out var directElement))
        {
            throw Invalid(label, "missing required field 'direct'");
        }

        if (!raw.TryGetValue("sei", out var seiElement))
        {
            throw Invalid(label, "missing required field 'sei'");
        }

        var target =
            raw.TryGetValue("target", out var targetElement)
                ? ParseTarget(targetElement, label)
                : null;
        var coverage =
            raw.TryGetValue("coverage", out var coverageElement)
                ? ParseCoverage(coverageElement, label)
                : null;

        var direct = ParseDirect(directElement, label);
        var sei = ParseSei(seiElement, label);
        return new SeikoLock
        {
            SchemaVersion = version,
            Target = target,
            Coverage = coverage,
            Direct = direct,
            Sei = sei,
        };
    }

    private static LockTarget ParseTarget(JsonElement element, string label)
    {
        var props = RequireObject(element, "target", label);
        CheckKnownFields(props, ["rids"], label, "target");
        if (!props.TryGetValue("rids", out var ridsElement))
        {
            throw Invalid(label, "missing required field 'target.rids'");
        }

        var rids = ParseRidSet(ridsElement, "target.rids", label);
        if (rids.Count == 0)
        {
            throw Invalid(label, "target.rids must not be empty");
        }

        return new LockTarget { Rids = rids };
    }

    private static LockCoverage ParseCoverage(JsonElement element, string label)
    {
        var props = RequireObject(element, "coverage", label);
        CheckKnownFields(
            props,
            ["supported", "unsupported", "other"],
            label,
            "coverage"
        );
        var supported =
            props.TryGetValue("supported", out var supportedElement)
                ? ParseRidSet(supportedElement, "coverage.supported", label)
                : [];
        var unsupported =
            props.TryGetValue("unsupported", out var unsupportedElement)
                ? ParseRidSet(unsupportedElement, "coverage.unsupported", label)
                : [];
        var other =
            props.TryGetValue("other", out var otherElement)
                ? ReadBool(otherElement, "coverage.other", label)
                : false;

        foreach (var rid in supported)
        {
            if (unsupported.Contains(rid, StringComparer.OrdinalIgnoreCase))
            {
                throw Invalid(
                    label,
                    $"coverage lists '{rid}' in both supported and unsupported"
                );
            }
        }

        if (supported.Count == 0 && !other)
        {
            throw Invalid(label, "coverage must contain at least one valid solution");
        }

        return new LockCoverage
        {
            Supported = supported,
            Unsupported = unsupported,
            Other = other,
        };
    }

    private static List<string> ParseDirect(JsonElement element, string label)
    {
        var array = RequireArray(element, "direct", label);
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in array.EnumerateArray())
        {
            var name = ReadString(item, "direct", label);
            if (!SeiName.IsValid(name))
            {
                throw Invalid(label, $"direct contains invalid package name '{name}'");
            }

            if (!seen.Add(name))
            {
                throw Invalid(label, $"direct contains duplicate package name '{name}'");
            }

            names.Add(name);
        }

        names.Sort(StringComparer.Ordinal);
        return names;
    }

    private static List<LockedSei> ParseSei(JsonElement element, string label)
    {
        var array = RequireArray(element, "sei", label);
        var nodes = new List<LockedSei>();
        foreach (var item in array.EnumerateArray())
        {
            nodes.Add(ParsePackage(item, label));
        }

        return nodes;
    }

    private static LockedSei ParsePackage(JsonElement element, string label)
    {
        var props = RequireObject(element, "sei[]", label);
        CheckKnownFields(
            props,
            [
                "name",
                "version",
                "source",
                "dependencies",
                "prerequisites",
                "optionalPeers",
                "conflicts",
                "artifacts",
            ],
            label,
            "sei[]"
        );

        var name = RequiredString(props, "name", "sei[]", label);
        if (!SeiName.IsValid(name))
        {
            throw Invalid(label, $"invalid package name '{name}'");
        }

        var versionText = RequiredString(props, "version", "sei[]", label);
        var version = LockText.NormalizeVersion(versionText, $"version of {name}");
        var source = RequiredString(props, "source", "sei[]", label);
        if (string.IsNullOrWhiteSpace(source))
        {
            throw Invalid(label, $"{name}: source must not be empty");
        }

        if (!props.TryGetValue("artifacts", out var artifactsElement))
        {
            throw Invalid(label, $"missing required field 'artifacts' for {name}");
        }

        var artifacts = RequireArray(artifactsElement, $"artifacts of {name}", label);
        if (artifacts.GetArrayLength() == 0)
        {
            throw Invalid(label, $"{name}: artifacts must not be empty");
        }

        var isOrigin = string.Equals(source, OriginPaths.SourceId, StringComparison.Ordinal);
        var parsedArtifacts = new List<LockedArtifact>();
        foreach (var artifactElement in artifacts.EnumerateArray())
        {
            parsedArtifacts.Add(ParseArtifact(artifactElement, name, isOrigin, label));
        }

        return new LockedSei
        {
            Name = name,
            Version = version,
            Source = source,
            Dependencies = ParseOptionalRelations(props, "dependencies", name, label),
            Prerequisites = ParseOptionalRelations(props, "prerequisites", name, label),
            OptionalPeers = ParseOptionalRelations(props, "optionalPeers", name, label),
            Conflicts = ParseOptionalRelations(props, "conflicts", name, label),
            Artifacts = parsedArtifacts,
        };
    }

    private static LockedArtifact ParseArtifact(
        JsonElement element,
        string packageName,
        bool isOrigin,
        string label
    )
    {
        var props = RequireObject(element, $"artifact of {packageName}", label);
        CheckKnownFields(
            props,
            [
                "rid",
                "sha256",
                "group",
                "originPath",
                "when",
                "dependencies",
                "prerequisites",
                "optionalPeers",
                "conflicts",
            ],
            label,
            $"artifact of {packageName}"
        );

        string? rid = null;
        if (props.TryGetValue("rid", out var ridElement))
        {
            var text = ReadString(ridElement, "artifact.rid", label);
            var trimmed = text.Trim();
            if (trimmed.Length == 0)
            {
                throw Invalid(label, $"{packageName}: artifact rid must not be empty");
            }

            rid = trimmed == "*" ? null : LockText.NormalizeConcreteRid(trimmed, "artifact rid");
        }

        var shaText = RequiredString(props, "sha256", "artifact", label);
        var sha = LockText.NormalizeSha256(shaText, $"{packageName} artifact sha256");

        int? group = null;
        if (props.TryGetValue("group", out var groupElement))
        {
            group = ReadInt(groupElement, "artifact.group", label);
            if (group < 0)
            {
                throw Invalid(label, $"{packageName}: artifact group must not be negative");
            }
        }

        string? originPath = null;
        if (props.TryGetValue("originPath", out var originElement))
        {
            originPath = ReadString(originElement, "artifact.originPath", label);
            if (string.IsNullOrWhiteSpace(originPath))
            {
                throw Invalid(label, $"{packageName}: artifact originPath must not be empty");
            }

            LockText.EnsureStoredOriginPath(originPath, $"{packageName} originPath");
        }

        if (isOrigin && originPath is null)
        {
            throw Invalid(label, $"{packageName}: origin artifact requires originPath");
        }

        if (!isOrigin && originPath is not null)
        {
            throw Invalid(label, $"{packageName}: originPath requires source 'origin'");
        }

        var when =
            props.TryGetValue("when", out var whenElement)
                ? ParseWhen(whenElement, packageName, label)
                : null;

        return new LockedArtifact
        {
            Rid = rid,
            Sha256 = sha,
            Group = group,
            OriginPath = originPath,
            When = when,
            Dependencies = ParseOptionalRelations(props, "dependencies", packageName, label),
            Prerequisites = ParseOptionalRelations(props, "prerequisites", packageName, label),
            OptionalPeers = ParseOptionalRelations(props, "optionalPeers", packageName, label),
            Conflicts = ParseOptionalRelations(props, "conflicts", packageName, label),
        };
    }

    private static LockWhen ParseWhen(JsonElement element, string packageName, string label)
    {
        var props = RequireObject(element, $"when of {packageName}", label);
        CheckKnownFields(props, ["rids", "other"], label, $"when of {packageName}");
        var rids =
            props.TryGetValue("rids", out var ridsElement)
                ? ParseRidSet(ridsElement, $"{packageName}.when.rids", label)
                : [];
        var other =
            props.TryGetValue("other", out var otherElement)
                ? ReadBool(otherElement, $"{packageName}.when.other", label)
                : false;
        if (rids.Count == 0 && !other)
        {
            throw Invalid(label, $"{packageName}: when condition must not be empty");
        }

        return new LockWhen { Rids = rids, Other = other };
    }

    private static List<string> ParseRidSet(
        JsonElement element,
        string what,
        string label
    )
    {
        var array = RequireArray(element, what, label);
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in array.EnumerateArray())
        {
            var text = ReadString(item, what, label);
            var normalized = LockText.NormalizeConcreteRid(text, what);
            if (!seen.Add(normalized))
            {
                throw Invalid(label, $"{what} contains duplicate RID '{normalized}'");
            }

            result.Add(normalized);
        }

        result.Sort(StringComparer.Ordinal);
        return result;
    }

    private static IReadOnlyList<SeiDependency> ParseOptionalRelations(
        Dictionary<string, JsonElement> props,
        string field,
        string packageName,
        string label
    )
    {
        if (!props.TryGetValue(field, out var element))
        {
            return [];
        }

        var array = RequireArray(element, $"{packageName}.{field}", label);
        var relations = new List<SeiDependency>();
        foreach (var item in array.EnumerateArray())
        {
            var text = ReadString(item, $"{packageName}.{field}", label);
            if (!LockRelations.TryDecode(text, out var relation, out var error))
            {
                throw Invalid(label, $"{packageName}.{field}: {error}");
            }

            relations.Add(relation);
        }

        return LockRelations.Canonicalize(relations, $"{packageName}.{field}");
    }

    private static string RequiredString(
        Dictionary<string, JsonElement> props,
        string field,
        string context,
        string label
    )
    {
        if (!props.TryGetValue(field, out var element))
        {
            throw Invalid(label, $"missing required field '{field}' in {context}");
        }

        return ReadString(element, field, label);
    }

    private static Dictionary<string, JsonElement> RequireObject(
        JsonElement element,
        string what,
        string label
    )
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw Invalid(label, $"{what} must be an object");
        }

        return CollectProperties(element, label, what);
    }

    private static JsonElement RequireArray(
        JsonElement element,
        string what,
        string label
    )
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            throw Invalid(label, $"{what} must be an array");
        }

        return element;
    }

    private static string ReadString(JsonElement element, string what, string label)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            throw Invalid(label, $"{what} must be a string");
        }

        return element.GetString() ?? throw Invalid(label, $"{what} must not be null");
    }

    private static bool ReadBool(JsonElement element, string what, string label)
    {
        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Invalid(label, $"{what} must be a boolean"),
        };
    }

    private static int ReadInt(JsonElement element, string what, string label)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var value))
        {
            throw Invalid(label, $"{what} must be an integer");
        }

        return value;
    }

    private static Dictionary<string, JsonElement> CollectProperties(
        JsonElement element,
        string label,
        string what
    )
    {
        var props = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!props.TryAdd(property.Name, property.Value))
            {
                throw Invalid(label, $"{what}: duplicate JSON property '{property.Name}'");
            }
        }

        return props;
    }

    private static void CheckKnownFields(
        Dictionary<string, JsonElement> props,
        IReadOnlyList<string> allowed,
        string label,
        string what
    )
    {
        foreach (var name in props.Keys)
        {
            if (!allowed.Contains(name, StringComparer.Ordinal))
            {
                throw Invalid(label, $"{what}: unknown field '{name}'");
            }
        }
    }

    private static SeikoException Invalid(string label, string message) =>
        new($"invalid lock file: {label} ({message})", "lock");

    public static string Serialize(SeikoLock value)
    {
        ArgumentNullException.ThrowIfNull(value);
        LockValidator.Validate(value);
        using var buffer = new MemoryStream();
        using (
            var writer = new Utf8JsonWriter(
                buffer,
                new JsonWriterOptions
                {
                    Indented = true,
                    IndentCharacter = ' ',
                    IndentSize = 2,
                    NewLine = "\n",
                }
            )
        )
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", SeikoLock.CurrentSchemaVersion);

            if (value.Target is { } target)
            {
                writer.WritePropertyName("target");
                writer.WriteStartObject();
                WriteRidArray(writer, "rids", target.Rids, "target.rids");
                writer.WriteEndObject();
            }
            else if (value.Coverage is { } coverage)
            {
                var supported = NormalizedRids(coverage.Supported, "coverage.supported");
                var unsupported = NormalizedRids(coverage.Unsupported, "coverage.unsupported");
                if (!(supported.Count == 0 && unsupported.Count == 0 && coverage.Other))
                {
                    writer.WritePropertyName("coverage");
                    writer.WriteStartObject();
                    if (supported.Count > 0)
                    {
                        WriteStringArray(writer, "supported", supported);
                    }

                    if (unsupported.Count > 0)
                    {
                        WriteStringArray(writer, "unsupported", unsupported);
                    }

                    if (coverage.Other)
                    {
                        writer.WriteBoolean("other", true);
                    }

                    writer.WriteEndObject();
                }
            }

            WriteStringArray(
                writer,
                "direct",
                (value.Direct ?? []).OrderBy(name => name, StringComparer.Ordinal)
            );
            writer.WritePropertyName("sei");
            writer.WriteStartArray();
            foreach (
                var package in (value.Sei ?? [])
                    .OrderBy(NodeSortKey, StringComparer.Ordinal)
            )
            {
                WritePackage(writer, package);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static void Write(string path, SeikoLock value)
    {
        var json = Serialize(value);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    private static void WritePackage(Utf8JsonWriter writer, LockedSei package)
    {
        writer.WriteStartObject();
        writer.WriteString("name", package.Name);
        writer.WriteString(
            "version",
            LockText.NormalizeVersion(package.Version, $"version of {package.Name}")
        );
        writer.WriteString("source", package.Source);
        WriteRelations(writer, "dependencies", package.Dependencies, $"{package.Name}.dependencies");
        WriteRelations(
            writer,
            "prerequisites",
            package.Prerequisites,
            $"{package.Name}.prerequisites"
        );
        WriteRelations(
            writer,
            "optionalPeers",
            package.OptionalPeers,
            $"{package.Name}.optionalPeers"
        );
        WriteRelations(writer, "conflicts", package.Conflicts, $"{package.Name}.conflicts");
        writer.WritePropertyName("artifacts");
        writer.WriteStartArray();
        foreach (
            var artifact in (package.Artifacts ?? [])
                .OrderBy(ArtifactSortKey, StringComparer.Ordinal)
        )
        {
            WriteArtifact(writer, package, artifact);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteArtifact(
        Utf8JsonWriter writer,
        LockedSei package,
        LockedArtifact artifact
    )
    {
        writer.WriteStartObject();
        if (artifact.Rid is { } rid)
        {
            var trimmed = rid.Trim();
            if (trimmed.Length > 0 && trimmed != "*")
            {
                writer.WriteString(
                    "rid",
                    LockText.NormalizeConcreteRid(trimmed, $"{package.Name} rid")
                );
            }
        }

        writer.WriteString(
            "sha256",
            LockText.NormalizeSha256(artifact.Sha256, $"{package.Name} sha256")
        );
        if (artifact.Group is { } group)
        {
            writer.WriteNumber("group", group);
        }

        if (artifact.OriginPath is { } originPath)
        {
            writer.WriteString("originPath", originPath);
        }

        if (artifact.When is { } when)
        {
            writer.WritePropertyName("when");
            writer.WriteStartObject();
            var rids = NormalizedRids(when.Rids, $"{package.Name} when.rids");
            if (rids.Count > 0)
            {
                WriteStringArray(writer, "rids", rids);
            }

            if (when.Other)
            {
                writer.WriteBoolean("other", true);
            }

            writer.WriteEndObject();
        }

        WriteRelations(
            writer,
            "dependencies",
            artifact.Dependencies,
            $"{package.Name}.artifact.dependencies"
        );
        WriteRelations(
            writer,
            "prerequisites",
            artifact.Prerequisites,
            $"{package.Name}.artifact.prerequisites"
        );
        WriteRelations(
            writer,
            "optionalPeers",
            artifact.OptionalPeers,
            $"{package.Name}.artifact.optionalPeers"
        );
        WriteRelations(
            writer,
            "conflicts",
            artifact.Conflicts,
            $"{package.Name}.artifact.conflicts"
        );
        writer.WriteEndObject();
    }

    private static void WriteRelations(
        Utf8JsonWriter writer,
        string name,
        IEnumerable<SeiDependency>? relations,
        string what
    )
    {
        var encoded = LockRelations.EncodeAll(relations, what);
        if (encoded.Count > 0)
        {
            WriteStringArray(writer, name, encoded);
        }
    }

    private static void WriteRidArray(
        Utf8JsonWriter writer,
        string name,
        IEnumerable<string> rids,
        string what
    ) => WriteStringArray(writer, name, NormalizedRids(rids, what));

    private static List<string> NormalizedRids(IEnumerable<string>? rids, string what)
    {
        if (rids is null)
        {
            throw LockText.Invalid($"{what} must not be null");
        }

        return rids
            .Select(rid => LockText.NormalizeConcreteRid(rid, what))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(rid => rid, StringComparer.Ordinal)
            .ToList();
    }

    private static void WriteStringArray(
        Utf8JsonWriter writer,
        string name,
        IEnumerable<string> values
    )
    {
        writer.WritePropertyName(name);
        writer.WriteStartArray();
        foreach (var value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }

    private static string NodeSortKey(LockedSei package) =>
        string.Join(
            "\u001f",
            package.Name,
            LockText.VersionKey(package.Version),
            package.Source,
            LockRelations.Key(package.Dependencies, $"{package.Name}.dependencies"),
            LockRelations.Key(package.Prerequisites, $"{package.Name}.prerequisites"),
            LockRelations.Key(package.OptionalPeers, $"{package.Name}.optionalPeers"),
            LockRelations.Key(package.Conflicts, $"{package.Name}.conflicts"),
            string.Join(
                "\u001e",
                (package.Artifacts ?? [])
                    .OrderBy(ArtifactSortKey, StringComparer.Ordinal)
                    .Select(ArtifactSortKey)
            )
        );

    private static string ArtifactSortKey(LockedArtifact artifact) =>
        string.Join(
            "\u001f",
            artifact.Rid is null || artifact.Rid.Trim() == "*"
                ? ""
                : LockText.NormalizeConcreteRid(artifact.Rid, "artifact rid"),
            LockText.NormalizeSha256(artifact.Sha256, "artifact sha256"),
            artifact.Group?.ToString("D10") ?? "",
            artifact.OriginPath ?? "",
            artifact.When is null
                ? ""
                : string.Join(
                    ",",
                    NormalizedRids(artifact.When.Rids, "when.rids")
                ) + (artifact.When.Other ? "\u0001other" : ""),
            LockRelations.Key(artifact.Dependencies, "artifact dependencies"),
            LockRelations.Key(artifact.Prerequisites, "artifact prerequisites"),
            LockRelations.Key(artifact.OptionalPeers, "artifact optionalPeers"),
            LockRelations.Key(artifact.Conflicts, "artifact conflicts")
        );
}
