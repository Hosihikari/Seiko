using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Seiko;

internal enum IndexParseFailure
{
    None,
    InvalidJson,
    NotObject,
    MissingSchemaVersion,
    UnsupportedSchemaVersion,
    InvalidDocument,
}

// Every reader of index.json, sei/<name>.json, and catalog.json parses the
// document with the same rule: schemaVersion must be an explicit integer equal
// to the current schema. Checking the JSON before deserialization matters
// because the models default schemaVersion to the current version for
// programmatic construction; a missing field would otherwise pass as valid.
internal static class IndexDocument
{
    public static bool TryParseRoot(byte[] bytes, out IndexRoot? index, out string? problem) =>
        TryParseRoot(bytes, out index, out problem, out _);

    public static bool TryParseRoot(
        byte[] bytes,
        out IndexRoot? index,
        out string? problem,
        out IndexParseFailure failure
    ) =>
        TryParse(
            bytes,
            "index",
            "index",
            IndexRoot.CurrentSchemaVersion,
            SeikoJsonContext.Default.IndexRoot,
            out index,
            out problem,
            out failure
        );

    public static bool TryParseSei(byte[] bytes, out SeiIndex? index, out string? problem) =>
        TryParseSei(bytes, out index, out problem, out _);

    public static bool TryParseSei(
        byte[] bytes,
        out SeiIndex? index,
        out string? problem,
        out IndexParseFailure failure
    ) =>
        TryParse(
            bytes,
            "sei index",
            "sei",
            SeiIndex.CurrentSchemaVersion,
            SeikoJsonContext.Default.SeiIndex,
            out index,
            out problem,
            out failure
        );

    public static bool TryParseCatalog(
        byte[] bytes,
        out SeiCatalog? catalog,
        out string? problem
    ) =>
        TryParse(
            bytes,
            "catalog",
            "catalog",
            SeiCatalog.CurrentSchemaVersion,
            SeikoJsonContext.Default.SeiCatalog,
            out catalog,
            out problem,
            out _
        );

    private static bool TryParse<T>(
        byte[] bytes,
        string label,
        string schemaSubject,
        int currentSchemaVersion,
        JsonTypeInfo<T> info,
        out T? document,
        out string? problem,
        out IndexParseFailure failure
    )
        where T : class
    {
        document = null;
        problem = null;
        failure = IndexParseFailure.None;
        try
        {
            using var parsed = JsonDocument.Parse(bytes);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
            {
                problem = $"{label} is not a JSON object";
                failure = IndexParseFailure.NotObject;
                return false;
            }

            if (
                !parsed.RootElement.TryGetProperty("schemaVersion", out var schemaElement)
                || schemaElement.ValueKind != JsonValueKind.Number
                || !schemaElement.TryGetInt32(out var schema)
            )
            {
                problem = $"{label} has no integer schemaVersion";
                failure = IndexParseFailure.MissingSchemaVersion;
                return false;
            }

            if (schema != currentSchemaVersion)
            {
                problem = $"unsupported {schemaSubject} schemaVersion {schema}";
                failure = IndexParseFailure.UnsupportedSchemaVersion;
                return false;
            }

            document = JsonSerializer.Deserialize(bytes, info);
            if (document is null)
            {
                problem = $"invalid {label}";
                failure = IndexParseFailure.InvalidDocument;
                return false;
            }

            return true;
        }
        catch (JsonException ex)
        {
            problem = $"invalid JSON ({ex.Message})";
            failure = IndexParseFailure.InvalidJson;
            return false;
        }
    }
}
