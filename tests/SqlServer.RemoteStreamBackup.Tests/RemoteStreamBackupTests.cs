using System;
using System.IO;
using SqlServer.RemoteStreamBackup;
using Xunit;

namespace SqlServer.RemoteStreamBackup.Tests;

public sealed class RemoteStreamBackupTests
{
    [Theory]
    [InlineData(500_000_000L, 1)]       // 500 MB -> single file
    [InlineData(1_400_000_000L, 1)]     // exact threshold -> single file
    [InlineData(1_500_000_000L, 2)]     // >1.4 GB -> 2 stripes
    [InlineData(3_600_000_000L, 4)]     // 3.6 GB / 900 MB -> 4 stripes
    [InlineData(500_000_000_000L, 32)]  // capped at MaxStripeCount = 32
    public void StripePlanner_CalculatesSafeStripeCount(long estimatedBytes, int expectedStripes)
    {
        Assert.Equal(expectedStripes, StripePlanner.CalculateStripeCount(estimatedBytes));
    }

    [Fact]
    public void SqlBackupCommandBuilder_EscapesIdentifiersAndLiteralsAgainstInjection()
    {
        var sql = SqlBackupCommandBuilder.BuildBackupDatabaseSql(
            "Plant]DB",
            [@"C:\Backup\file'1.bak", @"C:\Backup\file'2.bak"],
            useCompression: true);

        Assert.Contains("BACKUP DATABASE [Plant]]DB]", sql);
        Assert.Contains("DISK = N'C:\\Backup\\file''1.bak'", sql);
        Assert.Contains("DISK = N'C:\\Backup\\file''2.bak'", sql);
        Assert.Contains("COMPRESSION", sql);
        Assert.Contains("COPY_ONLY", sql);
    }

    [Fact]
    public void StripePlanner_CombinesWindowsAndLinuxRemotePaths()
    {
        Assert.Equal(@"C:\SQL\Backup\db.bak", StripePlanner.CombineRemotePath(@"C:\SQL\Backup\", "db.bak"));
        Assert.Equal("/var/opt/mssql/backup/db.bak", StripePlanner.CombineRemotePath("/var/opt/mssql/backup/", "db.bak"));
        Assert.DoesNotContain("..", StripePlanner.SanitizeFileSegment("../../evil\\db"));
    }

    [Fact]
    public void BackupRetentionCleaner_KeepsStripedSetsAtomicWhenPruning()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "SqlBackupRetentionTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var old1 = Path.Combine(tempDir, "AppDb_20260101_Part1of2.bak");
            var old2 = Path.Combine(tempDir, "AppDb_20260101_Part2of2.bak");
            var mid1 = Path.Combine(tempDir, "AppDb_20260102.bak");
            var new1 = Path.Combine(tempDir, "AppDb_20260103_Part1of2.bak");
            var new2 = Path.Combine(tempDir, "AppDb_20260103_Part2of2.bak");

            File.WriteAllText(old1, "a");
            File.WriteAllText(old2, "b");
            File.WriteAllText(mid1, "c");
            File.WriteAllText(new1, "d");
            File.WriteAllText(new2, "e");

            File.SetLastWriteTimeUtc(old1, DateTime.UtcNow.AddDays(-10));
            File.SetLastWriteTimeUtc(old2, DateTime.UtcNow.AddDays(-10));
            File.SetLastWriteTimeUtc(mid1, DateTime.UtcNow.AddDays(-5));
            File.SetLastWriteTimeUtc(new1, DateTime.UtcNow.AddDays(-1));
            File.SetLastWriteTimeUtc(new2, DateTime.UtcNow.AddDays(-1));

            var deleted = BackupRetentionCleaner.PruneOldBackupSets(tempDir, maxSetsToKeep: 2);

            Assert.Equal(2, deleted.Count);
            Assert.False(File.Exists(old1));
            Assert.False(File.Exists(old2));
            Assert.True(File.Exists(mid1));
            Assert.True(File.Exists(new1));
            Assert.True(File.Exists(new2));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
