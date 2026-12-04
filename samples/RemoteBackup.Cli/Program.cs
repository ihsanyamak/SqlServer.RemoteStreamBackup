using System;
using Microsoft.Data.SqlClient;
using SqlServer.RemoteStreamBackup;

if (args.Length < 3)
{
    Console.WriteLine("Usage: RemoteBackup.Cli <ConnectionString> <DatabaseName> <LocalOutputDir> [MaxSetsToKeep]");
    Console.WriteLine("Example: RemoteBackup.Cli \"Server=192.168.1.50;Database=AppDb;User Id=sa;Password=...;TrustServerCertificate=True\" AppDb ./backups 7");
    return;
}

string connStr = args[0];
string dbName = args[1];
string outDir = args[2];
int keep = args.Length >= 4 && int.TryParse(args[3], out var k) ? k : 7;

await using var conn = new SqlConnection(connStr);
await conn.OpenAsync();

var client = new RemoteSqlBackupClient();
var baseName = $"{StripePlanner.SanitizeFileSegment(dbName)}_{DateTime.UtcNow:yyyyMMdd_HHmmss}";
var progress = new Progress<BackupTransferProgress>(p =>
    Console.WriteLine($"[{p.Stage}] Stripe {p.CurrentStripe}/{p.TotalStripes} — {p.BytesTransferred / (1024.0 * 1024.0):F1} MiB"));

var result = await client.BackupToLocalDirectoryAsync(conn, dbName, outDir, baseName, progress);
Console.WriteLine($"Done! RemoteStream={result.UsedRemoteSqlStream}, Compression={result.UsedCompression}, Files={result.StripeCount}");
foreach (var f in result.LocalBackupFiles)
    Console.WriteLine($"  -> {f}");

var pruned = BackupRetentionCleaner.PruneOldBackupSets(outDir, keep);
if (pruned.Count > 0)
    Console.WriteLine($"Pruned {pruned.Count} expired backup file(s).");
