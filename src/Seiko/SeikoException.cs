namespace Seiko;

public sealed class SeikoException : Exception
{
    public string? Code { get; }

    // An actionable next step, shown after the message. It never changes the
    // exit code and never repairs anything by itself. HintKey is the
    // localisable form; Hint stays the English JSON text.
    public string? Hint { get; init; }

    public string? HintKey { get; init; }

    // Set when Message was already redacted at the throw site, so a display
    // boundary such as the MCP tool result must not run it through redaction
    // a second time.
    public bool MessageRedacted { get; init; }

    // Set when the HTTP request retry loop already spent its attempts, so an
    // enclosing download retry does not multiply them into a second 4x burst.
    internal bool RequestRetriesExhausted { get; init; }

    public SeikoException(string message)
        : base(message) { }

    public SeikoException(string message, Exception inner)
        : base(message, inner) { }

    public SeikoException(string message, string code)
        : base(message)
    {
        Code = code;
    }

    public SeikoException(string message, string code, Exception inner)
        : base(message, inner)
    {
        Code = code;
    }
}
