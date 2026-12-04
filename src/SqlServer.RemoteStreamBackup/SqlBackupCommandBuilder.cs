using System;
using System.Collections.Generic;
using System.Linq;

namespace SqlServer.RemoteStreamBackup;

/// <summary>
/// Builds SQL-injection-safe T-SQL commands for single and striped <c>BACKUP DATABASE</c>
/// operations and <c>OPENROWSET(BULK, SINGLE_BLOB)</c> streaming reads.
/// </summary>
public static class SqlBackupCommandBuilder
{
    /// <summary>Escapes a SQL Server identifier safely using bracket quoting (<c>]</c> -> <c>]]</c>).</summary>
    public static string QuoteIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
            throw new ArgumentException("SQL identifier cannot be empty.", nameof(identifier));

        return "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";
    }

    /// <summary>Escapes a SQL string literal safely (<c>'</c> -> <c>''</c>).</summary>
    public static string QuoteLiteral(string value) =>
        "N'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    public static string BuildBackupDatabaseSql(
        string databaseName,
        IReadOnlyList<string> diskPaths,
        bool useCompression,
        bool copyOnly = true)
    {
        if (diskPaths is null || diskPaths.Count == 0)
            throw new ArgumentException("At least one target disk path is required.", nameof(diskPaths));

        var dbQuoted = QuoteIdentifier(databaseName);
        var disksClause = string.Join(", ", diskPaths.Select(p => $"DISK = {QuoteLiteral(p)}"));

        var withOptions = new List<string> { "INIT", "FORMAT", "STATS = 20" };
        if (copyOnly) withOptions.Add("COPY_ONLY");
        if (useCompression) withOptions.Add("COMPRESSION");

        return $"BACKUP DATABASE {dbQuoted} TO {disksClause} WITH {string.Join(", ", withOptions)};";
    }

    public static string BuildOpenRowsetReadSql(string remoteFilePath) =>
        $"SELECT BulkColumn FROM OPENROWSET(BULK {QuoteLiteral(remoteFilePath)}, SINGLE_BLOB) AS BackupBlob;";
}
