using System.Text;
using V3 = Seiko.LockV3;

namespace Seiko;

public sealed partial class SeikoClient
{
    public WhyResult WhyForPlatform(string root, string name, string? rid = null)
    {
        root = Path.GetFullPath(root);
        var lockFile = ReadLockV3(root)
            ?? throw new SeikoException("no lock; run `sk sync`", "lock");
        var platformRid = NormalizeQueryRid(rid ?? QueryRid(root));
        var snapshot = PlatformViews.ReadInstalledSnapshot(root);
        var context = PlatformViews.SingleContext(lockFile, platformRid, snapshot.Rid);
        if (PlatformViews.IsOutsideTarget(lockFile, platformRid))
        {
            return new WhyResult(
                context,
                name,
                [],
                [
                    new QueryDiagnostic(
                        "platform-uncovered",
                        $"platform '{platformRid}' is outside lock target (target.rids: {string.Join(", ", lockFile.Target!.Rids)})"
                    ),
                ]
            );
        }

        var slice = lockFile.Slice(V3.ResolutionTarget.Concrete(platformRid));
        if (!slice.Supported)
        {
            return new WhyResult(
                context,
                name,
                [],
                [
                    new QueryDiagnostic(
                        "platform-unsupported",
                        $"the lock has no solution for platform '{platformRid}'"
                    ),
                ]
            );
        }

        var byName = slice.Packages.ToDictionary(package => package.Name, StringComparer.Ordinal);
        if (!byName.ContainsKey(name))
        {
            throw new SeikoException($"sei '{name}' is not in the lock", "resolve");
        }

        var chains = WhyChains(lockFile, slice, name);
        if (chains.Count == 0)
        {
            throw new SeikoException($"no dependency path to {name}", "resolve");
        }

        return new WhyResult(context, name, chains, []);
    }

    public WhyAllResult WhyAllPlatforms(string root, string name)
    {
        root = Path.GetFullPath(root);
        var lockFile = ReadLockV3(root)
            ?? throw new SeikoException("no lock; run `sk sync`", "lock");
        var classes = PlatformViews.Classes(lockFile);
        var anyPresent = false;
        var targets = new List<WhyTarget>();
        var other = new WhyOther([]);
        foreach (var platform in classes)
        {
            List<List<WhyLink>> chains = [];
            if (
                platform.Supported
                && platform.Slice.Packages.Any(package =>
                    string.Equals(package.Name, name, StringComparison.Ordinal)
                )
            )
            {
                anyPresent = true;
                chains = WhyChains(lockFile, platform.Slice, name);
            }

            if (platform.Target.IsOther)
            {
                other = new WhyOther(chains);
            }
            else
            {
                targets.Add(new WhyTarget(platform.Label, chains));
            }
        }

        if (!anyPresent)
        {
            throw new SeikoException($"sei '{name}' is not in the lock", "resolve");
        }

        return new WhyAllResult(PlatformViews.AllContext(lockFile), name, targets, other, []);
    }

    public TreeResult TreeQuery(string root, string? rid = null)
    {
        root = Path.GetFullPath(root);
        var lockFile = ReadLockV3(root)
            ?? throw new SeikoException("no lock; run `sk sync`", "lock");
        var platformRid = NormalizeQueryRid(rid ?? QueryRid(root));
        var snapshot = PlatformViews.ReadInstalledSnapshot(root);
        var context = PlatformViews.SingleContext(lockFile, platformRid, snapshot.Rid);
        var diagnostics = new List<QueryDiagnostic>();
        if (PlatformViews.IsOutsideTarget(lockFile, platformRid))
        {
            diagnostics.Add(
                new QueryDiagnostic(
                    "platform-uncovered",
                    $"platform '{platformRid}' is outside lock target (target.rids: {string.Join(", ", lockFile.Target!.Rids)})"
                )
            );
            return new TreeResult(context, [], diagnostics);
        }

        var slice = lockFile.Slice(V3.ResolutionTarget.Concrete(platformRid));
        if (!slice.Supported)
        {
            diagnostics.Add(
                new QueryDiagnostic(
                    "platform-unsupported",
                    $"the lock has no solution for platform '{platformRid}'"
                )
            );
            return new TreeResult(context, [], diagnostics);
        }

        return new TreeResult(context, TreeForest(lockFile, slice), diagnostics);
    }

    public TreeAllResult TreeAllPlatforms(string root)
    {
        root = Path.GetFullPath(root);
        var lockFile = ReadLockV3(root)
            ?? throw new SeikoException("no lock; run `sk sync`", "lock");
        var targets = new List<TreeTarget>();
        var other = new TreeOther([]);
        foreach (var platform in PlatformViews.Classes(lockFile))
        {
            var forest = platform.Supported ? TreeForest(lockFile, platform.Slice) : [];
            if (platform.Target.IsOther)
            {
                other = new TreeOther(forest);
            }
            else
            {
                targets.Add(new TreeTarget(platform.Label, forest));
            }
        }

        return new TreeAllResult(PlatformViews.AllContext(lockFile), targets, other, []);
    }

    private static List<List<WhyLink>> WhyChains(
        V3.SeikoLock lockFile,
        V3.LockSlice slice,
        string name
    )
    {
        var byName = slice.Packages.ToDictionary(package => package.Name, StringComparer.Ordinal);
        var directNames = new HashSet<string>(lockFile.Direct ?? [], StringComparer.Ordinal);
        var chains = new List<List<WhyLink>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (
            var direct in slice
                .Packages.Where(package => directNames.Contains(package.Name))
                .OrderBy(package => package.Name, StringComparer.Ordinal)
        )
        {
            var path = new List<WhyLink>();
            var pending = new Stack<SliceWhyFrame>();
            pending.Push(new SliceWhyFrame(direct.Name, "direct"));
            while (pending.Count > 0)
            {
                var frame = pending.Peek();
                if (!frame.Entered)
                {
                    frame.Entered = true;
                    if (
                        path.Any(link =>
                            string.Equals(link.Name, frame.Name, StringComparison.Ordinal)
                        )
                    )
                    {
                        pending.Pop();
                        continue;
                    }

                    path.Add(new WhyLink(frame.Name, frame.Kind));
                    if (string.Equals(frame.Name, name, StringComparison.Ordinal))
                    {
                        var key = string.Join(
                            "\0",
                            path.Select(link => $"{link.Kind}:{link.Name}")
                        );
                        if (seen.Add(key))
                        {
                            chains.Add(path.ToList());
                        }

                        path.RemoveAt(path.Count - 1);
                        pending.Pop();
                        continue;
                    }

                    if (!byName.TryGetValue(frame.Name, out var package))
                    {
                        path.RemoveAt(path.Count - 1);
                        pending.Pop();
                        continue;
                    }

                    frame.Edges = SliceEdges(package);
                }

                if (frame.Edges is not null && frame.Index < frame.Edges.Count)
                {
                    var (dependency, kind) = frame.Edges[frame.Index++];
                    pending.Push(new SliceWhyFrame(dependency.Name, kind));
                    continue;
                }

                path.RemoveAt(path.Count - 1);
                pending.Pop();
            }
        }

        return chains;
    }

    private static List<TreeNode> TreeForest(V3.SeikoLock lockFile, V3.LockSlice slice)
    {
        var byName = slice.Packages.ToDictionary(package => package.Name, StringComparer.Ordinal);
        var directNames = new HashSet<string>(lockFile.Direct ?? [], StringComparer.Ordinal);
        var forest = new List<TreeNode>();
        foreach (
            var direct in slice
                .Packages.Where(package => directNames.Contains(package.Name))
                .OrderBy(package => package.Name, StringComparer.Ordinal)
        )
        {
            var path = new HashSet<string>(StringComparer.Ordinal) { direct.Name };
            forest.Add(BuildTreeNode(direct, "direct", byName, path));
        }

        return forest;
    }

    private static TreeNode BuildTreeNode(
        V3.LockSlicePackage package,
        string kind,
        IReadOnlyDictionary<string, V3.LockSlicePackage> byName,
        HashSet<string> path
    )
    {
        var children = new List<TreeNode>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (edge, edgeKind) in SliceEdges(package))
        {
            if (!byName.TryGetValue(edge.Name, out var child) || path.Contains(edge.Name))
            {
                continue;
            }

            if (!seen.Add(edgeKind + "\0" + edge.Name))
            {
                continue;
            }

            path.Add(edge.Name);
            children.Add(BuildTreeNode(child, edgeKind, byName, path));
            path.Remove(edge.Name);
        }

        return new TreeNode(package.Name, package.Version, package.Source, kind, children);
    }

    private sealed class SliceWhyFrame
    {
        public SliceWhyFrame(string name, string kind)
        {
            Name = name;
            Kind = kind;
        }

        public string Name { get; }
        public string Kind { get; }
        public List<(SeiDependency Edge, string Kind)>? Edges { get; set; }
        public int Index { get; set; }
        public bool Entered { get; set; }
    }

    // Dependencies first (they are the only kind that adds a target), then the
    // kinds that merely constrain an already present one.
    private static List<(SeiDependency Edge, string Kind)> SliceEdges(
        V3.LockSlicePackage package
    ) =>
        package
            .Package.Dependencies.Select(edge => (edge, "dependency"))
            .Concat(
                package.Artifact.Dependencies.Select(edge => (edge, "artifact dependency"))
            )
            .Concat(package.Package.Prerequisites.Select(edge => (edge, "prerequisite")))
            .Concat(
                package.Artifact.Prerequisites.Select(edge => (edge, "artifact prerequisite"))
            )
            .Concat(package.Package.OptionalPeers.Select(edge => (edge, "optional peer")))
            .Concat(
                package
                    .Artifact.OptionalPeers.Select(edge => (edge, "artifact optional peer"))
            )
            .ToList();
}

internal static class GraphKeys
{
    public static string Why(IReadOnlyList<List<WhyLink>> chains)
    {
        var builder = new StringBuilder();
        foreach (var chain in chains)
        {
            builder.Append('[');
            foreach (var link in chain)
            {
                builder.Append(link.Kind).Append(':').Append(link.Name).Append(';');
            }

            builder.Append(']');
        }

        return builder.ToString();
    }

    public static string Tree(IReadOnlyList<TreeNode> nodes)
    {
        var builder = new StringBuilder();
        AppendTree(builder, nodes);
        return builder.ToString();
    }

    private static void AppendTree(StringBuilder builder, IReadOnlyList<TreeNode> nodes)
    {
        foreach (var node in nodes)
        {
            builder
                .Append('(')
                .Append(node.Kind)
                .Append(':')
                .Append(node.Name)
                .Append('@')
                .Append(node.Version)
                .Append('<')
                .Append(node.Source)
                .Append('>');
            AppendTree(builder, node.Children);
            builder.Append(')');
        }
    }
}
