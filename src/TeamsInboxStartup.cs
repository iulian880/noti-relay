using System.IO;

namespace NotiRelay;

internal sealed record TeamsInboxStartupResult(
    IReadOnlyList<(string FileName, TeamsInboxMessage Message, DateTimeOffset FileTimeUtc)> RecentMessages,
    int RemovedFiles,
    int UnavailableFiles);

internal static class TeamsInboxStartup
{
    /// <summary>Message files stay in the inbox this long.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromHours(48);

    /// <param name="paths">The files to look at; all message files in the inbox when null.</param>
    public static TeamsInboxStartupResult Scan(
        string inboxPath,
        DateTimeOffset launchTime,
        bool collectRecentMessages,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? paths = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DateTimeOffset cutoff = launchTime - KeepFor;
        var recentMessages = new List<(string, TeamsInboxMessage, DateTimeOffset)>();
        int removedFiles = 0;
        int unavailableFiles = 0;

        foreach (string path in paths ??
                     Directory.EnumerateFiles(inboxPath, "*.json", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.LinkTarget is not null)
                    continue;

                DateTimeOffset detectedAtUtc = DateTimeOffset.UtcNow;
                long length = info.Length;
                DateTimeOffset fileTime = new(info.LastWriteTimeUtc);
                TeamsMessageParser.TryParse(
                    File.ReadAllText(path), out TeamsInboxMessage? message, out _, out TeamsInboxMessage? ignored);
                TeamsInboxMessage? recognized = message ?? ignored;
                if (recognized is null)
                    continue;

                if ((recognized.CreatedAt ?? fileTime) < cutoff)
                {
                    // A recent OneDrive sync can replace the file while it is being read.
                    var current = new FileInfo(path);
                    if (!current.Exists)
                        continue;

                    if (current.Length != length || current.LastWriteTimeUtc != fileTime.UtcDateTime ||
                        current.LinkTarget is not null)
                    {
                        unavailableFiles++;
                        continue;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    File.Delete(path);
                    removedFiles++;
                    continue;
                }

                if (collectRecentMessages && message is not null)
                    recentMessages.Add((info.Name, message with { DetectedAtUtc = detectedAtUtc }, fileTime));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unavailableFiles++;
            }
        }

        return new TeamsInboxStartupResult(recentMessages, removedFiles, unavailableFiles);
    }
}
