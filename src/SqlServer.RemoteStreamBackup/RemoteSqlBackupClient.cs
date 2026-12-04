using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace SqlServer.RemoteStreamBackup;

/// <summary>
/// Executes SQL Server backups and transfers resulting <c>.bak</c> files to a local folder:
/// uses local file copy when SQL Server is on the same host and accessible, or streams over TCP 1433
/// via <c>OPENROWSET(BULK, SINGLE_BLOB)</c> (with automatic striped multi-file fallback above 1.4 GiB)
/// when connected to a remote SQL Server without SMB shares.
/// </summary>
public sealed class RemoteSqlBackupClient
{
    private readonly RemoteBackupOptions _options;
    private readonly ILogger<RemoteSqlBackupClient>? _logger;

    public RemoteSqlBackupClient(RemoteBackupOptions? options = null, ILogger<RemoteSqlBackupClient>? logger = null)
    {
        _options = options ?? new RemoteBackupOptions();
        _logger = logger;
    }

    public async Task<string> GetDefaultBackupDirectoryAsync(SqlConnection conn, CancellationToken ct = default)
    {
        const string sql = """
            DECLARE @BackupDir NVARCHAR(4000);
            BEGIN TRY
                EXEC master.dbo.xp_instance_regread
                    N'HKEY_LOCAL_MACHINE',
                    N'Software\Microsoft\MSSQLServer\MSSQLServer',
                    N'BackupDirectory',
                    @BackupDir OUTPUT;
            END TRY
            BEGIN CATCH
                SET @BackupDir = NULL;
            END CATCH;
            IF @BackupDir IS NULL
            BEGIN
                SELECT @BackupDir = CASE
                    WHEN CHARINDEX(N'\data\', LOWER(physical_name)) > 0
                        THEN SUBSTRING(physical_name, 1, CHARINDEX(N'\data\', LOWER(physical_name))) + N'Backup\'
                    WHEN CHARINDEX(N'/data/', LOWER(physical_name)) > 0
                        THEN SUBSTRING(physical_name, 1, CHARINDEX(N'/data/', LOWER(physical_name))) + N'Backup/'
                    WHEN CHARINDEX(N'master.mdf', LOWER(physical_name)) > 1
                        THEN SUBSTRING(physical_name, 1, CHARINDEX(N'master.mdf', LOWER(physical_name)) - 1)
                    ELSE N''
                END
                FROM master.sys.master_files
                WHERE name = N'master';
            END;
            SELECT @BackupDir;
            """;

        await using var cmd = new SqlCommand(sql, conn);
        var val = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return val is not null && val != DBNull.Value ? val.ToString()!.Trim() : string.Empty;
    }

    /// <summary>
    /// Queries SQL Server host name, edition compression support, and allocated data size for
    /// <paramref name="databaseName"/> via <c>master.sys.master_files</c> (works from any connection database context).
    /// </summary>
    public async Task<SqlServerBackupContext> QueryServerContextAsync(
        SqlConnection conn,
        string? databaseName = null,
        CancellationToken ct = default)
    {
        const string sql = """
            SELECT
                CAST(SERVERPROPERTY('MachineName') AS NVARCHAR(256)) AS MachineName,
                CAST(SERVERPROPERTY('Edition') AS NVARCHAR(256)) AS Edition,
                ISNULL((
                    SELECT SUM(CAST(size AS BIGINT)) * 8192
                    FROM master.sys.master_files
                    WHERE database_id = ISNULL(DB_ID(@dbName), DB_ID())
                      AND type = 0
                ), 0) AS UsedDataBytes;
            """;

        string machine = string.Empty, edition = string.Empty;
        long usedBytes = 0;

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@dbName", string.IsNullOrWhiteSpace(databaseName) ? DBNull.Value : databaseName.Trim());
        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow, ct).ConfigureAwait(false);
        if (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            machine = reader.IsDBNull(0) ? string.Empty : reader.GetString(0).Trim();
            edition = reader.IsDBNull(1) ? string.Empty : reader.GetString(1).Trim();
            usedBytes = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
        }

        bool isLocal = !string.IsNullOrWhiteSpace(machine) &&
                       string.Equals(machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
        bool supportsCompression = !string.IsNullOrWhiteSpace(edition) &&
                                   !edition.Contains("Express", StringComparison.OrdinalIgnoreCase);

        return new SqlServerBackupContext(machine, edition, usedBytes, isLocal, supportsCompression);
    }

    public async Task<RemoteBackupTransferResult> BackupToLocalDirectoryAsync(
        SqlConnection conn,
        string databaseName,
        string localTargetDir,
        string backupBaseFileName,
        IProgress<BackupTransferProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(databaseName))
            throw new ArgumentException("Database name cannot be empty.", nameof(databaseName));
        if (string.IsNullOrWhiteSpace(localTargetDir))
            throw new ArgumentException("Local target directory cannot be empty.", nameof(localTargetDir));

        Directory.CreateDirectory(localTargetDir);
        var ctx = await QueryServerContextAsync(conn, databaseName, ct).ConfigureAwait(false);
        var stagingDir = !string.IsNullOrWhiteSpace(_options.RemoteStagingDirectory)
            ? _options.RemoteStagingDirectory!
            : await GetDefaultBackupDirectoryAsync(conn, ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(stagingDir))
            stagingDir = Path.GetTempPath();

        var safeDb = StripePlanner.SanitizeFileSegment(databaseName);
        var safeBase = StripePlanner.SanitizeFileSegment(backupBaseFileName, fallback: safeDb);
        var runToken = Guid.NewGuid().ToString("N")[..10];
        bool wantCompression = _options.PreferCompression && ctx.SupportsCompression;

        long estBytes = StripePlanner.EstimateBackupBytes(ctx.UsedDataBytes, wantCompression);
        int stripeCount = StripePlanner.CalculateStripeCount(estBytes);

        // Local same-host fast path when staging directory is directly readable by this process
        if (ctx.IsLocalMachine && Directory.Exists(stagingDir))
        {
            var tempPath = StripePlanner.CombineRemotePath(stagingDir, $"{safeDb}_tmp_{runToken}.bak");
            var finalPath = Path.Combine(localTargetDir, $"{safeBase}.bak");
            try
            {
                bool usedCompression = await ExecuteBackupWithCompressionFallbackAsync(conn, databaseName, [tempPath], wantCompression, ct).ConfigureAwait(false);
                if (File.Exists(tempPath))
                {
                    File.Copy(tempPath, finalPath, overwrite: true);
                    try { File.Delete(tempPath); } catch { /* ignore */ }
                    return new RemoteBackupTransferResult
                    {
                        LocalBackupFiles = [finalPath],
                        UsedRemoteSqlStream = false,
                        UsedCompression = usedCompression
                    };
                }

                // Local NTFS permissions denied direct read: stream the already-created single file if safe (<1.4 GiB)
                if (stripeCount == 1)
                {
                    await StreamRemoteFileAsync(conn, tempPath, finalPath, 1, 1, progress, ct).ConfigureAwait(false);
                    return new RemoteBackupTransferResult
                    {
                        LocalBackupFiles = [finalPath],
                        UsedRemoteSqlStream = true,
                        UsedCompression = usedCompression
                    };
                }
            }
            finally
            {
                await TryDeleteRemoteFilesAsync(conn, [tempPath]).ConfigureAwait(false);
            }
        }

        // Remote TCP 1433 streaming path with automatic striped sizing
        var remotePaths = new List<string>(stripeCount);
        var localPaths = new List<string>(stripeCount);

        for (int i = 1; i <= stripeCount; i++)
        {
            remotePaths.Add(StripePlanner.CombineRemotePath(stagingDir, $"{safeDb}_tmp_{runToken}_P{i}of{stripeCount}.bak"));
            localPaths.Add(Path.Combine(localTargetDir, StripePlanner.FormatStripeFileName(safeBase, i, stripeCount)));
        }

        try
        {
            progress?.Report(new BackupTransferProgress("Running BACKUP DATABASE on SQL Server", 0, stripeCount, 0));
            bool usedCompression = await ExecuteBackupWithCompressionFallbackAsync(conn, databaseName, remotePaths, wantCompression, ct).ConfigureAwait(false);

            for (int i = 0; i < stripeCount; i++)
                await StreamRemoteFileAsync(conn, remotePaths[i], localPaths[i], i + 1, stripeCount, progress, ct).ConfigureAwait(false);

            _logger?.LogInformation("Streamed {Stripes} backup file(s) for {Db} via TCP 1433 (compression={Comp})", stripeCount, databaseName, usedCompression);
            return new RemoteBackupTransferResult
            {
                LocalBackupFiles = localPaths,
                UsedRemoteSqlStream = true,
                UsedCompression = usedCompression
            };
        }
        finally
        {
            // Never pass caller's possibly-cancelled token into remote staging cleanup
            await TryDeleteRemoteFilesAsync(conn, remotePaths).ConfigureAwait(false);
        }
    }

    private async Task<bool> ExecuteBackupWithCompressionFallbackAsync(
        SqlConnection conn, string dbName, IReadOnlyList<string> paths, bool tryCompression, CancellationToken ct)
    {
        if (tryCompression)
        {
            try
            {
                await using var cmd = new SqlCommand(SqlBackupCommandBuilder.BuildBackupDatabaseSql(dbName, paths, useCompression: true), conn)
                {
                    CommandTimeout = _options.CommandTimeoutSeconds
                };
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                return true;
            }
            catch (SqlException ex) when (ex.Number == 1844)
            {
                _logger?.LogWarning("SQL Server edition rejected BACKUP COMPRESSION; retrying uncompressed.");
            }
        }

        await using var cmdNoComp = new SqlCommand(SqlBackupCommandBuilder.BuildBackupDatabaseSql(dbName, paths, useCompression: false), conn)
        {
            CommandTimeout = _options.CommandTimeoutSeconds
        };
        await cmdNoComp.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return false;
    }

    private async Task StreamRemoteFileAsync(
        SqlConnection conn,
        string remoteFilePath,
        string localFilePath,
        int stripeIndex,
        int totalStripes,
        IProgress<BackupTransferProgress>? progress,
        CancellationToken ct)
    {
        await using var cmd = new SqlCommand(SqlBackupCommandBuilder.BuildOpenRowsetReadSql(remoteFilePath), conn)
        {
            CommandTimeout = _options.CommandTimeoutSeconds
        };
        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            throw new IOException($"Remote backup file returned no stream data: {remoteFilePath}");

        await using var sqlStream = reader.GetStream(0);
        await using var fs = new FileStream(localFilePath, FileMode.Create, FileAccess.Write, FileShare.None, _options.StreamBufferBytes, useAsync: true);

        var buffer = new byte[_options.StreamBufferBytes];
        long totalRead = 0;
        int read;
        while ((read = await sqlStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            totalRead += read;
            progress?.Report(new BackupTransferProgress("Streaming over TCP 1433", stripeIndex, totalStripes, totalRead));
        }
    }

    private static async Task TryDeleteRemoteFilesAsync(SqlConnection conn, IEnumerable<string> remotePaths)
    {
        foreach (var path in remotePaths)
        {
            try
            {
                if (conn.State != ConnectionState.Open) break;
                await using var cmd = new SqlCommand("EXEC master.sys.xp_delete_files @path;", conn) { CommandTimeout = 30 };
                cmd.Parameters.AddWithValue("@path", path);
                await cmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Ignore cleanup failure when SQL Server lacks xp_delete_files or file was already removed
            }
        }
    }
}
