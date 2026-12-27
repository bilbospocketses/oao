using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using oao.Web.Data;

namespace oao.Web.Services;

/// <summary>
/// Handles writing application settings and database encryption during setup.
/// </summary>
public class SetupSettingsService
{
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<SetupSettingsService> _logger;
    private readonly IDataProtectionProvider _dataProtection;

    public SetupSettingsService(
        IWebHostEnvironment env,
        ILogger<SetupSettingsService> logger,
        IDataProtectionProvider dataProtection)
    {
        _env = env;
        _logger = logger;
        _dataProtection = dataProtection;
    }

    public static string GenerateDatabaseKey()
    {
        return Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    }

    public virtual async Task SaveSettingsAsync(
        string databasePath,
        string checkpointsDir,
        string referencesDir,
        string outputDir,
        int portStart,
        int portEnd,
        string? domain,
        string? email,
        string? databaseKey = null)
    {
        var settingsPath = Path.Combine(_env.ContentRootPath, "appsettings.json");
        var json = await File.ReadAllTextAsync(settingsPath);
        var root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip })!;

        // Derive DataRoot as the common parent of the three directories
        var dataRoot = Path.GetDirectoryName(checkpointsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                       ?? checkpointsDir;

        // ConnectionStrings — use the user-specified database path
        root["ConnectionStrings"]!["Default"] = $"Data Source={Path.GetFullPath(databasePath)}";

        // oao
        var oao = root["oao"]!;
        oao["DataRoot"] = dataRoot;
        oao["PortRange"]!["Start"] = portStart;
        oao["PortRange"]!["End"] = portEnd;
        oao["Domain"] = domain ?? "";
        if (databaseKey is not null)
        {
            var protector = _dataProtection.CreateProtector("DatabaseKey");
            oao["DatabaseKey"] = protector.Protect(databaseKey);
        }
        else
        {
            oao["DatabaseKey"] = "";
        }

        // Acme
        root["Acme"]!["EmailAddress"] = string.IsNullOrWhiteSpace(domain) ? "" : email ?? "";

        var options = new JsonSerializerOptions { WriteIndented = true };
        var output = root.ToJsonString(options);
        await AtomicFileWriter.WriteAllTextAsync(settingsPath, output, logger: _logger);

        _logger.LogInformation("Settings saved to {Path}", settingsPath);
    }

    public virtual async Task<string> CreatePlainDatabaseBackupAsync(string dbPath)
    {
        if (!File.Exists(dbPath))
        {
            throw new FileNotFoundException($"Database file not found at '{dbPath}'.", dbPath);
        }

        if (File.Exists(dbPath + "-wal"))
        {
            using var checkpoint = SqliteDatabaseConfig.CreateConnectionForPath(dbPath, pooling: false);
            await checkpoint.OpenAsync();
            using var cmd = checkpoint.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await cmd.ExecuteNonQueryAsync();
        }

        var backupPath = dbPath + ".unencrypted-copy";
        SqliteConnection.ClearAllPools();
        File.Copy(dbPath, backupPath, overwrite: true);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(backupPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return backupPath;
    }

    public virtual async Task RestorePlainDatabaseBackupAsync(string dbPath, string backupPath)
    {
        SqliteConnection.ClearAllPools();
        await FileRetry.ExecuteAsync(
            () =>
            {
                File.Move(backupPath, dbPath, overwrite: true);
                return Task.CompletedTask;
            },
            ex => ex is IOException or UnauthorizedAccessException);
        _logger.LogWarning("Restored unencrypted database copy from {BackupPath} to {DbPath}", backupPath, dbPath);
    }

    public virtual Task DeletePlainDatabaseBackupAsync(string backupPath)
    {
        try
        {
            DeleteFileCore(backupPath);
            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not remove unencrypted database copy at {Path}. This file holds the unencrypted database and must be deleted manually.",
                backupPath);
            throw;
        }
    }

    protected virtual void DeleteFileCore(string path)
    {
        if (File.Exists(path))
            File.Delete(path);
    }

    /// <summary>
    /// Encrypts an unencrypted SQLite database file into SQLCipher 4 format using
    /// SQLite3 Multiple Ciphers through the shared <see cref="SqliteDatabaseConfig"/>.
    /// Accepts a pre-made unencrypted copy so the live DB file (held by EF Core) is not touched
    /// and the caller's plain backup copy remains unencrypted until settings are saved.
    /// </summary>
    public virtual async Task EncryptDatabaseAsync(string dbPath, string key, string? unlockedCopyPath = null)
    {
        if (!File.Exists(dbPath))
        {
            throw new FileNotFoundException($"Database file not found at '{dbPath}'.", dbPath);
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Database encryption key cannot be empty.", nameof(key));
        }

        var sourcePath = unlockedCopyPath ?? dbPath;
        var encryptedPath = dbPath + ".encrypted";
        try
        {
            // Copy into a dedicated working file so neither the live DB nor the caller's plain backup is mutated in place.
            if (unlockedCopyPath is null)
            {
                SqliteConnection.ClearAllPools();
            }

            File.Copy(sourcePath, encryptedPath, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(encryptedPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            if (unlockedCopyPath is null)
            {
                if (File.Exists(sourcePath + "-wal"))
                    File.Copy(sourcePath + "-wal", encryptedPath + "-wal", overwrite: true);
                if (File.Exists(sourcePath + "-shm"))
                    File.Copy(sourcePath + "-shm", encryptedPath + "-shm", overwrite: true);
            }

            // Open the working copy through the ONE shared SQLCipher 4 config, fold any WAL data
            // into the main file, switch off WAL mode (required before encrypting a plain DB),
            // and rekey directly via SQLitePCL.raw so key bytes never enter any SQL text or URI.
            await using (var working = SqliteDatabaseConfig.CreateConnectionForPath(encryptedPath, pooling: false))
            {
                await working.OpenAsync();

                using (var cmd = working.CreateCommand())
                {
                    cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode = DELETE;";
                    await cmd.ExecuteNonQueryAsync();
                }

                var keyBytes = Encoding.UTF8.GetBytes(key);
                try
                {
                    var rc = SQLitePCL.raw.sqlite3_rekey(working.Handle!, keyBytes);
                    if (rc != SQLitePCL.raw.SQLITE_OK)
                        SqliteException.ThrowExceptionForRC(rc, working.Handle);
                }
                finally
                {
                    Array.Clear(keyBytes);
                }
            }

            SqliteConnection.ClearAllPools();

            // Verify the encrypted file opens with the key before replacing the live database.
            await using (var verified = await SqliteDatabaseConfig.OpenVerifiedConnectionAsync(
                encryptedPath, key, pooling: false))
            {
                // OpenVerifiedConnectionAsync verifies header and sqlite_master readability.
            }

            SqliteConnection.ClearAllPools();

            await FileRetry.ExecuteAsync(
                () =>
                {
                    File.Move(encryptedPath, dbPath, overwrite: true);
                    return Task.CompletedTask;
                },
                ex => ex is IOException or UnauthorizedAccessException);

            // Remove WAL/SHM journal files (best effort after the encrypted DB is in place)
            var walPath = dbPath + "-wal";
            var shmPath = dbPath + "-shm";
            try
            {
                if (File.Exists(walPath)) File.Delete(walPath);
                if (File.Exists(shmPath)) File.Delete(shmPath);
            }
            catch (Exception walEx)
            {
                _logger.LogWarning(walEx, "Could not remove SQLite journal files for {Path}", dbPath);
            }

            _logger.LogInformation("Database encrypted successfully at {Path}", dbPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to encrypt database at {Path}", dbPath);
            throw;
        }
        finally
        {
            // Clean up temp files
            foreach (var tempFile in new[] { encryptedPath, encryptedPath + "-wal", encryptedPath + "-shm" })
            {
                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
            }
        }
    }
}
