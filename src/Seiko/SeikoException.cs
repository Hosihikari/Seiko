namespace Seiko;

public sealed class SeikoException : Exception
{
    public string? Code { get; }

    // An actionable next step, shown after the message. It never changes the
    // exit code and never repairs anything by itself. HintKey is the
    // localisable form; Hint stays the English JSON text.
    public string? Hint { get; init; }

    public string? HintKey { get; init; }

    // The unredacted text supplied at the throw site. Wrapping code composes
    // this instead of Message so every display boundary sees raw fragments
    // and redacts each address exactly once.
    internal string RawMessage { get; }

    // Set when the HTTP request retry loop already spent its attempts, so an
    // enclosing download retry does not multiply them into a second 4x burst.
    internal bool RequestRetriesExhausted { get; init; }

    public SeikoException(string message)
        : this(message, Urls.RedactValue(message), null, null) { }

    public SeikoException(string message, Exception inner)
        : this(message, Urls.RedactValue(message), null, inner) { }

    public SeikoException(string message, string code)
        : this(message, Urls.RedactValue(message), code, null) { }

    public SeikoException(string message, string code, Exception inner)
        : this(message, Urls.RedactValue(message), code, inner) { }

    private SeikoException(
        string rawMessage,
        string displayMessage,
        string? code,
        Exception? inner
    )
        : base(displayMessage, inner)
    {
        RawMessage = rawMessage;
        Code = code;
    }

    // Some throw sites already have a single-pass display value built from
    // structured data (for example a local path or URI field). Keep that
    // display while retaining the raw message for any outer wrapper.
    internal static SeikoException FromParts(
        string rawMessage,
        string displayMessage,
        string? code = null,
        Exception? inner = null,
        string? hint = null,
        string? hintKey = null,
        bool requestRetriesExhausted = false
    ) =>
        new(rawMessage, displayMessage, code, inner)
        {
            Hint = hint,
            HintKey = hintKey,
            RequestRetriesExhausted = requestRetriesExhausted,
        };

    internal static string RawMessageOf(Exception exception) =>
        exception is SeikoException seiko ? seiko.RawMessage : exception.Message;

    internal static string DisplayMessage(Exception exception) =>
        exception is SeikoException seiko ? seiko.Message : Urls.RedactValue(exception.Message);
}
