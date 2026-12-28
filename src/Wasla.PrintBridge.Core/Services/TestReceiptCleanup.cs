using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Wasla.PrintBridge.Configuration;

namespace Wasla.PrintBridge.Services;

/// <summary>
/// Deletes the receipt files that test mode writes to <see cref="PrintBridgePaths.TestReceiptDirectory"/> once they are
/// <see cref="RetentionDays"/> days old (WAS-369): they hold what the receipt says about the customer. Runs at the
/// service's start and then once a day, whether test mode is on or not. Only files with the exact name test mode gives
/// them, directly in that folder, are touched: no other file, no subfolder and no link. It works beside printing and
/// never throws into it.
/// </summary>
internal sealed partial class TestReceiptCleanup(ILogger logger, TimeProvider? timeProvider = null)
{
    public const int RetentionDays = 30;

    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>The name of a job's test mode file; <see cref="FileNamePattern"/> accepts exactly these.</summary>
    public static string FileName(Guid jobId) => $"receipt-{jobId:N}.txt";

    /// <summary>Cleans now and then once every <see cref="Interval"/>, until <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                DeleteExpired(ct);
                await Task.Delay(Interval, _time, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void DeleteExpired(CancellationToken ct)
    {
        try
        {
            var folder = new DirectoryInfo(PrintBridgePaths.TestReceiptDirectory);
            if (!folder.Exists)
                return;

            if (IsLink(folder))
            {
                logger.LogWarning("The folder of the test mode receipt files is a link; nothing in it is deleted.");
                return;
            }

            var cutoff = _time.GetUtcNow().UtcDateTime.AddDays(-RetentionDays);
            var deleted = 0;
            foreach (var file in folder.EnumerateFiles())
            {
                if (ct.IsCancellationRequested)
                    break;

                if (!FileNamePattern().IsMatch(file.Name) || IsLink(file) || file.LastWriteTimeUtc > cutoff)
                    continue;

                try
                {
                    file.Delete();
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(
                        "A test mode receipt file older than {Days} days could not be deleted; it is tried again at the next cleanup. File={File}, Error={Error}",
                        RetentionDays,
                        file.Name,
                        ex.GetType().Name);
                }
            }

            if (deleted > 0)
                logger.LogInformation("Deleted {Count} test mode receipt files older than {Days} days.", deleted, RetentionDays);
        }
        catch (Exception ex)
        {
            // Nothing here may reach the service: the next cleanup tries again.
            logger.LogWarning("The test mode receipt files could not be checked. Error={Error}", ex.GetType().Name);
        }
    }

    private static bool IsLink(FileSystemInfo entry) => (entry.Attributes & FileAttributes.ReparsePoint) != 0;

    [GeneratedRegex(@"\Areceipt-[0-9a-f]{32}\.txt\z", RegexOptions.CultureInvariant)]
    private static partial Regex FileNamePattern();
}
