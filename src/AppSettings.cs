
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NotiRelay;

public sealed class AppSettings
{
    private static readonly string SettingsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NotiRelay");

    private static readonly string SettingsPath =
        Path.Combine(SettingsDirectory, "settings.json");

    private static readonly string CorruptBackupPath =
        Path.Combine(SettingsDirectory, "settings.corrupt.json");

    private static readonly JsonSerializerOptions SettingsJson = new() { WriteIndented = true };
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    public string ProtectedTopic { get; set; } = string.Empty;

    // Local synchronized OneDrive folder containing Teams JSON messages.
    public string TeamsInboxPath { get; set; } = string.Empty;

    // The Teams switch. On unless the user turned it off; settings written before 1.6.0 have
    // no value, and there a chosen folder always meant "on".
    public bool TeamsEnabled { get; set; } = true;

    // The Outlook switch, which is also the explicit consent for forwarding Windows (Outlook)
    // toasts. Persisted so it is given once by the user and never switched on by the app itself.
    public bool OutlookForwardingConfirmed { get; set; }

    // Last moment NotiRelay was known to be running. On the next launch, Outlook
    // toasts newer than this count as missed while the app was closed.
    public DateTimeOffset? LastActiveUtc { get; set; }

    // The debug log switch: kept on across restarts until the user turns it off.
    public bool DebugLoggingEnabled { get; set; }

    // Outlook calendar notifications: started by the user, remembered across restarts.
    public bool CalendarEnabled { get; set; }

    // Optional ntfy topic per notification category (DPAPI-protected, base64),
    // keyed by category name. A category without one uses the main topic.
    public Dictionary<string, string> ProtectedCategoryTopics { get; set; } = new();

    // Low-battery alerts: started by the user, remembered across restarts.
    public bool BatteryAlertsEnabled { get; set; }

    // Light, dark, or the same as Windows.
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ThemeChoice Theme { get; set; }

    /// <summary>Set when settings.json existed but could not be read.</summary>
    [JsonIgnore]
    public string? LoadWarning { get; private set; }

    [JsonIgnore]
    public bool HasStoredTopic => !string.IsNullOrWhiteSpace(ProtectedTopic);

    public static AppSettings Load()
    {
        if (!File.Exists(SettingsPath))
            return new AppSettings();

        try
        {
            return JsonSerializer.Deserialize<AppSettings>(
                       File.ReadAllText(SettingsPath))
                   ?? throw new JsonException("The settings file is empty.");
        }
        catch (Exception ex)
        {
            // Never lose the old file silently: keep a copy before it gets overwritten.
            string backupNote = TryBackupCorruptFile()
                ? " The unreadable file was kept as settings.corrupt.json."
                : string.Empty;

            return new AppSettings
            {
                LoadWarning =
                    $"Saved settings could not be read ({ex.GetType().Name})." +
                    backupNote +
                    " Enter your ntfy topic again."
            };
        }
    }

    private static bool TryBackupCorruptFile()
    {
        try
        {
            File.Copy(SettingsPath, CorruptBackupPath, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Encrypts and persists a new topic. All or nothing: if writing fails, the
    /// previously saved topic stays in effect and the exception is rethrown.
    /// </summary>
    public void SaveTopic(string topic)
    {
        string previous = ProtectedTopic;

        SetTopic(topic);

        try
        {
            Save();
        }
        catch
        {
            ProtectedTopic = previous;
            throw;
        }
    }

    private void SetTopic(string topic)
    {
        byte[] plain = Encoding.UTF8.GetBytes(topic);

        try
        {
            byte[] encrypted = ProtectedData.Protect(
                plain, null, DataProtectionScope.CurrentUser);

            ProtectedTopic = Convert.ToBase64String(encrypted);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>The category's own topic; false when none is set or it cannot be decrypted.</summary>
    public bool TryGetCategoryTopic(NotificationCategory category, out string topic)
    {
        topic = string.Empty;

        var topics = ProtectedCategoryTopics;
        if (topics is null ||
            !topics.TryGetValue(category.ToString(), out string? stored) ||
            string.IsNullOrWhiteSpace(stored))
        {
            return false;
        }

        try
        {
            topic = Unprotect(stored);
            return topic.Length > 0;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            topic = string.Empty;
            return false;
        }
    }

    public bool HasStoredCategoryTopic(NotificationCategory category) =>
        ProtectedCategoryTopics?.ContainsKey(category.ToString()) == true;

    public IReadOnlyDictionary<NotificationCategory, string> GetCategoryTopics()
    {
        var topics = new Dictionary<NotificationCategory, string>();

        foreach (NotificationCategory category in NotificationTopics.All)
        {
            if (TryGetCategoryTopic(category, out string topic))
                topics[category] = topic;
        }

        return topics;
    }

    /// <summary>Where notifications of this category go: its own topic, else the main one.</summary>
    public string GetTopicFor(NotificationCategory category) =>
        TryGetCategoryTopic(category, out string own) ? own : GetTopic();

    /// <summary>Saves a category's own topic (already validated); null or empty removes it.</summary>
    public void SaveCategoryTopic(NotificationCategory category, string? topic)
    {
        var previous = ProtectedCategoryTopics ?? new Dictionary<string, string>();
        var updated = new Dictionary<string, string>(previous);

        string key = category.ToString();

        if (string.IsNullOrWhiteSpace(topic))
            updated.Remove(key);
        else
            updated[key] = Protect(topic);

        // Watchers read the settings on background threads. Publish a new dictionary
        // instead of modifying one a watcher may already be reading.
        ProtectedCategoryTopics = updated;
        try
        {
            Save();
        }
        catch
        {
            ProtectedCategoryTopics = previous;
            throw;
        }
    }

    private static string Protect(string value)
    {
        byte[] plain = Encoding.UTF8.GetBytes(value);

        try
        {
            return Convert.ToBase64String(ProtectedData.Protect(
                plain, null, DataProtectionScope.CurrentUser));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static string Unprotect(string protectedValue)
    {
        byte[] plain = ProtectedData.Unprotect(
            Convert.FromBase64String(protectedValue), null, DataProtectionScope.CurrentUser);

        try
        {
            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public string GetTopic()
    {
        string stored = ProtectedTopic;
        if (string.IsNullOrWhiteSpace(stored))
            return string.Empty;

        byte[] encrypted = Convert.FromBase64String(stored);
        byte[] plain = ProtectedData.Unprotect(
            encrypted, null, DataProtectionScope.CurrentUser);

        try
        {
            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>
    /// False when no topic is stored or it cannot be decrypted for this Windows user
    /// (for example settings copied from another PC or account).
    /// </summary>
    public bool TryGetTopic(out string topic)
    {
        topic = string.Empty;

        if (!HasStoredTopic)
            return false;

        try
        {
            topic = GetTopic();
            return topic.Length > 0;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Writes to a temporary file first and then swaps it in, so a crash or power
    /// loss mid-write cannot leave a half-written settings.json behind.
    /// </summary>
    public void Save()
    {
        _saveGate.Wait();
        try
        {
            WriteSettingsFile(JsonSerializer.Serialize(this, SettingsJson));
        }
        finally
        {
            _saveGate.Release();
        }
    }

    internal async Task SaveAsync()
    {
        // Capture the settings on their owning thread, and serialize disk writes with Save().
        string json = JsonSerializer.Serialize(this, SettingsJson);
        await _saveGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Only the "last active" time changes here, so a power loss costs nothing: do not
            // force the disk to flush every time.
            await Task.Run(() => WriteSettingsFile(json, flushToDisk: false)).ConfigureAwait(false);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private static void WriteSettingsFile(string json, bool flushToDisk = true)
    {
        Directory.CreateDirectory(SettingsDirectory);

        string tempPath = SettingsPath + ".tmp";

        using (var stream = new FileStream(
                   tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
        {
            writer.Write(json);
            writer.Flush();
            stream.Flush(flushToDisk);
        }

        File.Move(tempPath, SettingsPath, overwrite: true);
    }
}
