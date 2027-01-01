using System.Text.Json;
using Seiko.LockV3;
using V3 = Seiko.LockV3;

namespace Seiko;

// One platform class of a v3 lock: a named concrete RID or the Other class
// covering every remaining platform. An unsupported class is kept so full
// platform views can show that it is covered without a solution.
internal sealed record LockPlatformClass(ResolutionTarget Target, V3.LockSlice Slice)
{
    public string Label => PlatformViews.Label(Target);
    public bool Supported => Slice.Supported;
}

// The actual installed result derived from the current state, its recorded
// deployed RID and the current generation's full v3 lock sliced for that RID.
// The project lock is deliberately never consulted: it can be ahead of the
// deployment (for example after `sk lock` or `--no-sync`).
internal sealed class InstalledSnapshot
{
    public bool StateExists { get; init; }
    public string? Rid { get; init; }
    public bool Available { get; init; }
    public string? Reason { get; init; }
    public int Generation { get; init; }
    public V3.SeikoLock? Lock { get; init; }
    public V3.LockSlice? Slice { get; init; }

    public IReadOnlyList<V3.LockSlicePackage> Packages => Slice?.Packages ?? [];

    public static InstalledSnapshot NotDeployed { get; } =
        new() { StateExists = false, Available = true };
}

internal static class PlatformViews
{
    public const string Universal = "universal";
    public const string Coverage = "coverage";
    public const string Target = "target";
    // Concrete RIDs are normalized to lowercase, so the capitalized category
    // label cannot collide with the real concrete RID "other".
    public const string OtherLabel = "Other";

    public static string Mode(V3.SeikoLock? lockFile) =>
        lockFile is null ? Universal
        : lockFile.Target is not null ? Target
        : lockFile.Coverage is not null ? Coverage
        : Universal;

    public static string Label(ResolutionTarget target) =>
        target.IsOther ? OtherLabel : NormalizeRid(target.Rid!) ;

    public static string NormalizeRid(string rid) =>
        rid.Trim().ToLowerInvariant();

    public static PlatformContext SingleContext(
        V3.SeikoLock? lockFile,
        string rid,
        string? installedRid
    ) =>
        new(
            Mode(lockFile),
            NormalizeRid(rid),
            installedRid is null ? null : NormalizeRid(installedRid)
        );

    public static PlatformContextAll AllContext(V3.SeikoLock? lockFile) => new(Mode(lockFile));

    // Every platform class in a lock, in deterministic label order (Other
    // last). Universal locks have only the Other class: all concrete platforms
    // share its result.
    public static List<LockPlatformClass> Classes(V3.SeikoLock? lockFile)
    {
        if (lockFile is null)
        {
            return [];
        }

        var classes = new List<LockPlatformClass>();
        if (lockFile.Target is { } target)
        {
            foreach (var rid in target.Rids.OrderBy(rid => rid, StringComparer.Ordinal))
            {
                classes.Add(
                    new LockPlatformClass(
                        ResolutionTarget.Concrete(rid),
                        lockFile.Slice(ResolutionTarget.Concrete(rid))
                    )
                );
            }

            return classes;
        }

        if (lockFile.Coverage is { } coverage)
        {
            foreach (var rid in coverage.Supported.OrderBy(rid => rid, StringComparer.Ordinal))
            {
                classes.Add(
                    new LockPlatformClass(
                        ResolutionTarget.Concrete(rid),
                        lockFile.Slice(ResolutionTarget.Concrete(rid))
                    )
                );
            }

            foreach (var rid in coverage.Unsupported.OrderBy(rid => rid, StringComparer.Ordinal))
            {
                classes.Add(
                    new LockPlatformClass(
                        ResolutionTarget.Concrete(rid),
                        lockFile.Slice(ResolutionTarget.Concrete(rid))
                    )
                );
            }

            if (coverage.Other)
            {
                classes.Add(
                    new LockPlatformClass(
                        ResolutionTarget.Other,
                        lockFile.Slice(ResolutionTarget.Other)
                    )
                );
            }

            return classes;
        }

        classes.Add(
            new LockPlatformClass(
                ResolutionTarget.Other,
                lockFile.Slice(ResolutionTarget.Other)
            )
        );
        return classes;
    }

    public static bool IsOutsideTarget(V3.SeikoLock lockFile, string rid) =>
        lockFile.Target is { } target
        && !target.Rids.Any(candidate => V3.LockText.RidEquivalent(candidate, rid));

    // A slice for a concrete RID that may be outside an explicit target.
    // Returns null when the RID is not covered at all by the lock target.
    public static V3.LockSlice? TrySliceConcrete(V3.SeikoLock lockFile, string rid)
    {
        if (IsOutsideTarget(lockFile, rid))
        {
            return null;
        }

        return lockFile.Slice(ResolutionTarget.Concrete(rid));
    }

    public static QueryDiagnostic? CoverageDiagnostic(
        V3.SeikoLock lockFile,
        ResolutionTarget target
    )
    {
        if (!target.IsOther && IsOutsideTarget(lockFile, target.Rid!))
        {
            return new QueryDiagnostic(
                "platform-uncovered",
                $"platform '{NormalizeRid(target.Rid!)}' is outside lock target (target.rids: {string.Join(", ", lockFile.Target!.Rids)})"
            );
        }

        var slice = lockFile.Slice(target);
        if (!slice.Supported)
        {
            return new QueryDiagnostic(
                "platform-unsupported",
                target.IsOther
                    ? "the lock has no solution for other platforms"
                    : $"the lock has no solution for platform '{NormalizeRid(target.Rid!)}'"
            );
        }

        return null;
    }

    public static InstalledSnapshot ReadInstalledSnapshot(string root)
    {
        root = Path.GetFullPath(root);
        var statePath = Path.Combine(root, ".seiko", "state.json");
        if (!File.Exists(statePath))
        {
            return InstalledSnapshot.NotDeployed;
        }

        LocalState? state;
        try
        {
            state = JsonSerializer.Deserialize(
                File.ReadAllBytes(statePath),
                SeikoJsonContext.Default.LocalState
            );
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return Unavailable($"invalid deployment state ({ex.Message})");
        }

        if (state is null)
        {
            return Unavailable("invalid deployment state");
        }

        var recordedRid = DeploymentState.TryNormalizeRid(state.Rid);
        if (!DeploymentState.IsReadableSchema(state.SchemaVersion))
        {
            return recordedRid is not null
                ? Unavailable(
                    recordedRid,
                    state.Generation,
                    $"unsupported deployment state schemaVersion {state.SchemaVersion}"
                )
                : Unavailable(
                    $"unsupported deployment state schemaVersion {state.SchemaVersion}"
                );
        }

        if (state.Files is null)
        {
            return recordedRid is not null
                ? Unavailable(recordedRid, state.Generation, "deployment state has no file list")
                : Unavailable("deployment state has no file list");
        }

        var rid = recordedRid;
        if (rid is null)
        {
            // A transitional v3 state has no actual RID; never guess one.
            return new InstalledSnapshot
            {
                StateExists = true,
                Rid = null,
                Available = false,
                Reason = "deployment state has no recorded rid",
                Generation = state.Generation,
            };
        }

        var generation = state.Generation;
        if (generation <= 0)
        {
            return new InstalledSnapshot
            {
                StateExists = true,
                Rid = rid,
                Available = false,
                Reason = "deployment state has no generation",
                Generation = generation,
            };
        }

        var lockPath = Path.Combine(
            root,
            ".seiko",
            "generations",
            generation.ToString(),
            "lock.json"
        );
        V3.SeikoLock? snapshotLock;
        try
        {
            snapshotLock = V3.LockFile.Read(lockPath);
        }
        catch (Exception ex) when (ex is SeikoException or IOException or UnauthorizedAccessException or JsonException)
        {
            return Unavailable(rid, generation, $"generation {generation} lock is invalid ({ex.Message})");
        }

        if (snapshotLock is null)
        {
            return Unavailable(rid, generation, $"generation {generation} lock is missing");
        }

        V3.LockSlice slice;
        try
        {
            slice = snapshotLock.Slice(ResolutionTarget.Concrete(rid));
        }
        catch (SeikoException ex)
        {
            return Unavailable(
                rid,
                generation,
                $"generation {generation} lock has no slice for rid '{rid}' ({ex.Message})"
            );
        }

        return new InstalledSnapshot
        {
            StateExists = true,
            Rid = rid,
            Available = true,
            Generation = generation,
            Lock = snapshotLock,
            Slice = slice,
        };
    }

    private static InstalledSnapshot Unavailable(string reason) =>
        new() { StateExists = true, Available = false, Reason = reason };

    private static InstalledSnapshot Unavailable(string rid, int generation, string reason) =>
        new()
        {
            StateExists = true,
            Rid = rid,
            Available = false,
            Reason = reason,
            Generation = generation,
        };
}
