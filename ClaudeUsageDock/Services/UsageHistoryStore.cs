using System.Globalization;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace ClaudeUsageDock.Services;

/// <summary>One logged sample: when it was taken and how much of each window remained.</summary>
public sealed record UsagePoint(DateTimeOffset Timestamp, double? SessionRemainingPercent, double WeeklyRemainingPercent);

/// <summary>
/// Rolling local log of usage snapshots (CSV: unix-ms,session%,weekly%). Backs the
/// burn-rate estimate and the weekly trend graph. Data never leaves the machine.
/// </summary>
public sealed class UsageHistoryStore
{
    private static readonly TimeSpan MinSampleSpacing = TimeSpan.FromMinutes(4);
    // Longer than the weekly heatmap needs: keeps history accumulating for a
    // future multi-week view (see TODO "Longer history window") at trivial cost.
    private static readonly TimeSpan RetentionWindow = TimeSpan.FromDays(36);
    private const long PruneThresholdBytes = 1024 * 1024;

    private readonly object _gate = new();
    private readonly string _filePath;
    private DateTimeOffset _lastAppend = DateTimeOffset.MinValue;

    /// <param name="fileSuffix">
    /// Distinguishes one profile's history from another's on disk. Null/empty keeps
    /// the original single-profile filename so existing history isn't orphaned.
    /// </param>
    public UsageHistoryStore(string? fileSuffix = null)
    {
        var directory = Utilities.BaseSettingsPath("ClaudeUsageDock");
        Directory.CreateDirectory(directory);
        var fileName = string.IsNullOrEmpty(fileSuffix) ? "usage-history.csv" : $"usage-history-{fileSuffix}.csv";
        _filePath = Path.Combine(directory, fileName);
    }

    /// <summary>
    /// Appends a snapshot, rate-limited to one line per <see cref="MinSampleSpacing"/>
    /// so fast dock refresh intervals don't bloat the log. Append failures are
    /// logged and dropped — history is best-effort, never load-bearing.
    /// </summary>
    public void Record(ClaudeUsageSnapshot snapshot)
    {
        lock (_gate)
        {
            if (snapshot.RetrievedAt - _lastAppend < MinSampleSpacing)
            {
                return;
            }

            try
            {
                // The session column is left empty on plans without a 5-hour window,
                // so the burn estimate never sees a made-up session value.
                var line = string.Create(CultureInfo.InvariantCulture,
                    $"{snapshot.RetrievedAt.ToUnixTimeMilliseconds()},{snapshot.SessionRemainingPercent?.ToString("F1", CultureInfo.InvariantCulture)},{snapshot.WeeklyRemainingPercent:F1}");
                File.AppendAllText(_filePath, line + Environment.NewLine);
                _lastAppend = snapshot.RetrievedAt;

                if (new FileInfo(_filePath).Length > PruneThresholdBytes)
                {
                    Prune();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Also covers Prune (invoked inside this try). History is best-effort;
                // a read-only or ACL-denied file must never escape into the refresh path.
                DebugLogger.Log($"Could not append usage history: {ex.Message}");
            }
        }
    }

    /// <summary>Returns points within the given window, oldest first.</summary>
    public IReadOnlyList<UsagePoint> Load(TimeSpan window)
    {
        var cutoff = DateTimeOffset.UtcNow - window;
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_filePath))
                {
                    return [];
                }

                return File.ReadAllLines(_filePath)
                    .Select(ParseLine)
                    .OfType<UsagePoint>()
                    .Where(p => p.Timestamp >= cutoff)
                    .OrderBy(p => p.Timestamp)
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DebugLogger.Log($"Could not read usage history: {ex.Message}");
                return [];
            }
        }
    }

    /// <summary>
    /// Parses one CSV line; null for anything malformed (bad lines are simply skipped).
    /// An empty session column is valid and means the plan had no 5-hour window.
    /// </summary>
    private static UsagePoint? ParseLine(string line)
    {
        var parts = line.Split(',');
        if (parts.Length != 3 ||
            !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixMs) ||
            !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var weekly))
        {
            return null;
        }

        double? session = null;
        if (parts[1].Length > 0)
        {
            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedSession))
            {
                return null;
            }

            session = parsedSession;
        }

        return new UsagePoint(DateTimeOffset.FromUnixTimeMilliseconds(unixMs), session, weekly);
    }

    /// <summary>
    /// Drops lines older than the retention window, writing to a temp file first
    /// so a crash mid-prune can't destroy the log.
    /// </summary>
    private void Prune()
    {
        var cutoff = DateTimeOffset.UtcNow - RetentionWindow;
        var kept = File.ReadAllLines(_filePath)
            .Where(line => ParseLine(line) is { } point && point.Timestamp >= cutoff)
            .ToArray();

        var tempPath = _filePath + ".tmp";
        File.WriteAllLines(tempPath, kept);
        File.Move(tempPath, _filePath, overwrite: true);
    }
}
