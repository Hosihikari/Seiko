using System.Text.Json.Serialization;

namespace Seiko;

// Shared serialization for query results returned by MCP (and registered by
// the CLI context), so both surfaces keep identical field semantics. Null
// fields stay explicit except where the model omits them (installedRid,
// coverage preview platform/message).
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PlatformContext))]
[JsonSerializable(typeof(PlatformContextAll))]
[JsonSerializable(typeof(QueryDiagnostic))]
[JsonSerializable(typeof(PreviewChange))]
[JsonSerializable(typeof(List<PreviewChange>))]
[JsonSerializable(typeof(ListPackage))]
[JsonSerializable(typeof(ListTarget))]
[JsonSerializable(typeof(ListOther))]
[JsonSerializable(typeof(ListResult))]
[JsonSerializable(typeof(ListAllResult))]
[JsonSerializable(typeof(OutdatedResult))]
[JsonSerializable(typeof(OutdatedTarget))]
[JsonSerializable(typeof(OutdatedOther))]
[JsonSerializable(typeof(OutdatedAllResult))]
[JsonSerializable(typeof(AuditFindingView))]
[JsonSerializable(typeof(AuditUnknownView))]
[JsonSerializable(typeof(AuditQueryResult))]
[JsonSerializable(typeof(WhyResult))]
[JsonSerializable(typeof(WhyTarget))]
[JsonSerializable(typeof(WhyOther))]
[JsonSerializable(typeof(WhyAllResult))]
[JsonSerializable(typeof(TreeNode))]
[JsonSerializable(typeof(TreeResult))]
[JsonSerializable(typeof(TreeTarget))]
[JsonSerializable(typeof(TreeOther))]
[JsonSerializable(typeof(TreeAllResult))]
public partial class QueryJsonContext : JsonSerializerContext { }
