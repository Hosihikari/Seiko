using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Seiko.Tests;

// Runs the real seiko-mcp binary over stdio, so tests exercise the same
// JSON-RPC boundary an MCP client sees instead of calling server methods
// directly.
internal sealed class McpProcess : IDisposable
{
    private readonly Process _process;
    private readonly StreamWriter _input;
    private readonly Task<string> _stderr;
    private int _id;

    public McpProcess(IEnumerable<string> args)
    {
        var start = new ProcessStartInfo(Binary())
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["LANG"] = "en";
        start.Environment.Remove("LC_ALL");
        start.Environment.Remove("LC_MESSAGES");
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        _process = Process.Start(start)!;
        _input = _process.StandardInput;
        _input.AutoFlush = true;
        _stderr = _process.StandardError.ReadToEndAsync();
    }

    public JsonObject Call(string tool, JsonObject arguments)
    {
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = ++_id,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments },
        }.ToJsonString();
        _input.WriteLine(request);
        var response = JsonNode.Parse(ReadLine())!.AsObject();
        if (response["error"] is { } error)
        {
            throw new InvalidOperationException($"{tool}: {error.ToJsonString()}");
        }

        return response["result"]!.AsObject();
    }

    private string ReadLine()
    {
        var task = _process.StandardOutput.ReadLineAsync();
        if (!task.Wait(120_000))
        {
            try
            {
                _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }

            throw new TimeoutException($"seiko-mcp timed out\nstderr:\n{Stderr()}");
        }

        return task.Result
            ?? throw new InvalidOperationException($"seiko-mcp exited\nstderr:\n{Stderr()}");
    }

    private string Stderr() => _stderr.IsCompletedSuccessfully ? _stderr.Result : "";

    private static string Binary()
    {
        var configuration = AppContext.BaseDirectory.Contains(
            $"{System.IO.Path.DirectorySeparatorChar}Release{System.IO.Path.DirectorySeparatorChar}",
            StringComparison.Ordinal
        )
            ? "Release"
            : "Debug";
        var configurations =
            configuration == "Release"
                ? new[] { "Release", "Debug" }
                : new[] { "Debug", "Release" };
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            foreach (var candidateConfiguration in configurations)
            {
                var candidate = System.IO.Path.Combine(
                    directory.FullName,
                    "src",
                    "McpServer",
                    "bin",
                    candidateConfiguration,
                    "net10.0",
                    OperatingSystem.IsWindows() ? "seiko-mcp.exe" : "seiko-mcp"
                );
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            "seiko-mcp was not found; build src/McpServer before running the MCP tests"
        );
    }

    public void Dispose()
    {
        try
        {
            _input.Close();
        }
        catch (IOException) { }

        if (!_process.WaitForExit(5000))
        {
            try
            {
                _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }

            _process.WaitForExit(5000);
        }

        _process.Dispose();
    }
}
