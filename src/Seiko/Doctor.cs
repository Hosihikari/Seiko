using System.Text.Json;
using System.Text.Json.Serialization;
using NuGet.Versioning;
using Seiko.LockV3;

namespace Seiko;

public sealed record DoctorFinding(
    string Severity,
    string Code,
    string Message,
    string? Path,
    string? Hint = null,
    string? HintKey = null
)
{
    // The CLI localises the display text from these (ADR-0034); JSON keeps
    // the English Message and never exposes the keys.
    [JsonIgnore]
    public string? MessageKey { get; init; }

    [JsonIgnore]
    public object[]? MessageArgs { get; init; }
}

public sealed record DoctorResult(IReadOnlyList<DoctorFinding> Findings, int CleanCount);

public sealed class Doctor
{
    public DoctorResult Run(
        string root,
        string? storeRoot = null,
        ExecutionMode mode = ExecutionMode.ReadOnly
    )
    {
        root = Path.GetFullPath(root);
        var findings = new List<DoctorFinding>();
        using var installLock = TryLockForMode(
            Path.Combine(root, ".seiko", "install.lock"),
            mode,
            out var rootBusy
        );
        if (rootBusy)
        {
            findings.Add(
                new DoctorFinding(
                    "warning",
                    "root-busy",
                    "install root is in use by another process; run doctor again after it finishes",
                    root
                )
                {
                    MessageKey = "doctor.root-busy",
                }
            );
            return new DoctorResult(findings, 0);
        }

        var config = TryLoadConfig(root, findings);
        var lockFile = TryReadLock(root, findings);
        var storePath = Path.GetFullPath(storeRoot ?? SeikoClient.DefaultStorePath());
        CheckLockMatchesConfig(config, lockFile, findings);
        CheckStore(root, storePath, mode, findings);
        CheckDeployment(root, lockFile, config, findings);
        CheckTransaction(root, findings);
        var cleanCount = mode switch
        {
            ExecutionMode.ReadOnly => ReportLeftovers(storePath, findings),
            ExecutionMode.Preview => CleanLeftovers(storePath, findings, preview: true),
            ExecutionMode.Apply => CleanLeftovers(storePath, findings, preview: false),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
        };
        return new DoctorResult(findings, cleanCount);
    }

    private static SeikoConfig? TryLoadConfig(string root, List<DoctorFinding> findings)
    {
        try
        {
            return ConfigLoader.Load(root);
        }
        catch (Exception ex)
        {
            findings.Add(Error("config", ex.Message, Path.Combine(root, "seiko.conf")));
            return null;
        }
    }

    private static Seiko.LockV3.SeikoLock? TryReadLock(
        string root,
        List<DoctorFinding> findings
    )
    {
        var path = Path.Combine(root, "seiko.lock.json");
        try
        {
            var lockFile = Seiko.LockV3.LockFile.Read(path);
            if (lockFile is null)
            {
                findings.Add(
                    Warning("lock-missing", "no lock; run `sk sync`", path, "doctor.lock-missing")
                );
            }

            return lockFile;
        }
        catch (Exception ex)
        {
            findings.Add(Error("lock", ex.Message, path));
            return null;
        }
    }

    private static void CheckLockMatchesConfig(
        SeikoConfig? config,
        Seiko.LockV3.SeikoLock? lockFile,
        List<DoctorFinding> findings
    )
    {
        if (config is null || lockFile is null)
        {
            return;
        }

        var targetRid = SeikoClient.TargetRid(config);
        var displayRid = PlatformViews.NormalizeRid(targetRid);
        if (lockFile.Target is { } explicitTarget)
        {
            if (
                !explicitTarget.Rids.Any(candidate =>
                    Seiko.LockV3.LockText.RidEquivalent(candidate, targetRid)
                )
            )
            {
                findings.Add(
                    Warning(
                        "lock-target",
                        $"lock targets rid '{string.Join(", ", explicitTarget.Rids)}', but the config selects '{targetRid}'",
                        null,
                        "doctor.lock-target",
                        string.Join(", ", explicitTarget.Rids),
                        targetRid
                    )
                );
            }
        }
        else if (!lockFile.Slice(Seiko.LockV3.ResolutionTarget.Concrete(targetRid)).Supported)
        {
            // Coverage says the operation platform has no solution. The lock
            // is valid, so this is a warning rather than a broken lock.
            findings.Add(
                Warning(
                    "lock-uncovered",
                    $"lock has no solution for platform '{displayRid}'",
                    null,
                    "doctor.lock-uncovered",
                    displayRid
                )
            );
        }

        var specs = config.Sei;
        var names = new HashSet<string>(
            specs.Select(spec => spec.Name),
            StringComparer.Ordinal
        );
        var direct = new HashSet<string>(lockFile.Direct ?? [], StringComparer.Ordinal);
        var slices = LockV3Replay.SolvedSlices(lockFile);
        foreach (var spec in specs)
        {
            if (!direct.Contains(spec.Name))
            {
                var exists = lockFile.Sei.Any(item =>
                    string.Equals(item.Name, spec.Name, StringComparison.Ordinal)
                );
                if (exists)
                {
                    findings.Add(
                        Warning(
                            "lock-direct",
                            $"{spec.Name} is declared but locked as transitive",
                            null,
                            "doctor.lock-direct",
                            spec.Name
                        )
                    );
                }
                else
                {
                    findings.Add(
                        Warning(
                            "lock-missing-entry",
                            $"{spec.Name} is declared but not in the lock",
                            null,
                            "doctor.lock-missing-entry",
                            spec.Name
                        )
                    );
                }

                continue;
            }

            if (string.IsNullOrWhiteSpace(spec.Version) || spec.Version.Trim() == "*")
            {
                continue;
            }

            if (!VersionRange.TryParse(spec.Version, out var range))
            {
                findings.Add(
                    Error(
                        "config",
                        $"invalid version range '{spec.Version}' for {spec.Name}",
                        null,
                        "doctor.invalid-range",
                        spec.Version,
                        spec.Name
                    )
                );
                continue;
            }

            foreach (var slice in slices)
            {
                var locked = slice.Find(spec.Name);
                if (locked is null)
                {
                    continue;
                }

                if (
                    !NuGetVersion.TryParse(locked.Version, out var version)
                    || !range.Satisfies(version)
                )
                {
                    findings.Add(
                        Warning(
                            "lock-version",
                            $"{spec.Name} locks {locked.Version}, which does not satisfy {spec.Version}",
                            null,
                            "doctor.lock-version",
                            spec.Name,
                            locked.Version,
                            spec.Version
                        )
                    );
                    break;
                }
            }
        }

        foreach (var name in direct.OrderBy(name => name, StringComparer.Ordinal))
        {
            if (!names.Contains(name))
            {
                findings.Add(
                    Warning(
                        "lock-extra",
                        $"{name} is direct in the lock but not declared",
                        null,
                        "doctor.lock-extra",
                        name
                    )
                );
            }
        }
    }

    private static void CheckStore(
        string root,
        string storePath,
        ExecutionMode mode,
        List<DoctorFinding> findings
    )
    {
        // Store coverage follows the actual deployment: the current state,
        // its recorded RID, and the current generation's full v3 lock slice.
        // A lock written by `sk lock` or `--no-sync` may name newer artifacts
        // that were never fetched; that is deploy-pending info, not corruption.
        // A generation that has been deployed must still have its artifacts.
        var installed = PlatformViews.ReadInstalledSnapshot(root);
        if (
            !installed.Available
            || installed.Slice is not { Supported: true }
            || installed.Packages.Count == 0
        )
        {
            return;
        }

        foreach (var package in installed.Packages)
        {
            var digest = package.Artifact.Sha256?.ToLowerInvariant();
            if (!Hashing.IsSha256(digest))
            {
                findings.Add(
                    Error(
                        "store-digest",
                        $"{package.Name} has an invalid artifact digest",
                        null,
                        "doctor.store-digest",
                        package.Name
                    )
                );
                continue;
            }

            // Another root may be replacing this artifact under its artifact
            // lock. Hold the same lock so a transient missing manifest is not
            // reported as a corrupted store.
            using var artifactLock = TryLockForMode(
                Path.Combine(storePath, ".locks", digest! + ".lock"),
                mode,
                out var artifactBusy
            );
            if (artifactBusy)
            {
                findings.Add(
                    Warning(
                        "store-busy",
                        $"{package.Name} {package.Version} is being updated by another process; run doctor again",
                        Path.Combine(storePath, digest!),
                        "doctor.store-busy",
                        package.Name,
                        package.Version
                    )
                );
                continue;
            }

            var directory = Path.Combine(storePath, digest!);
            var manifestPath = Path.Combine(directory, "sei.json");
            if (!File.Exists(manifestPath))
            {
                findings.Add(
                    Error(
                        "store-missing",
                        $"{package.Name} {package.Version} is not in the store",
                        directory,
                        "doctor.store-missing",
                        package.Name,
                        package.Version
                    )
                );
                continue;
            }

            try
            {
                var manifest = JsonSerializer.Deserialize(
                    File.ReadAllBytes(manifestPath),
                    SeikoJsonContext.Default.SeiManifest
                );
                if (
                    manifest is null
                    || !string.Equals(manifest.Name, package.Name, StringComparison.Ordinal)
                    || !NuGetVersion.TryParse(manifest.Version, out var manifestVersion)
                    || !NuGetVersion.TryParse(package.Version, out var lockedVersion)
                    || !manifestVersion.Equals(lockedVersion)
                )
                {
                    findings.Add(
                        Error(
                            "store-manifest",
                            $"{package.Name} {package.Version} manifest does not match the lock",
                            directory,
                            "doctor.store-manifest",
                            package.Name,
                            package.Version
                        )
                    );
                }
            }
            catch (Exception ex)
            {
                findings.Add(Error("store-manifest", ex.Message, directory));
            }
        }
    }

    private static void CheckDeployment(
        string root,
        Seiko.LockV3.SeikoLock? lockFile,
        SeikoConfig? config,
        List<DoctorFinding> findings
    )
    {
        var statePath = Path.Combine(root, ".seiko", "state.json");
        if (!File.Exists(statePath))
        {
            if (lockFile is not null)
            {
                findings.Add(
                    Info(
                        "deploy-never",
                        "lock has been generated but never deployed; run `sk sync`",
                        statePath,
                        "doctor.deploy-never"
                    )
                );
            }

            return;
        }

        LocalState? state;
        try
        {
            state = JsonSerializer.Deserialize(
                File.ReadAllBytes(statePath),
                SeikoJsonContext.Default.LocalState
            );
        }
        catch (Exception ex)
        {
            findings.Add(Error("deploy-state", ex.Message, statePath));
            return;
        }

        if (state is null)
        {
            findings.Add(
                Error(
                    "deploy-state",
                    "invalid deployment state",
                    statePath,
                    "doctor.deploy-state-invalid"
                )
            );
            return;
        }

        if (!DeploymentState.IsReadableSchema(state.SchemaVersion))
        {
            // v0 does not read old state, so checking old file records would
            // report findings against ownership the next sync ignores.
            findings.Add(
                Error(
                    "deploy-state",
                    $"unsupported deployment state schemaVersion {state.SchemaVersion}",
                    statePath,
                    "doctor.deploy-state-schema",
                    state.SchemaVersion
                )
            );
            return;
        }

        if (state.Files is null)
        {
            findings.Add(
                Error(
                    "deploy-state",
                    "invalid deployment state: files is null",
                    statePath,
                    "doctor.deploy-state-files"
                )
            );
            return;
        }

        var actualRid = DeploymentState.TryNormalizeRid(state.Rid);
        if (
            state.SchemaVersion == LocalState.CurrentSchemaVersion
            && actualRid is null
        )
        {
            findings.Add(
                Error(
                    "deploy-state",
                    "invalid deployment state: rid is missing",
                    statePath
                )
            );
            return;
        }

        foreach (var (relative, file) in state.Files)
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (file is null)
            {
                findings.Add(
                    Error(
                        "deploy-state",
                        $"deployed file {relative} has no record",
                        statePath,
                        "doctor.deploy-record",
                        relative
                    )
                );
                continue;
            }

            if (!File.Exists(path))
            {
                findings.Add(
                    Error(
                        "deploy-missing-file",
                        $"deployed file {relative} is missing",
                        path,
                        "doctor.deploy-missing-file",
                        relative
                    )
                );
                continue;
            }

            try
            {
                var actual = Hashing.Sha256File(path);
                if (!actual.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    findings.Add(
                        Error(
                            "deploy-hash",
                            $"deployed file {relative} has changed",
                            path,
                            "doctor.deploy-hash",
                            relative
                        )
                    );
                }
            }
            catch (IOException ex)
            {
                findings.Add(Error("io", ex.Message, path));
            }
        }

        var snapshotLock = CheckGeneration(root, state, actualRid, findings);

        if (config is not null && actualRid is not null)
        {
            var configuredRid = SeikoClient.TargetRid(config);
            if (!RidIdentity.TargetEquivalent(actualRid, configuredRid))
            {
                findings.Add(
                    Warning(
                        "deploy-rid",
                        $"deployment was made for rid '{actualRid}', but the configured rid is '{configuredRid}'",
                        statePath,
                        "doctor.deploy-rid",
                        actualRid,
                        configuredRid
                    )
                );
            }
        }

        if (lockFile is not null && snapshotLock is not null && state.Generation > 0)
        {
            try
            {
                if (
                    !string.Equals(
                        Seiko.LockV3.LockFile.Serialize(lockFile),
                        Seiko.LockV3.LockFile.Serialize(snapshotLock),
                        StringComparison.Ordinal
                    )
                )
                {
                    findings.Add(
                        Info(
                            "deploy-pending",
                            $"lock has changed since generation {state.Generation} was deployed; run `sk sync`",
                            Path.Combine(root, "seiko.lock.json"),
                            "doctor.deploy-pending",
                            state.Generation
                        )
                    );
                }
            }
            catch (SeikoException) { }
        }
    }

    private static Seiko.LockV3.SeikoLock? CheckGeneration(
        string root,
        LocalState state,
        string? actualRid,
        List<DoctorFinding> findings
    )
    {
        if (state.Generation <= 0)
        {
            findings.Add(
                Error(
                    "deploy-generation",
                    "deployment state has no generation",
                    Path.Combine(root, ".seiko", "state.json")
                )
            );
            return null;
        }

        var directory = Path.Combine(
            root,
            ".seiko",
            "generations",
            state.Generation.ToString()
        );
        var lockPath = Path.Combine(directory, "lock.json");
        if (!File.Exists(lockPath))
        {
            findings.Add(
                Error(
                    "deploy-generation",
                    $"generation {state.Generation} lock is missing",
                    lockPath,
                    "doctor.deploy-generation-missing",
                    state.Generation
                )
            );
            return null;
        }

        Seiko.LockV3.SeikoLock? snapshot;
        try
        {
            snapshot = Seiko.LockV3.LockFile.Read(lockPath);
        }
        catch (Exception ex)
        {
            findings.Add(
                Error(
                    "deploy-generation",
                    $"generation {state.Generation} lock is invalid: {ex.Message}",
                    lockPath,
                    "doctor.deploy-generation-invalid",
                    state.Generation,
                    ex.Message
                )
            );
            return null;
        }

        if (snapshot is null)
        {
            findings.Add(
                Error(
                    "deploy-generation",
                    $"generation {state.Generation} lock is missing",
                    lockPath,
                    "doctor.deploy-generation-missing",
                    state.Generation
                )
            );
            return null;
        }

        var generationStatePath = Path.Combine(directory, "state.json");
        if (!File.Exists(generationStatePath))
        {
            findings.Add(
                Error(
                    "deploy-generation",
                    $"generation {state.Generation} state is missing",
                    generationStatePath,
                    "doctor.deploy-generation-state-missing",
                    state.Generation
                )
            );
        }
        else
        {
            try
            {
                var generationState = JsonSerializer.Deserialize(
                    File.ReadAllBytes(generationStatePath),
                    SeikoJsonContext.Default.LocalState
                );
                var generationRid =
                    generationState is null
                        ? null
                        : DeploymentState.TryNormalizeRid(generationState.Rid);
                if (
                    generationState is null
                    || !DeploymentState.IsReadableSchema(generationState.SchemaVersion)
                    || generationState.Files is null
                    || (
                        generationState.SchemaVersion == LocalState.CurrentSchemaVersion
                        && generationRid is null
                    )
                    || (
                        actualRid is not null
                        && generationRid is not null
                        && !RidIdentity.TargetEquivalent(actualRid, generationRid)
                    )
                )
                {
                    findings.Add(
                        Error(
                            "deploy-generation",
                            $"generation {state.Generation} state is invalid",
                            generationStatePath,
                            "doctor.deploy-generation-state-invalid",
                            state.Generation
                        )
                    );
                }
            }
            catch (Exception ex)
            {
                findings.Add(
                    Error(
                        "deploy-generation",
                        $"generation {state.Generation} state is invalid: {ex.Message}",
                        generationStatePath,
                        "doctor.deploy-generation-state-invalid",
                        state.Generation
                    )
                );
            }
        }

        var configPath = Path.Combine(directory, "seiko.conf");
        if (!File.Exists(configPath))
        {
            findings.Add(
                Error(
                    "deploy-generation",
                    $"generation {state.Generation} config is missing",
                    configPath,
                    "doctor.deploy-generation-config-missing",
                    state.Generation
                )
            );
        }
        else
        {
            try
            {
                ConfigLoader.LoadPath(configPath, requireSources: false);
            }
            catch (Exception ex)
            {
                findings.Add(
                    Error(
                        "deploy-generation",
                        $"generation {state.Generation} config is invalid: {ex.Message}",
                        configPath,
                        "doctor.deploy-generation-config-invalid",
                        state.Generation,
                        ex.Message
                    )
                );
            }
        }

        if (actualRid is not null)
        {
            try
            {
                var slice = snapshot.Slice(Seiko.LockV3.ResolutionTarget.Concrete(actualRid));
                if (!slice.Supported)
                {
                    findings.Add(
                        Error(
                            "deploy-generation",
                            $"generation {state.Generation} lock has no slice for rid '{actualRid}' (no solution)",
                            lockPath,
                            "doctor.deploy-generation-slice",
                            state.Generation,
                            actualRid,
                            "no solution"
                        )
                    );
                }
            }
            catch (SeikoException ex)
            {
                findings.Add(
                    Error(
                        "deploy-generation",
                        $"generation {state.Generation} lock has no slice for rid '{actualRid}' ({ex.Message})",
                        lockPath,
                        "doctor.deploy-generation-slice",
                        state.Generation,
                        actualRid,
                        ex.Message
                    )
                );
            }
        }

        return snapshot;
    }

    private static void CheckTransaction(string root, List<DoctorFinding> findings)
    {
        var journal = Path.Combine(root, ".seiko", "transaction.json");
        if (File.Exists(journal))
        {
            findings.Add(
                Error(
                    "deploy-transaction",
                    "an incomplete deployment transaction exists; run `sk sync` to roll it back",
                    journal,
                    "doctor.transaction"
                )
            );
        }
        else
        {
            var backup = Path.Combine(root, ".seiko", "transaction");
            if (Directory.Exists(backup))
            {
                findings.Add(
                    Warning(
                        "deploy-backup",
                        "leftover deployment backup; run `sk sync` or remove it",
                        backup,
                        "doctor.backup"
                    )
                );
            }
        }
    }

    private static int ReportLeftovers(string storePath, List<DoctorFinding> findings)
    {
        var partialRoot = Path.Combine(storePath, ".partial");
        if (Directory.Exists(partialRoot))
        {
            var count = Directory.EnumerateFileSystemEntries(partialRoot).Count();
            if (count > 0)
            {
                findings.Add(
                    Warning(
                        "partial",
                        $"{count} partial download item(s); run `sk doctor --clean`",
                        partialRoot,
                        "doctor.partial",
                        count
                    )
                );
            }
        }

        var staging = CountStaleStaging(storePath);
        if (staging > 0)
        {
            findings.Add(
                Warning(
                    "staging",
                    $"{staging} interrupted extraction(s); run `sk doctor --clean`",
                    storePath,
                    "doctor.staging",
                    staging
                )
            );
        }

        return 0;
    }

    private static int CleanLeftovers(
        string storePath,
        List<DoctorFinding> findings,
        bool preview
    )
    {
        var count = CleanPartials(storePath, findings, preview);
        foreach (var staging in StoreStaging.Enumerate(storePath))
        {
            try
            {
                var removable = preview
                    ? StoreStaging.CanDelete(storePath, staging)
                    : StoreStaging.TryDelete(storePath, staging);
                if (removable)
                {
                    count++;
                }
                else if (Directory.Exists(staging))
                {
                    findings.Add(
                        Warning(
                            "staging-in-use",
                            "interrupted extraction is in use by another process; skipped",
                            staging,
                            "doctor.staging-in-use"
                        )
                    );
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                findings.Add(Error("io", ex.Message, staging));
            }
        }

        return count;
    }

    private static int CountStaleStaging(string storePath)
    {
        var count = 0;
        foreach (var staging in StoreStaging.Enumerate(storePath))
        {
            if (!StoreStaging.IsStagingName(Path.GetFileName(staging), out var artifact))
            {
                continue;
            }

            using var artifactLock = StoreStaging.TryLockExisting(
                storePath,
                artifact,
                out var busy
            );
            if (!busy)
            {
                count++;
            }
        }

        return count;
    }

    // Read-only checks and previews open only lock files that already exist,
    // so an absent root or store stays absent. A real clean keeps materializing
    // and holding locks like any other mutation.
    private static ProcessLock? TryLockForMode(
        string path,
        ExecutionMode mode,
        out bool busy
    )
    {
        if (mode == ExecutionMode.Apply)
        {
            var lockFile = ProcessLock.TryAcquire(path);
            busy = lockFile is null;
            return lockFile;
        }

        return ProcessLock.TryAcquireExisting(path, out busy);
    }

    private static int CleanPartials(
        string storePath,
        List<DoctorFinding> findings,
        bool preview
    )
    {
        var partialRoot = Path.Combine(storePath, ".partial");
        if (!Directory.Exists(partialRoot))
        {
            return 0;
        }

        var count = 0;
        foreach (var path in Directory.EnumerateFileSystemEntries(partialRoot).ToList())
        {
            var name = Path.GetFileName(path);
            var lockPath = Path.Combine(storePath, ".locks", name + ".lock");
            if (preview)
            {
                // A preview must not create the artifact lock, but still skips
                // partials a download is holding, matching a real clean.
                if (!ProcessLock.IsFree(lockPath))
                {
                    findings.Add(
                        Warning(
                            "partial-in-use",
                            $"partial download {name} is in use by another process; skipped",
                            path,
                            "doctor.partial-in-use",
                            name
                        )
                    );
                    continue;
                }

                count++;
                continue;
            }

            using var artifactLock = ProcessLock.TryAcquire(lockPath);
            if (artifactLock is null)
            {
                findings.Add(
                    Warning(
                        "partial-in-use",
                        $"partial download {name} is in use by another process; skipped",
                        path,
                        "doctor.partial-in-use",
                        name
                    )
                );
                continue;
            }

            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
                else
                {
                    File.Delete(path);
                }

                count++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                findings.Add(Error("io", ex.Message, path));
            }
        }

        return count;
    }

    private static DoctorFinding Error(
        string code,
        string message,
        string? path,
        string? messageKey = null,
        params object[] messageArgs
    ) =>
        new("error", code, message, path, HintFor(code), HintKeyFor(code))
        {
            MessageKey = messageKey,
            MessageArgs = messageArgs.Length == 0 ? null : messageArgs,
        };

    private static DoctorFinding Warning(
        string code,
        string message,
        string? path,
        string? messageKey = null,
        params object[] messageArgs
    ) =>
        new("warning", code, message, path, HintFor(code), HintKeyFor(code))
        {
            MessageKey = messageKey,
            MessageArgs = messageArgs.Length == 0 ? null : messageArgs,
        };

    private static DoctorFinding Info(
        string code,
        string message,
        string? path,
        string? messageKey = null,
        params object[] messageArgs
    ) =>
        new("info", code, message, path, HintFor(code), HintKeyFor(code))
        {
            MessageKey = messageKey,
            MessageArgs = messageArgs.Length == 0 ? null : messageArgs,
        };

    // A fixed map keeps hints short and consistent across the finding sites.
    // The key lets the CLI show the hint in the UI language while the JSON
    // keeps the English text.
    private static string? HintKeyFor(string code) =>
        code switch
        {
            "config" => "hint.config",
            "lock" or "lock-missing" => "hint.lock",
            "lock-missing-entry" or "lock-direct" or "lock-version" or "lock-extra" =>
                "hint.lock-mismatch",
            "lock-target" or "lock-uncovered" => "hint.lock-target",
            "deploy-rid" or "deploy-pending" or "deploy-never" => "hint.deploy-pending",
            "deploy-generation" => "hint.deploy",
            "store-missing" or "store-digest" or "store-manifest" => "hint.store",
            "deploy-missing-state" or "deploy-missing-file" or "deploy-hash" => "hint.deploy",
            "deploy-transaction" => "hint.transaction",
            "root-busy" => "hint.root-busy",
            _ => null,
        };

    private static string? HintFor(string code) =>
        code switch
        {
            "config" => "fix seiko.conf, then run `sk sync`",
            "lock" or "lock-missing" => "run `sk sync` to rebuild the lock",
            "lock-missing-entry" or "lock-direct" or "lock-version" or "lock-extra" =>
                "run `sk sync` so the lock matches the declaration",
            "lock-target" or "lock-uncovered" =>
                "run `sk sync` to rebuild the lock for the configured rid",
            "deploy-rid" or "deploy-pending" or "deploy-never" =>
                "run `sk sync` to deploy the lock for the configured rid",
            "deploy-generation" =>
                "run `sk sync` to rebuild the current generation",
            "store-missing" or "store-digest" or "store-manifest" =>
                "run `sk cache verify`, then `sk sync` to refetch",
            "deploy-missing-state" or "deploy-missing-file" or "deploy-hash" =>
                "run `sk sync --force` to restore the deployment, or `sk rollback` to go back",
            "deploy-transaction" =>
                "run `sk sync` or `sk rollback` to finish the interrupted transaction",
            "root-busy" => "wait for the other process to finish, then run `sk doctor` again",
            _ => null,
        };
}
