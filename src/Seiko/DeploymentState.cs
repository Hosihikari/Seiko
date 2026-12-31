namespace Seiko;

// Shared rules for the local deployment state. Version 4 records the actual
// deployed RID; the transitional version 3 state may be read for its file
// records, but its RID is absent and must never be guessed (ADR-0047).
internal static class DeploymentState
{
    public static bool IsReadableSchema(int schemaVersion) =>
        schemaVersion is LocalState.PreviousSchemaVersion or LocalState.CurrentSchemaVersion;

    public static string? TryNormalizeRid(string? rid)
    {
        if (string.IsNullOrWhiteSpace(rid))
        {
            return null;
        }

        var trimmed = rid.Trim();
        return trimmed == "*" ? null : trimmed.ToLowerInvariant();
    }

    public static string NormalizeRid(string? rid, string what) =>
        TryNormalizeRid(rid)
        ?? throw new SeikoException($"{what} is not a concrete RID", "deploy");

    public static void RequireRecordedRid(LocalState state, string what)
    {
        if (
            state.SchemaVersion == LocalState.CurrentSchemaVersion
            && TryNormalizeRid(state.Rid) is null
        )
        {
            throw new SeikoException($"{what} has no rid", "io");
        }
    }
}
