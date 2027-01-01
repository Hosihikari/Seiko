using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Seiko;

namespace Seiko.McpServer;

public sealed class SeikoMcpServer
{
    // One declaration per tool ties the advertised schema, mutation gating,
    // and handler dispatch together. Mutating tools carry dryRun/offline in
    // their schema via MutationSchema and declare which arguments request a
    // mutation; ToolsCall derives the execution mode from that declaration.
    internal sealed record ToolDefinition(
        string Name,
        string Description,
        Func<JsonObject> Schema,
        Func<JsonObject, ExecutionMode, string> Handler,
        bool AlwaysRegistered,
        Func<JsonObject, bool>? MutatesWhen = null
    )
    {
        internal bool CanMutate => MutatesWhen is not null;
    }

    private const string ProtocolVersion = "2025-06-18";

    public static string Version { get; } =
        typeof(SeikoMcpServer)
            .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion
        ?? typeof(SeikoMcpServer).Assembly.GetName().Version?.ToString()
        ?? "0.0.0";

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly string _defaultRoot;
    private readonly bool _allowMutations;
    private readonly IReadOnlyList<string> _allowedRoots;
    private readonly IReadOnlyList<string> _allowedStores;
    private readonly string _defaultStore;
    private readonly SeikoClient _client = new();
    private readonly string? _auditLog;

    // Long tool results are capped; the cap must never cut the JSON line.
    private const int MaxAuditLength = 4096;

    public SeikoMcpServer(
        string defaultRoot,
        bool allowMutations,
        IReadOnlyList<string>? allowedRoots = null,
        IReadOnlyList<string>? allowedStores = null,
        string? defaultStore = null,
        string? auditLog = null
    )
    {
        // A bad audit path must fail at startup, while failures to append at
        // call time must not change the outcome of a completed operation.
        _auditLog = string.IsNullOrEmpty(auditLog) ? null : ValidateAuditPath(auditLog);
        _defaultRoot = Path.GetFullPath(defaultRoot);
        _allowMutations = allowMutations;
        _allowedRoots = (allowedRoots ?? [])
            .Select(SeikoClient.CanonicalizePath)
            .Distinct(PathComparer)
            .ToList();
        _allowedStores = (allowedStores ?? [])
            .Select(SeikoClient.CanonicalizePath)
            .Distinct(PathComparer)
            .ToList();
        _defaultStore = SeikoClient.CanonicalizePath(
            defaultStore ?? SeikoClient.DefaultStorePath()
        );
    }

    public string? Handle(string line)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(line);
        }
        catch (JsonException)
        {
            return Error(null, -32700, "parse error");
        }

        if (parsed is not JsonObject request)
        {
            return Error(null, -32600, "invalid request");
        }

        var version = request["jsonrpc"];
        if (
            version is null
            || version.GetValueKind() != JsonValueKind.String
            || !string.Equals(version.GetValue<string>(), "2.0", StringComparison.Ordinal)
        )
        {
            return Error(null, -32600, "invalid jsonrpc version");
        }

        var idNode = request["id"];
        if (
            idNode is not null
            && idNode.GetValueKind()
                is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null)
        )
        {
            return Error(null, -32600, "invalid id");
        }

        var id = idNode?.DeepClone();
        string? method;
        try
        {
            method = request["method"]?.GetValue<string>();
        }
        catch (Exception)
        {
            return id is null ? null : Error(id, -32600, "invalid method");
        }

        if (string.IsNullOrWhiteSpace(method))
        {
            return id is null ? null : Error(id, -32600, "missing method");
        }

        try
        {
            return method switch
            {
                "initialize" => id is null
                    ? null
                    : Result(id, Initialize(request["params"] as JsonObject)),
                "notifications/initialized" => null,
                "ping" => id is null ? null : Result(id, new JsonObject()),
                "tools/list" => id is null ? null : Result(id, ToolsList()),
                "tools/call" => id is null
                    ? null
                    : Result(id, ToolsCall(request["params"] as JsonObject)),
                _ => id is null ? null : Error(id, -32601, $"unknown method '{method}'"),
            };
        }
        catch (SeikoException ex)
        {
            return id is null ? null : Error(id, -32000, ex.Message);
        }
        catch (Exception ex)
        {
            return id is null ? null : Error(id, -32603, ex.Message);
        }
    }

    private static JsonObject Initialize(JsonObject? parameters)
    {
        // One supported version: report it whether or not the client asked for
        // something else, as MCP version negotiation requires.
        return new JsonObject
        {
            ["protocolVersion"] = ProtocolVersion,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
            ["serverInfo"] = new JsonObject { ["name"] = "seiko-mcp", ["version"] = Version },
        };
    }

    private JsonObject ToolsList()
    {
        var tools = new JsonArray();
        foreach (var definition in ToolDefinitions())
        {
            if (definition.AlwaysRegistered || _allowMutations)
            {
                tools.Add(
                    (JsonNode)
                        Tool(definition.Name, definition.Description, definition.Schema())
                );
            }
        }

        return new JsonObject { ["tools"] = tools };
    }

    internal IReadOnlyList<ToolDefinition> ToolDefinitions() =>
        [
            new(
                "list",
                "List installed and locked sei, or every platform covered by the lock.",
                ListSchema,
                (arguments, _) => List(arguments),
                AlwaysRegistered: true
            ),
            new(
                "search",
                "Search sei names in the configured indexes.",
                SearchSchema,
                (arguments, _) => Search(arguments),
                AlwaysRegistered: true
            ),
            new(
                "info",
                "Show versions, dependencies, and artifact counts.",
                InfoSchema,
                (arguments, _) => Info(arguments),
                AlwaysRegistered: true
            ),
            new(
                "lock",
                "With only root, return the full schemaVersion 3 lock document as stored. Otherwise manage the lock: write=true resolves and writes (rids/universal/regenerate set, clear, or ignore the old scope); check=true verifies the full solve without writing; dryRun=true previews lockChanges.",
                LockSchema,
                (arguments, _) => Lock(arguments),
                AlwaysRegistered: true,
                MutatesWhen: LockMutates
            ),
            new(
                "source_list",
                "List configured sources.",
                () => RootSchema(required: false),
                (arguments, _) => SourceList(arguments),
                AlwaysRegistered: true
            ),
            new(
                "source_status",
                "Check source reachability, index, and catalog.",
                SourceStatusSchema,
                (arguments, _) => SourceStatus(arguments),
                AlwaysRegistered: true
            ),
            new(
                "config_get",
                "Read an install-root configuration value.",
                ConfigGetSchema,
                (arguments, _) => ConfigGet(arguments),
                AlwaysRegistered: true
            ),
            new(
                "cache_status",
                "Show store artifact and partial counts.",
                StoreSchema,
                (arguments, _) => CacheStatus(arguments),
                AlwaysRegistered: true
            ),
            new(
                "cache_verify",
                "Verify stored artifacts.",
                StoreSchema,
                (arguments, _) => CacheVerify(arguments),
                AlwaysRegistered: true
            ),
            new(
                "why",
                "Explain why a sei is in a platform slice or across every lock platform.",
                WhySchema,
                (arguments, _) => Why(arguments),
                AlwaysRegistered: true
            ),
            new(
                "tree",
                "Show the dependency graph for a platform slice or across every lock platform.",
                TreeSchema,
                (arguments, _) => Tree(arguments),
                AlwaysRegistered: true
            ),
            new(
                "outdated",
                "Report sei that have newer versions for a platform or every lock platform.",
                OutdatedSchema,
                (arguments, _) => Outdated(arguments),
                AlwaysRegistered: true
            ),
            new(
                "audit",
                "Audit locked or installed sei against advisories and retirement.",
                AuditSchema,
                (arguments, _) => Audit(arguments),
                AlwaysRegistered: true
            ),
            new(
                "index_verify",
                "Validate an index directory or a sei-index.json file.",
                IndexVerifySchema,
                (arguments, _) => IndexVerify(arguments),
                AlwaysRegistered: true
            ),
            new(
                "index_catalog",
                "Generate catalog.json, check it with check=true, or preview the write with dryRun.",
                IndexCatalogSchema,
                IndexCatalog,
                AlwaysRegistered: true,
                MutatesWhen: arguments => !Bool(arguments, "check")
            ),
            new(
                "generation_list",
                "List deployment generations, newest first.",
                GenerationListSchema,
                (arguments, _) => GenerationList(arguments),
                AlwaysRegistered: true
            ),
            new(
                "doctor",
                "Check the lock, generation, managed files, store, and partial downloads; clean=true deletes leftovers unless dryRun, strict=true fails on warnings.",
                DoctorSchema,
                RunDoctor,
                AlwaysRegistered: true,
                MutatesWhen: arguments => Bool(arguments, "clean")
            ),
            new(
                "check",
                "Read-only doctor without cleaning; strict=true fails on warnings.",
                CheckSchema,
                (arguments, _) => RunDoctor(arguments, ExecutionMode.ReadOnly),
                AlwaysRegistered: true
            ),
            new(
                "add",
                "Add a direct sei declaration and sync; noSync=true updates declarations and the lock without deploying.",
                AddSchema,
                Add,
                AlwaysRegistered: false,
                MutatesWhen: _ => true
            ),
            new(
                "remove",
                "Remove a direct sei declaration and sync; noSync=true updates declarations and the lock without deploying.",
                RemoveSchema,
                Remove,
                AlwaysRegistered: false,
                MutatesWhen: _ => true
            ),
            new(
                "update",
                "Update direct declarations and sync; noSync=true updates declarations and the lock without deploying.",
                UpdateSchema,
                Update,
                AlwaysRegistered: false,
                MutatesWhen: _ => true
            ),
            new(
                "source_add",
                "Add a source.",
                SourceAddSchema,
                SourceAdd,
                AlwaysRegistered: false,
                MutatesWhen: _ => true
            ),
            new(
                "source_remove",
                "Remove a source.",
                SourceRemoveSchema,
                SourceRemove,
                AlwaysRegistered: false,
                MutatesWhen: _ => true
            ),
            new(
                "config_set",
                "Write an install-root configuration value.",
                ConfigSetSchema,
                ConfigSet,
                AlwaysRegistered: false,
                MutatesWhen: _ => true
            ),
            new(
                "cache_clean",
                "Remove artifacts not referenced by this root.",
                CacheCleanSchema,
                CacheClean,
                AlwaysRegistered: false,
                MutatesWhen: _ => true
            ),
            new(
                "sync",
                "Resolve and deploy sei.",
                SyncSchema,
                Sync,
                AlwaysRegistered: false,
                MutatesWhen: _ => true
            ),
            new(
                "rollback",
                "Restore a previous generation, or preview it with dryRun.",
                RollbackSchema,
                Rollback,
                AlwaysRegistered: false,
                MutatesWhen: _ => true
            ),
            new(
                "init",
                "Write a minimal seiko.conf.",
                InitSchema,
                Init,
                AlwaysRegistered: false,
                MutatesWhen: _ => true
            ),
        ];

    private JsonObject ToolsCall(JsonObject? parameters)
    {
        var name = parameters?["name"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(name))
        {
            return ToolError("missing tool name");
        }

        var arguments = parameters?["arguments"] as JsonObject ?? new JsonObject();
        try
        {
            var definition =
                ToolDefinitions().FirstOrDefault(item => item.Name == name)
                ?? throw new SeikoException($"unknown tool '{name}'");
            if (!definition.AlwaysRegistered && !_allowMutations)
            {
                throw new SeikoException(
                    "mutations are disabled; start seiko-mcp with --allow-mutations"
                );
            }

            var mode = ExecutionMode.ReadOnly;
            if (definition.MutatesWhen is not null)
            {
                var dryRun = Bool(arguments, "dryRun");
                _ = Bool(arguments, "offline");
                if (definition.MutatesWhen(arguments))
                {
                    // Preview is read-only and needs no mutation permission;
                    // only an actual write or delete does.
                    if (!dryRun && !_allowMutations)
                    {
                        throw new SeikoException(
                            "mutations are disabled; start seiko-mcp with --allow-mutations"
                        );
                    }

                    mode = dryRun ? ExecutionMode.Preview : ExecutionMode.Apply;
                }
            }

            var text = definition.Handler(arguments, mode);
            AuditText("ok", name, arguments, text);
            return ToolResult(text);
        }
        catch (SeikoException ex)
        {
            AuditText("error", name, arguments, ex.Message);
            return ToolError(ex.Message);
        }
        catch (Exception ex)
        {
            AuditText("error", name, arguments, ex.Message);
            return ToolError(ex.Message);
        }
    }

    // Tool results are JSON: redact them as a tree, so a URL is seen as one
    // string instead of being escaped by a later serialization step. Error
    // messages are plain text and take the text path.
    private void AuditText(string outcome, string tool, JsonObject arguments, string text)
    {
        // The length cap applies after redaction: truncating the raw JSON
        // first would cut a URL in half and save its secret tail as text.
        JsonNode? parsed = null;
        if (!string.IsNullOrWhiteSpace(text) && text[0] is '{' or '[')
        {
            try
            {
                parsed = JsonNode.Parse(text);
            }
            catch (System.Text.Json.JsonException) { }
        }

        if (parsed is null)
        {
            Audit(outcome, tool, arguments, null, Truncate(Urls.RedactText(text)));
            return;
        }

        Audit(outcome, tool, arguments, RedactUrls(parsed), null);
    }

    private static string Truncate(string text) =>
        text.Length > MaxAuditLength ? text[..MaxAuditLength] : text;

    // Already-redacted JSON, cut so that its serialized form fits the budget,
    // with a marker naming what was lost. The cut is inside a JSON string, so
    // the value stays valid whatever it lands on.
    private static JsonValue TruncationMarker(JsonNode redacted, int budget)
    {
        var json = redacted.ToJsonString();
        if (json.Length <= budget)
        {
            return JsonValue.Create(json)!;
        }

        // Escaping can expand the text, so measure the serialized form and
        // shrink until it fits instead of assuming a 1:1 ratio.
        var keep = json.Length;
        while (true)
        {
            keep /= 2;
            var candidate = JsonValue.Create($"[truncated, {json.Length} chars] {json[..keep]}");
            if (candidate!.ToJsonString().Length <= budget || keep == 0)
            {
                return candidate;
            }
        }
    }

    // One line per call. Arguments can contain URLs, so both arguments and the
    // result are redacted before they reach the log.
    private void Audit(
        string outcome,
        string tool,
        JsonObject arguments,
        JsonNode? resultTree,
        string? resultText
    )
    {
        if (_auditLog is null)
        {
            return;
        }

        try
        {
            var entry = new JsonObject
            {
                ["time"] = DateTimeOffset.UtcNow.ToString("O"),
                ["tool"] = tool,
                ["outcome"] = outcome,
                ["arguments"] = RedactUrls(arguments.DeepClone()),
                ["result"] = resultTree ?? (JsonNode)JsonValue.Create(resultText ?? "")!,
            };

            // The cap is applied to the redacted value, never to the
            // serialized line: a line cut mid-token is not JSON any more.
            var line = entry.ToJsonString();
            if (line.Length > MaxAuditLength)
            {
                entry["result"] = TruncationMarker(entry["result"]!, MaxAuditLength / 2);
                line = entry.ToJsonString();
            }

            if (line.Length > MaxAuditLength)
            {
                entry["arguments"] = TruncationMarker(entry["arguments"]!, MaxAuditLength / 4);
                line = entry.ToJsonString();
            }

            if (line.Length > MaxAuditLength)
            {
                // Fixed fields plus markers still overrun: keep the record
                // valid and short rather than cut it.
                entry["result"] = $"[truncated: {line.Length} chars]";
                line = entry.ToJsonString();
            }

            File.AppendAllText(_auditLog, line + "\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An audit failure must not fail the call itself.
        }
    }

    private static string ValidateAuditPath(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new SeikoException($"invalid audit log path '{path}': {ex.Message}", "usage");
        }

        if (Directory.Exists(full))
        {
            throw new SeikoException($"audit log path '{path}' is a directory", "usage");
        }

        var directory = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new SeikoException(
                    $"cannot create audit log directory '{directory}': {ex.Message}",
                    "usage"
                );
            }
        }

        return full;
    }

    // Arguments can carry URLs (proxy, source index) with userinfo or signed
    // query strings; redact them before they reach a persisted log.
    private static JsonNode RedactUrls(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var pair in obj.ToList())
                {
                    var redacted = RedactUrls(pair.Value);
                    if (!ReferenceEquals(redacted, pair.Value))
                    {
                        // Re-assigning a node that still belongs to this
                        // object throws; containers are edited in place.
                        obj[pair.Key] = redacted;
                    }
                }

                return obj;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    var redacted = RedactUrls(array[i]);
                    if (!ReferenceEquals(redacted, array[i]))
                    {
                        array[i] = redacted;
                    }
                }

                return array;
            case JsonValue value when value.TryGetValue<string>(out var text):
                // A structured argument that is exactly a URL is redacted as a
                // whole URI, so characters the text scanner must treat as
                // separators cannot cut it short.
                return JsonValue.Create(
                    Urls.TryGetHttp(text, out var uri) ? Urls.Redact(uri!) : Urls.RedactText(text)
                )!;
            default:
                return node ?? JsonValue.Create((string?)null)!;
        }
    }

    private string List(JsonObject arguments)
    {
        var root = Root(arguments, required: false, enforceAllowlist: false);
        var installed = Bool(arguments, "installed");
        var locked = Bool(arguments, "locked");
        if (Bool(arguments, "allPlatforms"))
        {
            return Serialize(
                _client.ListAllPlatforms(root, installed, locked),
                QueryJsonContext.Default.ListAllResult
            );
        }

        return Serialize(
            _client.List(root, installed, locked),
            QueryJsonContext.Default.ListResult
        );
    }

    private static string Serialize<T>(T value, JsonTypeInfo<T> info) =>
        JsonSerializer.Serialize(value, info);

    private string Search(JsonObject arguments)
    {
        var term = RequiredString(arguments, "term");
        var root = Root(arguments, required: false, enforceAllowlist: false);
        var results = new JsonArray();
        foreach (
            var result in _client.Search(
                root,
                term,
                OptionalString(arguments, "proxy"),
                Bool(arguments, "offline"),
                StorePath(arguments, enforceAllowlist: false),
                OptionalString(arguments, "tag"),
                OptionalString(arguments, "license"),
                arguments["limit"] is JsonValue limit && limit.TryGetValue<int>(out var max)
                    ? max
                    : null
            )
        )
        {
            results.Add(
                (JsonNode)
                    new JsonObject
                    {
                        ["name"] = result.Name,
                        ["version"] = result.Version,
                        ["source"] = result.Source,
                        ["description"] = result.Description,
                        ["tags"] = result.Tags is null
                            ? null
                            : new JsonArray(result.Tags.Select(TagNode).ToArray()),
                        ["license"] = result.License,
                        ["deprecated"] = result.Deprecated,
                        ["advisory"] = result.Advisory is null
                            ? null
                            : new JsonObject
                            {
                                ["severity"] = result.Advisory.Severity,
                                ["url"] = result.Advisory.Url,
                            },
                    }
            );
        }

        return results.ToJsonString();
    }

    private static JsonNode TagNode(string tag) => JsonValue.Create(tag)!;

    private string Info(JsonObject arguments)
    {
        var name = RequiredString(arguments, "name");
        var root = Root(arguments, required: false, enforceAllowlist: false);
        var info = _client.Info(
            root,
            name,
            OptionalString(arguments, "proxy"),
            Bool(arguments, "offline"),
            StorePath(arguments, enforceAllowlist: false)
        );
        var versions = new JsonArray();
        foreach (var version in info.Versions)
        {
            versions.Add(
                (JsonNode)
                    new JsonObject
                    {
                        ["version"] = version.Version,
                        ["yanked"] = version.Yanked,
                        ["sourceRetired"] = version.SourceRetired,
                        ["deprecated"] = version.Deprecated,
                        ["advisory"] = version.Advisory is null
                            ? null
                            : new JsonObject
                            {
                                ["severity"] = version.Advisory.Severity,
                                ["url"] = version.Advisory.Url,
                            },
                        ["artifacts"] = version.ArtifactCount,
                        ["dependencies"] = DependenciesNode(version.Dependencies),
                        ["prerequisites"] = DependenciesNode(version.Prerequisites),
                        ["optionalPeers"] = DependenciesNode(version.OptionalPeers),
                        ["conflicts"] = DependenciesNode(version.Conflicts),
                        ["artifactDetails"] = ArtifactDetailsNode(version.Artifacts),
                    }
            );
        }

        return new JsonObject
        {
            ["name"] = info.Name,
            ["source"] = info.Source,
            ["unlisted"] = info.Unlisted,
            ["deprecated"] = info.Deprecated,
            ["project"] = info.Project is null
                ? null
                : new JsonObject
                {
                    ["description"] = info.Project.Description,
                    ["authors"] = new JsonArray(info.Project.Authors.Select(TagNode).ToArray()),
                    ["license"] = info.Project.License,
                    ["tags"] = info.Project.Tags is null
                        ? null
                        : new JsonArray(info.Project.Tags.Select(TagNode).ToArray()),
                    ["projectUrl"] = info.Project.ProjectUrl,
                    ["repositoryUrl"] = info.Project.RepositoryUrl,
                    ["repositoryType"] = info.Project.RepositoryType,
                },
            ["upstreamHost"] = info.UpstreamHost,
            ["maintainedHere"] = info.MaintainedHere,
            ["indexVerified"] = info.IndexVerified,
            ["originPaths"] = info.OriginPaths is null
                ? null
                : new JsonArray(info.OriginPaths.Select(path => JsonValue.Create(path)).ToArray()),
            ["versions"] = versions,
        }.ToJsonString();
    }

    private string Lock(JsonObject arguments)
    {
        if (!LockActionRequested(arguments))
        {
            var root = Root(arguments, required: false, enforceAllowlist: false);
            var lockFile = SeikoClient.ReadLockV3(root);
            return lockFile is null
                ? "null"
                : Seiko.LockV3.LockFile.Serialize(lockFile);
        }

        var check = Bool(arguments, "check");
        var result = _client.Lock(
            Root(arguments, required: true, enforceAllowlist: !check),
            StorePath(arguments, enforceAllowlist: !check),
            StringArray(arguments, "rids"),
            Bool(arguments, "universal"),
            Bool(arguments, "regenerate"),
            check,
            Bool(arguments, "dryRun"),
            Bool(arguments, "pre"),
            Int(arguments, "jobs") ?? DownloadSession.DefaultJobs,
            OptionalString(arguments, "proxy"),
            allowCritical: Bool(arguments, "allowCritical"),
            offline: Bool(arguments, "offline")
        );
        return LockResultJson(result);
    }

    private static bool LockActionRequested(JsonObject arguments) =>
        Bool(arguments, "write")
        || Bool(arguments, "check")
        || Bool(arguments, "dryRun")
        || Bool(arguments, "universal")
        || Bool(arguments, "regenerate")
        || Bool(arguments, "pre")
        || Bool(arguments, "allowCritical")
        || StringArray(arguments, "rids") is { Count: > 0 };

    private static bool LockMutates(JsonObject arguments) =>
        !Bool(arguments, "check") && LockActionRequested(arguments);

    private static string LockResultJson(LockResult result) =>
        new JsonObject
        {
            ["written"] = result.Written,
            ["changed"] = result.Changed,
            ["lockChanges"] = JsonNode.Parse(
                Serialize(
                    result.LockChanges.ToList(),
                    QueryJsonContext.Default.ListPreviewChange
                )
            ),
            ["deploymentChanges"] = new JsonArray(),
            ["platform"] = PlatformNode(result.Platform),
            ["warnings"] = Strings(result.Warnings),
            ["offlineCacheBased"] = result.OfflineCacheBased,
        }.ToJsonString();

    private static JsonObject LockSchema() =>
        MutationSchema(
            new JsonObject
            {
                ["root"] = new JsonObject { ["type"] = "string" },
                ["rids"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                },
                ["universal"] = new JsonObject { ["type"] = "boolean" },
                ["regenerate"] = new JsonObject { ["type"] = "boolean" },
                ["check"] = new JsonObject { ["type"] = "boolean" },
                ["write"] = new JsonObject { ["type"] = "boolean" },
                ["pre"] = new JsonObject { ["type"] = "boolean" },
                ["allowCritical"] = new JsonObject { ["type"] = "boolean" },
                ["jobs"] = new JsonObject { ["type"] = "integer" },
                ["proxy"] = new JsonObject { ["type"] = "string" },
                ["store"] = new JsonObject { ["type"] = "string" },
            },
            new JsonArray()
        );

    private string SourceList(JsonObject arguments) =>
        SourcesJson(_client.ListSources(Root(arguments, required: false, enforceAllowlist: false)));

    private string SourceStatus(JsonObject arguments)
    {
        var root = Root(arguments, required: false, enforceAllowlist: false);
        var array = new JsonArray();
        foreach (
            var status in _client.SourceStatus(
                root,
                OptionalString(arguments, "id"),
                OptionalString(arguments, "proxy"),
                Bool(arguments, "offline"),
                StorePath(arguments, enforceAllowlist: false)
            )
        )
        {
            array.Add(
                (JsonNode)
                    new JsonObject
                    {
                        ["id"] = status.Id,
                        ["reachable"] = status.Reachable,
                        ["seiCount"] = status.SeiCount,
                        ["catalogPresent"] = status.CatalogPresent,
                        ["problems"] = Strings(status.Problems),
                        ["selected"] = status.Selected,
                        ["locations"] = new JsonArray(
                            status
                                .Locations.Select(location =>
                                    (JsonNode)
                                        new JsonObject
                                        {
                                            ["url"] = location.Url,
                                            ["reachable"] = location.Reachable,
                                            ["selected"] = location.Selected,
                                            ["seiCount"] = location.SeiCount,
                                            ["catalogPresent"] = location.CatalogPresent,
                                            ["problems"] = Strings(location.Problems),
                                        }
                                )
                                .ToArray()
                        ),
                    }
            );
        }

        return array.ToJsonString();
    }

    private static JsonObject SourceStatusSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["root"] = new JsonObject { ["type"] = "string" },
                ["id"] = new JsonObject { ["type"] = "string" },
                ["proxy"] = new JsonObject { ["type"] = "string" },
                ["store"] = new JsonObject { ["type"] = "string" },
                ["offline"] = new JsonObject { ["type"] = "boolean" },
            },
            ["required"] = new JsonArray(),
        };

    private static string SourcesJson(IReadOnlyList<SourceConfig> sources)
    {
        var array = new JsonArray();
        foreach (var source in sources)
        {
            array.Add((JsonNode)SourceJson(source));
        }

        return array.ToJsonString();
    }

    private static JsonObject SourceJson(SourceConfig source)
    {
        JsonArray? mirrors = null;
        if (source.Mirrors is { Count: > 0 })
        {
            mirrors = [];
            foreach (var mirror in source.Mirrors)
            {
                mirrors.Add((JsonNode)mirror);
            }
        }

        JsonArray? hosts = null;
        if (source.TokenHosts is { Count: > 0 })
        {
            hosts = [];
            foreach (var host in source.TokenHosts)
            {
                hosts.Add((JsonNode)host);
            }
        }

        return new JsonObject
        {
            ["id"] = source.Id,
            ["index"] = source.Index,
            ["mirrors"] = mirrors,
            ["tokenHosts"] = hosts,
        };
    }

    private string SourceAdd(JsonObject arguments, ExecutionMode mode)
    {
        var root = Root(arguments, required: true, enforceAllowlist: true);
        var id = RequiredString(arguments, "id");
        var index = RequiredString(arguments, "index");
        var dryRun = mode == ExecutionMode.Preview;
        var sources = _client.SourceAdd(
            root,
            id,
            index,
            StringArray(arguments, "tokenHosts"),
            StringArray(arguments, "mirrors", keepEmpty: true),
            dryRun
        );
        return SourcesJson(sources);
    }

    private string SourceRemove(JsonObject arguments, ExecutionMode mode)
    {
        var root = Root(arguments, required: true, enforceAllowlist: true);
        var id = RequiredString(arguments, "id");
        var dryRun = mode == ExecutionMode.Preview;
        return SourcesJson(_client.SourceRemove(root, id, dryRun));
    }

    private string ConfigGet(JsonObject arguments)
    {
        var root = Root(arguments, required: false, enforceAllowlist: false);
        var key = RequiredString(arguments, "key");
        return new JsonObject { ["rid"] = _client.ConfigGet(root, key) }.ToJsonString();
    }

    private string ConfigSet(JsonObject arguments, ExecutionMode mode)
    {
        var root = Root(arguments, required: true, enforceAllowlist: true);
        var key = RequiredString(arguments, "key");
        var value = OptionalString(arguments, "value");
        var dryRun = mode == ExecutionMode.Preview;
        var stored = _client.ConfigSet(root, key, value, dryRun);
        return new JsonObject { ["rid"] = stored }.ToJsonString();
    }

    private string CacheStatus(JsonObject arguments)
    {
        var status = _client.CacheStatus(OptionalString(arguments, "store"));
        return new JsonObject
        {
            ["artifacts"] = status.Artifacts,
            ["bytes"] = status.Bytes,
            ["partialItems"] = status.PartialItems,
            ["stagingItems"] = status.StagingItems,
            ["stagingBytes"] = status.StagingBytes,
        }.ToJsonString();
    }

    private string CacheVerify(JsonObject arguments)
    {
        var findings = new JsonArray();
        foreach (var finding in _client.CacheVerify(OptionalString(arguments, "store")))
        {
            findings.Add(
                (JsonNode)
                    new JsonObject
                    {
                        ["severity"] = finding.Severity,
                        ["code"] = finding.Code,
                        ["message"] = finding.Message,
                        ["path"] = finding.Path,
                    }
            );
        }

        return findings.ToJsonString();
    }

    private string CacheClean(JsonObject arguments, ExecutionMode mode)
    {
        var root = Root(arguments, required: true, enforceAllowlist: true);
        var dryRun = mode == ExecutionMode.Preview;
        var result = _client.CacheClean(root, StorePath(arguments, enforceAllowlist: true), dryRun);
        return new JsonObject
        {
            ["removed"] = result.Removed,
            ["bytes"] = result.Bytes,
        }.ToJsonString();
    }

    private string Why(JsonObject arguments)
    {
        var name = RequiredString(arguments, "name");
        var root = Root(arguments, required: false, enforceAllowlist: false);
        var rid = OptionalString(arguments, "rid");
        var allPlatforms = Bool(arguments, "allPlatforms");
        if (rid is not null && allPlatforms)
        {
            throw new SeikoException("rid and allPlatforms are mutually exclusive", "usage");
        }

        return allPlatforms
            ? Serialize(_client.WhyAllPlatforms(root, name), QueryJsonContext.Default.WhyAllResult)
            : Serialize(
                _client.WhyForPlatform(root, name, rid),
                QueryJsonContext.Default.WhyResult
            );
    }

    private string Tree(JsonObject arguments)
    {
        var root = Root(arguments, required: false, enforceAllowlist: false);
        var rid = OptionalString(arguments, "rid");
        var allPlatforms = Bool(arguments, "allPlatforms");
        if (rid is not null && allPlatforms)
        {
            throw new SeikoException("rid and allPlatforms are mutually exclusive", "usage");
        }

        return allPlatforms
            ? Serialize(_client.TreeAllPlatforms(root), QueryJsonContext.Default.TreeAllResult)
            : Serialize(
                _client.TreeQuery(root, rid),
                QueryJsonContext.Default.TreeResult
            );
    }

    private string Outdated(JsonObject arguments)
    {
        var root = Root(arguments, required: false, enforceAllowlist: false);
        var rid = OptionalString(arguments, "rid");
        var allPlatforms = Bool(arguments, "allPlatforms");
        if (rid is not null && allPlatforms)
        {
            throw new SeikoException("rid and allPlatforms are mutually exclusive", "usage");
        }

        var proxy = OptionalString(arguments, "proxy");
        var pre = Bool(arguments, "pre");
        var offline = Bool(arguments, "offline");
        var store = StorePath(arguments, enforceAllowlist: false);
        return allPlatforms
            ? Serialize(
                _client.OutdatedAllPlatforms(root, proxy, pre, offline, store),
                QueryJsonContext.Default.OutdatedAllResult
            )
            : Serialize(
                _client.OutdatedForPlatform(root, rid, proxy, pre, offline, store),
                QueryJsonContext.Default.OutdatedResult
            );
    }

    private string Add(JsonObject arguments, ExecutionMode mode)
    {
        var specs = StringArray(arguments, "specs");
        if (specs is null || specs.Count == 0)
        {
            var spec = OptionalString(arguments, "spec");
            if (string.IsNullOrWhiteSpace(spec))
            {
                throw new SeikoException("add requires specs or spec", "usage");
            }

            specs = [spec];
        }

        var root = Root(arguments, required: true, enforceAllowlist: true);
        var dryRun = mode == ExecutionMode.Preview;
        var diagnostics = Bool(arguments, "diagnostics");
        var result = _client.AddMany(
            root,
            specs,
            StringArray(arguments, "remove"),
            StorePath(arguments, enforceAllowlist: true),
            Bool(arguments, "pre"),
            Int(arguments, "jobs") ?? DownloadSession.DefaultJobs,
            OptionalString(arguments, "proxy"),
            latestInstallable: Bool(arguments, "latestInstallable"),
            allowCritical: Bool(arguments, "allowCritical"),
            dryRun: dryRun,
            adopt: Bool(arguments, "adopt"),
            force: Bool(arguments, "force"),
            offline: Bool(arguments, "offline"),
            resetPreserved: Bool(arguments, "resetPreserved"),
            noSync: Bool(arguments, "noSync")
        );
        return MutationResult(result, dryRun, diagnostics);
    }

    private string Remove(JsonObject arguments, ExecutionMode mode)
    {
        var name = RequiredString(arguments, "name");
        var root = Root(arguments, required: true, enforceAllowlist: true);
        var dryRun = mode == ExecutionMode.Preview;
        var diagnostics = Bool(arguments, "diagnostics");
        var result = _client.Remove(
            root,
            name,
            StorePath(arguments, enforceAllowlist: true),
            Bool(arguments, "pre"),
            Int(arguments, "jobs") ?? DownloadSession.DefaultJobs,
            OptionalString(arguments, "proxy"),
            allowCritical: Bool(arguments, "allowCritical"),
            dryRun: dryRun,
            purge: Bool(arguments, "purge"),
            adopt: Bool(arguments, "adopt"),
            force: Bool(arguments, "force"),
            offline: Bool(arguments, "offline"),
            resetPreserved: Bool(arguments, "resetPreserved"),
            noSync: Bool(arguments, "noSync")
        );
        return MutationResult(result, dryRun, diagnostics);
    }

    private string Update(JsonObject arguments, ExecutionMode mode)
    {
        var root = Root(arguments, required: true, enforceAllowlist: true);
        var dryRun = mode == ExecutionMode.Preview;
        var diagnostics = Bool(arguments, "diagnostics");
        var result = _client.Update(
            root,
            OptionalString(arguments, "name"),
            Bool(arguments, "latest"),
            StorePath(arguments, enforceAllowlist: true),
            Bool(arguments, "pre"),
            Int(arguments, "jobs") ?? DownloadSession.DefaultJobs,
            OptionalString(arguments, "proxy"),
            latestInstallable: Bool(arguments, "latestInstallable"),
            allowCritical: Bool(arguments, "allowCritical"),
            dryRun: dryRun,
            adopt: Bool(arguments, "adopt"),
            force: Bool(arguments, "force"),
            offline: Bool(arguments, "offline"),
            resetPreserved: Bool(arguments, "resetPreserved"),
            noSync: Bool(arguments, "noSync")
        );
        return MutationResult(result, dryRun, diagnostics);
    }

    private static string MutationResult(SyncResult result, bool dryRun, bool diagnostics) =>
        dryRun
            ? PreviewJson(result.Preview!, diagnostics)
            : SyncResultJson(result, SyncMode.Normal, diagnostics);

    private static string PreviewJson(PreviewResult preview, bool diagnostics)
    {
        var blocked = new JsonArray();
        foreach (var block in preview.Blocked)
        {
            blocked.Add(
                (JsonNode)new JsonObject { ["code"] = block.Code, ["message"] = block.Message }
            );
        }

        return new JsonObject
        {
            ["platform"] = PlatformNode(preview.Platform),
            ["lockChanges"] = JsonNode.Parse(
                Serialize(
                    preview.LockChanges.ToList(),
                    QueryJsonContext.Default.ListPreviewChange
                )
            ),
            ["deploymentChanges"] = JsonNode.Parse(
                Serialize(
                    preview.DeploymentChanges.ToList(),
                    QueryJsonContext.Default.ListPreviewChange
                )
            ),
            ["blocked"] = blocked,
            ["warnings"] = new JsonArray([
                .. preview.Warnings.Select(warning => (JsonNode?)JsonValue.Create(warning)),
            ]),
            ["diagnostics"] = diagnostics ? DiagnosticsNode(preview.Diagnostics) : null,
            ["downloaded"] = false,
            ["external"] = preview.ExternalItems,
            ["externalBytes"] = preview.ExternalBytes,
            ["externalHosts"] = Strings(preview.ExternalHosts),
            ["externalUnknown"] = Strings(preview.ExternalUnknown),
        }.ToJsonString();
    }

    private static JsonArray DiagnosticsNode(IReadOnlyList<PreviewDiagnostic> diagnostics)
    {
        var array = new JsonArray();
        foreach (var diagnostic in diagnostics)
        {
            array.Add(
                (JsonNode)
                    new JsonObject
                    {
                        ["name"] = diagnostic.Name,
                        ["kind"] = diagnostic.Kind,
                        ["message"] = diagnostic.Message,
                    }
            );
        }

        return array;
    }

    private static PlatformContext PlatformForSync(SyncResult result) =>
        result.Platform ?? new PlatformContext(PlatformViews.Mode(result.LockV3));

    private static JsonNode PlatformNode(PlatformContext platform) =>
        JsonSerializer.SerializeToNode(platform, QueryJsonContext.Default.PlatformContext)!;

    private static JsonArray WarningsNode(SyncResult result)
    {
        var warnings = new JsonArray();
        foreach (var warning in result.Warnings)
        {
            warnings.Add((JsonNode)JsonValue.Create(warning));
        }

        return warnings;
    }

    private static JsonArray PackagesNode(SeikoLock lockFile)
    {
        var packages = new JsonArray();
        foreach (var sei in lockFile.Sei)
        {
            packages.Add(
                (JsonNode)
                    new JsonObject
                    {
                        ["name"] = sei.Name,
                        ["version"] = sei.Version,
                        ["source"] = sei.Source,
                        ["indexVerified"] = !string.Equals(
                            sei.Source,
                            OriginPaths.SourceId,
                            StringComparison.Ordinal
                        ),
                    }
            );
        }

        return packages;
    }

    private static string SyncResultJson(SyncResult result, SyncMode mode, bool diagnostics) =>
        new JsonObject
        {
            ["sei"] = result.SeiInstalled,
            ["files"] = result.FilesDeployed,
            ["mode"] = mode.ToString(),
            ["platform"] = PlatformNode(PlatformForSync(result)),
            ["warnings"] = WarningsNode(result),
            ["diagnostics"] = diagnostics ? DiagnosticsNode(result.Diagnostics) : null,
            ["external"] = result.ExternalItems,
            ["externalHosts"] = Strings(result.ExternalHosts),
            ["packages"] = PackagesNode(result.Lock),
        }.ToJsonString();

    private string Sync(JsonObject arguments, ExecutionMode mode)
    {
        var root = Root(arguments, required: true, enforceAllowlist: true);
        var diagnostics = Bool(arguments, "diagnostics");
        var frozen = Bool(arguments, "frozen");
        var locked = Bool(arguments, "locked");
        if (frozen && locked)
        {
            throw new SeikoException("frozen and locked are mutually exclusive");
        }

        var syncMode =
            frozen ? SyncMode.Frozen
            : locked ? SyncMode.Locked
            : SyncMode.Normal;
        var dryRun = mode == ExecutionMode.Preview;
        var result = _client.Sync(
            root,
            StorePath(arguments, enforceAllowlist: true),
            Bool(arguments, "pre"),
            syncMode,
            jobs: Int(arguments, "jobs") ?? DownloadSession.DefaultJobs,
            proxy: OptionalString(arguments, "proxy"),
            latestInstallable: Bool(arguments, "latestInstallable"),
            allowCritical: Bool(arguments, "allowCritical"),
            dryRun: dryRun,
            adopt: Bool(arguments, "adopt"),
            force: Bool(arguments, "force"),
            offline: Bool(arguments, "offline"),
            resetPreserved: Bool(arguments, "resetPreserved")
        );
        if (dryRun)
        {
            return PreviewJson(result.Preview!, diagnostics);
        }

        return SyncResultJson(result, syncMode, diagnostics);
    }

    private string IndexVerify(JsonObject arguments)
    {
        var path = OptionalString(arguments, "path");
        var strict = Bool(arguments, "strict");
        var result = IndexVerifier.VerifyPath(
            path ?? Directory.GetCurrentDirectory(),
            Bool(arguments, "checkArtifacts"),
            OptionalString(arguments, "proxy"),
            offline: Bool(arguments, "offline")
        );
        var findings = new JsonArray();
        foreach (var finding in result.Findings)
        {
            findings.Add(
                (JsonNode)
                    new JsonObject
                    {
                        ["severity"] = finding.Severity,
                        ["code"] = finding.Code,
                        ["message"] = finding.Message,
                        ["path"] = finding.Path,
                    }
            );
        }

        return new JsonObject
        {
            ["root"] = result.Root,
            ["sei"] = result.Sei,
            ["versions"] = result.Versions,
            ["artifacts"] = result.Artifacts,
            ["checkedArtifacts"] = result.CheckedArtifacts,
            ["findings"] = findings,
            ["errors"] = result.Errors,
            ["warnings"] = result.Warnings,
            ["failed"] = result.Errors > 0 || (strict && result.Warnings > 0),
        }.ToJsonString();
    }

    private string Init(JsonObject arguments, ExecutionMode mode)
    {
        var root = Root(arguments, required: true, enforceAllowlist: true);
        var dryRun = mode == ExecutionMode.Preview;
        var path = InitTemplate.Write(root, dryRun);
        return new JsonObject { ["created"] = path }.ToJsonString();
    }

    private string RunDoctor(JsonObject arguments, ExecutionMode mode)
    {
        var enforceAllowlist = mode != ExecutionMode.ReadOnly;
        var root = Root(arguments, required: true, enforceAllowlist: enforceAllowlist);
        var strict = Bool(arguments, "strict");
        var result = new Doctor().Run(root, StorePath(arguments, enforceAllowlist), mode);
        var findings = new JsonArray();
        foreach (var finding in result.Findings)
        {
            findings.Add(
                (JsonNode)
                    new JsonObject
                    {
                        ["severity"] = finding.Severity,
                        ["code"] = finding.Code,
                        ["message"] = finding.Message,
                        ["path"] = finding.Path,
                        ["hint"] = finding.Hint,
                    }
            );
        }

        return new JsonObject
        {
            ["findings"] = findings,
            ["cleanCount"] = result.CleanCount,
            ["failed"] =
                result.Findings.Any(finding => finding.Severity == "error")
                || (
                    strict
                    && result.Findings.Any(finding => finding.Severity == "warning")
                ),
        }.ToJsonString();
    }

    private string Rollback(JsonObject arguments, ExecutionMode mode)
    {
        var root = Root(arguments, required: true, enforceAllowlist: true);
        if (mode == ExecutionMode.Preview)
        {
            var preview = _client.PreviewRollback(
                root,
                Int(arguments, "to"),
                StorePath(arguments, enforceAllowlist: true),
                Bool(arguments, "offline"),
                Bool(arguments, "allowRidChange")
            );
            return new JsonObject
            {
                ["fromGeneration"] = preview.FromGeneration,
                ["toGeneration"] = preview.ToGeneration,
                ["platform"] = PlatformNode(
                    preview.Platform ?? new PlatformContext(PlatformViews.Universal)
                ),
                ["configChanges"] = Strings(preview.ConfigChanges),
                ["lock"] = Strings(preview.LockChanges),
                ["lockChanges"] = JsonNode.Parse(
                    Serialize(
                        preview.LockChangeEntries?.ToList() ?? [],
                        QueryJsonContext.Default.ListPreviewChange
                    )
                ),
                ["deploymentChanges"] = JsonNode.Parse(
                    Serialize(
                        preview.DeploymentChangeEntries?.ToList() ?? [],
                        QueryJsonContext.Default.ListPreviewChange
                    )
                ),
                ["added"] = Strings(preview.Added),
                ["removed"] = Strings(preview.Removed),
                ["replaced"] = Strings(preview.Replaced),
                ["adopted"] = Strings(preview.Adopted),
                ["missingStore"] = Strings(preview.MissingStore),
            }.ToJsonString();
        }

        var result = _client.Rollback(
            root,
            StorePath(arguments, enforceAllowlist: true),
            Int(arguments, "to"),
            OptionalString(arguments, "proxy"),
            Bool(arguments, "offline"),
            Bool(arguments, "allowRidChange")
        );
        return new JsonObject
        {
            ["generation"] = result.Generation,
            ["sei"] = result.SeiInstalled,
            ["files"] = result.FilesDeployed,
            ["platform"] = PlatformNode(
                result.Platform ?? new PlatformContext(PlatformViews.Universal)
            ),
        }.ToJsonString();
    }

    private static JsonArray Strings(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values)
        {
            array.Add((JsonNode)JsonValue.Create(value)!);
        }

        return array;
    }

    private string GenerationList(JsonObject arguments)
    {
        var root = Root(arguments, required: false, enforceAllowlist: false);
        var array = new JsonArray();
        foreach (
            var generation in _client.Generations(
                root,
                StorePath(arguments, enforceAllowlist: false)
            )
        )
        {
            array.Add(
                (JsonNode)
                    new JsonObject
                    {
                        ["generation"] = generation.Generation,
                        ["createdAt"] = generation.CreatedAt?.ToString("O"),
                        ["current"] = generation.Current,
                        ["sei"] = generation.SeiCount,
                        ["files"] = generation.FileCount,
                        ["rollbackable"] = generation.Valid,
                    }
            );
        }

        return array.ToJsonString();
    }

    private static JsonObject GenerationListSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["root"] = new JsonObject { ["type"] = "string" },
                ["store"] = new JsonObject { ["type"] = "string" },
            },
            ["required"] = new JsonArray(),
        };

    private string Audit(JsonObject arguments)
    {
        var root = Root(arguments, required: false, enforceAllowlist: false);
        var result = _client.AuditQuery(
            root,
            OptionalString(arguments, "proxy"),
            Bool(arguments, "offline"),
            StorePath(arguments, enforceAllowlist: false),
            Bool(arguments, "securityOnly"),
            OptionalString(arguments, "rid"),
            Bool(arguments, "installed")
        );
        return Serialize(result, QueryJsonContext.Default.AuditQueryResult);
    }

    private static JsonObject AuditSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["root"] = new JsonObject { ["type"] = "string" },
                ["proxy"] = new JsonObject { ["type"] = "string" },
                ["store"] = new JsonObject { ["type"] = "string" },
                ["offline"] = new JsonObject { ["type"] = "boolean" },
                ["securityOnly"] = new JsonObject { ["type"] = "boolean" },
                ["rid"] = new JsonObject { ["type"] = "string" },
                ["installed"] = new JsonObject { ["type"] = "boolean" },
            },
            ["required"] = new JsonArray(),
        };

    private string Root(JsonObject arguments, bool required, bool enforceAllowlist)
    {
        var root = OptionalString(arguments, "root");
        if (!string.IsNullOrWhiteSpace(root))
        {
            var full = SeikoClient.CanonicalizePath(root);
            if (
                enforceAllowlist
                && _allowedRoots.Count > 0
                && !RootedPath.IsUnderAny(full, _allowedRoots)
            )
            {
                throw new SeikoException($"root '{full}' is outside --allowed-root", "usage");
            }

            return full;
        }

        if (required)
        {
            throw new SeikoException("root is required for mutation tools", "usage");
        }

        return _defaultRoot;
    }

    private string StorePath(JsonObject arguments, bool enforceAllowlist)
    {
        var store = OptionalString(arguments, "store");
        var full = SeikoClient.CanonicalizePath(store ?? _defaultStore);
        if (!enforceAllowlist || (_allowedRoots.Count == 0 && _allowedStores.Count == 0))
        {
            return full;
        }

        if (_allowedStores.Count > 0)
        {
            if (!RootedPath.IsUnderAny(full, _allowedStores))
            {
                throw new SeikoException($"store '{full}' is outside --allowed-store", "usage");
            }

            return full;
        }

        if (!RootedPath.IsUnderAny(full, new[] { _defaultStore }))
        {
            throw new SeikoException($"store '{full}' is outside the default store", "usage");
        }

        return full;
    }

    private static string RequiredString(JsonObject arguments, string name) =>
        OptionalString(arguments, name) ?? throw new SeikoException($"{name} is required");

    private static string? OptionalString(JsonObject arguments, string name)
    {
        if (!arguments.TryGetPropertyValue(name, out var node))
        {
            return null;
        }

        if (node is null)
        {
            throw new SeikoException($"{name} must be a string");
        }

        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        throw new SeikoException($"{name} must be a string");
    }

    private static bool Bool(JsonObject arguments, string name)
    {
        if (!arguments.TryGetPropertyValue(name, out var node))
        {
            return false;
        }

        if (node is null)
        {
            throw new SeikoException($"{name} must be a boolean");
        }

        if (node is JsonValue value && value.TryGetValue<bool>(out var result))
        {
            return result;
        }

        throw new SeikoException($"{name} must be a boolean");
    }

    private static int? Int(JsonObject arguments, string name)
    {
        if (!arguments.TryGetPropertyValue(name, out var node))
        {
            return null;
        }

        if (node is null)
        {
            throw new SeikoException($"{name} must be an integer");
        }

        if (node is JsonValue value && value.TryGetValue<int>(out var result))
        {
            return result;
        }

        throw new SeikoException($"{name} must be an integer");
    }

    private static IReadOnlyList<string>? StringArray(
        JsonObject arguments,
        string name,
        bool keepEmpty = false
    )
    {
        if (!arguments.TryGetPropertyValue(name, out var node))
        {
            return null;
        }

        if (node is not JsonArray array)
        {
            throw new SeikoException($"{name} must be an array of strings");
        }

        var result = new List<string>();
        foreach (var item in array)
        {
            if (item is not JsonValue value || !value.TryGetValue<string>(out var text))
            {
                throw new SeikoException($"{name} must be an array of strings");
            }

            if (keepEmpty || !string.IsNullOrWhiteSpace(text))
            {
                result.Add(text.Trim());
            }
        }

        return result;
    }

    private static JsonObject? RidNode(string? rid)
    {
        if (rid is null)
        {
            return null;
        }

        var node = new JsonObject { ["rid"] = rid };

        return node;
    }

    private static JsonArray DependenciesNode(IReadOnlyList<SeiDependency> dependencies)
    {
        var array = new JsonArray();
        foreach (var dependency in dependencies)
        {
            array.Add(
                (JsonNode)
                    new JsonObject { ["name"] = dependency.Name, ["version"] = dependency.Version }
            );
        }

        return array;
    }

    private static JsonArray ArtifactDetailsNode(IReadOnlyList<SeiArtifactInfo> artifacts)
    {
        var array = new JsonArray();
        foreach (var artifact in artifacts)
        {
            var node = new JsonObject
            {
                ["rid"] = artifact.Rid,
                ["dependencies"] = DependenciesNode(artifact.Dependencies),
                ["prerequisites"] = DependenciesNode(artifact.Prerequisites),
                ["optionalPeers"] = DependenciesNode(artifact.OptionalPeers),
                ["conflicts"] = DependenciesNode(artifact.Conflicts),
            };

            // The group index is part of the artifact's identity to the
            // resolver and the lock, so an answer that hides the groups
            // describes a different artifact than the one `sk info` prints.
            if (artifact.DependencyGroups is { } groups)
            {
                var groupsNode = new JsonArray();
                foreach (var group in groups)
                {
                    groupsNode.Add(
                        (JsonNode)
                            new JsonObject
                            {
                                ["dependencies"] = DependenciesNode(group.Dependencies),
                                ["prerequisites"] = DependenciesNode(group.Prerequisites),
                                ["optionalPeers"] = DependenciesNode(group.OptionalPeers),
                                ["conflicts"] = DependenciesNode(group.Conflicts),
                            }
                    );
                }

                node["dependencyGroups"] = groupsNode;
            }

            array.Add(node);
        }

        return array;
    }

    private static JsonObject Tool(string name, string description, JsonObject schema) =>
        new()
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = schema,
        };

    // Every tool with a mutation branch declares dryRun/offline through this
    // helper, so the schema cannot omit flags the dispatcher validates.
    private static JsonObject MutationSchema(JsonObject properties, JsonArray required)
    {
        properties["dryRun"] = new JsonObject { ["type"] = "boolean" };
        properties["offline"] = new JsonObject { ["type"] = "boolean" };
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = required,
        };
    }

    private static JsonObject RootSchema(bool required) =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["root"] = new JsonObject { ["type"] = "string" } },
            ["required"] = required ? new JsonArray(JsonValue.Create("root")) : new JsonArray(),
        };

    private static JsonObject SearchSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["term"] = new JsonObject { ["type"] = "string" },
                ["tag"] = new JsonObject { ["type"] = "string" },
                ["license"] = new JsonObject { ["type"] = "string" },
                ["limit"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 },
                ["root"] = new JsonObject { ["type"] = "string" },
                ["proxy"] = new JsonObject { ["type"] = "string" },
                ["store"] = new JsonObject { ["type"] = "string" },
                ["offline"] = new JsonObject { ["type"] = "boolean" },
            },
            ["required"] = new JsonArray(JsonValue.Create("term")),
        };

    private static JsonObject InfoSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["name"] = new JsonObject { ["type"] = "string" },
                ["root"] = new JsonObject { ["type"] = "string" },
                ["proxy"] = new JsonObject { ["type"] = "string" },
                ["store"] = new JsonObject { ["type"] = "string" },
                ["offline"] = new JsonObject { ["type"] = "boolean" },
            },
            ["required"] = new JsonArray(JsonValue.Create("name")),
        };

    private static JsonObject SyncSchema() =>
        MutationSchema(
            new JsonObject
            {
                ["root"] = new JsonObject { ["type"] = "string" },
                ["store"] = new JsonObject { ["type"] = "string" },
                ["frozen"] = new JsonObject { ["type"] = "boolean" },
                ["locked"] = new JsonObject { ["type"] = "boolean" },
                ["pre"] = new JsonObject { ["type"] = "boolean" },
                ["latestInstallable"] = new JsonObject { ["type"] = "boolean" },
                ["allowCritical"] = new JsonObject { ["type"] = "boolean" },
                ["adopt"] = new JsonObject { ["type"] = "boolean" },
                ["force"] = new JsonObject { ["type"] = "boolean" },
                ["resetPreserved"] = new JsonObject { ["type"] = "boolean" },
                ["diagnostics"] = new JsonObject { ["type"] = "boolean" },
                ["jobs"] = new JsonObject { ["type"] = "integer" },
                ["proxy"] = new JsonObject { ["type"] = "string" },
            },
            new JsonArray(JsonValue.Create("root"))
        );

    private static JsonObject ConfigGetSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["root"] = new JsonObject { ["type"] = "string" },
                ["key"] = new JsonObject { ["type"] = "string" },
            },
            ["required"] = new JsonArray(JsonValue.Create("key")),
        };

    private static JsonObject StoreSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["store"] = new JsonObject { ["type"] = "string" } },
            ["required"] = new JsonArray(),
        };

    private static JsonObject SourceAddSchema() =>
        MutationSchema(
            new JsonObject
            {
                ["root"] = new JsonObject { ["type"] = "string" },
                ["id"] = new JsonObject { ["type"] = "string" },
                ["index"] = new JsonObject { ["type"] = "string" },
                ["tokenHosts"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                },
                ["mirrors"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                },
            },
            new JsonArray(
                JsonValue.Create("root"),
                JsonValue.Create("id"),
                JsonValue.Create("index")
            )
        );

    private static JsonObject SourceRemoveSchema() =>
        MutationSchema(
            new JsonObject
            {
                ["root"] = new JsonObject { ["type"] = "string" },
                ["id"] = new JsonObject { ["type"] = "string" },
            },
            new JsonArray(JsonValue.Create("root"), JsonValue.Create("id"))
        );

    private static JsonObject ConfigSetSchema() =>
        MutationSchema(
            new JsonObject
            {
                ["root"] = new JsonObject { ["type"] = "string" },
                ["key"] = new JsonObject { ["type"] = "string" },
                ["value"] = new JsonObject { ["type"] = "string" },
            },
            new JsonArray(JsonValue.Create("root"), JsonValue.Create("key"))
        );

    private static JsonObject CacheCleanSchema() =>
        MutationSchema(
            new JsonObject
            {
                ["root"] = new JsonObject { ["type"] = "string" },
                ["store"] = new JsonObject { ["type"] = "string" },
            },
            new JsonArray(JsonValue.Create("root"))
        );

    private static JsonObject InitSchema() =>
        MutationSchema(
            new JsonObject
            {
                ["root"] = new JsonObject { ["type"] = "string" },
            },
            new JsonArray(JsonValue.Create("root"))
        );

    private static JsonObject ListSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["root"] = new JsonObject { ["type"] = "string" },
                ["installed"] = new JsonObject { ["type"] = "boolean" },
                ["locked"] = new JsonObject { ["type"] = "boolean" },
                ["allPlatforms"] = new JsonObject { ["type"] = "boolean" },
            },
            ["required"] = new JsonArray(),
        };

    private static JsonObject WhySchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["name"] = new JsonObject { ["type"] = "string" },
                ["root"] = new JsonObject { ["type"] = "string" },
                ["rid"] = new JsonObject { ["type"] = "string" },
                ["allPlatforms"] = new JsonObject { ["type"] = "boolean" },
            },
            ["required"] = new JsonArray(JsonValue.Create("name")),
        };

    private static JsonObject TreeSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["root"] = new JsonObject { ["type"] = "string" },
                ["rid"] = new JsonObject { ["type"] = "string" },
                ["allPlatforms"] = new JsonObject { ["type"] = "boolean" },
            },
            ["required"] = new JsonArray(),
        };

    private static JsonObject OutdatedSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["root"] = new JsonObject { ["type"] = "string" },
                ["proxy"] = new JsonObject { ["type"] = "string" },
                ["pre"] = new JsonObject { ["type"] = "boolean" },
                ["store"] = new JsonObject { ["type"] = "string" },
                ["offline"] = new JsonObject { ["type"] = "boolean" },
                ["rid"] = new JsonObject { ["type"] = "string" },
                ["allPlatforms"] = new JsonObject { ["type"] = "boolean" },
            },
            ["required"] = new JsonArray(),
        };

    private static JsonObject AddSchema() =>
        MutationSchema(
            new JsonObject
            {
                ["root"] = new JsonObject { ["type"] = "string" },
                ["specs"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                },
                ["remove"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                },
                ["spec"] = new JsonObject { ["type"] = "string" },
                ["store"] = new JsonObject { ["type"] = "string" },
                ["pre"] = new JsonObject { ["type"] = "boolean" },
                ["jobs"] = new JsonObject { ["type"] = "integer" },
                ["proxy"] = new JsonObject { ["type"] = "string" },
                ["latestInstallable"] = new JsonObject { ["type"] = "boolean" },
                ["allowCritical"] = new JsonObject { ["type"] = "boolean" },
                ["adopt"] = new JsonObject { ["type"] = "boolean" },
                ["force"] = new JsonObject { ["type"] = "boolean" },
                ["resetPreserved"] = new JsonObject { ["type"] = "boolean" },
                ["noSync"] = new JsonObject { ["type"] = "boolean" },
                ["diagnostics"] = new JsonObject { ["type"] = "boolean" },
            },
            new JsonArray(JsonValue.Create("root"))
        );

    private static JsonObject RemoveSchema() => SyncMutationSchema(requireSpec: false);

    private static JsonObject UpdateSchema() =>
        MutationSchema(
            new JsonObject
            {
                ["root"] = new JsonObject { ["type"] = "string" },
                ["name"] = new JsonObject { ["type"] = "string" },
                ["latest"] = new JsonObject { ["type"] = "boolean" },
                ["store"] = new JsonObject { ["type"] = "string" },
                ["pre"] = new JsonObject { ["type"] = "boolean" },
                ["latestInstallable"] = new JsonObject { ["type"] = "boolean" },
                ["allowCritical"] = new JsonObject { ["type"] = "boolean" },
                ["adopt"] = new JsonObject { ["type"] = "boolean" },
                ["force"] = new JsonObject { ["type"] = "boolean" },
                ["resetPreserved"] = new JsonObject { ["type"] = "boolean" },
                ["noSync"] = new JsonObject { ["type"] = "boolean" },
                ["diagnostics"] = new JsonObject { ["type"] = "boolean" },
                ["jobs"] = new JsonObject { ["type"] = "integer" },
                ["proxy"] = new JsonObject { ["type"] = "string" },
            },
            new JsonArray(JsonValue.Create("root"))
        );

    private static JsonObject SyncMutationSchema(bool requireSpec)
    {
        var properties = new JsonObject
        {
            ["root"] = new JsonObject { ["type"] = "string" },
            [requireSpec ? "spec" : "name"] = new JsonObject { ["type"] = "string" },
            ["store"] = new JsonObject { ["type"] = "string" },
            ["pre"] = new JsonObject { ["type"] = "boolean" },
            ["jobs"] = new JsonObject { ["type"] = "integer" },
            ["proxy"] = new JsonObject { ["type"] = "string" },
        };
        if (requireSpec)
        {
            properties["latestInstallable"] = new JsonObject { ["type"] = "boolean" };
        }

        properties["allowCritical"] = new JsonObject { ["type"] = "boolean" };
        properties["adopt"] = new JsonObject { ["type"] = "boolean" };
        properties["force"] = new JsonObject { ["type"] = "boolean" };
        properties["resetPreserved"] = new JsonObject { ["type"] = "boolean" };
        properties["noSync"] = new JsonObject { ["type"] = "boolean" };
        properties["diagnostics"] = new JsonObject { ["type"] = "boolean" };
        if (!requireSpec)
        {
            properties["purge"] = new JsonObject { ["type"] = "boolean" };
        }

        return MutationSchema(
            properties,
            new JsonArray(
                JsonValue.Create("root"),
                JsonValue.Create(requireSpec ? "spec" : "name")
            )
        );
    }

    private static JsonObject DoctorSchema() =>
        MutationSchema(
            new JsonObject
            {
                ["root"] = new JsonObject { ["type"] = "string" },
                ["store"] = new JsonObject { ["type"] = "string" },
                ["clean"] = new JsonObject { ["type"] = "boolean" },
                ["strict"] = new JsonObject { ["type"] = "boolean" },
            },
            new JsonArray(JsonValue.Create("root"))
        );

    private static JsonObject CheckSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["root"] = new JsonObject { ["type"] = "string" },
                ["strict"] = new JsonObject { ["type"] = "boolean" },
            },
            ["required"] = new JsonArray(JsonValue.Create("root")),
        };

    private static JsonObject IndexVerifySchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string" },
                ["checkArtifacts"] = new JsonObject { ["type"] = "boolean" },
                ["strict"] = new JsonObject { ["type"] = "boolean" },
                ["proxy"] = new JsonObject { ["type"] = "string" },
                ["offline"] = new JsonObject { ["type"] = "boolean" },
            },
            ["required"] = new JsonArray(),
        };

    private string IndexCatalog(JsonObject arguments, ExecutionMode mode)
    {
        var check = Bool(arguments, "check");
        var pathOption = OptionalString(arguments, "path");
        if (!check)
        {
            // Writing is a mutation: it needs an explicit target and the same
            // directory boundary as other mutation tools (ADR-0015). Check
            // mode stays read-only and unrestricted.
            if (string.IsNullOrWhiteSpace(pathOption))
            {
                throw new SeikoException("path is required when index_catalog writes", "usage");
            }
        }

        var directory = Path.GetFullPath(pathOption ?? Directory.GetCurrentDirectory());
        if (!check)
        {
            directory = SeikoClient.CanonicalizePath(directory);
            if (_allowedRoots.Count > 0 && !RootedPath.IsUnderAny(directory, _allowedRoots))
            {
                throw new SeikoException($"path '{directory}' is outside --allowed-root", "usage");
            }
        }

        var result = CatalogFile.Sync(directory, mode);
        return new JsonObject
        {
            ["root"] = result.Root,
            ["sei"] = result.Sei,
            ["wrote"] = result.Wrote,
            ["stale"] = result.Stale,
        }.ToJsonString();
    }

    private static JsonObject IndexCatalogSchema() =>
        MutationSchema(
            new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string" },
                ["check"] = new JsonObject { ["type"] = "boolean" },
            },
            []
        );

    private static JsonObject RollbackSchema() =>
        MutationSchema(
            new JsonObject
            {
                ["root"] = new JsonObject { ["type"] = "string" },
                ["store"] = new JsonObject { ["type"] = "string" },
                ["to"] = new JsonObject { ["type"] = "integer" },
                ["proxy"] = new JsonObject { ["type"] = "string" },
                ["allowRidChange"] = new JsonObject { ["type"] = "boolean" },
            },
            new JsonArray(JsonValue.Create("root"))
        );

    private static JsonObject ToolResult(string text) =>
        new()
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["isError"] = false,
        };

    private static JsonObject ToolError(string message) =>
        new()
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = message }),
            ["isError"] = true,
        };

    private static string Result(JsonNode? id, JsonNode result) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["result"] = result,
        }.ToJsonString();

    private static string Error(JsonNode? id, int code, string message) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        }.ToJsonString();
}
