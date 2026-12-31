using System.Text;
using System.Text.Json;

namespace Seiko;

public sealed record DeployedSei(
    string Name,
    string Version,
    string Directory,
    SeiManifest Manifest,
    IReadOnlyDictionary<string, StoreFileDigest> Digests
);

public sealed class DeployResult
{
    public required int FileCount { get; init; }
}

public static class Deployer
{
    internal static AsyncLocal<Action<int>?> AppliedForTests { get; } = new();

    // Runs once, immediately before the first non-overwriting publish move.
    // The window between the plan and that move is otherwise only reachable
    // by a second process.
    internal static AsyncLocal<Action?> BeforeFirstPublishForTests { get; } = new();

    // Runs once, after the first held copy was written and before it replaces
    // the path: the moment a kill would leave the temporary behind.
    internal static AsyncLocal<Action?> BeforeFirstDetachMoveForTests { get; } = new();

    // Runs immediately before an existing managed target is moved into the
    // transaction's captured versions, for tests that inject a save in the
    // plan-to-capture window.
    internal static AsyncLocal<Action<string>?> BeforeExistingCaptureForTests { get; } = new();

    // Runs immediately after an existing managed target was moved into the
    // transaction's captured versions and before its replacement is published:
    // the window where the original path can be saved again.
    internal static AsyncLocal<Action<string>?> AfterExistingCaptureForTests { get; } = new();

    public static void Recover(string root, string stateDirectory) =>
        DeploymentTransaction.Recover(root, stateDirectory);

    public static DeployResult Deploy(
        string root,
        IReadOnlyList<DeployedSei> sei,
        string stateDirectory,
        SeikoLock lockFile,
        int? generationOverride = null,
        bool writeLock = false,
        byte[]? restoreConfig = null,
        bool adopt = false,
        bool force = false,
        IReadOnlyDictionary<string, string>? adoptedSnapshots = null,
        bool resetPreserved = false,
        IReadOnlyDictionary<string, DeployedFile>? targetFiles = null,
        Seiko.LockV3.SeikoLock? lockV3 = null,
        string? deployedRid = null
    ) =>
        DeployCore(
            root,
            sei,
            stateDirectory,
            lockFile,
            generationOverride,
            writeLock,
            restoreConfig,
            transaction: null,
            adopt,
            force,
            adoptedSnapshots,
            resetPreserved,
            targetFiles,
            lockV3,
            deployedRid
        );

    internal static DeployResult DeployInTransaction(
        string root,
        IReadOnlyList<DeployedSei> sei,
        string stateDirectory,
        SeikoLock lockFile,
        DeploymentTransaction transaction,
        int? generationOverride = null,
        bool writeLock = false,
        byte[]? restoreConfig = null,
        bool adopt = false,
        bool force = false,
        IReadOnlyDictionary<string, string>? adoptedSnapshots = null,
        bool resetPreserved = false,
        Seiko.LockV3.SeikoLock? lockV3 = null,
        string? deployedRid = null
    ) =>
        DeployCore(
            root,
            sei,
            stateDirectory,
            lockFile,
            generationOverride,
            writeLock,
            restoreConfig,
            transaction,
            adopt,
            force,
            adoptedSnapshots,
            resetPreserved,
            targetFiles: null,
            lockV3,
            deployedRid
        );

    private static DeployResult DeployCore(
        string root,
        IReadOnlyList<DeployedSei> sei,
        string stateDirectory,
        SeikoLock lockFile,
        int? generationOverride,
        bool writeLock,
        byte[]? restoreConfig,
        DeploymentTransaction? transaction,
        bool adopt,
        bool force,
        IReadOnlyDictionary<string, string>? adoptedSnapshots,
        bool resetPreserved,
        IReadOnlyDictionary<string, DeployedFile>? targetFiles,
        Seiko.LockV3.SeikoLock? lockV3,
        string? deployedRid
    )
    {
        root = Path.GetFullPath(root);
        stateDirectory = Path.GetFullPath(stateDirectory);
        var configPath = Path.Combine(root, "seiko.conf");
        if (restoreConfig is null && !File.Exists(configPath))
        {
            throw new SeikoException("missing seiko.conf; cannot record a generation", "config");
        }

        var configSnapshot = restoreConfig ?? File.ReadAllBytes(configPath);
        var desired = BuildDesired(sei);

        // A rollback restores the target generation's adopted content, which
        // only exists as a per-file snapshot: the store holds package bytes.
        var adoptedFrom = new Dictionary<string, string>(StringComparer.Ordinal);
        if (adoptedSnapshots is not null)
        {
            foreach (var (relative, snapshot) in adoptedSnapshots)
            {
                if (!desired.TryGetValue(relative, out var entry))
                {
                    continue;
                }

                if (!File.Exists(snapshot))
                {
                    throw new SeikoException(
                        $"generation snapshot for adopted file {relative} is missing",
                        "deploy"
                    );
                }

                // The caller validated the snapshot against the target
                // generation's record; reusing that digest keeps the new state
                // identical to the restored one.
                var sha256 = Hashing.Sha256File(snapshot);
                desired[relative] = new DesiredFile
                {
                    SourcePath = snapshot,
                    StoreDirectory = stateDirectory,
                    Sha256 = sha256,
                    Owners = entry.Owners,
                    Modes = entry.Modes,
                    SnapshotSource = true,
                };
                adoptedFrom[relative] = snapshot;
            }
        }

        var statePath = Path.Combine(stateDirectory, "state.json");
        var hadState = File.Exists(statePath);
        var state = hadState
            ? JsonSerializer.Deserialize(
                File.ReadAllBytes(statePath),
                SeikoJsonContext.Default.LocalState
            ) ?? new LocalState()
            : new LocalState();
        if (!DeploymentState.IsReadableSchema(state.SchemaVersion))
        {
            // v0 accepts the current and the transitional v3 state: anything
            // older is a hard error, not a silent reset, so an upgrade cannot
            // look like an empty root and deploy over the old environment.
            throw new SeikoException(
                $"unsupported deployment state schemaVersion {state.SchemaVersion}",
                "io"
            );
        }

        if (state.Files is null)
        {
            throw new SeikoException("deployment state has no file list", "deploy");
        }

        PathSafety.EnsureNoLinks(root, Relative(root, stateDirectory));
        foreach (var relative in desired.Keys)
        {
            PathSafety.EnsureNoLinks(root, relative);
        }

        foreach (var (relative, record) in state.Files)
        {
            if (record is null)
            {
                throw new SeikoException(
                    $"deployment state has no record for {relative}",
                    "deploy"
                );
            }

            PathSafety.EnsureNoLinks(root, relative);
        }

        if (hadState)
        {
            DeploymentState.RequireRecordedRid(state, "deployment state");
        }

        var managed = new HashSet<string>(state.Files.Keys, StringComparer.Ordinal);

        // A rollback reproduces the target generation, so that generation's
        // own records are the authority for what it deployed; a normal run
        // reads the current state. `preserved` marks are how --reset-preserved
        // records its opt-in, and they only matter for the normal run: on a
        // rollback the target's file list already says what it managed.
        var rollback = targetFiles is not null;
        var authoritative = targetFiles ?? state.Files;

        var preservedPaths = new HashSet<string>(
            sei.SelectMany(item => item.Manifest.Artifact?.Preserve ?? []),
            StringComparer.Ordinal
        );

        // Whether the reset survives on the new record: the target's own mark
        // on a rollback, the flag or the previous mark on a normal run.
        bool PreservedOnRecord(string relative, string after) =>
            preservedPaths.Contains(after)
            && (
                resetPreserved
                || (authoritative.TryGetValue(relative, out var record) && record.Preserved)
            );
        var preservedHere = new HashSet<string>(StringComparer.Ordinal);
        var retained = new List<string>();
        // The temporary name each held copy is written to. Chosen with the
        // journal entry so recovery and the copy agree on one file.
        var detachTemporaries = new Dictionary<string, string>(StringComparer.Ordinal);
        var replaceable = ValidateDesiredTree(root, desired, managed, force);
        var adoptedHashes = new Dictionary<string, string>(StringComparer.Ordinal);

        var mutations = new List<Mutation>();
        foreach (var oldFile in state.Files.Keys)
        {
            if (IsReserved(oldFile))
            {
                throw new SeikoException(
                    $"deployment state contains a reserved path: {oldFile}",
                    "deploy"
                );
            }

            if (desired.ContainsKey(oldFile) || !File.Exists(Native(root, oldFile)))
            {
                continue;
            }

            var record = state.Files[oldFile];
            var actual = Hashing.Sha256File(Native(root, oldFile));
            var edited = !string.Equals(actual, record.Sha256, StringComparison.Ordinal);
            if (edited && !record.Adopted && !force && !adopt)
            {
                throw new SeikoException(
                    $"deployment conflict: managed file {oldFile} was modified; pass --force to delete it or --adopt to keep it",
                    "deploy"
                );
            }

            // Adopted content is user state: keep it on disk and drop only the
            // ownership record. force still deletes; an untouched file is
            // cleaned up as before. A rollback reproduces the target
            // generation, so a file adopted only in newer generations goes.
            if (!force && adoptedSnapshots is null && (record.Adopted || adopt))
            {
                continue;
            }

            mutations.Add(
                new Mutation(
                    oldFile,
                    null,
                    OverwriteAllowed: force,
                    PlannedSha256: actual
                )
            );
        }

        foreach (var (relative, file) in desired)
        {
            var destination = Native(root, relative);
            var exists = File.Exists(destination);
            var managedHere = authoritative.TryGetValue(relative, out var previous);

            // A preserve path is the user's from the moment it first lands:
            // existing content wins over the artifact's copy and the path is
            // left out of the state, so no later run rewrites or deletes it.
            // Two things override that: --reset-preserved, which turns the
            // path into a managed file and records that it was reset; and the
            // state already carrying that record. A path an earlier version
            // managed without a reset is still the user's from the moment the
            // declaration appears. A rollback instead reproduces the target
            // generation, so there its own record decides — and when the
            // record exists the path is managed again, which means a user
            // edit made since falls under the ordinary conflict rules.
            if (
                preservedPaths.Contains(relative)
                && !resetPreserved
                && !(managedHere && previous!.Preserved)
            )
            {
                preservedHere.Add(relative);
                if (!exists)
                {
                    mutations.Add(new Mutation(relative, file, CreatedHere: true));
                }
                else
                {
                    // An owned link (hardlink or reflink) still writes through
                    // an in-place edit into the store. The file just left
                    // management, so it must become an independent copy.
                    retained.Add(relative);
                }

                continue;
            }

            // --reset-preserved turns the declared paths back into ordinary
            // desired files, so an existing copy is replaced without asking
            // for --force as well. A rollback does not: reproducing a
            // generation must not overwrite what the user changed after it.
            // Every other collision keeps the usual rule.
            var reset = resetPreserved && preservedPaths.Contains(relative);
            var unchanged = false;
            string? plannedSha256 = null;
            if (exists)
            {
                var actual = Hashing.Sha256File(destination);
                plannedSha256 = actual;
                if (!managedHere && !adopt && !force && !reset)
                {
                    throw new SeikoException(
                        $"deployment conflict: unmanaged path {relative} is in the way; pass --adopt to keep it or --force to overwrite it",
                        "deploy"
                    );
                }

                // Whether the user changed the file is judged against the
                // current state's record of it — that is the deployment the
                // file on disk belongs to. The target's record only says
                // whether the path is in scope.
                var modified = !rollback
                    ? managedHere
                        && !previous!.Adopted
                        && !string.Equals(actual, previous.Sha256, StringComparison.Ordinal)
                    : !(
                        authoritative.TryGetValue(relative, out var targetRecord)
                        && string.Equals(actual, targetRecord.Sha256, StringComparison.Ordinal)
                    )
                        && (
                            state.Files.TryGetValue(relative, out var live)
                                ? !live.Adopted
                                    && !string.Equals(actual, live.Sha256, StringComparison.Ordinal)
                                // Not managed in the current generation either:
                                // nobody records this content, so it is the user's.
                                : true
                        );
                if (modified && !adopt && !force && !reset)
                {
                    throw new SeikoException(
                        $"deployment conflict: managed file {relative} was modified; pass --force to overwrite it or --adopt to keep it",
                        "deploy"
                    );
                }

                // On a rollback the target generation decides: a desired file
                // it recorded as adopted is served from its snapshot, every
                // other desired file is restored from the store.
                var keepExisting =
                    !force
                    && !reset
                    && adoptedSnapshots is null
                    && (adopt || (managedHere && previous!.Adopted));
                if (keepExisting)
                {
                    adoptedHashes[relative] = actual;
                    continue;
                }

                unchanged = string.Equals(actual, file.Sha256, StringComparison.Ordinal);
            }

            if (!unchanged)
            {
                mutations.Add(
                    new Mutation(
                        relative,
                        file,
                        CreatedHere: !exists,
                        OverwriteAllowed: force || reset,
                        PlannedSha256: plannedSha256
                    )
                );
            }
        }

        var temporaryPaths = mutations
            .Where(mutation => mutation.File is not null)
            .ToDictionary(
                mutation => mutation.RelativePath,
                mutation => DeploymentTemporaryName(mutation.RelativePath),
                StringComparer.Ordinal
            );

        var mutatedPaths = mutations
            .Where(mutation => mutation.File is not null)
            .Select(mutation => mutation.RelativePath)
            .ToHashSet(StringComparer.Ordinal);

        // A preserve path the run left untouched is not ours to chmod: its
        // permissions stay the user's, exactly like its content. Only a file
        // that was actually created or written gets the declared mode.
        var modes = new Dictionary<string, UnixFileMode>(StringComparer.Ordinal);
        foreach (var (relative, file) in desired)
        {
            if (preservedHere.Contains(relative) && !mutatedPaths.Contains(relative))
            {
                continue;
            }

            if (TryParseMode(relative, file.Modes, out var mode))
            {
                modes[relative] = mode;
            }
        }
        var modeChanges = modes
            .Where(pair =>
                !mutatedPaths.Contains(pair.Key)
                && File.Exists(Native(root, pair.Key))
                && ModeDiffers(Native(root, pair.Key), pair.Value)
            )
            .Select(pair => pair.Key)
            .OrderBy(relative => relative, StringComparer.Ordinal)
            .ToList();

        var actualRid = DeploymentState.NormalizeRid(
            deployedRid ?? state.Rid ?? lockFile.Target?.Rid,
            "deployment rid"
        );
        var fullLockV3 = lockV3 ?? LockV3Projection.FromLegacy(lockFile);
        var newState = new LocalState
        {
            SchemaVersion = LocalState.CurrentSchemaVersion,
            Generation = generationOverride ?? state.Generation + 1,
            Rid = actualRid,
            Files = desired
                .Where(pair => !preservedHere.Contains(pair.Key))
                .ToDictionary(
                    pair => pair.Key,
                    pair => new DeployedFile
                    {
                        Owners = pair
                            .Value.Owners.Distinct(StringComparer.Ordinal)
                            .OrderBy(o => o, StringComparer.Ordinal)
                            .ToList(),
                        Sha256 = adoptedHashes.TryGetValue(pair.Key, out var kept)
                            ? kept
                            : pair.Value.Sha256,
                        Adopted =
                            adoptedHashes.ContainsKey(pair.Key)
                            || adoptedFrom.ContainsKey(pair.Key),
                        // The reset survives until the declaration disappears;
                        // a rollback reproduces the target generation's marks.
                        Preserved = PreservedOnRecord(pair.Key, pair.Key),
                    },
                    StringComparer.Ordinal
                ),
        };
        var generationDirectory = Path.Combine(
            stateDirectory,
            "generations",
            newState.Generation.ToString()
        );
        var adoptedSources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var relative in adoptedHashes.Keys)
        {
            adoptedSources[relative] = Native(root, relative);
        }

        foreach (var (relative, snapshot) in adoptedFrom)
        {
            adoptedSources[relative] = snapshot;
        }

        var installedPaths = sei.Select(item =>
                Path.Combine(stateDirectory, "installed", item.Name, item.Version, "sei.json")
            )
            .ToList();

        var createdDirectories = new List<string>();
        try
        {
            transaction ??= DeploymentTransaction.Begin(root, stateDirectory);
            if (restoreConfig is not null)
            {
                transaction.WillChange("seiko.conf");
            }

            foreach (var mutation in mutations)
            {
                transaction.WillChange(
                    mutation.RelativePath,
                    allowDirectory: mutation.File is not null
                        && replaceable.Contains(mutation.RelativePath),
                    sha256: mutation.File?.Sha256,
                    deleted: mutation.File is null
                );
            }

            foreach (var temporary in temporaryPaths.Values)
            {
                transaction.WillCreateTemporary(temporary);
            }

            transaction.WillChange(Relative(root, statePath));
            foreach (var installed in installedPaths)
            {
                transaction.WillChange(Relative(root, installed));
            }

            if (writeLock)
            {
                transaction.WillChange("seiko.lock");
            }

            if (Directory.Exists(generationDirectory))
            {
                transaction.WillChange(
                    Relative(root, Path.Combine(generationDirectory, "state.json"))
                );
                transaction.WillChange(
                    Relative(root, Path.Combine(generationDirectory, "lock.json"))
                );
                transaction.WillChange(
                    Relative(root, Path.Combine(generationDirectory, "seiko.conf"))
                );
            }
            else
            {
                transaction.SetNewGeneration(Relative(root, generationDirectory));
            }

            // Adopted bytes are copied into the generation snapshot through a
            // staging directory. Register it before the journal so a crash
            // between copy and move leaves nothing behind.
            var adoptedDirectory = Path.Combine(generationDirectory, "adopted");
            var staging = Path.Combine(
                generationDirectory,
                DeploymentTransaction.AdoptedStagingPrefix + Guid.NewGuid().ToString("N")
            );
            transaction.WillCreateTemporary(Relative(root, staging));
            foreach (
                var existing in Directory.Exists(adoptedDirectory)
                    ? Directory.EnumerateFiles(adoptedDirectory, "*", SearchOption.AllDirectories)
                    : []
            )
            {
                transaction.WillChange(Relative(root, existing));
            }

            var adoptedTargets = adoptedSnapshots is null
                ? adoptedHashes.Keys
                : adoptedHashes.Keys.Concat(adoptedFrom.Keys);
            foreach (var relative in adoptedTargets)
            {
                var path = Relative(root, Path.Combine(adoptedDirectory, relative));
                if (!File.Exists(Native(root, path)))
                {
                    transaction.WillChange(path);
                }
            }

            foreach (var relative in modeChanges)
            {
                // A mode-only change leaves the content unchanged, so its
                // postimage is the file's current bytes.
                transaction.WillChange(
                    relative,
                    sha256: Hashing.Sha256File(Native(root, relative))
                );
            }

            foreach (var relative in retained)
            {
                // A held copy is registered before it replaces the path, so a
                // crash between the two leaves a restorable picture. The name
                // is chosen once and kept: registering one name and copying to
                // another would leave the real file behind on recovery.
                var temporary = DetachTemporaryName(relative);
                detachTemporaries[relative] = temporary;
                transaction.WillChange(
                    relative,
                    sha256: Hashing.Sha256File(Native(root, relative))
                );
                transaction.WillCreateTemporary(temporary);
            }

            transaction.WriteJournal();
            if (restoreConfig is not null)
            {
                WriteAtomic(configPath, restoreConfig);
            }

            var applied = 0;
            var lateAdoptions = new List<string>();
            foreach (var mutation in mutations)
            {
                if (mutation.File is null)
                {
                    // Moving the file into an append-only version is the
                    // delete: the path is removed atomically and a later save
                    // at the same path is never deleted by a check-then-delete.
                    BeforeExistingCaptureForTests.Value?.Invoke(mutation.RelativePath);
                    var captured = transaction.CaptureExisting(mutation.RelativePath);
                    RunAfterExistingCaptureHook(mutation.RelativePath);
                    if (
                        captured is not null
                        && mutation.PlannedSha256 is not null
                        && !string.Equals(
                            captured,
                            mutation.PlannedSha256,
                            StringComparison.Ordinal
                        )
                        && !mutation.OverwriteAllowed
                    )
                    {
                        throw new SeikoException(
                            $"deployment conflict: managed file {mutation.RelativePath} was modified during the deployment; pass --force to delete it or --adopt to keep it",
                            "deploy"
                        );
                    }

                    AppliedForTests.Value?.Invoke(++applied);
                    continue;
                }

                var destination = Native(root, mutation.RelativePath);
                var parent = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(parent))
                {
                    EnsureDirectory(parent, createdDirectories);
                }

                if (!mutation.CreatedHere)
                {
                    // Capture the existing target immediately before replacing
                    // it: the rename itself is the takeover, so the recorded
                    // preimage can no longer change without being seen.
                    BeforeExistingCaptureForTests.Value?.Invoke(mutation.RelativePath);
                    var captured = transaction.CaptureExisting(mutation.RelativePath);
                    RunAfterExistingCaptureHook(mutation.RelativePath);
                    if (
                        captured is not null
                        && mutation.PlannedSha256 is not null
                        && !string.Equals(
                            captured,
                            mutation.PlannedSha256,
                            StringComparison.Ordinal
                        )
                        && !mutation.OverwriteAllowed
                    )
                    {
                        throw new SeikoException(
                            $"deployment conflict: managed file {mutation.RelativePath} was modified during the deployment; pass --force to overwrite it or --adopt to keep it",
                            "deploy"
                        );
                    }
                }

                // The plan saw no file here. A late arrival is someone else's
                // content: back it up, then apply the normal unmanaged-path
                // rule. The publish itself also refuses to overwrite, so the
                // remaining window is closed by the rename, not by this check.
                var raced =
                    mutation.CreatedHere && transaction.SnapshotLateCreation(mutation.RelativePath);
                if (raced)
                {
                    // A preserve target that appears in the window wins: the
                    // same rule applies as if it had been there when the plan
                    // was made.
                    if (preservedHere.Contains(mutation.RelativePath))
                    {
                        // The late copy is the user's now; it keeps its
                        // permissions and is detached if it arrived linked.
                        // The plan meant to create this path, so the declared
                        // mode has to be retracted with the write.
                        retained.Add(mutation.RelativePath);
                        modes.Remove(mutation.RelativePath);
                        continue;
                    }

                    if (!adopt && !force)
                    {
                        throw new SeikoException(
                            $"deployment conflict: unmanaged path {mutation.RelativePath} appeared during the deployment; pass --adopt to keep it or --force to overwrite it",
                            "deploy"
                        );
                    }

                    if (adopt)
                    {
                        // Same rule as a path that already existed at plan
                        // time: keep the user's content and record it. The
                        // state and snapshot are built after publishing.
                        lateAdoptions.Add(mutation.RelativePath);
                        continue;
                    }
                }

                if (Directory.Exists(destination))
                {
                    DeploymentTransaction.RemoveEmptyDirectories(destination);
                    if (Directory.Exists(destination))
                    {
                        throw new SeikoException(
                            $"deployment path is a directory: {mutation.RelativePath}",
                            "deploy"
                        );
                    }
                }

                EnsureStoreUnchanged(mutation.File);
                var temp = Native(root, temporaryPaths[mutation.RelativePath]);
                try
                {
                    // A preserve file becomes the user's: a hardlink would let
                    // an in-place edit write through to the store.
                    FileLink.Create(
                        mutation.File.SourcePath,
                        temp,
                        allowHardlink: !mutation.File.SnapshotSource
                            && !modes.ContainsKey(mutation.RelativePath)
                            && !preservedHere.Contains(mutation.RelativePath)
                    );
                    if (mutation.CreatedHere && !raced)
                    {
                        if (
                            PublishCreated(
                                temp,
                                destination,
                                mutation.RelativePath,
                                transaction,
                                adopt,
                                force,
                                lateAdoptions,
                                preserve: preservedHere.Contains(mutation.RelativePath)
                            ) && preservedHere.Contains(mutation.RelativePath)
                        )
                        {
                            // A preserve copy landed in the second window too;
                            // it is the user's now, so its permissions stay as
                            // they are and any share it arrived with is cut.
                            retained.Add(mutation.RelativePath);
                            modes.Remove(mutation.RelativePath);
                        }
                    }
                    else if (mutation.CreatedHere)
                    {
                        // A force run after a late arrival still captures the
                        // late file before publishing so a second appearance
                        // or a later failure keeps the newest saved version.
                        PublishCaptured(
                            temp,
                            destination,
                            mutation.RelativePath,
                            transaction,
                            allowOverwrite: true,
                            conflictMessage: null
                        );
                    }
                    else
                    {
                        PublishCaptured(
                            temp,
                            destination,
                            mutation.RelativePath,
                            transaction,
                            mutation.OverwriteAllowed,
                            $"deployment conflict: managed file {mutation.RelativePath} was modified during the deployment; pass --force to overwrite it or --adopt to keep it"
                        );
                    }
                }
                finally
                {
                    if (File.Exists(temp))
                    {
                        File.Delete(temp);
                    }
                }

                AppliedForTests.Value?.Invoke(++applied);
            }

            foreach (var relative in retained)
            {
                // A path held only since the journal was written (it appeared
                // mid-deployment) has no entry yet; it is registered then.
                if (!detachTemporaries.TryGetValue(relative, out var temporary))
                {
                    temporary = DetachTemporaryName(relative);
                    detachTemporaries[relative] = temporary;
                    transaction.WillCreateTemporary(temporary);
                }

                DetachFromShare(root, relative, temporary, transaction);
            }

            foreach (var relative in modes.Keys.OrderBy(key => key, StringComparer.Ordinal))
            {
                if (modeChanges.Contains(relative))
                {
                    // A mode-only change must not chmod a hardlink shared with
                    // the store; replace the deployed entry with an independent
                    // copy first.
                    transaction.Detach(relative);
                }

                ApplyMode(Native(root, relative), relative, modes[relative]);
            }

            foreach (var relative in lateAdoptions)
            {
                // The state was built before publishing, so the record must be
                // flipped to adopted now that the content is known.
                var record = newState.Files[relative];
                record.Adopted = true;
                record.Sha256 = Hashing.Sha256File(Native(root, relative));
                adoptedSources[relative] = Native(root, relative);
            }

            WriteAtomic(
                statePath,
                JsonSerializer.Serialize(newState, SeikoJsonContext.Default.LocalState)
            );
            WriteGeneration(
                stateDirectory,
                newState,
                lockFile,
                configSnapshot,
                adoptedSources,
                staging,
                fullLockV3
            );
            WriteInstalledManifests(installedPaths, sei);
            if (writeLock)
            {
                Seiko.LockV3.LockFile.Write(
                    Path.Combine(root, "seiko.lock"),
                    fullLockV3
                );
            }

            transaction.Commit();
        }
        catch (Exception ex)
        {
            try
            {
                transaction?.RollbackAfterFailure(ex);
            }
            finally
            {
                CleanupCreatedDirectories(createdDirectories);
            }

            throw;
        }

        PruneGenerations(stateDirectory, newState.Generation);
        return new DeployResult { FileCount = desired.Count };
    }

    private static void RunAfterExistingCaptureHook(string relative)
    {
        AfterExistingCaptureForTests.Value?.Invoke(relative);
    }

    // Publish a target whose previous content was already captured. The
    // non-overwriting move is the conflict check; if somebody saved at the
    // path again in the meantime, capture that newer version into its own
    // append-only version instead of overwriting it. Without explicit
    // overwrite permission the newer version wins and the caller reports a
    // conflict; with it, the non-overwriting move is retried.
    private static void PublishCaptured(
        string temp,
        string destination,
        string relative,
        DeploymentTransaction transaction,
        bool allowOverwrite,
        string? conflictMessage
    )
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temp, destination);
                return;
            }
            catch (IOException)
                when (attempt < 8
                    && !File.Exists(destination)
                    && !Directory.Exists(destination)
                )
            {
                continue;
            }
            catch (IOException) { }

            if (!File.Exists(destination))
            {
                if (Directory.Exists(destination))
                {
                    throw new SeikoException(
                        $"deployment path is a directory: {relative}",
                        "deploy"
                    );
                }

                if (attempt < 8)
                {
                    continue;
                }

                File.Move(temp, destination);
                return;
            }

            if (transaction.CaptureExisting(relative) is null)
            {
                if (attempt < 8)
                {
                    continue;
                }

                throw new SeikoException(
                    $"deployment conflict: could not publish {relative} because the path kept changing",
                    "deploy"
                );
            }

            if (!allowOverwrite)
            {
                throw new SeikoException(
                    conflictMessage
                        ?? $"deployment conflict: managed file {relative} was modified during the deployment; pass --force to overwrite it or --adopt to keep it",
                    "deploy"
                );
            }

            if (attempt >= 8)
            {
                throw new SeikoException(
                    $"deployment conflict: could not publish {relative} because the path kept changing",
                    "deploy"
                );
            }
        }
    }

    // Publish a target that the plan recorded as absent without overwriting:
    // the rename itself is the conflict check. A failure only means somebody
    // created the path; if it vanished again since, the same non-overwriting
    // move is retried instead of switching to an overwriting one.
    // Publishes a path the plan saw as free. Returns true when a preserve
    // target appeared in the window and its copy was kept instead, so the
    // caller can retract the write and its modes as well.
    private static bool PublishCreated(
        string temp,
        string destination,
        string relative,
        DeploymentTransaction transaction,
        bool adopt,
        bool force,
        List<string> lateAdoptions,
        bool preserve
    )
    {
        for (var attempt = 0; ; attempt++)
        {
            if (BeforeFirstPublishForTests.Value is { } beforePublish)
            {
                BeforeFirstPublishForTests.Value = null;
                beforePublish();
            }

            try
            {
                File.Move(temp, destination);
                return false;
            }
            catch (IOException) when (attempt < 8 && !File.Exists(destination))
            {
                // The winner removed the file again before the filter ran;
                // retry the same non-overwriting move.
                continue;
            }
            catch (IOException) { }

            if (!File.Exists(destination))
            {
                // Vanished after the failed move; retry rather than overwrite.
                if (attempt < 8)
                {
                    continue;
                }

                File.Move(temp, destination);
                return false;
            }

            if (!transaction.SnapshotLateCreation(relative))
            {
                // Gone while it was being backed up; the next attempt decides
                // again instead of assuming the path is free.
                continue;
            }

            if (preserve)
            {
                // Free when the plan was made; the content that appeared in
                // the window wins, exactly as it would have at plan time.
                return true;
            }

            if (!adopt && !force)
            {
                throw new SeikoException(
                    $"deployment conflict: unmanaged path {relative} appeared during the deployment; pass --adopt to keep it or --force to overwrite it",
                    "deploy"
                );
            }

            if (adopt)
            {
                lateAdoptions.Add(relative);
                return true;
            }

            PublishCaptured(
                temp,
                destination,
                relative,
                transaction,
                allowOverwrite: true,
                conflictMessage: null
            );
            return false;
        }
    }

    private static string DetachTemporaryName(string relative)
    {
        var slash = relative.LastIndexOf('/');
        var directory = slash < 0 ? "" : relative[..(slash + 1)];
        return directory + ".seiko-detach-" + Guid.NewGuid().ToString("N");
    }

    // Replace the file with a private copy when it still shares its bytes
    // with the store. One link means a plain copy already; more than one
    // means the store (or another root) still shares the inode.
    private static void DetachFromShare(
        string root,
        string relative,
        string temporaryName,
        DeploymentTransaction transaction
    )
    {
        var destination = Native(root, relative);
        if (LinkCount(destination) <= 1)
        {
            return;
        }

        transaction.Detach(relative, temporaryName);
    }

    private static int LinkCount(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return 2;
        }

        try
        {
            var mode = File.GetUnixFileMode(path);
            _ = mode;
            var output = new System.Diagnostics.ProcessStartInfo("stat", ["-f", "%l", path])
            {
                RedirectStandardOutput = true,
            };
            using var process = System.Diagnostics.Process.Start(output);
            if (process is null)
            {
                return 2;
            }

            var text = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return int.TryParse(
                text,
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var count
            )
                ? count
                : 2;
        }
        catch (Exception ex)
            when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // Without a usable stat, assume a shared link and copy: a needless
            // copy only costs space.
            return 2;
        }
    }

    // A fixed-length leaf avoids exceeding a filesystem component limit when
    // the destination basename is already long.
    private static string DeploymentTemporaryName(string relative)
    {
        var slash = relative.LastIndexOf('/');
        var directory = slash < 0 ? "" : relative[..(slash + 1)];
        return directory + ".seiko-tmp-" + Guid.NewGuid().ToString("N");
    }

    private static Dictionary<string, DesiredFile> BuildDesired(IReadOnlyList<DeployedSei> sei)
    {
        var desired = new Dictionary<string, DesiredFile>(StringComparer.Ordinal);
        var caseInsensitive = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in sei)
        {
            foreach (
                var file in Directory.EnumerateFiles(
                    item.Directory,
                    "*",
                    SearchOption.AllDirectories
                )
            )
            {
                var relative = Path.GetRelativePath(item.Directory, file).Replace('\\', '/');
                if (relative is "sei.json")
                {
                    continue;
                }

                if (IsReserved(relative))
                {
                    throw new SeikoException(
                        $"sei '{item.Name}' declares a reserved path: {relative}",
                        "deploy"
                    );
                }

                var normalized = relative.Normalize(System.Text.NormalizationForm.FormC);
                if (
                    caseInsensitive.TryGetValue(normalized, out var other)
                    && !string.Equals(other, relative, StringComparison.Ordinal)
                )
                {
                    throw new SeikoException(
                        $"path conflict: {other} and {relative} differ only by case or Unicode normalization",
                        "deploy"
                    );
                }

                caseInsensitive[normalized] = relative;

                var hash = HashStoredFile(item, file, relative);
                if (desired.TryGetValue(relative, out var existing))
                {
                    if (!string.Equals(existing.Sha256, hash, StringComparison.Ordinal))
                    {
                        throw new SeikoException(
                            $"file conflict: {relative} differs between {existing.Owners[0]} and {item.Name}",
                            "deploy"
                        );
                    }

                    var existingMode = GetModeText(existing.Modes, relative);
                    var incomingMode = GetModeText(item.Manifest.Artifact?.Modes, relative);
                    if (
                        existingMode is not null
                        && incomingMode is not null
                        && ParseModeValue(relative, existingMode)
                            != ParseModeValue(relative, incomingMode)
                    )
                    {
                        throw new SeikoException(
                            $"mode conflict: {relative} is {existingMode} for {string.Join(", ", existing.Owners)} and {incomingMode} for {item.Name}",
                            "deploy"
                        );
                    }

                    if (existingMode is null && incomingMode is not null)
                    {
                        existing.Modes = new Dictionary<string, string>(
                            existing.Modes ?? [],
                            StringComparer.Ordinal
                        )
                        {
                            [relative] = incomingMode,
                        };
                    }

                    existing.Owners.Add(item.Name);
                    continue;
                }

                desired[relative] = new DesiredFile
                {
                    SourcePath = file,
                    StoreDirectory = item.Directory,
                    Sha256 = hash,
                    Owners = [item.Name],
                    Modes = item.Manifest.Artifact?.Modes,
                };
            }
        }

        return desired;
    }

    private static HashSet<string> ValidateDesiredTree(
        string root,
        IReadOnlyDictionary<string, DesiredFile> desired,
        IReadOnlySet<string> managed,
        bool force
    )
    {
        var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var relative in desired.Keys)
        {
            normalized[relative.Normalize(System.Text.NormalizationForm.FormC)] = relative;
        }

        var replaceable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var relative in desired.Keys)
        {
            var destination = Native(root, relative);
            if (Directory.Exists(destination))
            {
                EnsureReplaceableDirectory(root, relative, destination, managed, desired, force);
                replaceable.Add(relative);
            }

            var parts = relative.Split('/');
            var prefix = "";
            for (var i = 0; i < parts.Length - 1; i++)
            {
                prefix = prefix.Length == 0 ? parts[i] : $"{prefix}/{parts[i]}";
                if (
                    normalized.TryGetValue(
                        prefix.Normalize(System.Text.NormalizationForm.FormC),
                        out var file
                    )
                )
                {
                    throw new SeikoException(
                        $"path conflict: {file} is both a file and a directory of {relative}",
                        "deploy"
                    );
                }

                if (
                    File.Exists(Native(root, prefix))
                    && !(managed.Contains(prefix) && !desired.ContainsKey(prefix))
                )
                {
                    throw new SeikoException(
                        $"path conflict: {prefix} is a file but {relative} needs a directory",
                        "deploy"
                    );
                }
            }
        }

        return replaceable;
    }

    private static void EnsureReplaceableDirectory(
        string root,
        string relative,
        string destination,
        IReadOnlySet<string> managed,
        IReadOnlyDictionary<string, DesiredFile> desired,
        bool force
    )
    {
        var allowedDirectories = new HashSet<string>(StringComparer.Ordinal) { relative };
        var prefix = relative + "/";
        foreach (var managedPath in managed)
        {
            if (
                !managedPath.StartsWith(prefix, StringComparison.Ordinal)
                || desired.ContainsKey(managedPath)
            )
            {
                continue;
            }

            var slash = managedPath.LastIndexOf('/');
            while (slash > relative.Length)
            {
                var directory = managedPath[..slash];
                if (!allowedDirectories.Add(directory))
                {
                    break;
                }

                slash = directory.LastIndexOf('/');
            }
        }

        var pending = new Stack<string>();
        pending.Push(destination);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new SeikoException(
                        $"path conflict: {relative} contains a link at {Path.GetRelativePath(root, entry)}",
                        "deploy"
                    );
                }

                var child = Path.GetRelativePath(root, entry).Replace('\\', '/');
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (!allowedDirectories.Contains(child) && !force)
                    {
                        throw new SeikoException(
                            $"path conflict: {relative} is a directory containing unmanaged directory {child}; pass --force to replace it",
                            "deploy"
                        );
                    }

                    if (!force || allowedDirectories.Contains(child))
                    {
                        pending.Push(entry);
                    }

                    continue;
                }

                if (!managed.Contains(child) || desired.ContainsKey(child))
                {
                    if (!force)
                    {
                        throw new SeikoException(
                            $"path conflict: {relative} is a directory containing unmanaged file {child}; pass --force to replace it",
                            "deploy"
                        );
                    }
                }
            }
        }
    }

    private static void EnsureDirectory(string path, List<string> created)
    {
        if (Directory.Exists(path))
        {
            return;
        }

        var missing = new Stack<string>();
        var current = path;
        while (!string.IsNullOrEmpty(current) && !Directory.Exists(current))
        {
            missing.Push(current);
            current = Path.GetDirectoryName(current);
        }

        Directory.CreateDirectory(path);
        created.AddRange(missing);
    }

    private static void CleanupCreatedDirectories(List<string> created)
    {
        for (var i = created.Count - 1; i >= 0; i--)
        {
            var directory = created[i];
            try
            {
                if (
                    Directory.Exists(directory)
                    && !Directory.EnumerateFileSystemEntries(directory).Any()
                )
                {
                    Directory.Delete(directory);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void WriteGeneration(
        string stateDirectory,
        LocalState state,
        SeikoLock lockFile,
        byte[] config,
        IReadOnlyDictionary<string, string>? adoptedFiles = null,
        string? staging = null,
        Seiko.LockV3.SeikoLock? lockV3 = null
    )
    {
        var directory = Path.Combine(stateDirectory, "generations", state.Generation.ToString());
        Directory.CreateDirectory(directory);
        WriteAtomic(
            Path.Combine(directory, "meta.json"),
            JsonSerializer.Serialize(
                new GenerationMeta { CreatedAt = DateTimeOffset.UtcNow },
                SeikoJsonContext.Default.GenerationMeta
            )
        );
        WriteAtomic(
            Path.Combine(directory, "state.json"),
            JsonSerializer.Serialize(state, SeikoJsonContext.Default.LocalState)
        );
        var snapshotLock = lockV3 ?? LockV3Projection.FromLegacy(lockFile);
        Seiko.LockV3.LockFile.Write(Path.Combine(directory, "lock.json"), snapshotLock);

        WriteAtomic(Path.Combine(directory, "seiko.conf"), config);

        // Adopted files are the only deployed bytes the store cannot supply,
        // so the snapshot must carry them for a later rollback. Stage them
        // first: a rollback reads its sources from the target generation's own
        // adopted directory, which is replaced here. The caller already
        // registered the staging path with the transaction.
        var adoptedDirectory = Path.Combine(directory, "adopted");
        staging ??= Path.Combine(
            directory,
            DeploymentTransaction.AdoptedStagingPrefix + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(staging);
        try
        {
            foreach (var (relative, source) in adoptedFiles ?? new Dictionary<string, string>())
            {
                var destination = RootedPath.Resolve(staging, RelativePath.Parse(relative));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                ReadableFile.Copy(source, destination, overwrite: true);
            }
        }
        catch
        {
            Directory.Delete(staging, recursive: true);
            throw;
        }

        if (Directory.Exists(adoptedDirectory))
        {
            Directory.Delete(adoptedDirectory, recursive: true);
        }

        Directory.Move(staging, adoptedDirectory);
    }

    private static void PruneGenerations(string stateDirectory, int generation)
    {
        var generations = Path.Combine(stateDirectory, "generations");
        if (!Directory.Exists(generations))
        {
            return;
        }

        foreach (var path in Directory.EnumerateDirectories(generations))
        {
            var name = Path.GetFileName(path);
            if (int.TryParse(name, out var value) && value <= generation - 3)
            {
                try
                {
                    Directory.Delete(path, recursive: true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static void WriteInstalledManifests(
        IReadOnlyList<string> paths,
        IReadOnlyList<DeployedSei> sei
    )
    {
        for (var i = 0; i < paths.Count; i++)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(paths[i])!);
            File.Copy(Path.Combine(sei[i].Directory, "sei.json"), paths[i], overwrite: true);
        }
    }

    private static string? GetModeText(Dictionary<string, string>? modes, string relative) =>
        modes is not null && modes.TryGetValue(relative, out var text) ? text : null;

    private static int ParseModeValue(string relative, string text)
    {
        if (!FileModes.TryParse(text, out var value))
        {
            throw new SeikoException($"invalid mode '{text}' for {relative}", "deploy");
        }

        if (FileModes.HasSpecialBits(value))
        {
            throw new SeikoException(
                $"mode '{text}' for {relative} sets setuid/setgid/sticky; only 0000-0777 is allowed",
                "deploy"
            );
        }

        return value;
    }

    private static bool TryParseMode(
        string relative,
        Dictionary<string, string>? modes,
        out UnixFileMode mode
    )
    {
        mode = default;
        if (modes is null || !modes.TryGetValue(relative, out var text))
        {
            return false;
        }

        var value = ParseModeValue(relative, text);
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        mode = (UnixFileMode)value;
        return true;
    }

    private static bool ModeDiffers(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        return File.GetUnixFileMode(path) != mode;
    }

    private static void ApplyMode(string path, string relative, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, mode);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new SeikoException($"deployed file is missing: {relative}", "deploy", ex);
        }
    }

    private static bool IsReserved(string relative)
    {
        // Case-insensitive everywhere: macOS volumes are case-insensitive by
        // default, and a stricter check on case-sensitive filesystems is
        // harmless.
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        return relative.Equals("seiko.conf", comparison)
            || relative.Equals("seiko.lock", comparison)
            // The old root lock name stays reserved so a leftover
            // seiko.lock.json from v0.5.x is not overwritten by a package.
            || relative.Equals("seiko.lock.json", comparison)
            || relative.Equals(".seiko", comparison)
            || relative.StartsWith(".seiko/", comparison);
    }

    private static string Relative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace('\\', '/');

    private static string Native(string root, string relative) =>
        RootedPath.Resolve(root, RelativePath.Parse(relative));

    private static void WriteAtomic(string path, string contents) =>
        WriteAtomic(
            path,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(contents)
        );

    private static void WriteAtomic(string path, byte[] contents)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(temp, contents);
        File.Move(temp, path, overwrite: true);
    }

    // CreatedHere marks a target that did not exist when the plan was made.
    // Publishing it must not overwrite a file another process created in the
    // meantime; the transaction knows no backup for that file (ADR-0019).
    private sealed record Mutation(
        string RelativePath,
        DesiredFile? File,
        bool CreatedHere = false,
        bool OverwriteAllowed = false,
        string? PlannedSha256 = null
    );

    private static string HashStoredFile(DeployedSei sei, string file, string relative)
    {
        var actual = Hashing.Sha256File(file);
        if (sei.Digests.Count == 0)
        {
            return actual;
        }

        if (
            !sei.Digests.TryGetValue(relative, out var digest)
            || !actual.Equals(digest.Sha256, StringComparison.Ordinal)
        )
        {
            throw CorruptStore(sei, relative);
        }

        return actual;
    }

    private static void EnsureStoreUnchanged(DesiredFile file)
    {
        var actual = Hashing.Sha256File(file.SourcePath);
        if (!actual.Equals(file.Sha256, StringComparison.Ordinal))
        {
            throw CorruptStore(file.StoreDirectory, file.SourcePath);
        }
    }

    private static SeikoException CorruptStore(DeployedSei sei, string relative) =>
        CorruptStore(sei.Directory, Path.Combine(sei.Directory, relative));

    private static SeikoException CorruptStore(string storeDirectory, string path) =>
        new(
            $"store artifact is corrupted ({path}); delete {storeDirectory} and run `sk sync` to download it again",
            "checksum"
        );

    private sealed class DesiredFile
    {
        public required string SourcePath { get; init; }
        public required string StoreDirectory { get; init; }
        public required string Sha256 { get; init; }
        public required List<string> Owners { get; init; }
        public Dictionary<string, string>? Modes { get; set; }

        // Generation snapshots must stay intact for a later rollback, so an
        // adopted file is copied rather than hardlinked.
        public bool SnapshotSource { get; init; }
    }
}
