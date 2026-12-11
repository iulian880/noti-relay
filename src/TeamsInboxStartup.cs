using System.IO;

namespace NotiRelay;

internal sealed record TeamsInboxStartupResult(
    IReadOnlyList<(string FileName, TeamsInboxMessage Message, DateTimeOffset FileTimeUtc)> RecentMessages,
    int RemovedFiles,
    int UnavailableFiles);

internal static class TeamsInboxStartup
{
    public static TeamsInboxStartupResult Scan(
        string inboxPath,
        DateTimeOffset launchTime,
        bool collectRecentMessages,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DateTimeOffset cutoff = launchTime - TimeSpan.FromHours(48);
        var recentMessages = new List<(string, TeamsInboxMessage, DateTimeOffset)>();
        int removedFiles = 0;
        int unavailableFiles = 0;

        foreach (string path in Directory.EnumerateFiles(inboxPath, "*.json", SearchOption.TopDirectoryOnly))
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
