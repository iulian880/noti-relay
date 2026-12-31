using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace NotiRelay;

/// <summary>
/// The Teams messages already handled, so none is sent twice. Saved encrypted after every
/// message, so it only keeps the last week: inbox files are removed after 48 hours anyway, and
/// a registry that grows forever makes every new message slower to process.
/// </summary>
internal sealed class ProcessedMessages
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(7);

    private readonly ProtectedFile _file;

    // Message key → when it was handled (Unix seconds).
    private Dictionary<string, long> _handled;
    private bool _unsaved;

    public ProcessedMessages(string directory, IByteProtection protection)
    {
        _file = new ProtectedFile(Path.Combine(directory, "teams-processed.dat"), protection);
        _handled = Load();
    }

    public string? RecoveryWarning { get; private set; }

    public ISet<string> Keys => _handled.Keys.ToHashSet(StringComparer.Ordinal);

    public bool Contains(string key) => _handled.ContainsKey(key);

    /// <summary>
    /// Records and saves. When the save fails the error is thrown, but the messages stay recorded:
    /// they are already in the delivery queue, and forgetting them would send them again.
    /// </summary>
    public void Add(IReadOnlyCollection<string> keys, DateTimeOffset now)
    {
        if (keys.All(_handled.ContainsKey))
            return;

        long oldest = (now - KeepFor).ToUnixTimeSeconds();
        var updated = new Dictionary<string, long>(StringComparer.Ordinal);

        foreach (var (key, when) in _handled)
        {
            if (when >= oldest)
                updated[key] = when;
        }

        foreach (string key in keys)
            updated[key] = now.ToUnixTimeSeconds();

        _handled = updated;
        _unsaved = true;
        Save();
    }

    /// <summary>Repeats a save that failed. False when it fails again.</summary>
    public bool TrySave()
    {
        try
        {
            if (_unsaved)
                Save();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            DebugTrace.Detail("The list of handled Teams messages could not be saved", ex);
            return false;
        }
    }

    private void Save()
    {
        _file.Write(JsonSerializer.SerializeToUtf8Bytes(_handled));
        _unsaved = false;
    }

    private Dictionary<string, long> Load()
    {
        if (!_file.Exists)
            return new(StringComparer.Ordinal);

        try
        {
            return _file.Read(Parse);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException or IOException)
        {
            try
            {
                RecoveryWarning =
                    "Teams processed-message registry was unreadable. " +
                    "Original preserved as " + _file.SetAside() + ".";
            }
            catch (Exception moveException)
            {
                RecoveryWarning =
                    "Teams processed-message registry recovery failed: " + moveException.Message;
            }

            return new(StringComparer.Ordinal);
        }
    }

    private static Dictionary<string, long> Parse(byte[] json)
    {
        // Up to 1.5.1 the file was a plain list without times: keep those for another week.
        if (json.AsSpan().TrimStart(" \r\n\t"u8) is [(byte)'[', ..])
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return (JsonSerializer.Deserialize<string[]>(json) ?? [])
                .Distinct(StringComparer.Ordinal)
                .ToDictionary(key => key, _ => now, StringComparer.Ordinal);
        }

        return new(
            JsonSerializer.Deserialize<Dictionary<string, long>>(json) ?? [],
            StringComparer.Ordinal);
    }
}
