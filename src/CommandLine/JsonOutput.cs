using System.Text.Json.Serialization;
using Seiko;

namespace Seiko.CommandLine;

public sealed record ListItem(
    string Name,
    string Version,
    string Source,
    bool Direct,
    Dictionary<string, string>? Selectors
);

public sealed record SyncData(
    int Sei,
    int Files,
    string Mode,
    PlatformContext Platform,
    List<string> Warnings,
    List<PreviewDiagnostic>? Diagnostics,
    int External,
    List<string> ExternalHosts,
    // Per package: where it came from and whether an index cross-checked it.
    List<SyncSeiData>? Packages = null
);

public sealed record SyncSeiData(string Name, string Version, string Source, bool IndexVerified);

public sealed record PreviewData(
    PlatformContext Platform,
    List<PreviewChange> LockChanges,
    List<PreviewChange> DeploymentChanges,
    List<PreviewBlock> Blocked,
    List<string> Warnings,
    bool Downloaded,
    List<PreviewDiagnostic>? Diagnostics,
    int External,
    long ExternalBytes,
    List<string> ExternalHosts,
    List<string> ExternalUnknown
);

public sealed record PreviewEnvelope(int SchemaVersion, string Command, PreviewData Data);

public sealed record RollbackData(int Generation, int Sei, int Files, PlatformContext Platform);

public sealed record InitData(string Created);

public sealed record ErrorData(string Code, string Message, string? Hint = null);

public sealed record ListEnvelope(int SchemaVersion, string Command, ListResult Data);

public sealed record ListAllEnvelope(int SchemaVersion, string Command, ListAllResult Data);

public sealed record SyncEnvelope(int SchemaVersion, string Command, SyncData Data);

public sealed record LockData(
    bool Written,
    bool Changed,
    List<string> Changes,
    List<PreviewChange> LockChanges,
    List<PreviewChange> DeploymentChanges,
    PlatformContext Platform,
    List<string> Warnings,
    bool OfflineCacheBased
);

public sealed record LockEnvelope(int SchemaVersion, string Command, LockData Data);

public sealed record RollbackEnvelope(int SchemaVersion, string Command, RollbackData Data);

public sealed record InitEnvelope(int SchemaVersion, string Command, InitData Data);

public sealed record SearchEnvelope(int SchemaVersion, string Command, List<SeiSummary> Data);

public sealed record InfoArtifact(
    string? Rid,
    List<SeiDependency> Dependencies,
    List<SeiDependency> Prerequisites,
    List<SeiDependency> OptionalPeers,
    List<SeiDependency> Conflicts,
    int External,
    List<string> ExternalHosts,
    bool ExternalKnown,
    List<DependencyGroup>? DependencyGroups
);

public sealed record InfoVersion(
    string Version,
    bool Yanked,
    string? Deprecated,
    AdvisoryInfo? Advisory,
    int Artifacts,
    List<SeiDependency> Dependencies,
    List<SeiDependency> Prerequisites,
    List<SeiDependency> OptionalPeers,
    List<SeiDependency> Conflicts,
    List<InfoArtifact> ArtifactDetails,
    bool SourceRetired
);

public sealed record InfoData(
    string Name,
    string Source,
    bool Unlisted,
    string? Deprecated,
    List<InfoVersion> Versions,
    ProjectMetadata? Project,
    string? UpstreamHost,
    bool MaintainedHere,
    bool IndexVerified,
    List<string>? OriginPaths
);

public sealed record InfoEnvelope(int SchemaVersion, string Command, InfoData Data);

public sealed record WhyData(string Name, List<List<WhyLink>> Chains);

public sealed record WhyEnvelope(int SchemaVersion, string Command, WhyResult Data);

public sealed record WhyAllEnvelope(int SchemaVersion, string Command, WhyAllResult Data);

public sealed record OutdatedEnvelope(int SchemaVersion, string Command, OutdatedResult Data);

public sealed record OutdatedAllEnvelope(int SchemaVersion, string Command, OutdatedAllResult Data);

public sealed record TreeEnvelope(int SchemaVersion, string Command, TreeResult Data);

public sealed record TreeAllEnvelope(int SchemaVersion, string Command, TreeAllResult Data);

public sealed record SourceItem(
    string Id,
    string Index,
    List<string>? Mirrors,
    List<string>? TokenHosts
);

public sealed record SourceEnvelope(int SchemaVersion, string Command, List<SourceItem> Data);

public sealed record ConfigData(string? Rid);

public sealed record ConfigEnvelope(int SchemaVersion, string Command, ConfigData Data);

public sealed record CacheStatusEnvelope(int SchemaVersion, string Command, CacheStatusInfo Data);

public sealed record CacheVerifyEnvelope(
    int SchemaVersion,
    string Command,
    List<CacheFinding> Data
);

public sealed record CacheCleanEnvelope(int SchemaVersion, string Command, CacheCleanResult Data);

public sealed record DoctorEnvelope(int SchemaVersion, string Command, DoctorResult Data);

public sealed record SourceStatusEnvelope(
    int SchemaVersion,
    string Command,
    List<SourceStatus> Data
);

public sealed record AuditData(List<AuditFinding> Findings, List<string> Unknown);

public sealed record AuditEnvelope(int SchemaVersion, string Command, AuditQueryResult Data);

public sealed record RollbackPreviewData(
    int FromGeneration,
    int ToGeneration,
    PlatformContext Platform,
    List<string> ConfigChanges,
    List<string> Lock,
    List<PreviewChange> LockChanges,
    List<PreviewChange> DeploymentChanges,
    List<string> Added,
    List<string> Removed,
    List<string> Replaced,
    List<string> Adopted,
    List<string> MissingStore
);

public sealed record RollbackPreviewEnvelope(
    int SchemaVersion,
    string Command,
    RollbackPreviewData Data
);

public sealed record GenerationData(List<GenerationInfo> Generations);

public sealed record GenerationEnvelope(int SchemaVersion, string Command, GenerationData Data);

public sealed record IndexCatalogData(int Sei, bool Wrote, bool Stale);

public sealed record IndexCatalogEnvelope(int SchemaVersion, string Command, IndexCatalogData Data);

public sealed record IndexVerifyEnvelope(int SchemaVersion, string Command, IndexVerifyResult Data);

public sealed record ErrorEnvelope(int SchemaVersion, string Command, ErrorData Error);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ListEnvelope))]
[JsonSerializable(typeof(ListAllEnvelope))]
[JsonSerializable(typeof(ListResult))]
[JsonSerializable(typeof(ListAllResult))]
[JsonSerializable(typeof(ListPackage))]
[JsonSerializable(typeof(ListTarget))]
[JsonSerializable(typeof(ListOther))]
[JsonSerializable(typeof(PlatformContext))]
[JsonSerializable(typeof(PlatformContextAll))]
[JsonSerializable(typeof(QueryDiagnostic))]
[JsonSerializable(typeof(PreviewChange))]
[JsonSerializable(typeof(SyncEnvelope))]
[JsonSerializable(typeof(LockEnvelope))]
[JsonSerializable(typeof(PreviewEnvelope))]
[JsonSerializable(typeof(PreviewData))]
[JsonSerializable(typeof(PlannedChange))]
[JsonSerializable(typeof(PreviewBlock))]
[JsonSerializable(typeof(PreviewDiagnostic))]
[JsonSerializable(typeof(List<PlannedChange>))]
[JsonSerializable(typeof(List<PreviewBlock>))]
[JsonSerializable(typeof(RollbackEnvelope))]
[JsonSerializable(typeof(InitEnvelope))]
[JsonSerializable(typeof(SearchEnvelope))]
[JsonSerializable(typeof(InfoEnvelope))]
[JsonSerializable(typeof(WhyEnvelope))]
[JsonSerializable(typeof(WhyAllEnvelope))]
[JsonSerializable(typeof(WhyResult))]
[JsonSerializable(typeof(WhyAllResult))]
[JsonSerializable(typeof(WhyTarget))]
[JsonSerializable(typeof(WhyOther))]
[JsonSerializable(typeof(WhyLink))]
[JsonSerializable(typeof(TreeEnvelope))]
[JsonSerializable(typeof(TreeAllEnvelope))]
[JsonSerializable(typeof(TreeResult))]
[JsonSerializable(typeof(TreeAllResult))]
[JsonSerializable(typeof(TreeTarget))]
[JsonSerializable(typeof(TreeOther))]
[JsonSerializable(typeof(TreeNode))]
[JsonSerializable(typeof(OutdatedEnvelope))]
[JsonSerializable(typeof(OutdatedAllEnvelope))]
[JsonSerializable(typeof(OutdatedResult))]
[JsonSerializable(typeof(OutdatedAllResult))]
[JsonSerializable(typeof(OutdatedTarget))]
[JsonSerializable(typeof(OutdatedOther))]
[JsonSerializable(typeof(OutdatedSei))]
[JsonSerializable(typeof(SourceEnvelope))]
[JsonSerializable(typeof(SourceItem))]
[JsonSerializable(typeof(ConfigEnvelope))]
[JsonSerializable(typeof(ConfigData))]
[JsonSerializable(typeof(CacheStatusEnvelope))]
[JsonSerializable(typeof(CacheStatusInfo))]
[JsonSerializable(typeof(CacheVerifyEnvelope))]
[JsonSerializable(typeof(CacheFinding))]
[JsonSerializable(typeof(CacheCleanEnvelope))]
[JsonSerializable(typeof(CacheCleanResult))]
[JsonSerializable(typeof(DoctorEnvelope))]
[JsonSerializable(typeof(IndexVerifyEnvelope))]
[JsonSerializable(typeof(IndexCatalogEnvelope))]
[JsonSerializable(typeof(AuditEnvelope))]
[JsonSerializable(typeof(AuditQueryResult))]
[JsonSerializable(typeof(AuditFindingView))]
[JsonSerializable(typeof(AuditUnknownView))]
[JsonSerializable(typeof(SourceStatusEnvelope))]
[JsonSerializable(typeof(RollbackPreviewEnvelope))]
[JsonSerializable(typeof(RollbackPreviewData))]
[JsonSerializable(typeof(GenerationEnvelope))]
[JsonSerializable(typeof(IndexVerifyResult))]
[JsonSerializable(typeof(IndexFinding))]
[JsonSerializable(typeof(ErrorEnvelope))]
[JsonSerializable(typeof(InfoData))]
[JsonSerializable(typeof(InfoVersion))]
[JsonSerializable(typeof(InfoArtifact))]
[JsonSerializable(typeof(SeiDependency))]
[JsonSerializable(typeof(SeiSummary))]
[JsonSerializable(typeof(DoctorResult))]
[JsonSerializable(typeof(DoctorFinding))]
public partial class CliJsonContext : JsonSerializerContext { }
