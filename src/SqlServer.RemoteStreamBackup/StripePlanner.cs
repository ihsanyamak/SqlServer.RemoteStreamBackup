using System;
using System.Text.RegularExpressions;

namespace SqlServer.RemoteStreamBackup;

/// <summary>
/// Plans single-file vs striped multi-file backup counts to stay safely below SQL Server's
/// 2 GiB <c>VARBINARY(MAX)</c> ceiling during <c>OPENROWSET(BULK, SINGLE_BLOB)</c> streaming.
/// </summary>
public static class StripePlanner
{
    /// <summary>Maximum single-file threshold (~1.30 GiB) keeping safety headroom below 2 GiB.</summary>
    public const long DefaultSingleFileThresholdBytes = 1_400_000_000L;

    /// <summary>Target size per stripe (~858 MiB) when multi-file striped backups are required.</summary>
    public const long DefaultTargetStripeBytes = 900_000_000L;

    /// <summary>Hard safety ceiling (~1.81 GiB) before triggering striped fallback.</summary>
    public const long HardOpenRowsetCeilingBytes = 1_950_000_000L;

    public const int MaxStripeCount = 32;

    private static readonly Regex InvalidFileCharsRegex = new(@"[^A-Za-z0-9_\-\.]", RegexOptions.Compiled);

    /// <summary>Estimates backup byte size based on used data pages and edition compression support.</summary>
    public static long EstimateBackupBytes(long usedDataBytes, bool supportsCompression)
    {
        if (usedDataBytes <= 0)
            return 64L * 1024 * 1024;

        double ratio = supportsCompression ? 0.35 : 1.15;
        return (long)(usedDataBytes * ratio) + (64L * 1024 * 1024);
    }

    /// <summary>Computes the required stripe count (1..32) so each file remains safely streamable via OPENROWSET.</summary>
    public static int CalculateStripeCount(
        long estimatedBackupBytes,
        long singleFileThreshold = DefaultSingleFileThresholdBytes,
        long targetStripeBytes = DefaultTargetStripeBytes)
    {
        if (estimatedBackupBytes <= 0 || estimatedBackupBytes <= singleFileThreshold)
            return 1;

        long effectiveTarget = Math.Max(64L * 1024 * 1024, targetStripeBytes);
        int stripes = (int)Math.Ceiling((double)estimatedBackupBytes / effectiveTarget);
        return Math.Clamp(Math.Max(2, stripes), 2, MaxStripeCount);
    }

    public static string SanitizeFileSegment(string? raw, string fallback = "Database")
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var clean = InvalidFileCharsRegex.Replace(raw.Trim(), "_").Trim('_');
        return string.IsNullOrEmpty(clean) ? fallback : clean;
    }

    /// <summary>Combines a remote SQL Server directory path (Windows or Linux style) with a file name.</summary>
    public static string CombineRemotePath(string remoteDirectory, string fileName)
    {
        var dir = remoteDirectory.Trim();
        char sep = dir.Contains('/') && !dir.Contains('\\') ? '/' : '\\';
        return dir.TrimEnd('\\', '/') + sep + fileName;
    }

    public static string FormatStripeFileName(string baseFileName, int partNumber, int totalParts) =>
        totalParts <= 1
            ? $"{baseFileName}.bak"
            : $"{baseFileName}_Part{partNumber}of{totalParts}.bak";
}
