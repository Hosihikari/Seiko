using System.Text;
using System.Text.Json;

namespace Seiko;

internal sealed class DeploymentTransaction
{
    public const string AdoptedStagingPrefix = ".adopted-staging-";

    // Runs before each journal entry is restored, for tests that inject an
    // external save into the rollback window.
    internal static AsyncLocal<Action<string>?> BeforeRestoreEntryForTests { get; } = new();

    // Runs immediately after a created file was moved into an append-only
    // version during rollback, before its captured content is checked.
    internal static AsyncLocal<Action<string>?> AfterCreatedCaptureForTests { get; } = new();

    private const string JournalName = "transaction.json";
    private const string BackupName = "transaction";
    private const string VersionsName = "transaction-versions";
    private const string ConflictsName = "conflicts";
    private const string OwnershipName = "transaction.created";
    private const string TrashName = "trash";

    private readonly string _root;
    private readonly string _journalPath;
    private readonly string _backupDirectory;
    private readonly string _versionsDirectory;
    private readonly string _conflictsDirectory;
    private readonly string _ownershipDirectory;
    private readonly DeploymentJournal _journal = new();
    private readonly Dictionary<string, DeploymentJournalEntry> _entries = new(
        StringComparer.Ordinal
    );
    private readonly HashSet<string> _detachedEntries = new(StringComparer.Ordinal);

    // Set once the journal reached the disk. Later additions (a temporary for
    // a path that only appeared mid-deployment) persist themselves instead of
    // waiting for a write that may never come.
    private bool _journalWritten;

    private DeploymentTransaction(string root, string stateDirectory)
    {
        _root = Path.GetFullPath(root);
        _journalPath = Path.Combine(stateDirectory, JournalName);
        _backupDirectory = Path.Combine(stateDirectory, BackupName);
        _versionsDirectory = Path.Combine(stateDirectory, VersionsName);
        _conflictsDirectory = Path.Combine(stateDirectory, ConflictsName);
        _ownershipDirectory = Path.Combine(stateDirectory, OwnershipName);
        Directory.CreateDirectory(_backupDirectory);
        Directory.CreateDirectory(_ownershipDirectory);
    }

    public static DeploymentTransaction Begin(string root, string stateDirectory)
    {
        EnsureStateDirectory(root, stateDirectory);
        Directory.CreateDirectory(stateDirectory);
        var journalPath = Path.Combine(stateDirectory, JournalName);
        if (File.Exists(journalPath))
        {
            throw new SeikoException(
                "an incomplete deployment transaction exists; run `sk sync` to recover it",
                "deploy"
            );
        }

        var backup = Path.Combine(stateDirectory, BackupName);
        if (Directory.Exists(backup))
        {
            Directory.Delete(backup, recursive: true);
        }

        var versions = Path.Combine(stateDirectory, VersionsName);
        if (Directory.Exists(versions))
        {
            Directory.Delete(versions, recursive: true);
        }

        var ownership = Path.Combine(stateDirectory, OwnershipName);
        if (Directory.Exists(ownership))
        {
            Directory.Delete(ownership, recursive: true);
        }

        return new DeploymentTransaction(root, stateDirectory);
    }

    public void WillChange(
        string relative,
        bool allowDirectory = false,
        string? sha256 = null,
        bool deleted = false
    )
    {
        var normalized = Normalize(relative);
        if (_entries.ContainsKey(normalized))
        {
            return;
        }

        var fullPath = Resolve(_root, normalized);
        if (Directory.Exists(fullPath) && !allowDirectory)
        {
            throw new SeikoException($"deployment path is a directory: {normalized}", "deploy");
        }

        var entry = new DeploymentJournalEntry
        {
            Path = normalized,
            Existed = File.Exists(fullPath),
            Sha256 = sha256,
            Deleted = deleted,
        };
        if (entry.Existed)
        {
            entry.UnixMode = GetMode(fullPath);
            var backup = Resolve(_backupDirectory, normalized);
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            ReadableFile.Copy(fullPath, backup, overwrite: true);
        }
        else
        {
            WriteCreatedMarker(_ownershipDirectory, "entry", normalized, sha256);
        }

        _entries[normalized] = entry;
        _journal.Entries.Add(entry);
    }

    // Move the current file at a managed target into an append-only version
    // file, leaving the target path absent for a non-overwriting publish.
    // The version path is journaled before the rename so a crash cannot leave
    // an untracked saved version, and an earlier version is never replaced.
    // Rename errors (a held handle without delete sharing, a cross-volume
    // state directory) fail closed: the target has not been overwritten.
    // A writer that already holds a delete-shared handle keeps the old inode
    // after the rename and can still change this version through it; restore
    // rehashes the version file, so those bytes stay recoverable but the
    // deployer does not claim isolation from an actively writing old handle.
    public string? CaptureExisting(string relative, bool external = true)
    {
        var normalized = Normalize(relative);
        if (!_entries.TryGetValue(normalized, out var entry))
        {
            throw new SeikoException(
                $"cannot capture unregistered deployment path: {normalized}",
                "deploy"
            );
        }

        var fullPath = Resolve(_root, normalized);
        if (!File.Exists(fullPath) || Directory.Exists(fullPath))
        {
            return null;
        }

        var mode = GetMode(fullPath);
        var anticipated = Hashing.Sha256File(fullPath);
        var versionName = Guid.NewGuid().ToString("N");
        var versionFull = Path.Combine(_versionsDirectory, versionName);
        Directory.CreateDirectory(_versionsDirectory);
        var capture = new DeploymentJournalCapture
        {
            Path = RelativeToRoot(versionFull),
            Sha256 = anticipated,
            UnixMode = mode,
            External = external,
        };
        entry.Captures ??= [];
        entry.Captures.Add(capture);
        if (_journalWritten)
        {
            WriteJournalFile(_journalPath, _journal);
        }

        try
        {
            File.Move(fullPath, versionFull);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SeikoException(
                $"deployment conflict: cannot move managed file {normalized} aside: {ex.Message}",
                "deploy",
                ex
            );
        }

        var sha256 = Hashing.Sha256File(versionFull);
        if (!string.Equals(sha256, anticipated, StringComparison.Ordinal))
        {
            // The file changed between the pre-scan and the rename; the
            // journal must record the bytes actually captured.
            capture.Sha256 = sha256;
            capture.UnixMode = mode;
            if (_journalWritten)
            {
                WriteJournalFile(_journalPath, _journal);
            }
        }

        return sha256;
    }

    // A target recorded as absent can still be created by someone else before
    // it is published. Re-check it at publish time; when it now exists, take
    // the backup the plan skipped and report true so the caller can apply the
    // same conflict rule instead of overwriting silently.
    public bool SnapshotLateCreation(string relative)
    {
        var normalized = Normalize(relative);
        if (!_entries.TryGetValue(normalized, out var entry) || entry.Existed)
        {
            return entry?.Existed ?? false;
        }

        var fullPath = Resolve(_root, normalized);
        if (!File.Exists(fullPath) || Directory.Exists(fullPath))
        {
            return false;
        }

        entry.Existed = true;
        entry.UnixMode = GetMode(fullPath);
        var backup = Resolve(_backupDirectory, normalized);
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        ReadableFile.Copy(fullPath, backup, overwrite: true);
        WriteJournalFile(_journalPath, _journal);
        return true;
    }

    public void WillCreateTemporary(string relative)
    {
        var normalized = Normalize(relative);
        _journal.TemporaryPaths ??= [];
        if (_journal.TemporaryPaths.Contains(normalized, StringComparer.Ordinal))
        {
            return;
        }

        _journal.TemporaryPaths.Add(normalized);
        WriteCreatedMarker(_ownershipDirectory, "temporary", normalized, null);

        // A name added after the journal was written (a path that only
        // appeared mid-deployment) has to reach the disk now; otherwise a
        // crash leaves a file the journal never named.
        if (_journalWritten)
        {
            WriteJournalFile(_journalPath, _journal);
        }
    }

    public void Detach(string relative, string? temporaryName = null)
    {
        var normalized = Normalize(relative);
        var destination = Resolve(_root, normalized);
        if (!File.Exists(destination))
        {
            return;
        }

        _detachedEntries.Add(normalized);

        string relativeTemporary;
        if (temporaryName is null)
        {
            relativeTemporary = RestoreTemporaryName(_root, normalized);
            WriteCreatedMarker(_ownershipDirectory, "temporary", relativeTemporary, null);
            _journal.TemporaryPaths ??= [];
            _journal.TemporaryPaths.Add(relativeTemporary);
            WriteJournalFile(_journalPath, _journal);
        }
        else
        {
            relativeTemporary = Normalize(temporaryName);
        }

        var temporary = Resolve(_root, relativeTemporary);
        try
        {
            // Take over the existing path atomically before replacing it with
            // a private copy. If it changed after the copy or saved again
            // before the replacement, that newer content wins and becomes the
            // file at the path; the earlier capture stays in the versions.
            var captured = CaptureExisting(normalized, external: true);
            if (captured is null)
            {
                return;
            }

            CopyLatestCaptureToTemporary(normalized, temporary);
            if (Deployer.BeforeFirstDetachMoveForTests.Value is { } beforeMove)
            {
                Deployer.BeforeFirstDetachMoveForTests.Value = null;
                beforeMove();
            }

            PublishDetachedCopy(normalized, destination, temporary);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private void CopyLatestCaptureToTemporary(string relative, string temporary)
    {
        if (!_entries.TryGetValue(relative, out var entry) || entry.Captures is null)
        {
            throw new SeikoException($"captured version is missing: {relative}", "deploy");
        }

        for (var i = entry.Captures.Count - 1; i >= 0; i--)
        {
            var capture = entry.Captures[i];
            var source = Resolve(_root, Normalize(capture.Path));
            if (!File.Exists(source))
            {
                continue;
            }

            ReadableFile.Copy(source, temporary, overwrite: true);
            SetMode(temporary, capture.UnixMode);
            return;
        }

        throw new SeikoException($"captured version is missing: {relative}", "deploy");
    }

    private void PublishDetachedCopy(string relative, string destination, string temporary)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temporary, destination);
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

                File.Move(temporary, destination);
                return;
            }

            if (CaptureExisting(relative, external: true) is null)
            {
                if (attempt < 8)
                {
                    continue;
                }

                throw new SeikoException(
                    $"deployment conflict: could not detach {relative} because the path kept changing",
                    "deploy"
                );
            }

            CopyLatestCaptureToTemporary(relative, temporary);
            if (attempt >= 8)
            {
                throw new SeikoException(
                    $"deployment conflict: could not detach {relative} because the path kept changing",
                    "deploy"
                );
            }
        }
    }

    // A successful non-force detach may have captured more than one external
    // save when the path changed again before its copy was published. The
    // newest version ends up at the target; earlier distinct captures are
    // permanent user versions, written to content-addressed conflict files
    // before commit deletes the transaction versions. An ordinary detach whose
    // only capture is the target content writes nothing.
    private void PreserveDetachedCaptures(IEnumerable<string> relatives)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var relative in relatives)
        {
            var normalized = Normalize(relative);
            if (!seen.Add(normalized))
            {
                continue;
            }

            if (
                !_entries.TryGetValue(normalized, out var entry)
                || entry.Captures is not { Count: > 0 }
            )
            {
                continue;
            }

            var destination = Resolve(_root, normalized);
            string? targetSha =
                File.Exists(destination) && !Directory.Exists(destination)
                    ? Hashing.Sha256File(destination)
                    : null;
            var sources = new List<RestoreSource>();
            foreach (var capture in entry.Captures)
            {
                var full = Resolve(_root, Normalize(capture.Path));
                if (!File.Exists(full) || Directory.Exists(full))
                {
                    continue;
                }

                var sha256 = Hashing.Sha256File(full);
                if (
                    targetSha is not null
                    && string.Equals(sha256, targetSha, StringComparison.Ordinal)
                )
                {
                    continue;
                }

                sources.Add(new RestoreSource(full, sha256, capture.UnixMode));
            }

            if (sources.Count == 0)
            {
                continue;
            }

            PreserveRestoreSidecars(
                _root,
                _conflictsDirectory,
                normalized,
                sources,
                targetSha ?? "",
                entry,
                _journal,
                _journalPath
            );
        }
    }

    public void SetNewGeneration(string relative)
    {
        var normalized = Normalize(relative);
        PathSafety.EnsureNoLinks(_root, normalized);
        _journal.NewGenerationPath = normalized;
        WriteCreatedMarker(_ownershipDirectory, "generation", normalized, null);
    }

    // Purge moves config/data into the transaction trash so rollback can move
    // it back. A cross-volume rename is a hard failure: the caller must not
    // continue with a half-published change.
    public void MoveToTrash(string relative)
    {
        var normalized = Normalize(relative);
        var source = Resolve(_root, normalized);
        if (!File.Exists(source) && !Directory.Exists(source))
        {
            return;
        }

        PathSafety.EnsureNoLinks(_root, normalized);
        var trash = Resolve(Path.Combine(_backupDirectory, TrashName), normalized);
        Directory.CreateDirectory(Path.GetDirectoryName(trash)!);
        // The journal and ownership marker use the same slash-separated stored
        // path shape as every other transaction entry. Path.Join would mix
        // separators on Windows and make the marker lookup miss on recovery.
        var trashRelative = TrashPrefix(_backupDirectory, _root) + normalized;
        WriteCreatedMarker(_ownershipDirectory, "trash", trashRelative, null);
        _journal.TrashPaths ??= [];
        _journal.TrashPaths.Add(trashRelative);
        WriteJournalFile(_journalPath, _journal);
        try
        {
            Move(source, trash);
        }
        catch (IOException ex) when (IsCrossDevice(ex))
        {
            throw new SeikoException(
                $"cannot purge {normalized}: config/data and the install root are on different volumes ({ex.Message})",
                "io",
                ex
            );
        }
    }

    private static void Move(string source, string destination)
    {
        if (Directory.Exists(source))
        {
            Directory.Move(source, destination);
        }
        else
        {
            File.Move(source, destination);
        }
    }

    private static bool IsCrossDevice(IOException ex) =>
        ex.HResult is 18 or unchecked((int)0x80070011);

    public void WriteJournal()
    {
        WriteJournalFile(_journalPath, _journal);
        _journalWritten = true;
    }

    public void Commit()
    {
        PreserveDetachedCaptures(_detachedEntries);
        _journal.Committed = true;
        try
        {
            WriteJournalFile(_journalPath, _journal);
        }
        catch
        {
            // The on-disk journal is still uncommitted; rollback must see the
            // same state even though this in-memory instance is reused.
            _journal.Committed = false;
            throw;
        }

        Cleanup(_journalPath, _backupDirectory);
    }

    public void RollbackAfterFailure(Exception original)
    {
        try
        {
            Restore(_root, _backupDirectory, _journal, _journalPath);
            Cleanup(_journalPath, _backupDirectory);
        }
        catch (Exception rollback)
        {
            throw new SeikoException(
                $"deployment failed ({original.Message}) and rollback also failed ({rollback.Message}); "
                    + "the transaction journal is kept for the next sync",
                "deploy",
                rollback
            );
        }
    }

    public static void Recover(string root, string stateDirectory)
    {
        EnsureStateDirectory(root, stateDirectory);
        var journalPath = Path.Combine(stateDirectory, JournalName);
        var backupDirectory = Path.Combine(stateDirectory, BackupName);
        if (!File.Exists(journalPath))
        {
            if (Directory.Exists(backupDirectory))
            {
                Directory.Delete(backupDirectory, recursive: true);
            }

            var versionsDirectory = Path.Combine(stateDirectory, VersionsName);
            if (Directory.Exists(versionsDirectory))
            {
                Directory.Delete(versionsDirectory, recursive: true);
            }

            var ownership = Path.Combine(stateDirectory, OwnershipName);
            if (Directory.Exists(ownership))
            {
                Directory.Delete(ownership, recursive: true);
            }

            return;
        }

        DeploymentJournal journal;
        try
        {
            journal = JsonSerializer.Deserialize(
                File.ReadAllBytes(journalPath),
                SeikoJsonContext.Default.DeploymentJournal
            ) ?? throw new SeikoException("invalid deployment transaction journal", "deploy");
        }
        catch (JsonException ex)
        {
            throw new SeikoException(
                $"invalid deployment transaction journal: {ex.Message}",
                "deploy",
                ex
            );
        }

        if (journal.SchemaVersion != 1)
        {
            throw new SeikoException(
                $"unsupported deployment transaction schema {journal.SchemaVersion}",
                "deploy"
            );
        }

        var rootFull = Path.GetFullPath(root);
        var backupFull = Path.GetFullPath(backupDirectory);
        var backupRelative = Path.GetRelativePath(rootFull, backupFull).Replace('\\', '/');
        PathSafety.EnsureNoLinks(rootFull, backupRelative);
        var versionsRelative = Path.GetRelativePath(
                rootFull,
                Path.Combine(Path.GetDirectoryName(backupFull)!, VersionsName)
            )
            .Replace('\\', '/');
        PathSafety.EnsureNoLinks(rootFull, versionsRelative);
        var conflictsRelative = Path.GetRelativePath(
                rootFull,
                Path.Combine(Path.GetDirectoryName(backupFull)!, ConflictsName)
            )
            .Replace('\\', '/');
        PathSafety.EnsureNoLinks(rootFull, conflictsRelative);

        if (!journal.Committed)
        {
            Restore(rootFull, backupFull, journal, journalPath);
        }

        Cleanup(journalPath, backupDirectory);
    }

    private static void Restore(
        string root,
        string backupDirectory,
        DeploymentJournal journal,
        string journalPath
    )
    {
        var rootFull = Path.GetFullPath(root);
        var backupFull = Path.GetFullPath(backupDirectory);
        var stateDirectory = Path.GetDirectoryName(backupFull)!;
        var ownershipDirectory = Path.Combine(stateDirectory, OwnershipName);
        var versionsDirectory = Path.Combine(stateDirectory, VersionsName);
        var conflictsDirectory = Path.Combine(stateDirectory, ConflictsName);
        ValidateJournalPaths(rootFull, backupFull, journal, ownershipDirectory);
        PathSafety.EnsureNoLinks(rootFull, RootRelative(rootFull, versionsDirectory));
        PathSafety.EnsureNoLinks(rootFull, RootRelative(rootFull, conflictsDirectory));
        foreach (var temporary in journal.TemporaryPaths ?? [])
        {
            var normalized = Normalize(temporary);
            var path = Resolve(rootFull, normalized);
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        foreach (var trashed in journal.TrashPaths ?? [])
        {
            var normalized = Normalize(trashed);
            var trashPath = Resolve(rootFull, normalized);
            var prefix = TrashPrefix(backupFull, rootFull);
            var original = normalized[prefix.Length..];
            var destination = Resolve(rootFull, original);
            if (!File.Exists(trashPath) && !Directory.Exists(trashPath))
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (!File.Exists(destination) && !Directory.Exists(destination))
            {
                Move(trashPath, destination);
            }
        }

        // This path only handles an uncommitted transaction. Persist that
        // state before any restore work, and register every temporary in one
        // journal write instead of rewriting the whole journal per file.
        var wasCommitted = journal.Committed;
        journal.Committed = false;
        journal.TemporaryPaths = [];
        var restoreTemporaries = PlanRestoreTemporaries(rootFull, journal, ownershipDirectory);
        if (restoreTemporaries.Count > 0 || journal.Entries.Count > 0 || wasCommitted)
        {
            WriteJournalFile(journalPath, journal);
        }

        for (var i = journal.Entries.Count - 1; i >= 0; i--)
        {
            var entry = journal.Entries[i];
            var relative = Normalize(entry.Path);
            BeforeRestoreEntryForTests.Value?.Invoke(relative);
            var destination = Resolve(rootFull, relative);
            if (entry.Existed)
            {
                var backup = Resolve(backupFull, relative);
                if (!File.Exists(backup))
                {
                    throw new SeikoException($"rollback backup is missing: {relative}", "deploy");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (Directory.Exists(destination))
                {
                    RemoveEmptyDirectories(destination);
                    if (Directory.Exists(destination))
                    {
                        throw new SeikoException(
                            $"rollback cannot restore file {relative}: a non-empty directory is in the way",
                            "deploy"
                        );
                    }
                }

                if (
                    entry.Deleted
                    || entry.Sha256 is not null
                    || entry.Captures is { Count: > 0 }
                )
                {
                    RestoreCapturedEntry(
                        rootFull,
                        versionsDirectory,
                        conflictsDirectory,
                        entry,
                        journal,
                        journalPath,
                        relative,
                        destination,
                        backup,
                        entry.Deleted ? null : entry.Sha256,
                        restoreTemporaries
                    );
                    continue;
                }

                // Legacy journal entries (config/state metadata and hand-built
                // journals) have no recorded postimage, so the preimage backup
                // is the only known content and replaces the path as before.
                // Do not copy over an existing path: a deployed file may be a
                // hardlink to a shared store payload, and an in-place copy
                // would truncate the store inode. Replace the directory entry
                // through a fresh temporary file owned by this transaction.
                var temporary = Resolve(rootFull, restoreTemporaries[relative]);
                CreateRestoreTemporary(temporary, backup);
                File.Move(temporary, destination, overwrite: true);
                SetMode(destination, entry.UnixMode);
            }
            else
            {
                RestoreCreatedEntry(
                    rootFull,
                    versionsDirectory,
                    conflictsDirectory,
                    entry,
                    journal,
                    journalPath,
                    relative,
                    destination,
                    ownershipDirectory,
                    restoreTemporaries
                );
            }
        }

        if (journal.NewGenerationPath is { } generation)
        {
            var normalized = Normalize(generation);
            var path = Resolve(rootFull, normalized);
            if (Directory.Exists(path))
            {
                if (!IsNewGeneration(backupFull, normalized))
                {
                    throw new SeikoException(
                        $"rollback cannot delete generation directory {normalized}: it predates this transaction",
                        "deploy"
                    );
                }

                Directory.Delete(path, recursive: true);
            }
        }
    }

    private static void RestoreCapturedEntry(
        string root,
        string versionsDirectory,
        string conflictsDirectory,
        DeploymentJournalEntry entry,
        DeploymentJournal journal,
        string journalPath,
        string relative,
        string destination,
        string backup,
        string? postSha,
        Dictionary<string, string> restoreTemporaries
    )
    {
        if (postSha is not null && File.Exists(destination))
        {
            var actual = Hashing.Sha256File(destination);
            if (string.Equals(actual, postSha, StringComparison.Ordinal))
            {
                // The transaction's own postimage is still here. Move it aside
                // atomically so an external save racing before the restore
                // cannot be mistaken for it or deleted.
                CaptureRestoreDestination(
                    root,
                    versionsDirectory,
                    relative,
                    destination,
                    entry,
                    journal,
                    journalPath,
                    postSha
                );
            }
            else
            {
                // The path holds the untouched preimage or a newer external
                // save: it is the latest version, so leave it where it is.
                var (existingSources, _) = CollectRestoreSources(
                    root,
                    entry,
                    backup,
                    postSha,
                    journal,
                    journalPath
                );
                PreserveRestoreSidecars(
                    root,
                    conflictsDirectory,
                    relative,
                    existingSources,
                    actual,
                    entry,
                    journal,
                    journalPath
                );
                return;
            }
        }

        if (File.Exists(destination))
        {
            // Reappeared after the postimage was displaced, or recreated for a
            // deleted path: keep it as the newest target version.
            var actual = Hashing.Sha256File(destination);
            var (existingSources, _) = CollectRestoreSources(
                root,
                entry,
                backup,
                postSha,
                journal,
                journalPath
            );
            PreserveRestoreSidecars(
                root,
                conflictsDirectory,
                relative,
                existingSources,
                actual,
                entry,
                journal,
                journalPath
            );
            return;
        }

        if (Directory.Exists(destination))
        {
            RemoveEmptyDirectories(destination);
            if (Directory.Exists(destination))
            {
                throw new SeikoException(
                    $"rollback cannot restore file {relative}: a non-empty directory is in the way",
                    "deploy"
                );
            }
        }

        var (sources, latestCapture) = CollectRestoreSources(
            root,
            entry,
            backup,
            postSha,
            journal,
            journalPath
        );
        var target = latestCapture ?? sources[0];
        InstallRestoreSource(root, destination, relative, target, restoreTemporaries);
        if (!File.Exists(destination))
        {
            if (Directory.Exists(destination))
            {
                throw new SeikoException(
                    $"rollback cannot restore file {relative}: a non-empty directory is in the way",
                    "deploy"
                );
            }

            throw new SeikoException($"rollback could not restore file {relative}", "deploy");
        }

        var finalSha = Hashing.Sha256File(destination);
        PreserveRestoreSidecars(
            root,
            conflictsDirectory,
            relative,
            sources,
            finalSha,
            entry,
            journal,
            journalPath
        );
    }

    private static void RestoreCreatedEntry(
        string root,
        string versionsDirectory,
        string conflictsDirectory,
        DeploymentJournalEntry entry,
        DeploymentJournal journal,
        string journalPath,
        string relative,
        string destination,
        string ownershipDirectory,
        Dictionary<string, string> restoreTemporaries
    )
    {
        if (!HasCreatedMarker(ownershipDirectory, "entry", relative, entry.Sha256))
        {
            // Ownership is unknown: fail closed before touching the path.
            throw new SeikoException(
                $"rollback cannot delete {relative}: it is not a file created by this transaction",
                "deploy"
            );
        }

        if (File.Exists(destination))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            // Capture first, then judge the captured bytes. There is no
            // check-then-delete window in which a newer save can be removed.
            CaptureRestoreDestination(
                root,
                versionsDirectory,
                relative,
                destination,
                entry,
                journal,
                journalPath,
                entry.Sha256
            );
            AfterCreatedCaptureForTests.Value?.Invoke(relative);
            if (entry.Sha256 is null)
            {
                return;
            }

            if (File.Exists(destination))
            {
                // A save reappeared after the capture: it is the newest user
                // version and stays at the target path.
                var actual = Hashing.Sha256File(destination);
                var (existingSources, _) = CollectRestoreSources(
                    root,
                    entry,
                    backup: null,
                    entry.Sha256,
                    journal,
                    journalPath
                );
                PreserveRestoreSidecars(
                    root,
                    conflictsDirectory,
                    relative,
                    existingSources,
                    actual,
                    entry,
                    journal,
                    journalPath
                );
                return;
            }
        }

        if (entry.Sha256 is null)
        {
            return;
        }

        var (sources, latestCapture) = CollectRestoreSources(
            root,
            entry,
            backup: null,
            entry.Sha256,
            journal,
            journalPath
        );
        if (latestCapture is null)
        {
            // The captured bytes matched the transaction-created content, so
            // the created file is removed; matching captures are cleanup-only.
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        InstallRestoreSource(root, destination, relative, latestCapture, restoreTemporaries);
        if (!File.Exists(destination))
        {
            if (Directory.Exists(destination))
            {
                throw new SeikoException(
                    $"rollback cannot restore file {relative}: a non-empty directory is in the way",
                    "deploy"
                );
            }

            throw new SeikoException($"rollback could not restore file {relative}", "deploy");
        }

        var finalSha = Hashing.Sha256File(destination);
        PreserveRestoreSidecars(
            root,
            conflictsDirectory,
            relative,
            sources,
            finalSha,
            entry,
            journal,
            journalPath
        );
    }

    private static void CaptureRestoreDestination(
        string root,
        string versionsDirectory,
        string relative,
        string destination,
        DeploymentJournalEntry entry,
        DeploymentJournal journal,
        string journalPath,
        string? postSha
    )
    {
        var mode = GetMode(destination);
        var versionFull = Path.Combine(versionsDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(versionsDirectory);
        var capture = new DeploymentJournalCapture
        {
            Path = RootRelative(root, versionFull),
            UnixMode = mode,
            External = false,
        };
        entry.Captures ??= [];
        entry.Captures.Add(capture);
        // Reserve the version path before the rename: a crash between the two
        // leaves either the postimage in place or its version tracked here.
        WriteJournalFile(journalPath, journal);
        try
        {
            File.Move(destination, versionFull);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SeikoException(
                $"rollback cannot move managed file {relative} aside: {ex.Message}",
                "deploy",
                ex
            );
        }

        var sha256 = Hashing.Sha256File(versionFull);
        capture.Sha256 = sha256;
        if (postSha is not null && !string.Equals(sha256, postSha, StringComparison.Ordinal))
        {
            // A save raced in between the hash check and the rename.
            capture.External = true;
        }

        WriteJournalFile(journalPath, journal);
    }

    private static (
        List<RestoreSource> Sources,
        RestoreSource? LatestCapture
    ) CollectRestoreSources(
        string root,
        DeploymentJournalEntry entry,
        string? backup,
        string? postSha,
        DeploymentJournal journal,
        string journalPath
    )
    {
        var sources = new List<RestoreSource>();
        if (backup is not null)
        {
            sources.Add(new(backup, Hashing.Sha256File(backup), entry.UnixMode));
        }
        RestoreSource? latestCapture = null;
        var changed = false;
        foreach (var capture in entry.Captures ?? [])
        {
            var relative = Normalize(capture.Path);
            var full = Resolve(root, relative);
            if (!File.Exists(full) || Directory.Exists(full))
            {
                // Reserved before a rename that never happened.
                continue;
            }

            var sha256 = Hashing.Sha256File(full);
            if (!string.Equals(capture.Sha256, sha256, StringComparison.Ordinal))
            {
                capture.Sha256 = sha256;
                changed = true;
            }

            if (
                !capture.External
                && postSha is not null
                && string.Equals(sha256, postSha, StringComparison.Ordinal)
            )
            {
                // The transaction wrote this content and displaced it while
                // restoring; it is not a user version to preserve.
                continue;
            }

            if (!capture.External)
            {
                capture.External = true;
                changed = true;
            }

            var source = new RestoreSource(full, sha256, capture.UnixMode);
            sources.Add(source);
            latestCapture = source;
        }

        if (changed)
        {
            WriteJournalFile(journalPath, journal);
        }

        return (sources, latestCapture);
    }

    private static bool InstallRestoreSource(
        string root,
        string destination,
        string relative,
        RestoreSource source,
        Dictionary<string, string> restoreTemporaries
    )
    {
        var temporary = Resolve(root, restoreTemporaries[relative]);
        for (var attempt = 0; ; attempt++)
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }

            CreateRestoreTemporary(temporary, source.Path);
            try
            {
                // The rename itself refuses to overwrite a file that appeared
                // during the restore.
                File.Move(temporary, destination);
                SetMode(destination, source.UnixMode);
                return true;
            }
            catch (IOException)
                when (attempt < 8
                    && !File.Exists(destination)
                    && !Directory.Exists(destination)
                )
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }

                continue;
            }
            catch (IOException)
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }

                if (File.Exists(destination) || Directory.Exists(destination))
                {
                    return false;
                }

                if (attempt < 8)
                {
                    continue;
                }

                throw;
            }
        }
    }

    private static void PreserveRestoreSidecars(
        string root,
        string conflictsDirectory,
        string relative,
        IReadOnlyList<RestoreSource> sources,
        string targetSha,
        DeploymentJournalEntry entry,
        DeploymentJournal journal,
        string journalPath
    )
    {
        var sidecars = new List<(RestoreSource Source, string Relative, string Full)>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { targetSha };
        foreach (var source in sources)
        {
            if (!seen.Add(source.Sha256))
            {
                continue;
            }

            var conflictFull = Path.Combine(
                conflictsDirectory,
                relative.Replace('/', Path.DirectorySeparatorChar),
                source.Sha256
            );
            var conflictRelative = RootRelative(root, conflictFull);
            PathSafety.EnsureNoLinks(root, conflictRelative);
            sidecars.Add((source, conflictRelative, Resolve(root, conflictRelative)));
        }

        if (sidecars.Count == 0)
        {
            return;
        }

        entry.Preserved ??= [];
        var changed = false;
        foreach (var sidecar in sidecars)
        {
            if (
                entry.Preserved.Any(item =>
                    string.Equals(item.Path, sidecar.Relative, StringComparison.Ordinal)
                    && string.Equals(
                        item.Sha256,
                        sidecar.Source.Sha256,
                        StringComparison.Ordinal
                    )
                )
            )
            {
                continue;
            }

            entry.Preserved.Add(
                new DeploymentJournalPreserved
                {
                    Path = sidecar.Relative,
                    Sha256 = sidecar.Source.Sha256,
                    UnixMode = sidecar.Source.UnixMode,
                }
            );
            changed = true;
        }

        if (changed)
        {
            // Record the permanent sidecar paths before writing them so a
            // crash leaves enough in the journal to recreate them on retry.
            WriteJournalFile(journalPath, journal);
        }

        foreach (var sidecar in sidecars)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(sidecar.Full)!);
            if (
                !File.Exists(sidecar.Full)
                || !string.Equals(
                    Hashing.Sha256File(sidecar.Full),
                    sidecar.Source.Sha256,
                    StringComparison.Ordinal
                )
            )
            {
                var temporary = sidecar.Full + ".tmp-" + Guid.NewGuid().ToString("N");
                try
                {
                    ReadableFile.Copy(sidecar.Source.Path, temporary, overwrite: false);
                    File.Move(temporary, sidecar.Full, overwrite: true);
                }
                finally
                {
                    if (File.Exists(temporary))
                    {
                        File.Delete(temporary);
                    }
                }
            }

            SetMode(sidecar.Full, sidecar.Source.UnixMode);
        }
    }

    private sealed record RestoreSource(string Path, string Sha256, int? UnixMode);

    private static void WriteCreatedMarker(
        string ownershipDirectory,
        string kind,
        string relative,
        string? sha256
    )
    {
        var marker = MarkerPath(ownershipDirectory, kind, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        File.WriteAllText(marker, $"{kind}\n{relative}\n{sha256 ?? ""}\n");
    }

    private static string MarkerPath(string ownershipDirectory, string kind, string relative) =>
        Path.Combine(
            ownershipDirectory,
            Hashing.Sha256Bytes(Encoding.UTF8.GetBytes($"{kind}\n{relative}")) + ".created"
        );

    private static bool HasCreatedMarker(
        string ownershipDirectory,
        string kind,
        string relative,
        string? sha256
    )
    {
        var marker = MarkerPath(ownershipDirectory, kind, relative);
        if (!File.Exists(marker) || PathSafety.IsLink(marker))
        {
            return false;
        }

        var lines = File.ReadAllText(marker).Split('\n');
        return lines.Length >= 3
            && string.Equals(lines[0], kind, StringComparison.Ordinal)
            && string.Equals(lines[1], relative, StringComparison.Ordinal)
            && string.Equals(lines[2], sha256 ?? "", StringComparison.Ordinal);
    }

    private static string TrashPrefix(string backupFull, string rootFull)
    {
        var relative = Path.GetRelativePath(
                Path.GetFullPath(rootFull),
                Path.GetFullPath(backupFull)
            )
            .Replace('\\', '/');
        return relative + "/" + TrashName + "/";
    }

    private static bool IsNewGeneration(string backupDirectory, string relative)
    {
        var slash = relative.LastIndexOf('/');
        if (slash < 0 || !int.TryParse(relative[(slash + 1)..], out var generation))
        {
            return false;
        }

        var stateDirectory = Path.GetDirectoryName(Path.GetFullPath(backupDirectory))!;
        var statePath = Path.Combine(stateDirectory, "state.json");
        var current = 0;
        if (File.Exists(statePath))
        {
            try
            {
                var state = JsonSerializer.Deserialize(
                    File.ReadAllBytes(statePath),
                    SeikoJsonContext.Default.LocalState
                );
                if (state is null)
                {
                    return false;
                }

                current = state.Generation;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        return generation == current + 1;
    }

    private static void ValidateJournalPaths(
        string root,
        string backupDirectory,
        DeploymentJournal journal,
        string ownershipDirectory
    )
    {
        var ownershipRelative = Path.GetRelativePath(root, ownershipDirectory).Replace('\\', '/');
        PathSafety.EnsureNoLinks(root, ownershipRelative);
        var stateDir = Path.GetDirectoryName(Path.GetFullPath(backupDirectory))!;
        var versionsPrefix = RootRelative(root, Path.Combine(stateDir, VersionsName)) + "/";
        var conflictsPrefix = RootRelative(root, Path.Combine(stateDir, ConflictsName)) + "/";

        var entries = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in journal.Entries)
        {
            var relative = Normalize(entry.Path);
            Resolve(root, relative);
            if (!entries.Add(relative))
            {
                throw new SeikoException(
                    $"duplicate entry in deployment transaction: {relative}",
                    "deploy"
                );
            }

            if (
                !entry.Existed
                && !HasCreatedMarker(ownershipDirectory, "entry", relative, entry.Sha256)
            )
            {
                throw new SeikoException(
                    $"rollback path {relative} is not a file created by this transaction",
                    "deploy"
                );
            }

            foreach (var capture in entry.Captures ?? [])
            {
                var captureRelative = Normalize(capture.Path);
                Resolve(root, captureRelative);
                if (
                    !captureRelative.StartsWith(versionsPrefix, StringComparison.Ordinal)
                    || captureRelative.Length == versionsPrefix.Length
                )
                {
                    throw new SeikoException(
                        $"invalid deployment transaction capture path: {captureRelative}",
                        "deploy"
                    );
                }
            }

            foreach (var preserved in entry.Preserved ?? [])
            {
                var preservedRelative = Normalize(preserved.Path);
                Resolve(root, preservedRelative);
                if (
                    !preservedRelative.StartsWith(conflictsPrefix, StringComparison.Ordinal)
                    || preservedRelative.Length == conflictsPrefix.Length
                )
                {
                    throw new SeikoException(
                        $"invalid deployment transaction preserved path: {preservedRelative}",
                        "deploy"
                    );
                }
            }
        }

        foreach (var temporary in journal.TemporaryPaths ?? [])
        {
            var relative = Normalize(temporary);
            Resolve(root, relative);
            if (
                !IsDeploymentTemporary(relative, entries)
                && !IsRestoreTemporary(relative, entries)
                && !IsDetachTemporary(relative, entries)
                && !IsAdoptedStaging(relative)
            )
            {
                throw new SeikoException(
                    $"invalid deployment transaction temporary path: {relative}",
                    "deploy"
                );
            }

            if (!HasCreatedMarker(ownershipDirectory, "temporary", relative, null))
            {
                throw new SeikoException(
                    $"rollback temporary {relative} is not owned by this transaction",
                    "deploy"
                );
            }
        }

        var trashPrefix = TrashPrefix(backupDirectory, root);
        foreach (var trashed in journal.TrashPaths ?? [])
        {
            var relative = Normalize(trashed);
            if (
                !relative.StartsWith(trashPrefix, StringComparison.Ordinal)
                || relative.Length == trashPrefix.Length
            )
            {
                throw new SeikoException(
                    $"invalid deployment transaction trash path: {relative}",
                    "deploy"
                );
            }

            Resolve(root, relative);
            if (!HasCreatedMarker(ownershipDirectory, "trash", relative, null))
            {
                throw new SeikoException(
                    $"rollback trash {relative} is not owned by this transaction",
                    "deploy"
                );
            }
        }

        if (journal.NewGenerationPath is { } generation)
        {
            var relative = Normalize(generation);
            Resolve(root, relative);
            var stateDirectory = Path.GetDirectoryName(Path.GetFullPath(backupDirectory))!;
            var stateRelative = Path.GetRelativePath(root, stateDirectory).Replace('\\', '/');
            if (stateRelative == ".")
            {
                stateRelative = "";
            }

            var prefix =
                stateRelative.Length == 0 ? "generations/" : stateRelative + "/generations/";
            var leaf = relative.StartsWith(prefix, StringComparison.Ordinal)
                ? relative[prefix.Length..]
                : "";
            if (leaf.Length == 0 || !leaf.All(char.IsAsciiDigit))
            {
                throw new SeikoException(
                    $"invalid deployment transaction generation path: {relative}",
                    "deploy"
                );
            }

            if (!HasCreatedMarker(ownershipDirectory, "generation", relative, null))
            {
                throw new SeikoException(
                    $"rollback generation directory {relative} is not owned by this transaction",
                    "deploy"
                );
            }
        }
    }

    private static bool IsDeploymentTemporary(string relative, HashSet<string> entries) =>
        HasTemporaryLeaf(relative, entries, ".seiko-tmp-");

    private static bool IsRestoreTemporary(string relative, HashSet<string> entries) =>
        HasTemporaryLeaf(relative, entries, ".seiko-restore-");

    // The private copy that lets a file leave management without keeping the
    // store's inode (preserve).
    private static bool IsDetachTemporary(string relative, HashSet<string> entries) =>
        HasTemporaryLeaf(relative, entries, ".seiko-detach-");

    // The adopted staging directory is a generation-local directory, not a
    // sibling file, so it needs its own shape check.
    private static bool IsAdoptedStaging(string relative)
    {
        var leaf = relative[(relative.LastIndexOf('/') + 1)..];
        return leaf.StartsWith(AdoptedStagingPrefix, StringComparison.Ordinal)
            && leaf.Length == AdoptedStagingPrefix.Length + 32
            && Hashing.IsLowerHex(leaf.AsSpan(AdoptedStagingPrefix.Length));
    }

    private static bool HasTemporaryLeaf(string relative, HashSet<string> entries, string prefix)
    {
        var slash = relative.LastIndexOf('/');
        var leaf = slash < 0 ? relative : relative[(slash + 1)..];
        if (
            !leaf.StartsWith(prefix, StringComparison.Ordinal)
            || leaf.Length != prefix.Length + 32
            || !Hashing.IsLowerHex(leaf.AsSpan(prefix.Length))
        )
        {
            return false;
        }

        var directory = slash < 0 ? "" : relative[..(slash + 1)];
        foreach (var entry in entries)
        {
            var entrySlash = entry.LastIndexOf('/');
            var entryDirectory = entrySlash < 0 ? "" : entry[..(entrySlash + 1)];
            if (string.Equals(entryDirectory, directory, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<string, string> PlanRestoreTemporaries(
        string root,
        DeploymentJournal journal,
        string ownershipDirectory
    )
    {
        var temporaries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in journal.Entries)
        {
            var relative = Normalize(entry.Path);
            if (temporaries.ContainsKey(relative))
            {
                continue;
            }

            var relativeTemporary = RestoreTemporaryName(root, relative);
            temporaries[relative] = relativeTemporary;
            journal.TemporaryPaths!.Add(relativeTemporary);
            WriteCreatedMarker(ownershipDirectory, "temporary", relativeTemporary, null);
        }

        return temporaries;
    }

    // A fixed-length leaf keeps the temporary path valid when the destination
    // basename is already close to the filesystem's component limit.
    private static string RestoreTemporaryName(string root, string relative)
    {
        var slash = relative.LastIndexOf('/');
        var directory = slash < 0 ? "" : relative[..(slash + 1)];
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var candidate = directory + ".seiko-restore-" + Guid.NewGuid().ToString("N");
            var path = Resolve(root, candidate);
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                return candidate;
            }
        }

        throw new SeikoException($"could not reserve a restore temporary for {relative}", "deploy");
    }

    private static void CreateRestoreTemporary(string temporary, string backup)
    {
        ReadableFile.Copy(backup, temporary, overwrite: false);
    }

    internal static void RemoveEmptyDirectories(string path)
    {
        var order = new List<string>();
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            var info = new DirectoryInfo(current);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            order.Add(current);
            try
            {
                foreach (var child in Directory.EnumerateDirectories(current))
                {
                    pending.Push(child);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        for (var i = order.Count - 1; i >= 0; i--)
        {
            var current = order[i];
            try
            {
                if (!Directory.EnumerateFileSystemEntries(current).Any())
                {
                    Directory.Delete(current);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void Cleanup(string journalPath, string backupDirectory)
    {
        try
        {
            if (File.Exists(journalPath))
            {
                File.Delete(journalPath);
            }

            if (Directory.Exists(backupDirectory))
            {
                Directory.Delete(backupDirectory, recursive: true);
            }

            var stateDirectory = Path.GetDirectoryName(journalPath);
            if (!string.IsNullOrEmpty(stateDirectory))
            {
                var versions = Path.Combine(stateDirectory, VersionsName);
                if (Directory.Exists(versions))
                {
                    Directory.Delete(versions, recursive: true);
                }

                var ownership = Path.Combine(stateDirectory, OwnershipName);
                if (Directory.Exists(ownership))
                {
                    Directory.Delete(ownership, recursive: true);
                }
            }
        }
        catch (IOException)
        {
            // A committed journal can be cleaned on the next sync.
        }
        catch (UnauthorizedAccessException) { }
    }

    private static void WriteJournalFile(string journalPath, DeploymentJournal journal)
    {
        var temp = journalPath + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(
            temp,
            JsonSerializer.SerializeToUtf8Bytes(journal, SeikoJsonContext.Default.DeploymentJournal)
        );
        File.Move(temp, journalPath, overwrite: true);
    }

    private static void EnsureStateDirectory(string root, string stateDirectory)
    {
        var relative = Path.GetRelativePath(
                Path.GetFullPath(root),
                Path.GetFullPath(stateDirectory)
            )
            .Replace('\\', '/');
        PathSafety.EnsureNoLinks(root, relative);
    }

    private static string Normalize(string relative) => RelativePath.Parse(relative).Value;

    private static string RootRelative(string root, string path) =>
        Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path)).Replace('\\', '/');

    private string RelativeToRoot(string path) => RootRelative(_root, path);

    private static string Resolve(string root, string relative) =>
        RootedPath.Resolve(root, RelativePath.Parse(relative));

    private static int? GetMode(string path) =>
        OperatingSystem.IsWindows() ? null : (int)File.GetUnixFileMode(path);

    private static void SetMode(string path, int? mode)
    {
        if (OperatingSystem.IsWindows() || mode is null)
        {
            return;
        }

        File.SetUnixFileMode(path, (UnixFileMode)mode.Value);
    }
}
