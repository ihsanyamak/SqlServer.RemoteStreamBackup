using System;
using System.Collections.Generic;

namespace SqlServer.RemoteStreamBackup;

public sealed record SqlServerBackupContext(
    string MachineName,
    string Edition,
    long UsedDataBytes,
    bool IsLocalMachine,
    bool SupportsCompression);

public sealed class RemoteBackupOptions
{
    /// <summary>Command timeout for BACKUP DATABASE and OPENROWSET streaming (default: 10 minutes).</summary>
    public int CommandTimeoutSeconds { get; init; } = 600;

    /// <summary>Stream read chunk buffer size in bytes (default: 80 KB).</summary>
    public int StreamBufferBytes { get; init; } = 81920;

    /// <summary>Optional remote SQL Server staging directory. Auto-detected from SQL Server BackupDirectory if null.</summary>
    public string? RemoteStagingDirectory { get; init; }

    /// <summary>Try SQL Server native COMPRESSION when supported by the server edition.</summary>
    public bool PreferCompression { get; init; } = true;
}

public sealed record BackupTransferProgress(
    string Stage,
    int CurrentStripe,
    int TotalStripes,
    long BytesTransferred);

public sealed class RemoteBackupTransferResult
{
    public IReadOnlyList<string> LocalBackupFiles { get; init; } = [];
    public bool UsedRemoteSqlStream { get; init; }
    public bool UsedCompression { get; init; }
    public int StripeCount => LocalBackupFiles.Count;
    public string PrimaryFilePath => LocalBackupFiles.Count > 0 ? LocalBackupFiles[0] : string.Empty;
}
