using System.Text.Json.Serialization;

namespace Seiko;

// Platform context shared by CLI JSON and MCP. `mode` is derived from the
// lock's coverage restriction; `rid` is the current operation/query platform;
// `installedRid` exists only when an actual deployment platform is recorded
// (a transitional v3 state or a missing state omits it rather than guessing).
public sealed record PlatformContext(
    string Mode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? Rid = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? InstalledRid = null
);

public sealed record PlatformContextAll(string Mode);

public sealed record QueryDiagnostic(string Kind, string Message);

// One structured preview change. Lock changes are platform-qualified (or a
// coverage entry with no platform); deployment changes name the platform
// receiving the deployment. `indexVerified` is false for local origin files.
public sealed record PreviewChange(
    string Action,
    string? Name,
    string? From,
    string? To,
    string? Source,
    string? Artifact,
    bool IndexVerified = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? Platform = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? Message = null
);

public sealed record ListPackage(
    string Name,
    string? Installed,
    string? Locked,
    string Status,
    string? Source,
    bool Direct,
    Dictionary<string, string>? Selectors
);

public sealed record ListTarget(string Rid, List<ListPackage> Packages);

public sealed record ListOther(List<ListPackage> Packages);

public sealed record ListResult(
    PlatformContext Platform,
    List<ListPackage> Packages,
    List<QueryDiagnostic> Diagnostics
);

public sealed record ListAllResult(
    PlatformContextAll Platform,
    List<ListTarget> Targets,
    ListOther Other,
    List<QueryDiagnostic> Diagnostics
);

public sealed record OutdatedResult(
    PlatformContext Platform,
    List<OutdatedSei> Packages,
    List<QueryDiagnostic> Diagnostics
);

public sealed record OutdatedTarget(string Rid, List<OutdatedSei> Packages);

public sealed record OutdatedOther(List<OutdatedSei> Packages);

public sealed record OutdatedAllResult(
    PlatformContextAll Platform,
    List<OutdatedTarget> Targets,
    OutdatedOther Other,
    List<QueryDiagnostic> Diagnostics
);

public sealed record AuditFindingView(
    string Name,
    string Version,
    string Source,
    string Kind,
    string? Severity,
    string? Url,
    string? Fix,
    List<string> Platforms
);

public sealed record AuditUnknownView(
    string Name,
    string Version,
    string Source,
    List<string> Platforms
);

public sealed record AuditQueryResult(
    PlatformContext Platform,
    List<AuditFindingView> Findings,
    List<AuditUnknownView> Unknown,
    List<QueryDiagnostic> Diagnostics
);

public sealed record WhyResult(
    PlatformContext Platform,
    string Name,
    List<List<WhyLink>> Chains,
    List<QueryDiagnostic> Diagnostics
);

public sealed record WhyTarget(string Rid, List<List<WhyLink>> Chains);

public sealed record WhyOther(List<List<WhyLink>> Chains);

public sealed record WhyAllResult(
    PlatformContextAll Platform,
    string Name,
    List<WhyTarget> Targets,
    WhyOther Other,
    List<QueryDiagnostic> Diagnostics
);

public sealed record TreeNode(
    string Name,
    string Version,
    string Source,
    string Kind,
    List<TreeNode> Children
);

public sealed record TreeResult(
    PlatformContext Platform,
    List<TreeNode> Packages,
    List<QueryDiagnostic> Diagnostics
);

public sealed record TreeTarget(string Rid, List<TreeNode> Packages);

public sealed record TreeOther(List<TreeNode> Packages);

public sealed record TreeAllResult(
    PlatformContextAll Platform,
    List<TreeTarget> Targets,
    TreeOther Other,
    List<QueryDiagnostic> Diagnostics
);
