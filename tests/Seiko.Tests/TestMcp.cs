using System.Text.Json.Nodes;
using Seiko.McpServer;

namespace Seiko.Tests;

internal static class TestMcp
{
    internal static JsonObject CallTool(
        SeikoMcpServer server,
        string name,
        JsonObject arguments
    )
    {
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = name, ["arguments"] = arguments },
        }.ToJsonString();
        return JsonNode.Parse(server.Handle(request)!)!.AsObject()["result"]!.AsObject();
    }

    internal static string ToolText(JsonObject result) =>
        result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>();
}
