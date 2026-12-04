using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace SqlServer.RemoteStreamBackup;

/// <summary>
/// Prunes old backup files in a directory while keeping striped multi-part backups
/// (<c>*_Part1of3.bak .. *_Part3of3.bak</c>) grouped atomically as a single backup set.
/// </summary>
public static class BackupRetentionCleaner
{
    private static readonly Regex StripeSuffixRegex =
        new(@"_Part\d+of\d+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string GetBackupSetKey(string filePath)
    {
        var nameWithoutExt = Path.GetFileNameWithoutExtension(filePath);
        return StripeSuffixRegex.Replace(nameWithoutExt, string.Empty);
    }

    /// <summary>
    /// Deletes older <c>.bak</c> backup sets beyond <paramref name="maxSetsToKeep"/> (ordered newest first)
    /// and returns the list of deleted file paths.
    /// </summary>
    public static IReadOnlyList<string> PruneOldBackupSets(string backupDirectory, int maxSetsToKeep)
    {
        if (maxSetsToKeep < 1)
            throw new ArgumentOutOfRangeException(nameof(maxSetsToKeep), "Must retain at least 1 backup set.");
        if (!Directory.Exists(backupDirectory))
            return [];

        var files = Directory.GetFiles(backupDirectory, "*.bak", SearchOption.TopDirectoryOnly)
            .Select(f => new FileInfo(f))
            .ToList();

        var sets = files
            .GroupBy(f => GetBackupSetKey(f.FullName), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Max(f => f.LastWriteTimeUtc))
            .ToList();

        var deleted = new List<string>();
        foreach (var staleSet in sets.Skip(maxSetsToKeep))
        {
            foreach (var file in staleSet)
            {
                file.Delete();
                deleted.Add(file.FullName);
            }
        }

        return deleted;
    }
}
