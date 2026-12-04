# SqlServer.RemoteStreamBackup

[![Build & Test](https://github.com/ihsanyamak/SqlServer.RemoteStreamBackup/actions/workflows/ci.yml/badge.svg)](https://github.com/ihsanyamak/SqlServer.RemoteStreamBackup/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4.svg)](https://dotnet.microsoft.com/)

Zero-SMB remote **SQL Server** `.bak` backup streaming library for .NET. Pulls database backups from a remote SQL Server directly over the existing **TCP 1433** connection using `OPENROWSET(BULK, SINGLE_BLOB)` with 80 KB sequential streaming — no Windows file shares, no UNC credentials, and no 2 GiB `VARBINARY(MAX)` limit.

---

## How It Solves the 2 GiB `OPENROWSET` Ceiling

Standard `OPENROWSET(BULK, SINGLE_BLOB)` returns a `VARBINARY(MAX)` column capped at **2 GiB**. `SqlServer.RemoteStreamBackup` handles databases of arbitrary size automatically:

1. **Same-Host Fast Path:** Detects whether SQL Server runs on the local machine (`SERVERPROPERTY('MachineName')`) and performs a fast local copy when accessible.
2. **Edition-Aware Compression:** Checks `SERVERPROPERTY('Edition')` (e.g., Standard/Enterprise vs Express) and automatically applies `BACKUP DATABASE ... WITH COMPRESSION` with graceful fallback.
3. **Automatic Striped Multi-File Backups:** When estimated backup size exceeds **1.4 GiB**, `StripePlanner` calculates an optimal stripe count (`2..32`, ~900 MiB/stripe) and issues `BACKUP DATABASE ... TO DISK = Part1, DISK = Part2, ...`, streaming each part sequentially over TCP 1433 and cleaning up remote staging files.
4. **Atomic Retention Pruning:** `BackupRetentionCleaner` groups `_Part1ofN.bak .. _PartNofN.bak` as a single backup set so retention policies never leave half-deleted stripes behind.

---

## Quick Usage

```csharp
using Microsoft.Data.SqlClient;
using SqlServer.RemoteStreamBackup;

await using var conn = new SqlConnection(connectionString);
await conn.OpenAsync();

var client = new RemoteSqlBackupClient();
var result = await client.BackupToLocalDirectoryAsync(
    conn,
    databaseName: "ProductionDb",
    localTargetDir: @"C:\LocalBackups",
    backupBaseFileName: $"ProductionDb_{DateTime.UtcNow:yyyyMMdd_HHmmss}");

// Keep latest 7 complete backup sets (striped sets handled atomically)
BackupRetentionCleaner.PruneOldBackupSets(@"C:\LocalBackups", maxSetsToKeep: 7);
```

## Build & Test

```bash
dotnet build --configuration Release
dotnet test --configuration Release
```

## Prerequisites & SQL Server Permissions

- The SQL login used in the connection string requires **`BACKUP DATABASE`** permission on the target database (or `db_backupoperator` / `sysadmin`).
- Streaming remote files over TCP 1433 via `OPENROWSET(BULK, SINGLE_BLOB)` requires **`ADMINISTER BULK OPERATIONS`** (or `sysadmin`) and read access for the SQL Server service account to its staging backup directory.
- Automatic remote staging file cleanup uses `master.sys.xp_delete_files` (SQL Server 2019+); on older versions or restricted accounts, cleanup errors are safely ignored and logged.

## License

MIT — see [LICENSE](LICENSE).

## Author

Developed by [İhsan Yamak](https://github.com/ihsanyamak).
