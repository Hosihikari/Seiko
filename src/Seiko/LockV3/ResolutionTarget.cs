namespace Seiko.LockV3;

// A resolution target is either one concrete RID or the synthetic `Other`
// class covering every concrete platform not individually represented in a
// lock's coverage. Only concrete targets may be deployed.
public readonly record struct ResolutionTarget
{
    public bool IsOther { get; }
    public string? Rid { get; }

    private ResolutionTarget(bool isOther, string? rid)
    {
        IsOther = isOther;
        Rid = rid;
    }

    public static ResolutionTarget Other => new(true, null);

    public static ResolutionTarget Concrete(string rid)
    {
        return new(false, LockText.NormalizeConcreteRid(rid, "resolution target"));
    }

    public override string ToString() => IsOther ? "Other" : Rid!;
}
