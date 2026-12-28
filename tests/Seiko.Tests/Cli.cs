using System.Diagnostics;

namespace Seiko.Tests;

// The CLI lives in its own project output; the test project only references
// the library, so process-level tests resolve the binary by walking up to the
// repo root.
internal static class Cli
{
    private static string Path()
    {
        // The test assembly lives under bin/<configuration>; CI builds Release
        // while a local run is usually Debug, so try the matching one first.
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
                    "CommandLine",
                    "bin",
                    candidateConfiguration,
                    "net10.0",
                    OperatingSystem.IsWindows() ? "sk.exe" : "sk"
                );
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            directory = directory.Parent;
        }

        // Returning empty output made every CLI assertion pass vacuously.
        throw new InvalidOperationException(
            "sk was not found; build src/CommandLine before running the CLI tests"
        );
    }

    public static (string Stdout, string Stderr, int ExitCode) Run(
        IEnumerable<string> args,
        IDictionary<string, string>? environment = null
    )
    {
        using var process = Start(args, environment);
        // Drain both pipes concurrently: reading stdout to EOF first would
        // deadlock a process that fills stderr while stdout is still open.
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeoutMilliseconds))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // The process exited between the timeout and the kill.
            }

            process.WaitForExit(5000);
            var partialOut = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : "";
            var partialErr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : "";
            throw new TimeoutException(
                $"sk {string.Join(' ', args)} timed out after {TimeoutMilliseconds} ms\n"
                    + $"stdout:\n{partialOut}\nstderr:\n{partialErr}"
            );
        }

        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();
        return (stdout, stderr, process.ExitCode);
    }

    public static Process Start(
        IEnumerable<string> args,
        IDictionary<string, string>? environment = null
    )
    {
        var start = new ProcessStartInfo(Path())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        start.Environment["DOTNET_NOLOGO"] = "1";
        // Human text is localised; tests that assert English substrings must
        // not depend on the machine's UI language (ADR-0034). Locale tests
        // override LANG through the environment argument below.
        start.Environment["LANG"] = "en";
        start.Environment.Remove("LC_ALL");
        start.Environment.Remove("LC_MESSAGES");
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        foreach (var (key, value) in environment ?? new Dictionary<string, string>())
        {
            start.Environment.Remove(key);
            start.Environment[key] = value;
        }

        return Process.Start(start)!;
    }

    private const int TimeoutMilliseconds = 120_000;
}
