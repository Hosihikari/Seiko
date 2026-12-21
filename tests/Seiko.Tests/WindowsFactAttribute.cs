using Xunit;

namespace Seiko.Tests;

internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "requires Windows file replacement semantics";
        }
    }
}
