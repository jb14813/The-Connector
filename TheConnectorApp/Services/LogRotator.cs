using System.Globalization;

namespace TheConnectorApp.Services;

/// <summary>
/// Shared rotation engine for NetLogWriter. Triggers a roll on either:
///   1. Size: the hot file's length exceeds maxSize bytes, or
///   2. Date: the first write of a new local day rolls the prior day's file.
///
/// Backup naming: "name.log.2026-04-23" (first roll of that day).
/// If a same-day second roll is needed (size triggered before midnight),
/// ".1", ".2", ... is appended: "name.log.2026-04-23.1".
///
/// Retention prunes oldest backups when the count exceeds maxBackups. Hot
/// file is never pruned.
/// </summary>
internal static class LogRotator
{
    /// <summary>
    /// If rotation is needed, roll the hot file to a dated backup, prune
    /// old backups, and return true. Otherwise return false.
    /// </summary>
    /// <param name="logPath">Path to the hot log file (e.g. network_traffic.log).</param>
    /// <param name="maxSizeBytes">Size trigger in bytes (e.g. 10 MB).</param>
    /// <param name="maxBackups">Retention cap (keep N most-recent backups).</param>
    /// <param name="lastWriteDate">Last-known local date a record was written.
    /// If today is later, date trigger fires. Pass DateTime.MinValue on startup.</param>
    /// <param name="nowLocal">Injectable "now" for testability. Defaults to DateTime.Now.</param>
    /// <returns>true if a rotation occurred.</returns>
    public static bool CheckAndRoll(
        string logPath,
        long maxSizeBytes,
        int maxBackups,
        DateTime lastWriteDate,
        DateTime? nowLocal = null)
    {
        var now = nowLocal ?? DateTime.Now;
        if (!File.Exists(logPath))
        {
            // Hot file doesn't exist yet — nothing to rotate. The writer will
            // create it on the next write.
            return false;
        }

        bool sizeExceeded;
        try
        {
            var info = new FileInfo(logPath);
            sizeExceeded = info.Length > maxSizeBytes;
        }
        catch
        {
            // If we can't stat the file, don't rotate — the writer will retry.
            return false;
        }

        bool dateRollover = lastWriteDate != DateTime.MinValue && lastWriteDate.Date < now.Date;

        if (!sizeExceeded && !dateRollover) return false;

        // Date-triggered rolls are tagged with YESTERDAY's date (the last day
        // that content was written). Size-triggered rolls use today. If both
        // fire at once, prefer the yesterday tag — a size breach the moment
        // we open a new day is still the prior day's content.
        var rollDate = dateRollover ? lastWriteDate.Date : now.Date;
        var backupPath = MakeBackupPath(logPath, rollDate);

        try
        {
            File.Move(logPath, backupPath);
        }
        catch
        {
            // Best effort. If the rename fails (e.g. antivirus lock) the writer
            // keeps writing to the hot file until the next check.
            return false;
        }

        PruneBackups(logPath, maxBackups);
        return true;
    }

    /// <summary>
    /// Prune backup files beyond the retention cap. "Oldest" is determined
    /// by LastWriteTime, which matches the dated rename order.
    /// </summary>
    public static void PruneBackups(string logPath, int maxBackups)
    {
        if (maxBackups <= 0) return;

        try
        {
            var dir = Path.GetDirectoryName(logPath);
            var nameBase = Path.GetFileName(logPath);
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(nameBase) || !Directory.Exists(dir))
                return;

            var fullLogPath = Path.GetFullPath(logPath);
            var backups = Directory.EnumerateFiles(dir, nameBase + ".*")
                .Select(p => new FileInfo(p))
                // Windows wildcard matching treats "name.log.*" as matching
                // the extensionless hot file "name.log" too. Never let the
                // retention pass count or delete the active log.
                .Where(f => !string.Equals(f.FullName, fullLogPath, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();

            for (int i = maxBackups; i < backups.Count; i++)
            {
                try { backups[i].Delete(); }
                catch { /* best effort — locked or missing is acceptable */ }
            }
        }
        catch
        {
            // Pruning is best-effort; a failure here shouldn't block the write.
        }
    }

    private static string MakeBackupPath(string logPath, DateTime rollDate)
    {
        var baseName = logPath + "." + rollDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (!File.Exists(baseName)) return baseName;

        // Same-day collision — append .1, .2, ... until free.
        for (int n = 1; n < 1000; n++)
        {
            var candidate = baseName + "." + n.ToString();
            if (!File.Exists(candidate)) return candidate;
        }
        // Extremely unlikely 1000 same-day rolls — fall back to millisecond tag.
        return baseName + "." + DateTime.Now.ToString("HHmmssfff");
    }
}
