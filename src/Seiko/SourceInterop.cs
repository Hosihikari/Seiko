namespace Seiko;

// Multi-platform resolution wraps sources for a shared metadata snapshot, so
// downstream code that needs the concrete backend must unwrap first.
internal static class SourceInterop
{
    public static ISeiSource Unwrap(ISeiSource source)
    {
        while (source is ISourceWrapper wrapper)
        {
            source = wrapper.InnerSource;
        }

        return source;
    }

    public static bool IsOrigin(ISeiSource source) => Unwrap(source) is OriginSource;

    public static bool IsHttp(ISeiSource source)
    {
        var inner = Unwrap(source);
        return inner is HttpSource || inner is UnavailableSource { IsHttp: true };
    }

    public static bool IsLocal(ISeiSource source) => Unwrap(source) is LocalSource;
}
