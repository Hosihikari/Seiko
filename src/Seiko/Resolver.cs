using NuGet.Versioning;
using Seiko.LockV3;

namespace Seiko;

public sealed class ResolvedSei
{
    public required string Name { get; init; }
    public required NuGetVersion ParsedVersion { get; init; }
    public required SeiVersionEntry Entry { get; init; }
    public required ISeiSource Source { get; init; }
    public bool Direct { get; set; }
    public ArtifactEntry Artifact { get; set; } = null!;

    // Selected position in Artifact.DependencyGroups; null when the artifact
    // declares no groups or the lock predates them.
    public int? GroupIndex { get; set; }
    public string? PackageDeprecated { get; init; }
    public string Version => ParsedVersion.ToNormalizedString();

    // Every version node the source offered for this exact version, so
    // artifact ranking and ambiguity still see sibling nodes that only differ
    // in version-level relations (local origin files, lock-format-v3 §5.2).
    internal IReadOnlyList<SeiVersionEntry> VersionEntries { get; init; } = [];

    internal IReadOnlyList<SeiVersionEntry> NodesForVersion() =>
        VersionEntries.Count > 0 ? VersionEntries : [Entry];
}

// Depth-first search over package versions with chronological backtracking.
// A candidate that makes a later requirement unsatisfiable is abandoned, so
// the resolver can fall back to an older version of an upstream package when
// that version avoids the conflicting constraint entirely.
public sealed class Resolver
{
    private const long MaxTotalAssignments = 1_000_000;
    private const int MaxSearchDepth = 512;

    private readonly IReadOnlyList<ISeiSource> _sources;
    private readonly SeikoLock? _lock;
    private readonly string _rid;
    private readonly ResolutionTarget _target;
    private readonly bool _allowPrerelease;
    private readonly IReadOnlySet<string>? _updateNames;
    private readonly bool _latestInstallable;
    private readonly bool _allowCritical;
    private readonly SortedDictionary<string, SortedSet<string>> _skippedCritical = new(
        StringComparer.Ordinal
    );
    private readonly List<Requirement> _pending = [];
    private readonly Dictionary<string, ResolvedSei> _assigned = new(StringComparer.Ordinal);
    private readonly HashSet<SeiIndex> _validatedIndexes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, List<VersionRange>> _prereleaseHints = new(
        StringComparer.Ordinal
    );
    private readonly Dictionary<string, HashSet<string>> _prereleaseHintTexts = new(
        StringComparer.Ordinal
    );
    private readonly Dictionary<string, ForcedPick> _forced;
    private readonly bool _checkAmbiguity;
    private readonly SearchBudget _budget;
    private readonly Action<IReadOnlyList<ResolvedSei>>? _onSolution;
    private readonly bool _collectAll;
    private IReadOnlyList<SeiSpec> _specs = [];
    private HashSet<string> _directNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<VersionRange>> _unknownConstraints = new(
        StringComparer.Ordinal
    );
    private readonly Dictionary<string, List<VersionRange>> _unknownExcluded = new(
        StringComparer.Ordinal
    );
    private readonly HashSet<string> _shadowed = new(StringComparer.Ordinal);
    private SeikoException? _lastConflict;
    private bool _lastConflictUnsolvable;
    private bool _hintsGrew;
    private bool _exhausted;
    private List<IReadOnlyList<ResolvedSei>>? _collected;

    public Resolver(
        IReadOnlyList<ISeiSource> sources,
        SeikoLock? existingLock,
        string rid,
        bool allowPrerelease,
        IReadOnlySet<string>? updateNames = null,
        bool latestInstallable = false,
        bool allowCritical = false,
        Action<IReadOnlyList<ResolvedSei>>? onSolution = null,
        bool collectAll = false
    )
        : this(
            sources,
            existingLock,
            RidIdentity.IsWildcard(rid) ? ResolutionTarget.Other : ResolutionTarget.Concrete(rid),
            allowPrerelease,
            updateNames,
            latestInstallable,
            allowCritical,
            onSolution,
            collectAll,
            globalBudget: null
        ) { }

    public Resolver(
        IReadOnlyList<ISeiSource> sources,
        SeikoLock? existingLock,
        ResolutionTarget target,
        bool allowPrerelease,
        IReadOnlySet<string>? updateNames = null,
        bool latestInstallable = false,
        bool allowCritical = false,
        Action<IReadOnlyList<ResolvedSei>>? onSolution = null,
        bool collectAll = false,
        ResolutionBudget? globalBudget = null
    )
        : this(
            sources,
            existingLock,
            target,
            allowPrerelease,
            updateNames,
            latestInstallable,
            allowCritical,
            new Dictionary<string, ForcedPick>(StringComparer.Ordinal),
            checkAmbiguity: true,
            new SearchBudget(globalBudget),
            onSolution,
            collectAll
        )
    { }

    private Resolver(
        IReadOnlyList<ISeiSource> sources,
        SeikoLock? existingLock,
        ResolutionTarget target,
        bool allowPrerelease,
        IReadOnlySet<string>? updateNames,
        bool latestInstallable,
        bool allowCritical,
        Dictionary<string, ForcedPick> forced,
        bool checkAmbiguity,
        SearchBudget budget,
        Action<IReadOnlyList<ResolvedSei>>? onSolution = null,
        bool collectAll = false,
        List<IReadOnlyList<ResolvedSei>>? collected = null
    )
    {
        _sources = sources;
        _lock = existingLock;
        _target = target;
        _rid = target.IsOther ? "Other" : target.Rid!;
        _allowPrerelease = allowPrerelease;
        _updateNames = updateNames;
        _latestInstallable = latestInstallable;
        _allowCritical = allowCritical;
        _forced = forced;
        _checkAmbiguity = checkAmbiguity;
        _budget = budget;
        _onSolution = onSolution;
        _collectAll = collectAll;
        _collected = collected;
    }

    public IReadOnlyList<string> Warnings()
    {
        var warnings = SkippedWarnings();
        warnings.AddRange(Retirement.Warnings(_assigned.Values.ToList()));
        return warnings;
    }

    // True when a search limit stopped the walk: parts of the graph may never
    // have been visited, so a caller collecting gaps cannot call its list
    // complete. The limits live on the shared budget so a child probe's
    // exhaustion counts too.
    public bool Incomplete => _budget.Exhausted || _budget.DepthSpent;

    private List<string> SkippedWarnings()
    {
        var warnings = new List<string>();
        foreach (var (name, versions) in _skippedCritical)
        {
            warnings.Add(
                $"skipped critical version(s) of {name}: {string.Join(", ", versions)}; pass --allow-critical to install"
            );
        }

        return warnings;
    }

    public IReadOnlyList<ResolvedSei> Resolve(IReadOnlyList<SeiSpec> specs)
    {
        _specs = specs;
        // A collecting run wants every graph it reaches, not only the answer:
        // the sources it read are the gaps somebody has to fill. Every leaf
        // solution is reported as soon as it is found, so an optional set that
        // cannot be solved is still measured up to the point it fails.
        _collected = _collectAll ? _collected ?? [] : null;
        _probeError = null;
        // The budget belongs to one operation; a reused instance starts a new
        // one. Probe children share the instance's object, so the reset has to
        // happen here and nowhere deeper.
        _budget.Reset();
        // So do the preferences: a limit hit inside a retry throws before the
        // fallback removes them, and the next call must not inherit the dead
        // ones.
        _forced.Clear();
        // The skipped-critical report belongs to the graph of this call;
        // Warnings() reads it after the call, so it is cleared here, not read
        // from the previous answer.
        _skippedCritical.Clear();
        _openTies.Clear();
        try
        {
            return ResolveWithPreference(specs);
        }
        finally
        {
            _collected = null;
        }
    }

    private IReadOnlyList<ResolvedSei> ResolveWithPreference(IReadOnlyList<SeiSpec> specs)
    {
        IReadOnlyList<ResolvedSei> result;
        try
        {
            result = AcceptAfterProbeErrors(ResolveOnce(specs));
        }
        catch (SeikoException ex)
            when (_checkAmbiguity
                && ex.Code == "resolve"
                && !_budget.Exhausted
                && !_budget.DepthSpent
            )
        {
            // An open tie is settled by forcing it; when that does not help,
            // the tie was not the obstacle and the unfrozen answer stands.
            if (RetryOpenTies(ex, specs) is { } retried)
            {
                result = retried;
            }
            else
            {
                _forced.Clear();
                _openTies.Clear();
                try
                {
                    result = AcceptAfterProbeErrors(ResolveOnce(specs));
                }
                catch (SeikoException) when (!_budget.Exhausted && !_budget.DepthSpent)
                {
                    // The unfrozen run fails too. Its wording is the search's
                    // (a plain "version conflict"); the first failure names
                    // the source-level problem, so it is the one reported.
                    throw ex;
                }
            }
        }

        if (!_checkAmbiguity)
        {
            return result;
        }

        // Specificity is a selection rule, not only an ambiguity test: when
        // exactly one artifact is solvable at the highest specificity, the
        // final answer must use it. Each round can only add a force, and a
        // force is re-checked by a full search, so this settles quickly.
        for (var round = 0; round < 64; round++)
        {
            var added = PreferMoreSpecificArtifact(result);
            if (added.Count == 0)
            {
                return AcceptAfterProbeErrors(result);
            }

            try
            {
                result = ResolveOnce(specs);
            }
            catch (SeikoException ex)
            {
                if (_budget.Exhausted || _budget.DepthSpent)
                {
                    throw;
                }

                // A tie whose verdict stayed open only because answers kept
                // dropping the candidate: force the candidate and search
                // again, until no new tie is opened.
                if (RetryOpenTies(ex, specs) is { } retried)
                {
                    result = retried;
                    continue;
                }
                // The preference does not survive the other forced choices;
                // fall back to the solution that was already complete. A spent
                // limit is not "does not survive": the question was never
                // decided, so the whole resolution fails (ADR-0025).
                foreach (var name in added)
                {
                    _forced.Remove(name);
                }

                return AcceptAfterProbeErrors(ResolveOnce(specs));
            }
        }

        return AcceptAfterProbeErrors(result);
    }

    // A tie whose verdict stayed open only because answers kept dropping the
    // candidate is settled by forcing the candidate and searching again,
    // until no new one opens. Null when nothing was newly forced.
    private IReadOnlyList<ResolvedSei>? RetryOpenTies(
        SeikoException ex,
        IReadOnlyList<SeiSpec> specs
    )
    {
        if (ex.Code != "resolve" || _openTies.Count == 0)
        {
            return null;
        }

        // When the lock already picked one of these groups, prefer it over
        // the others: it is the answer the user chose last time.
        var ordered = _openTies
            .OrderBy(item =>
                GetLockedArtifact(item.Name) is { } locked
                && string.Equals(
                    locked.Sha256,
                    item.Pick.Artifact.Source?.Sha256,
                    StringComparison.OrdinalIgnoreCase
                )
                && locked.Group == item.Pick.Group
                    ? 0
                    : 1
            )
            .ToList();
        // One candidate per name: forcing every tied one would let the last
        // win arbitrarily, and the search can fall back on its own when the
        // forced one is not viable.
        var changed = false;
        foreach (var name in ordered.Select(item => item.Name).Distinct(StringComparer.Ordinal))
        {
            var pick = ordered
                .First(item => string.Equals(item.Name, name, StringComparison.Ordinal))
                .Pick;
            if (
                _forced.TryGetValue(name, out var current)
                && current.Group == pick.Group
                && string.Equals(
                    current.Artifact.Source?.Sha256,
                    pick.Artifact.Source?.Sha256,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                _openTies.RemoveAll(item =>
                    string.Equals(item.Name, name, StringComparison.Ordinal)
                );
                continue;
            }

            _forced[name] = pick;
            _openTies.RemoveAll(item => string.Equals(item.Name, name, StringComparison.Ordinal));
            changed = true;
        }

        if (!changed)
        {
            return null;
        }

        try
        {
            return AcceptAfterProbeErrors(ResolveOnce(specs));
        }
        catch (SeikoException again) when (!_budget.Exhausted && !_budget.DepthSpent)
        {
            // Nothing new to force: the open tie was not the reason after
            // all, and the caller's fallback (dropping this round's forces)
            // gets its chance instead of a hard failure.
            return RetryOpenTies(again, specs);
        }
    }

    // A probe error met while judging an artifact does not settle that
    // artifact; if the answer is accepted anyway, the error has to reach the
    // caller rather than be dropped with the probe.
    private IReadOnlyList<ResolvedSei> AcceptAfterProbeErrors(IReadOnlyList<ResolvedSei> result)
    {
        if (_probeError is not null)
        {
            throw _probeError;
        }

        return result;
    }

    // Force the unique highest-specificity solvable artifact of each package
    // where the current answer is less specific. Returns the names forced.
    private List<string> PreferMoreSpecificArtifact(IReadOnlyList<ResolvedSei> result)
    {
        var added = new List<string>();
        foreach (var resolved in result.OrderBy(sei => sei.Name, StringComparer.Ordinal))
        {
            if (_forced.ContainsKey(resolved.Name))
            {
                continue;
            }

            var units = CandidateUnits(resolved);
            if (units.Count < 2)
            {
                continue;
            }

            // A "maybe" counts only when its own gate can still end: every
            // prerequisite must already be assigned or pending, and the known
            // ones must fit. Otherwise forcing it only reaches a branch that
            // dies on a name nobody will add (prerequisites are not pulled
            // in). Proven-dead units are skipped too.
            var solvable = units
                .Where(unit =>
                    (
                        ReferenceEquals(unit.Entry, resolved.Entry)
                        && ReferenceEquals(unit.Artifact, resolved.Artifact)
                        && unit.Group == resolved.GroupIndex
                    )
                    || (
                        CanStillMatch(unit, resolved)
                        && Reachable(unit)
                        && TrySolveWith(unit, resolved) != SolveVerdict.Unsolvable
                    )
                )
                .ToList();
            var top = solvable.Max(CandidateRank);
            var best = solvable.Where(unit => CandidateRank(unit).Equals(top)).ToList();

            // The lock breaks a tie between equally specific candidates: it is
            // the answer the user settled on last time.
            var chosen =
                best.Count > 1 && LockedPick(resolved.Name, best) is { } preferredLock
                    ? preferredLock
                : best.Count == 1 ? best[0]
                : null;
            var currentRank = (
                resolved.Artifact.OriginSelectorRank,
                RidIdentity.IsWildcard(resolved.Artifact.Rid) ? 0 : 1,
                DependencyGroups.Score(resolved.Artifact, resolved.GroupIndex)
            );
            if (chosen is null || currentRank.CompareTo(top) >= 0)
            {
                continue;
            }

            _forced[resolved.Name] = new ForcedPick(
                resolved.ParsedVersion,
                chosen.Entry,
                chosen.Artifact,
                chosen.Group
            );
            added.Add(resolved.Name);
        }

        return added;
    }

    private IReadOnlyList<ResolvedSei> ResolveOnce(IReadOnlyList<SeiSpec> specs)
    {
        var directNames = _directNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var spec in specs)
        {
            if (!SeiName.IsValid(spec.Name))
            {
                throw Fail($"invalid sei name '{spec.Name}'");
            }

            directNames.Add(spec.Name);
        }

        while (true)
        {
            _pending.Clear();
            _assigned.Clear();
            _lastConflict = null;
            _lastConflictUnsolvable = false;
            _hintsGrew = false;
            _exhausted = false;

            // Roots enter in a fixed order, not declaration order: with an
            // artifact that matches only when some other root is still on its
            // fallback group, the order decides which group wins. A pinned
            // root is fully determined, so assigning it first prunes the most;
            // ties fall back to the name.
            foreach (
                var spec in specs
                    .OrderByDescending(spec => spec.Version is not null)
                    .ThenBy(spec => spec.Name, StringComparer.Ordinal)
            )
            {
                _pending.Add(CreateRequirement(spec.Name, spec.Version, null));
            }

            // Direct declarations are visible for the whole run; only hints
            // discovered while exploring dependencies require a restart.
            _hintsGrew = false;

            if (Search(0))
            {
                return Answer(directNames);
            }

            // A guessed leaf never ends the walk, so "no solution" here is not
            // a stop signal: every graph reached was already reported and the
            // first one is the answer. A grown hint set still wins, because a
            // restart may widen the candidates this pass never saw.
            if (!_hintsGrew && _collectAll && _collected is { Count: > 0 })
            {
                return _collected[0].ToList();
            }

            if (!_hintsGrew)
            {
                // The whole search finished without a solution; any error that
                // leaves earlier (a source read, an index check, a listener)
                // is not this answer.
                _exhausted = true;
                var solvableFailure = _lastConflict is null || _lastConflictUnsolvable;
                var failure = _lastConflict ?? Fail("no version satisfies the declared ranges");
                failure.IsUnsolvable = solvableFailure;
                var skipped = SkippedWarnings();
                if (skipped.Count > 0)
                {
                    throw new SeikoException(
                        $"{failure.Message} ({string.Join("; ", skipped)})",
                        failure.Code ?? "resolve"
                    )
                    {
                        Hint = failure.Hint,
                        HintKey = failure.HintKey,
                        IsUnsolvable = solvableFailure,
                    };
                }

                throw failure;
            }
        }
    }

    // Record the current leaf: a snapshot, because the artifact loop mutates
    // the assignment it came from, and the probe wants a stable graph.
    private void Report()
    {
        // Assignment order, not name order: the cross-source check in the
        // real run walks the graph the way it was built, and its first
        // failure decides which later reads never happen.
        var answer = _assigned
            .Values.Select(sei => new ResolvedSei
            {
                Name = sei.Name,
                ParsedVersion = sei.ParsedVersion,
                Entry = sei.Entry,
                Source = sei.Source,
                Direct = _directNames.Contains(sei.Name),
                Artifact = sei.Artifact,
                GroupIndex = sei.GroupIndex,
                PackageDeprecated = sei.PackageDeprecated,
                VersionEntries = sei.VersionEntries,
            })
            .ToList();
        // The listener's verdict is part of the leaf's verdict: if it fails,
        // the failure leaves this search. A child probe catches it at
        // CanSolveWith and calls the artifact unsolvable; the main search
        // lets it reach the caller. Only leaves that passed are collected.
        _onSolution?.Invoke(answer);
        _collected?.Add(answer);
    }

    // Constraint bookkeeping is part of the branch, so it is saved here and
    // restored when the branch below fails. A plain deep copy is enough; the
    // searches are small and this only exists in collecting runs.
    private (
        Dictionary<string, List<VersionRange>> Keep,
        Dictionary<string, List<VersionRange>> Excluded,
        HashSet<string> Shadowed
    ) Snapshot() =>
        (
            Copy(_unknownConstraints),
            Copy(_unknownExcluded),
            new HashSet<string>(_shadowed, StringComparer.Ordinal)
        );

    private static Dictionary<string, List<VersionRange>> Copy(
        Dictionary<string, List<VersionRange>> source
    ) =>
        source.ToDictionary(
            pair => pair.Key,
            pair => new List<VersionRange>(pair.Value),
            StringComparer.Ordinal
        );

    private void Restore(
        (
            Dictionary<string, List<VersionRange>> Keep,
            Dictionary<string, List<VersionRange>> Excluded,
            HashSet<string> Shadowed
        ) snapshot
    )
    {
        Replace(_unknownConstraints, snapshot.Keep);
        Replace(_unknownExcluded, snapshot.Excluded);
        _shadowed.Clear();
        _shadowed.UnionWith(snapshot.Shadowed);
    }

    private static void Replace(
        Dictionary<string, List<VersionRange>> target,
        Dictionary<string, List<VersionRange>> source
    )
    {
        // The lists are copied, not shared: a later Add on the working state
        // would otherwise write through into the snapshot and survive the
        // next restore.
        target.Clear();
        foreach (var (name, ranges) in source)
        {
            target[name] = new List<VersionRange>(ranges);
        }
    }

    // The known ranges on an untrusted name, created on first use.
    private List<VersionRange> Constraints(string name) =>
        _unknownConstraints.TryGetValue(name, out var list) ? list : _unknownConstraints[name] = [];

    // A name whose assignment cannot be trusted: an invented placeholder, or
    // an answer from a later source while an earlier one could not be read.
    private bool Uncertain(string name) =>
        _assigned.TryGetValue(name, out var sei) && sei.Entry.ProbeUnknown
        || _shadowed.Contains(name);

    // Whether the known ranges leave any version once the exclusions from
    // conflicts are cut away. Only a proven-empty remainder counts; a partial
    // overlap stays a guess. Several exclusions may cover between them what
    // none covers alone, so the union is subtracted, not matched one by one.
    private bool Contradicts(string name)
    {
        if (!_unknownConstraints.TryGetValue(name, out var ranges) || ranges.Count == 0)
        {
            return false;
        }

        var common = VersionRange.CommonSubSet(ranges);
        if (Empty(common))
        {
            return true;
        }

        if (!_unknownExcluded.TryGetValue(name, out var excluded) || excluded.Count == 0)
        {
            return false;
        }

        return Covered(common, excluded);
    }

    // Whether the exclusions between them leave no version of the allowed
    // interval. The interval list is cut by each exclusion in turn, so a
    // union of several narrow exclusions covers exactly like one wide one.
    private static bool Covered(VersionRange allowed, IReadOnlyList<VersionRange> excluded)
    {
        var left = new List<(NuGetVersion? Lo, bool LoInc, NuGetVersion? Hi, bool HiInc)>
        {
            (
                allowed.MinVersion,
                allowed.IsMinInclusive,
                allowed.MaxVersion,
                allowed.IsMaxInclusive
            ),
        };

        foreach (var range in excluded)
        {
            var next = new List<(NuGetVersion? Lo, bool LoInc, NuGetVersion? Hi, bool HiInc)>();
            foreach (var (lo, loInc, hi, hiInc) in left)
            {
                Cut(lo, loInc, hi, hiInc, range, next);
            }

            left = next;
            if (left.Count == 0)
            {
                return true;
            }
        }

        return left.Count == 0;
    }

    // Subtract one exclusion from one interval, appending what is left. A
    // disjoint exclusion leaves the interval untouched; only the overlap is
    // cut out, so the pieces are the interval's own ends. A null bound is
    // unbounded on that side.
    private static void Cut(
        NuGetVersion? lo,
        bool loInc,
        NuGetVersion? hi,
        bool hiInc,
        VersionRange cut,
        List<(NuGetVersion? Lo, bool LoInc, NuGetVersion? Hi, bool HiInc)> output
    )
    {
        var cLo = cut.MinVersion;
        var cHi = cut.MaxVersion;

        // Disjoint: the exclusion lies wholly before or after the interval,
        // or touches it only at a point neither side includes.
        var disjoint =
            (
                hi is not null
                && cLo is not null
                && (cLo > hi || (cLo.Equals(hi) && !(hiInc && cut.IsMinInclusive)))
            )
            || (
                lo is not null
                && cHi is not null
                && (cHi < lo || (cHi.Equals(lo) && !(loInc && cut.IsMaxInclusive)))
            );
        if (disjoint)
        {
            Add(lo, loInc, hi, hiInc, output);
            return;
        }

        // The overlap is the tighter of the two on each side.
        var oLo = lo is not null && (cLo is null || lo > cLo) ? lo : cLo;
        var oLoInc = ReferenceEquals(oLo, lo) ? loInc : cut.IsMinInclusive;
        var oHi = hi is not null && (cHi is null || hi < cHi) ? hi : cHi;
        var oHiInc = ReferenceEquals(oHi, hi) ? hiInc : cut.IsMaxInclusive;

        // Left of the overlap.
        if (oLo is not null)
        {
            Add(lo, loInc, oLo, !oLoInc, output);
        }

        // Right of it.
        if (oHi is not null)
        {
            Add(oHi, !oHiInc, hi, hiInc, output);
        }
    }

    private static void Add(
        NuGetVersion? lo,
        bool loInc,
        NuGetVersion? hi,
        bool hiInc,
        List<(NuGetVersion? Lo, bool LoInc, NuGetVersion? Hi, bool HiInc)> output
    )
    {
        if (lo is not null && hi is not null)
        {
            if (lo > hi || (lo.Equals(hi) && !(loInc && hiInc)))
            {
                return;
            }
        }

        output.Add((lo, loInc, hi, hiInc));
    }

    // An empty intersection is the degenerate `(0.0.0, 0.0.0)` — a singleton
    // with both ends open. An unbounded answer has no bounds at all, and a
    // real singleton is inclusive.
    private static bool Empty(VersionRange range) =>
        range.MinVersion is { } min
        && range.MaxVersion is { } max
        && min.Equals(max)
        && !range.IsMinInclusive
        && !range.IsMaxInclusive;

    // Would this artifact certainly lose against the untrusted names already
    // in the graph? The real run drops it in CanStillMatch as soon as any X is
    // in hand, so its dependencies never join the search. Prerequisite, peer
    // and conflict ranges all narrow the same names, so the whole set is
    // applied at once instead of one range at a time.
    private bool CannotMatch(ArtifactCandidate candidate)
    {
        var requirements = new List<(string Name, VersionRange Range, bool Keep)>();
        foreach (var relation in candidate.Prerequisites.Concat(candidate.OptionalPeers))
        {
            requirements.Add((relation.Name, ParseRange(relation.Version, relation.Name), true));
        }

        foreach (var relation in candidate.Conflicts)
        {
            requirements.Add((relation.Name, ParseRange(relation.Version, relation.Name), false));
        }

        foreach (
            var name in requirements
                .Select(item => item.Name)
                .Where(Uncertain)
                .Distinct(StringComparer.Ordinal)
        )
        {
            var kept = Constraints(name).ToList();
            var excluded = _unknownExcluded.TryGetValue(name, out var trimmed)
                ? trimmed.ToList()
                : [];
            foreach (var item in requirements.Where(item => item.Name == name))
            {
                (item.Keep ? kept : excluded).Add(item.Range);
            }

            var allowed = VersionRange.CommonSubSet(kept);
            if (Empty(allowed) || (excluded.Count > 0 && Covered(allowed, excluded)))
            {
                return true;
            }
        }

        return false;
    }

    // The accepted graph, in lock order. A collecting run also reports it
    // here: in that mode a found leaf does not end the search, so the answer
    // the caller gets is the first one found.
    private List<ResolvedSei> Answer(HashSet<string> directNames)
    {
        foreach (var sei in _assigned.Values)
        {
            sei.Direct = directNames.Contains(sei.Name);
        }

        // Verification first, in build order; only the result is ordered by
        // name for display, so both runs judge the same reads in the same
        // order. A collecting run leaves the check to its listener: the
        // resolver only ever sees one aggregate source, so the comparison
        // belongs to whoever built that aggregate.
        if (!_collectAll)
        {
            CrossSourceCheck.Verify(_sources, _assigned.Values, "checksum");
        }
        return _assigned.Values.OrderBy(p => p.Name, StringComparer.Ordinal).ToList();
    }

    private bool Search(int index)
    {
        if (index > MaxSearchDepth)
        {
            _budget.DepthSpent = true;
            throw Fail($"dependency resolution exceeded the depth budget of {MaxSearchDepth}");
        }

        if (index >= _pending.Count)
        {
            var solved = ValidateFinalSolution();
            if (!solved || !_collectAll)
            {
                return solved;
            }

            Report();
            // The normal run would stop here, and it may only when the leaf is
            // proven. Two things make it a guess: a placeholder, which
            // answers for its name where the real version could not, and a
            // name taken from a later source after an earlier one could not
            // be read — that earlier source may well have a different answer
            // and wins. Keep walking until neither remains, or the
            // alternatives run out.
            return !_assigned.Values.Any(sei =>
                sei.Entry.ProbeUnknown || _shadowed.Contains(sei.Name)
            );
        }

        var requirement = _pending[index];
        if (!SeiName.IsValid(requirement.Name))
        {
            throw Fail($"invalid sei name '{requirement.Name}'");
        }

        if (_assigned.TryGetValue(requirement.Name, out var existing))
        {
            if (Uncertain(requirement.Name))
            {
                // The version is invented, so the range is not judged against
                // it — but two known ranges can still contradict each other,
                // and then no answer for this name could satisfy both. That is
                // the one thing already-cached metadata proves, so it has to
                // fail the branch and send the search to another one.
                var ranges = Constraints(requirement.Name);
                ranges.Add(requirement.Range);
                if (Contradicts(requirement.Name))
                {
                    _lastConflict = new SeikoException(
                        $"version ranges for {requirement.Name} contradict each other ({string.Join(", ", ranges.Distinct())}); "
                            + $"latest from {Describe(requirement.From)}",
                        "resolve"
                    );
                    _lastConflictUnsolvable = true;
                    return false;
                }

                return Search(index + 1);
            }

            if (requirement.Range.Satisfies(existing.ParsedVersion))
            {
                return Search(index + 1);
            }

            _lastConflict = new SeikoException(
                $"version conflict for {requirement.Name}: selected {existing.Version}, but {requirement.Range} is required by {Describe(requirement.From)}",
                "resolve"
            );
            _lastConflictUnsolvable = true;
            return false;
        }

        if (!TryFindSource(requirement.Name, out var source, out var indexData))
        {
            _lastConflict = new SeikoException(
                $"sei '{requirement.Name}' not found in any source (required by {Describe(requirement.From)})",
                "resolve"
            );
            _lastConflictUnsolvable = false;
            return false;
        }

        var candidates = Candidates(requirement.Name, source, indexData, _pending);
        if (_forced.TryGetValue(requirement.Name, out var forcedVersion))
        {
            candidates = candidates
                .Where(candidate =>
                    VersionIdentity.Equivalent(candidate.Version, forcedVersion.Version)
                )
                .ToList();
        }

        if (candidates.Count == 0)
        {
            _lastConflict = Conflict(requirement.Name, source.Id, _pending);
            _lastConflictUnsolvable = true;
            return false;
        }

        foreach (var (entries, version) in OrderVersions(requirement.Name, candidates))
        {
            if (!_budget.TryConsume())
            {
                throw Fail("dependency resolution exceeded the work budget");
            }

            // A placeholder is a guess pending the cache; nothing about it may
            // make the walk stop, or the remaining gaps would go unreported.
            // See OfflineMetadata.ProbeSource.
            var resolved = new ResolvedSei
            {
                Name = requirement.Name,
                ParsedVersion = version,
                Entry = entries[0],
                Source = source,
                PackageDeprecated = indexData.Deprecated,
                VersionEntries = entries,
            };
            _assigned[requirement.Name] = resolved;
            if (indexData.ProbeShadowed)
            {
                _shadowed.Add(requirement.Name);
            }

            if (entries.Any(entry => entry.ProbeUnknown) || indexData.ProbeShadowed)
            {
                // Everything already pending for the name is a known range
                // too; the untrusted answer satisfies all of them at once,
                // which is exactly the over-fit this guards against. It holds
                // for a shadowed answer as much as for a placeholder.
                _unknownConstraints[requirement.Name] = _pending
                    .Where(item =>
                        string.Equals(item.Name, requirement.Name, StringComparison.Ordinal)
                    )
                    .Select(item => item.Range)
                    .Concat(
                        _unknownExcluded.TryGetValue(requirement.Name, out var excluded)
                            ? excluded
                            : []
                    )
                    .Distinct()
                    .ToList();
            }

            // The version's own uncertainty has been recorded by now, so an
            // artifact backtrack restores to "this version, still uncertain"
            // with its whole known range set — not to before the name was
            // assigned at all.
            var constraintsBefore = Snapshot();

            var pendingBeforeVersion = _pending.Count;
            var units = CandidateUnits(resolved);
            if (units.Count == 0)
            {
                _lastConflict = Fail(
                    NoArtifactMessage(requirement.Name, version, entries)
                );
                _lastConflictUnsolvable = true;
                _assigned.Remove(requirement.Name);
                Restore(constraintsBefore);
                if (_latestInstallable)
                {
                    continue;
                }

                // This version had no applicable artifact and the search does
                // not fall back to older versions. Return false without
                // throwing so an upstream artifact/version can still
                // backtrack: a concrete artifact whose complete graph is
                // unsolvable must let a wildcard candidate take over.
                return false;
            }

            var artifactCandidates = units
                .Where(candidate => CanStillMatch(candidate, resolved))
                // An artifact already proven dead against a placeholder is
                // dropped before its dependencies join the search, exactly
                // where the real run drops it once the version is in hand.
                .Where(candidate => !CannotMatch(candidate))
                .ToList();

            // A probe pins the sibling it is testing, so the search must not
            // silently fall back to the other one. Sources hand out fresh
            // index objects per read, so the candidate is matched by its
            // manifest relations and artifact content, not object identity.
            if (_forced.TryGetValue(requirement.Name, out var forced))
            {
                artifactCandidates = artifactCandidates
                    .Where(candidate =>
                        SameCandidate(candidate, forced)
                        && VersionIdentity.Equivalent(version, forced.Version)
                    )
                    .ToList();
            }

            if (artifactCandidates.Count == 0)
            {
                _lastConflict = Fail(
                    NoArtifactMessage(requirement.Name, version, entries)
                );
                _lastConflictUnsolvable = true;
                _assigned.Remove(requirement.Name);
                Restore(constraintsBefore);
                continue;
            }

            var found = false;
            foreach (var candidate in OrderCandidates(requirement.Name, artifactCandidates))
            {
                if (!_budget.TryConsume())
                {
                    throw Fail("dependency resolution exceeded the work budget");
                }

                _assigned[requirement.Name] = new ResolvedSei
                {
                    Name = requirement.Name,
                    ParsedVersion = version,
                    Entry = candidate.Entry,
                    Source = source,
                    PackageDeprecated = indexData.Deprecated,
                    Artifact = candidate.Artifact,
                    GroupIndex = candidate.Group,
                    VersionEntries = entries,
                };
                AddDependencies(
                    candidate.Entry.Dependencies,
                    requirement.Name,
                    requirement.Name
                );
                AddDependencies(
                    candidate.Dependencies,
                    requirement.Name,
                    $"{requirement.Name} (artifact)"
                );
                if (Search(index + 1))
                {
                    found = true;
                    break;
                }

                _pending.RemoveRange(pendingBeforeVersion, _pending.Count - pendingBeforeVersion);
                Restore(constraintsBefore);
                if (_hintsGrew)
                {
                    break;
                }
            }

            if (found)
            {
                return true;
            }

            _pending.RemoveRange(pendingBeforeVersion, _pending.Count - pendingBeforeVersion);
            _assigned.Remove(requirement.Name);
            Restore(constraintsBefore);
            if (_hintsGrew)
            {
                // A deeper branch found a prerelease range this run did not
                // consider; restart with the wider hint set instead of
                // committing to a partial result.
                return false;
            }
        }

        return false;
    }

    private void AddDependencies(
        List<SeiDependency>? dependencies,
        string owner,
        string description
    )
    {
        // Same reason as the root order: the queue decides which ambiguous
        // name is resolved first, so the declaration order of the list must
        // not reach it.
        foreach (
            var dependency in (dependencies ?? []).OrderBy(
                dependency => dependency?.Name ?? "",
                StringComparer.Ordinal
            )
        )
        {
            if (!SeiName.IsValid(dependency.Name))
            {
                throw Fail($"invalid sei name '{dependency.Name}'");
            }

            if (string.Equals(dependency.Name, owner, StringComparison.Ordinal))
            {
                throw Fail($"sei '{owner}' depends on itself");
            }

            _pending.Add(CreateRequirement(dependency.Name, dependency.Version, description));
        }
    }

    // Every prerequisite name is already in the graph, or is at least a
    // direct declaration of this operation — prerequisites are not pulled in,
    // so a name outside both can never be satisfied by this run.
    private bool Reachable(ArtifactCandidate candidate) =>
        candidate.Prerequisites.All(prerequisite =>
            _assigned.ContainsKey(prerequisite.Name)
            || _specs.Any(spec =>
                string.Equals(spec.Name, prerequisite.Name, StringComparison.Ordinal)
            )
        );

    private bool CanStillMatch(ArtifactCandidate candidate, ResolvedSei owner)
    {
        foreach (var prerequisite in candidate.Prerequisites)
        {
            if (
                _assigned.TryGetValue(prerequisite.Name, out var target)
                && !Uncertain(prerequisite.Name)
                && !ParseRange(prerequisite.Version, prerequisite.Name)
                    .Satisfies(target.ParsedVersion)
            )
            {
                return false;
            }
        }

        foreach (var peer in candidate.OptionalPeers)
        {
            if (
                _assigned.TryGetValue(peer.Name, out var target)
                && !Uncertain(peer.Name)
                && !ParseRange(peer.Version, peer.Name).Satisfies(target.ParsedVersion)
            )
            {
                return false;
            }
        }

        foreach (var conflict in candidate.Conflicts)
        {
            if (
                _assigned.TryGetValue(conflict.Name, out var target)
                && !Uncertain(conflict.Name)
                && ParseRange(conflict.Version, conflict.Name).Satisfies(target.ParsedVersion)
            )
            {
                return false;
            }
        }

        return true;
    }

    // Specificity first (origin selector priority, then concrete artifact RID,
    // then ADR-0045's prerequisite/group score), then the locked artifact and
    // group, then the index order. Only the search order; the ambiguity verdict
    // is separate.
    private List<ArtifactCandidate> OrderCandidates(string name, List<ArtifactCandidate> candidates)
    {
        var locked = GetLockedArtifact(name);
        return candidates
            .Select((candidate, index) => (Candidate: candidate, Index: index))
            .OrderByDescending(item => CandidateRank(item.Candidate))
            .ThenByDescending(item =>
                locked is { } preference
                && string.Equals(
                    item.Candidate.Artifact.Source?.Sha256,
                    preference.Sha256,
                    StringComparison.OrdinalIgnoreCase
                )
                && item.Candidate.Group == preference.Group
            )
            .ThenBy(item => item.Index)
            .Select(item => item.Candidate)
            .ToList();
    }

    private bool MatchesArtifactRid(string? artifactRid) =>
        _target.IsOther
            ? RidIdentity.IsWildcard(artifactRid)
            : RidIdentity.Matches(artifactRid, _target.Rid!);

    private static (int Selector, int Rid, int Specificity) CandidateRank(
        ArtifactCandidate candidate
    ) =>
        (
            candidate.Artifact.OriginSelectorRank,
            RidIdentity.IsWildcard(candidate.Artifact.Rid) ? 0 : 1,
            DependencyGroups.Score(candidate.Artifact, candidate.Group)
        );

    // One candidate per (artifact, group). An artifact without groups is a
    // single candidate with no group scope (ADR-0045).
    private static IEnumerable<ArtifactCandidate> UnitsOf(
        SeiVersionEntry entry,
        ArtifactEntry artifact
    )
    {
        if (artifact.DependencyGroups is not { Count: > 0 })
        {
            yield return new ArtifactCandidate(
                entry,
                artifact,
                null,
                artifact.Dependencies ?? [],
                artifact.Prerequisites ?? [],
                artifact.OptionalPeers ?? [],
                artifact.Conflicts ?? []
            );
            yield break;
        }

        for (var index = 0; index < artifact.DependencyGroups.Count; index++)
        {
            yield return new ArtifactCandidate(
                entry,
                artifact,
                index,
                DependencyGroups.Dependencies(artifact, index),
                DependencyGroups.Prerequisites(artifact, index),
                DependencyGroups.OptionalPeers(artifact, index),
                DependencyGroups.Conflicts(artifact, index)
            );
        }
    }

    private List<ArtifactCandidate> CandidateUnits(ResolvedSei resolved) =>
        resolved
            .NodesForVersion()
            .SelectMany(entry =>
                entry
                    .Artifacts.Where(artifact =>
                        artifact is not null && MatchesArtifactRid(artifact.Rid)
                    )
                    .SelectMany(artifact => UnitsOf(entry, artifact))
            )
            .ToList();

    private string NoArtifactMessage(
        string name,
        NuGetVersion version,
        IReadOnlyList<SeiVersionEntry> entries
    )
    {
        var graphNames = _assigned.Keys.OrderBy(name => name, StringComparer.Ordinal);
        var message =
            $"no artifact of {name} {version.ToNormalizedString()} matches rid '{_rid}' and sei [{string.Join(", ", graphNames)}]";

        // A group that lost every candidate is worth naming: without it the
        // error only says "the artifact", and the artifact is often the one
        // thing that did not change (ADR-0045's group diagnoses). The gates
        // are two different tests — a prerequisite has to match, a conflict
        // has to be absent — so a positive and a negative condition that
        // share the same text cannot be judged by the same check.
        var blocked = new List<string>();
        foreach (var artifact in entries.SelectMany(entry => entry.Artifacts))
        {
            for (var index = 0; index < (artifact?.DependencyGroups?.Count ?? 0); index++)
            {
                var group = artifact!.DependencyGroups![index];
                var unmet = new List<string>();
                foreach (var prerequisite in group.Prerequisites)
                {
                    if (AssignedAndFails(prerequisite))
                    {
                        unmet.Add($"{prerequisite.Name} {prerequisite.Version ?? "*"}");
                    }
                }

                foreach (var conflict in group.Conflicts)
                {
                    if (AssignedAndMatches(conflict))
                    {
                        unmet.Add($"not {conflict.Name} {conflict.Version ?? "*"}");
                    }
                }

                if (unmet.Count > 0)
                {
                    blocked.Add($"#{index} ({string.Join(", ", unmet)})");
                }
            }
        }

        return blocked.Count == 0
            ? message
            : message + $"; unmatched group(s): {string.Join("; ", blocked)}";
    }

    // True once the name is assigned, certain, and the version no longer fits.
    private bool AssignedAndFails(SeiDependency relation) =>
        _assigned.TryGetValue(relation.Name, out var target)
        && !Uncertain(relation.Name)
        && !ParseRange(relation.Version, relation.Name).Satisfies(target.ParsedVersion);

    // True once the name is assigned, certain, and the version does fit — the
    // conflict excludes the group.
    private bool AssignedAndMatches(SeiDependency relation) =>
        _assigned.TryGetValue(relation.Name, out var target)
        && !Uncertain(relation.Name)
        && ParseRange(relation.Version, relation.Name).Satisfies(target.ParsedVersion);

    private List<(SeiVersionEntry Entry, NuGetVersion Version)> Candidates(
        string name,
        ISeiSource source,
        SeiIndex index,
        List<Requirement> pending
    )
    {
        var constraints = pending
            .Where(requirement => string.Equals(requirement.Name, name, StringComparison.Ordinal))
            .ToList();
        var lockedVersion = GetLockedVersion(name);
        var allowPrerelease =
            _allowPrerelease
            || constraints.Any(constraint => RangeAllowsPrerelease(constraint.Range));
        var candidates = new List<(SeiVersionEntry Entry, NuGetVersion Version)>();
        var seenVersions = new HashSet<NuGetVersion>();
        // Origin files may declare the same version with different
        // version-level relations; OriginSource groups equal relations into
        // one node and leaves the rest as distinct nodes to choose from. The
        // public origin fields on an index are only display data an ordinary
        // index can carry too; use the source instance or the internal mark
        // OriginSource places on its read model, which the offline probe
        // forwards unchanged.
        var allowDuplicateVersions =
            SourceInterop.IsOrigin(source) || index.FromOrigin;
        if (!_validatedIndexes.Contains(index))
        {
            SourceValidation.EnsureIndex(index, source.Id, "resolve");
            _validatedIndexes.Add(index);
        }

        foreach (var entry in index.Versions)
        {
            // The validation above only runs once per index object; a second
            // pass over the same object would otherwise walk a null entry.
            if (entry is null)
            {
                throw Fail($"source '{source.Id}': invalid version entry for {name}");
            }

            if (!NuGetVersion.TryParse(entry.Version, out var version))
            {
                throw Fail($"source '{source.Id}': invalid version '{entry.Version}' for {name}");
            }

            if (!seenVersions.Add(version) && !allowDuplicateVersions)
            {
                throw Fail($"source '{source.Id}': duplicate version '{entry.Version}' for {name}");
            }

            // A placeholder stands in for metadata the offline probe could not
            // read; its version is invented, so no admission check applies to
            // it. The same holds for the answer of a later source while an
            // earlier one is unread: that earlier source's version is the one
            // the real run would take, and it may sit elsewhere in the range
            // (see OfflineMetadata.ProbeSource).
            if (entry.ProbeUnknown || index.ProbeShadowed)
            {
                candidates.Add((entry, version));
                continue;
            }

            if (!constraints.All(constraint => constraint.Range.Satisfies(version)))
            {
                continue;
            }

            if (version.IsPrerelease && !allowPrerelease && !HintAllows(name, version))
            {
                continue;
            }

            if (entry.Yanked && !(lockedVersion is not null && version.Equals(lockedVersion)))
            {
                if (Retirement.IsCritical(entry))
                {
                    AddSkipped(_skippedCritical, name, AdvisoryLabel(entry, entry.Version));
                }

                continue;
            }

            if (Retirement.IsCritical(entry) && !_allowCritical)
            {
                AddSkipped(_skippedCritical, name, AdvisoryLabel(entry, entry.Version));
                continue;
            }

            candidates.Add((entry, version));
        }

        return candidates;
    }

    // A version is one choice in the search even when an origin supplies
    // several nodes for it with different version-level relations. The
    // candidates of one version resolve together as alternatives, so their
    // artifacts compete under the same selector/rid/group ranking.
    private IEnumerable<(
        IReadOnlyList<SeiVersionEntry> Entries,
        NuGetVersion Version
    )> OrderVersions(
        string name,
        List<(SeiVersionEntry Entry, NuGetVersion Version)> candidates
    )
    {
        var explicitPrerelease =
            _allowPrerelease
            || _pending.Any(requirement =>
                string.Equals(requirement.Name, name, StringComparison.Ordinal)
                && RangeAllowsPrerelease(requirement.Range)
            );
        var groups = candidates
            .GroupBy(candidate => candidate.Version)
            .Select(group => (
                Entries: (IReadOnlyList<SeiVersionEntry>)
                    group.Select(candidate => candidate.Entry).ToList(),
                Version: group.Key
            ))
            .ToList();
        var ordered = explicitPrerelease
            ? groups.OrderByDescending(group => group.Version).ToList()
            : groups
                .OrderBy(group => group.Version.IsPrerelease)
                .ThenByDescending(group => group.Version)
                .ToList();
        var lockedVersion = GetLockedVersion(name);
        if (lockedVersion is not null)
        {
            var locked = ordered.FindIndex(group => group.Version.Equals(lockedVersion));
            if (locked >= 0)
            {
                var item = ordered[locked];
                ordered.RemoveAt(locked);
                ordered.Insert(0, item);
            }
        }

        return ordered;
    }

    private bool TryFindSource(
        string name,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ISeiSource? found,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SeiIndex? index
    )
    {
        foreach (var source in _sources)
        {
            index = source.GetSei(name);
            if (index is not null)
            {
                found = source;
                return true;
            }
        }

        found = null;
        index = null;
        return false;
    }

    private NuGetVersion? GetLockedVersion(string name)
    {
        if (_updateNames?.Contains(name) == true)
        {
            return null;
        }

        var locked = _lock?.Sei.FirstOrDefault(p =>
            string.Equals(p.Name, name, StringComparison.Ordinal)
        );
        if (locked is null)
        {
            return null;
        }

        return NuGetVersion.TryParse(locked.Version, out var version) ? version : null;
    }

    // The current selection is exactly the locked one; an update of some
    // other name may have made both groups solvable, and then the lock no
    // longer decides between them.
    private bool IsKeptFromLock(ResolvedSei resolved)
    {
        var locked = _lock?.Sei.FirstOrDefault(sei =>
            string.Equals(sei.Name, resolved.Name, StringComparison.Ordinal)
        );
        return locked is not null
            && VersionIdentity.Equivalent(locked.Version, resolved.ParsedVersion)
            && string.Equals(
                locked.Artifact.Sha256,
                resolved.Artifact.Source?.Sha256,
                StringComparison.OrdinalIgnoreCase
            )
            && locked.Artifact.Group == resolved.GroupIndex;
    }

    // The candidate among `units` that the lock picked, if it is there.
    private ArtifactCandidate? LockedPick(string name, IEnumerable<ArtifactCandidate> units)
    {
        if (GetLockedArtifact(name) is not { } locked)
        {
            return null;
        }

        return units.FirstOrDefault(unit =>
            string.Equals(
                unit.Artifact.Source?.Sha256,
                locked.Sha256,
                StringComparison.OrdinalIgnoreCase
            )
            && unit.Group == locked.Group
        );
    }

    private (string Sha256, int? Group)? GetLockedArtifact(string name)
    {
        if (_updateNames?.Contains(name) == true)
        {
            return null;
        }

        var locked = _lock?.Sei.FirstOrDefault(sei =>
            string.Equals(sei.Name, name, StringComparison.Ordinal)
        );
        return locked is null ? null : (locked.Artifact.Sha256, locked.Artifact.Group);
    }

    private Requirement CreateRequirement(string name, string? version, string? from)
    {
        var range = ParseRange(version, name);
        if (version is not null && RangeAllowsPrerelease(range))
        {
            if (!_prereleaseHintTexts.TryGetValue(name, out var texts))
            {
                texts = new HashSet<string>(StringComparer.Ordinal);
                _prereleaseHintTexts[name] = texts;
            }

            if (texts.Add(version))
            {
                if (!_prereleaseHints.TryGetValue(name, out var ranges))
                {
                    ranges = [];
                    _prereleaseHints[name] = ranges;
                }

                ranges.Add(range);
                _hintsGrew = true;
            }
        }

        return new Requirement(name, range, from);
    }

    private bool ValidateFinalSolution()
    {
        foreach (var (name, resolved) in _assigned)
        {
            if (!resolved.ParsedVersion.IsPrerelease || _allowPrerelease)
            {
                continue;
            }

            if (Uncertain(name))
            {
                // The prerelease label belongs to the cached answer; the
                // earlier source that could not be read may well serve a
                // stable version and win. So the label cannot disqualify it.
                continue;
            }

            var authorized = _pending.Any(requirement =>
                string.Equals(requirement.Name, name, StringComparison.Ordinal)
                && RangeAllowsPrerelease(requirement.Range)
            );
            if (!authorized)
            {
                _lastConflict = new SeikoException(
                    $"prerelease {name} {resolved.Version} is not required by the resolved graph",
                    "resolve"
                );
                _lastConflictUnsolvable = true;
                return false;
            }
        }

        foreach (var (name, resolved) in _assigned)
        {
            if (
                !ValidateRelations(
                    name,
                    resolved,
                    resolved.Entry.Prerequisites,
                    requirePresent: true,
                    "prerequisite"
                )
            )
            {
                return false;
            }

            if (
                !ValidateRelations(
                    name,
                    resolved,
                    resolved.Entry.OptionalPeers,
                    requirePresent: false,
                    "optional peer"
                )
            )
            {
                return false;
            }

            if (!ValidateConflicts(name, resolved, resolved.Entry.Conflicts, "conflict"))
            {
                return false;
            }

            // The selected group's relations are part of the artifact scope;
            // checking the merged lists validates both layers at once. The
            // label names the group so a failure points at the declaration
            // that has to change (ADR-0045).
            var scope = resolved.GroupIndex is { } group ? $" (group #{group})" : "";
            if (
                !ValidateRelations(
                    name,
                    resolved,
                    DependencyGroups.Prerequisites(resolved.Artifact, resolved.GroupIndex),
                    requirePresent: true,
                    "artifact prerequisite" + scope
                )
            )
            {
                return false;
            }

            if (
                !ValidateRelations(
                    name,
                    resolved,
                    DependencyGroups.OptionalPeers(resolved.Artifact, resolved.GroupIndex),
                    requirePresent: false,
                    "artifact optional peer" + scope
                )
            )
            {
                return false;
            }

            if (
                !ValidateConflicts(
                    name,
                    resolved,
                    DependencyGroups.Conflicts(resolved.Artifact, resolved.GroupIndex),
                    "artifact conflict" + scope
                )
            )
            {
                return false;
            }
        }

        EnsureNoAmbiguousArtifacts();
        return true;
    }

    private void EnsureNoAmbiguousArtifacts()
    {
        // Only the ambiguity verdict belongs to the search. Choosing the sole
        // most specific candidate happens in Resolve, after the accepted
        // solution is known, so a probe must not recurse into selection.
        if (!_checkAmbiguity)
        {
            return;
        }

        foreach (var resolved in _assigned.Values)
        {
            var units = CandidateUnits(resolved);
            if (units.Count < 2)
            {
                continue;
            }

            // Every candidate is judged in its own complete graph. A
            // prerequisite that only holds under a different dependency
            // version is still a real alternative, so it must not be filtered
            // out against the current assignment first.
            var verdicts = units
                .Select(unit =>
                    ReferenceEquals(unit.Entry, resolved.Entry)
                    && ReferenceEquals(unit.Artifact, resolved.Artifact)
                    && unit.Group == resolved.GroupIndex
                        ? (Unit: unit, Verdict: SolveVerdict.Solvable)
                        : (Unit: unit, Verdict: TrySolveWith(unit, resolved))
                )
                .Where(item => item.Verdict != SolveVerdict.Unsolvable)
                .ToList();
            var solvable = verdicts.Select(item => item.Unit).ToList();
            if (solvable.Count < 2)
            {
                continue;
            }

            var top = solvable.Max(CandidateRank);
            var tied = solvable.Count(unit => CandidateRank(unit).Equals(top));
            if (tied < 2)
            {
                continue;
            }

            // A lock already decided between equally specific groups: the
            // recorded group keeps winning instead of re-reporting ambiguity
            // on every run. Only a recorded group that is itself on the top
            // layer can decide the tie; a less specific one sitting below it
            // means the top layer was never compared and stays ambiguous
            // (ADR-0045).
            var locked = GetLockedArtifact(resolved.Name);
            if (
                locked is { } preference
                && sheIsOnTop(preference)
                && (IsKeptFromLock(resolved) || LockedPick(resolved.Name, solvable) is not null)
            )
            {
                continue;
            }

            bool sheIsOnTop((string Sha256, int? Group) pick) =>
                NodeRank(pick) is { } rank && rank.Equals(top);

            (int Selector, int Rid, int Specificity)? NodeRank((string Sha256, int? Group) pick)
            {
                var unit = solvable.FirstOrDefault(candidate =>
                    string.Equals(
                        candidate.Artifact.Source?.Sha256,
                        pick.Sha256,
                        StringComparison.OrdinalIgnoreCase
                    )
                    && candidate.Group == pick.Group
                );
                return unit is null ? null : CandidateRank(unit);
            }

            // With a guessed node in the graph, "solvable" was judged against
            // placeholder answers: the real resolution may not even reach this
            // version or this name. That is a gap answer, not an ambiguity
            // verdict — the fill-in run decides it. A certain graph keeps the
            // verdict, and so does one whose alternatives were all proven: a
            // "maybe" alone means only the fill-in run can settle the tie.
            if (_assigned.Values.Any(sei => sei.Entry.ProbeUnknown || _shadowed.Contains(sei.Name)))
            {
                continue;
            }

            // Only the tied top layer decides the verdict; a lower, unknown
            // candidate cannot change whether the top is ambiguous. An open
            // verdict on the top layer is recorded so the preference round
            // can force the candidate and settle it.
            foreach (
                var item in verdicts.Where(item =>
                    CandidateRank(item.Unit).Equals(top)
                    && item.Verdict == SolveVerdict.Maybe
                    && Reachable(item.Unit)
                )
            )
            {
                _openTies.Add(
                    (
                        resolved.Name,
                        new ForcedPick(
                            resolved.ParsedVersion,
                            item.Unit.Entry,
                            item.Unit.Artifact,
                            item.Unit.Group
                        )
                    )
                );
            }

            if (
                verdicts.Any(item =>
                    CandidateRank(item.Unit).Equals(top)
                    && item.Verdict == SolveVerdict.Maybe
                )
            )
            {
                continue;
            }

            // An error met while probing says the tie was judged on partial
            // evidence; it is raised beside the ambiguity.
            if (_probeError is not null)
            {
                throw new SeikoException(
                    $"ambiguous artifact for {resolved.Name} {resolved.Version}: {tied} candidates match at specificity {top.Specificity}; "
                        + $"also: {_probeError.Message}",
                    "resolve",
                    _probeError
                );
            }

            throw Fail(
                $"ambiguous artifact for {resolved.Name} {resolved.Version}: {tied} candidates match at specificity {top.Specificity}"
            );
        }
    }

    // Ask the real search whether swapping this artifact in still yields a
    // solution. A local existence check is not enough: the alternative can
    // introduce its own conflicts, missing transitive targets or an
    // unsatisfiable prerequisite, and it must not create a false ambiguity.
    private bool CanSolveWith(ArtifactCandidate candidate, ResolvedSei owner) =>
        TrySolveWith(candidate, owner) == SolveVerdict.Solvable;

    // Solvable only when the artifact's own graph is proven: a probe that
    // had to guess is a maybe, not an answer.
    private SolveVerdict TrySolveWith(ArtifactCandidate candidate, ResolvedSei owner)
    {
        var forced = new Dictionary<string, ForcedPick>(_forced, StringComparer.Ordinal)
        {
            [owner.Name] = new ForcedPick(
                owner.ParsedVersion,
                candidate.Entry,
                candidate.Artifact,
                candidate.Group
            ),
        };
        // The child explores alternative artifacts; its reads are real reads
        // of the same sources, so it reports gaps to the same listener and
        // shares the budget. Its collected leaves stay its own, though: a
        // graph the parent found does not prove that this artifact is
        // solvable.
        var probe = new Resolver(
            _sources,
            _lock,
            _target,
            _allowPrerelease,
            _updateNames,
            _latestInstallable,
            _allowCritical,
            forced,
            checkAmbiguity: false,
            _budget,
            _onSolution,
            _collectAll,
            _collectAll ? [] : null
        );
        try
        {
            probe.ResolveOnce(_specs);
            // A backtrack upstream can drop the package that required this
            // candidate; the returned graph is then a complete solution that
            // does not contain the candidate at all, so it proves nothing.
            // It must not be called dead either — the preference round can
            // still force the upstream choice and try again (ADR-0027's "its
            // own complete graph").
            if (
                !probe._assigned.TryGetValue(owner.Name, out var kept)
                || kept.GroupIndex != candidate.Group
                || !string.Equals(
                    kept.Artifact.Source?.Sha256,
                    candidate.Artifact.Source?.Sha256,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                return SolveVerdict.Maybe;
            }

            // A graph holding placeholders or shadowed answers was reached by
            // guessing; the real fill-in run may land elsewhere.
            return probe._assigned.Values.Any(sei => probe.Uncertain(sei.Name))
                ? SolveVerdict.Maybe
                : SolveVerdict.Solvable;
        }
        catch (SeikoException ex)
        {
            // A spent budget or depth limit means the question was never
            // decided; the whole resolution is unfinished (ADR-0025). The
            // child's own depth counter is the one that tripped, so its flag
            // is what counts here.
            if (_budget.Exhausted || _budget.DepthSpent || probe._budget.DepthSpent)
            {
                _budget.DepthSpent |= probe._budget.DepthSpent;
                throw;
            }

            // Only a search that ran to completion proves the artifact dead.
            // Anything else — a source read, an index check, a checksum, the
            // leaf listener — can fail without saying so, and the walk stops
            // before the remaining versions and combinations are tried. So it
            // is kept for the caller and the question stays open.
            if (!probe._exhausted)
            {
                _probeError ??= ex;
                return SolveVerdict.Maybe;
            }

            return SolveVerdict.Unsolvable;
        }
    }

    // The first real error a probe met, if any. It says nothing about the
    // artifact, so it has to reach the caller rather than be reported as a
    // verdict. Cleared per public resolution.
    private SeikoException? _probeError;

    // Tied candidates whose verdict stayed open because a probe's answer
    // dropped them. Forcing them and searching again is what settles the
    // question; a forced answer that fails just falls back.
    private readonly List<(string Name, ForcedPick Pick)> _openTies = [];

    private enum SolveVerdict
    {
        Unsolvable,
        Maybe,
        Solvable,
    }

    // Sources return a fresh object graph per read, so a forced candidate is
    // identified by its content-addressed digest, its group position and the
    // merged relations that position produces.
    private static bool SameCandidate(ArtifactCandidate candidate, ForcedPick forced) =>
        string.Equals(
            candidate.Artifact.Source?.Sha256,
            forced.Artifact.Source?.Sha256,
            StringComparison.OrdinalIgnoreCase
        )
        && candidate.Group == forced.Group
        && SameVersionRelations(candidate.Entry, forced.Entry)
        && SameRelations(
            candidate.Dependencies,
            DependencyGroups.Dependencies(forced.Artifact, forced.Group)
        )
        && SameRelations(
            candidate.Prerequisites,
            DependencyGroups.Prerequisites(forced.Artifact, forced.Group)
        )
        && SameRelations(
            candidate.OptionalPeers,
            DependencyGroups.OptionalPeers(forced.Artifact, forced.Group)
        )
        && SameRelations(
            candidate.Conflicts,
            DependencyGroups.Conflicts(forced.Artifact, forced.Group)
        );

    private static bool SameVersionRelations(SeiVersionEntry left, SeiVersionEntry right) =>
        SameRelations(left.Dependencies, right.Dependencies)
        && SameRelations(left.Prerequisites, right.Prerequisites)
        && SameRelations(left.OptionalPeers, right.OptionalPeers)
        && SameRelations(left.Conflicts, right.Conflicts);

    private static bool SameRelations(List<SeiDependency>? left, List<SeiDependency>? right) =>
        (left ?? []).Count == (right ?? []).Count
        && (left ?? [])
            .Zip(right ?? [])
            .All(pair =>
                string.Equals(pair.First.Name, pair.Second.Name, StringComparison.Ordinal)
                && VersionIdentity.RangeEquivalent(
                    pair.First.Version,
                    pair.Second.Version
                )
            );

    private bool ValidateRelations(
        string owner,
        ResolvedSei resolved,
        List<SeiDependency>? relations,
        bool requirePresent,
        string label
    )
    {
        foreach (var relation in relations ?? [])
        {
            if (!_assigned.TryGetValue(relation.Name, out var target))
            {
                if (!requirePresent)
                {
                    continue;
                }

                _lastConflict = Fail(
                    $"{label} '{relation.Name}' required by {owner} {resolved.Version} is not in the resolved graph; add it explicitly or through a dependency"
                );
                _lastConflictUnsolvable = true;
                return false;
            }

            // A placeholder's version is invented, so its range is not judged
            // against it — but it is still a known requirement on that name,
            // and it may contradict one recorded elsewhere.
            var range = ParseRange(relation.Version, relation.Name);
            if (Uncertain(relation.Name))
            {
                var ranges = Constraints(relation.Name);
                ranges.Add(range);
                if (Contradicts(relation.Name))
                {
                    _lastConflict = Fail(
                        $"version ranges for {relation.Name} contradict each other "
                            + $"({string.Join(", ", ranges.Distinct())})"
                    );
                    _lastConflictUnsolvable = true;
                    return false;
                }

                continue;
            }

            if (!range.Satisfies(target.ParsedVersion))
            {
                _lastConflict = Fail(
                    $"{label} '{relation.Name}' for {owner} {resolved.Version} is {target.Version}, which does not satisfy {relation.Version ?? "*"}"
                );
                _lastConflictUnsolvable = true;
                return false;
            }
        }

        return true;
    }

    private bool ValidateConflicts(
        string owner,
        ResolvedSei resolved,
        List<SeiDependency>? conflicts,
        string label
    )
    {
        foreach (var conflict in conflicts ?? [])
        {
            var range = ParseRange(conflict.Version, conflict.Name);
            if (!_assigned.TryGetValue(conflict.Name, out var target))
            {
                continue;
            }

            if (Uncertain(conflict.Name))
            {
                // The placeholder may well collide with this; record what is
                // ruled out so a branch whose own ranges cover the whole
                // exclusion is dropped now instead of at its leaf.
                var excluded = _unknownExcluded.TryGetValue(conflict.Name, out var list)
                    ? list
                    : _unknownExcluded[conflict.Name] = [];
                excluded.Add(range);
                if (Contradicts(conflict.Name))
                {
                    _lastConflict = Fail(
                        $"{label}: {conflict.Name} cannot satisfy both its ranges and the conflict from {owner} {resolved.Version}"
                    );
                    _lastConflictUnsolvable = true;
                    return false;
                }

                continue;
            }

            if (range.Satisfies(target.ParsedVersion))
            {
                _lastConflict = Fail(
                    $"{label}: {owner} {resolved.Version} cannot coexist with {conflict.Name} {target.Version}"
                );
                _lastConflictUnsolvable = true;
                return false;
            }
        }

        return true;
    }

    private bool HintAllows(string name, NuGetVersion version) =>
        _prereleaseHints.TryGetValue(name, out var ranges)
        && ranges.Any(range => range.Satisfies(version));

    internal static bool RangeAllowsPrerelease(VersionRange range) =>
        range.MinVersion?.IsPrerelease == true
        || range.MaxVersion?.IsPrerelease == true
        || range.Float is { IncludePrerelease: true };

    private static VersionRange ParseRange(string? text, string sei)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Trim() == "*")
        {
            return VersionRange.All;
        }

        if (!VersionRange.TryParse(text, out var range))
        {
            throw Fail($"invalid version range '{text}' for {sei}");
        }

        return range;
    }

    private static SeikoException Conflict(string name, string sourceId, List<Requirement> pending)
    {
        var parts = pending
            .Where(requirement => string.Equals(requirement.Name, name, StringComparison.Ordinal))
            .Select(requirement =>
                $"{requirement.Range} (required by {Describe(requirement.From)})"
            )
            .Distinct(StringComparer.Ordinal);
        return new SeikoException(
            $"version conflict for {name} in source '{sourceId}': no version satisfies {string.Join(", ", parts)}",
            "resolve"
        )
        {
            Hint = "relax the version range, or add a source that carries a satisfying version",
            HintKey = "hint.resolve",
        };
    }

    private static string Describe(string? from) => from is null ? "direct" : from;

    private static SeikoException Fail(string message) => new(message, "resolve");

    private static void AddSkipped(
        SortedDictionary<string, SortedSet<string>> target,
        string name,
        string version
    )
    {
        if (!target.TryGetValue(name, out var versions))
        {
            versions = new SortedSet<string>(StringComparer.Ordinal);
            target[name] = versions;
        }

        versions.Add(version);
    }

    private static string AdvisoryLabel(SeiVersionEntry entry, string version) =>
        string.IsNullOrWhiteSpace(entry.Advisory?.Url)
            ? version
            : $"{version} ({entry.Advisory.Url})";

    // One budget for the whole operation: the main search and every probe
    // share it, so a wide set of alternatives cannot multiply the cap.
    private sealed class SearchBudget(ResolutionBudget? global)
    {
        private readonly ResolutionBudget? _global = global;
        public bool Exhausted { get; private set; }

        public bool DepthSpent { get; set; }

        // Shared by every search of one operation, so only the public entry
        // resets it.
        public void Reset()
        {
            Exhausted = false;
            DepthSpent = false;
            _used = 0;
        }

        public bool TryConsume()
        {
            if (Exhausted)
            {
                return false;
            }

            if (_global is not null)
            {
                try
                {
                    _global.TryConsumeSearch();
                }
                catch
                {
                    // Mark the platform budget spent before letting the
                    // operation-level failure leave: retry paths must not
                    // mistake an exhausted global budget for a search answer.
                    Exhausted = true;
                    throw;
                }
            }

            if (++_used <= MaxTotalAssignments)
            {
                return true;
            }

            Exhausted = true;
            return false;
        }

        private long _used;
    }

    private sealed record ForcedPick(
        NuGetVersion Version,
        SeiVersionEntry Entry,
        ArtifactEntry Artifact,
        int? Group
    );

    // One (entry, artifact, group) resolution unit. Group is the position in
    // the artifact's DependencyGroups, or null when it declares none. The
    // four lists are the artifact's common relations merged with the group's.
    private sealed record ArtifactCandidate(
        SeiVersionEntry Entry,
        ArtifactEntry Artifact,
        int? Group,
        List<SeiDependency> Dependencies,
        List<SeiDependency> Prerequisites,
        List<SeiDependency> OptionalPeers,
        List<SeiDependency> Conflicts
    );

    private sealed record Requirement(string Name, VersionRange Range, string? From);
}
