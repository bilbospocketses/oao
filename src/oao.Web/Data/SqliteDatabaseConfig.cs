using Microsoft.Data.Sqlite;

namespace oao.Web.Data;

/// <summary>
/// Single shared configuration for SQLite connections across the application.
/// Enforces SQLCipher 4 file-format compatibility (<c>cipher=sqlcipher&amp;legacy=4</c>)
/// under SQLite3 Multiple Ciphers so encrypted databases remain interoperable with
/// SQLCipher 4 while unencrypted databases continue working without a key.
/// </summary>
public static class SqliteDatabaseConfig
{
    public const string CipherName = "sqlcipher";
    public const int LegacyVersion = 4;

    private const int SqliteNotADbErrorCode = 26;
    private static ReadOnlySpan<byte> PlainSqliteHeader => "SQLite format 3\0"u8;

    /// <summary>
    /// Builds a SQLite connection string from an existing connection string (such as
    /// <c>ConnectionStrings:Default</c>) with SQLCipher 4 compatibility parameters applied.
    /// </summary>
    public static string BuildConnectionString(
        string connectionString,
        string? password = null,
        bool? pooling = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var builder = new SqliteConnectionStringBuilder(connectionString);
        return ApplySqlCipher4Format(builder, password, pooling);
    }

    /// <summary>
    /// Builds a SQLite connection string directly from a database file path with
    /// SQLCipher 4 compatibility parameters applied.
    /// </summary>
    public static string BuildConnectionStringForPath(
        string filePath,
        string? password = null,
        bool? pooling = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var builder = new SqliteConnectionStringBuilder { DataSource = filePath };
        return ApplySqlCipher4Format(builder, password, pooling);
    }

    public static SqliteConnection CreateConnection(
        string connectionString,
        string? password = null,
        bool? pooling = null)
    {
        return new SqliteConnection(BuildConnectionString(connectionString, password, pooling));
    }

    public static SqliteConnection CreateConnectionForPath(
        string filePath,
        string? password = null,
        bool? pooling = null)
    {
        return new SqliteConnection(BuildConnectionStringForPath(filePath, password, pooling));
    }

    /// <summary>
    /// Opens a SQLite database at <paramref name="filePath"/> using the shared SQLCipher 4
    /// configuration and verifies that the database schema can be read. Translates SQLite's
    /// opaque error 26 ("file is not a database") into a clear error message without ever
    /// including key material.
    /// </summary>
    public static async Task<SqliteConnection> OpenVerifiedConnectionAsync(
        string filePath,
        string? password = null,
        bool? pooling = null,
        CancellationToken cancellationToken = default)
    {
        var hasKey = !string.IsNullOrEmpty(password);
        var connection = CreateConnectionForPath(filePath, password, pooling);
        try
        {
            await connection.OpenAsync(cancellationToken);
            using var verifyCmd = connection.CreateCommand();
            verifyCmd.CommandText = "SELECT count(*) FROM sqlite_master;";
            _ = await verifyCmd.ExecuteScalarAsync(cancellationToken);
            return connection;
        }
        catch (SqliteException ex)
        {
            connection.Dispose();
            var translated = TranslateOpenFailure(ex, hasKey);
            if (translated is not null)
                throw translated;
            throw;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Translates SQLite error 26 (SQLITE_NOTADB) into a clear exception explaining
    /// whether the encryption key is missing or incorrect. Never includes key material.
    /// </summary>
    public static InvalidOperationException? TranslateOpenFailure(SqliteException ex, bool hasKey)
    {
        if (ex.SqliteErrorCode != SqliteNotADbErrorCode)
            return null;

        var message = hasKey
            ? "Cannot open encrypted database: the encryption key is incorrect, the Data Protection keys are missing or rotated, or the database file is not a valid SQLCipher 4 database."
            : "Cannot open database: the database file is encrypted or invalid, and no encryption key was provided. Configure the database encryption key in oao:DatabaseKey.";

        return new InvalidOperationException(message, ex);
    }

    /// <summary>
    /// Extracts the resolved filesystem path from a SQLite connection string (handling both
    /// plain paths and <c>file:</c> URIs), or returns <c>null</c> for <c>:memory:</c> / empty.
    /// </summary>
    public static string? TryExtractDatabasePath(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            return null;

        SqliteConnectionStringBuilder builder;
        try
        {
            builder = new SqliteConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException)
        {
            return null;
        }

        var dataSource = builder.DataSource;
        if (string.IsNullOrWhiteSpace(dataSource) ||
            dataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            var queryIdx = dataSource.IndexOf('?');
            var baseUri = queryIdx >= 0 ? dataSource[..queryIdx] : dataSource;
            if (Uri.TryCreate(baseUri, UriKind.Absolute, out var uri) && uri.IsFile)
                return Path.GetFullPath(uri.LocalPath);

            var rawPath = Uri.UnescapeDataString(baseUri["file:".Length..]);
            return Path.GetFullPath(rawPath);
        }

        return Path.GetFullPath(dataSource);
    }

    /// <summary>
    /// Returns <c>true</c> if <paramref name="filePath"/> exists and starts with the
    /// 16-byte unencrypted SQLite file header (<c>"SQLite format 3\0"</c>).
    /// </summary>
    public static bool HasPlainSqliteHeader(string filePath)
    {
        if (!File.Exists(filePath))
            return false;

        Span<byte> header = stackalloc byte[16];
        using var stream = new FileStream(
            filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var totalRead = 0;
        while (totalRead < header.Length)
        {
            var read = stream.Read(header[totalRead..]);
            if (read == 0)
                return false;
            totalRead += read;
        }

        return header.SequenceEqual(PlainSqliteHeader);
    }

    private static string ApplySqlCipher4Format(
        SqliteConnectionStringBuilder builder,
        string? password,
        bool? pooling)
    {
        if (!string.IsNullOrWhiteSpace(builder.DataSource) &&
            !builder.DataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            builder.DataSource = ToSqlCipher4Uri(builder.DataSource);
        }

        if (!string.IsNullOrEmpty(password))
            builder.Password = password;

        if (pooling.HasValue)
            builder.Pooling = pooling.Value;

        return builder.ToString();
    }

    private static string ToSqlCipher4Uri(string dataSource)
    {
        string baseUri;
        var extraParams = new List<string>();

        if (dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            var queryIdx = dataSource.IndexOf('?');
            baseUri = queryIdx >= 0 ? dataSource[..queryIdx] : dataSource;
            if (queryIdx >= 0 && queryIdx + 1 < dataSource.Length)
            {
                foreach (var pair in dataSource[(queryIdx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eqIdx = pair.IndexOf('=');
                    var key = eqIdx >= 0 ? pair[..eqIdx] : pair;
                    if (!key.Equals("cipher", StringComparison.OrdinalIgnoreCase) &&
                        !key.Equals("legacy", StringComparison.OrdinalIgnoreCase))
                    {
                        extraParams.Add(pair);
                    }
                }
            }
        }
        else
        {
            var fullPath = Path.GetFullPath(dataSource);
            baseUri = new Uri(fullPath).AbsoluteUri;
        }

        extraParams.Add($"cipher={CipherName}");
        extraParams.Add($"legacy={LegacyVersion}");
        return $"{baseUri}?{string.Join('&', extraParams)}";
    }
}
