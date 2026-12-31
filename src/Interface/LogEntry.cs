using System.Globalization;

namespace NotiRelay;

/// <summary>One line of the activity log. As text (Copy, debug log) it reads "[12:34:56] message".</summary>
public sealed record LogEntry(DateTime At, string Message)
{
    public string Time => At.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    public override string ToString() => $"[{Time}] {Message}";
}
