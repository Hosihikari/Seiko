using System.Collections.Immutable;

namespace Seiko.LockV3;

// Backing storage for public lock collections. Copies caller-supplied lists
// into a persistent immutable array so neither a later change to the caller's
// collection nor a cast of the exposed IReadOnlyList can alter the document.
internal static class LockCollections
{
    public static IReadOnlyList<T> Empty<T>() => EmptyList<T>.Value;

    public static IReadOnlyList<T> Freeze<T>(IReadOnlyList<T>? values)
    {
        if (values is null)
        {
            return null!;
        }

        if (values is ImmutableArray<T>)
        {
            return values;
        }

        if (values.Count == 0)
        {
            return Empty<T>();
        }

        return ImmutableArray.CreateRange(values);
    }

    public static IReadOnlyList<T> FreezeRange<T>(IEnumerable<T> values) =>
        ImmutableArray.CreateRange(values);

    private static class EmptyList<T>
    {
        public static readonly IReadOnlyList<T> Value = ImmutableArray<T>.Empty;
    }
}
