namespace Seiko;

// Shared contract for operations that have a write branch: report without
// touching disk, preview the mutation without touching disk, or apply it.
// Tool dispatch and library entrypoints both choose from this enum so a
// preview cannot drift from the real write.
public enum ExecutionMode
{
    ReadOnly,
    Preview,
    Apply,
}
