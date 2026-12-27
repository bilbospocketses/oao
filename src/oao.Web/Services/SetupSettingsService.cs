using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;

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
            using var checkpoint = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}");
            await checkpoint.OpenAsync();
            using var cmd = checkpoint.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await cmd.ExecuteNonQueryAsync();
        }

        var backupPath = dbPath + ".unencrypted-copy";
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Copy(dbPath, backupPath, overwrite: true);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(backupPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return backupPath;
    }

    public virtual async Task RestorePlainDatabaseBackupAsync(string dbPath, string backupPath)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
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
    /// Encrypts an unencrypted SQLite database file using SQLCipher.
    /// Accepts a pre-made unencrypted copy so the live DB file (held by EF Core) is not touched.
    /// If <paramref name="unlockedCopyPath"/> is null, the method copies <paramref name="dbPath"/> itself.
    /// </summary>
    public virtual async Task EncryptDatabaseAsync(string dbPath, string key, string? unlockedCopyPath = null)
    {
        if (!File.Exists(dbPath))
        {
            throw new FileNotFoundException($"Database file not found at '{dbPath}'.", dbPath);
        }

        var sourcePath = unlockedCopyPath ?? dbPath;
        var encryptedPath = dbPath + ".encrypted";
        try
        {
            // If no unlocked copy was provided, make one so we don't fight EF Core's file lock
            if (unlockedCopyPath is null)
            {
                sourcePath = dbPath + ".unencrypted-copy";
                // Clear pools first so the copy gets a consistent snapshot
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                await Task.Delay(500);
                File.Copy(dbPath, sourcePath, overwrite: true);
            }

            // Open the unencrypted copy and export to an encrypted file
            // using SQLCipher's ATTACH + sqlcipher_export approach.
            using var source = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={sourcePath}");
            await source.OpenAsync();

            using (var cmd = source.CreateCommand())
            {
                cmd.CommandText = $"ATTACH DATABASE '{encryptedPath.Replace("'", "''")}' AS encrypted KEY '{key.Replace("'", "''")}';";
                await cmd.ExecuteNonQueryAsync();
            }

            using (var cmd = source.CreateCommand())
            {
                cmd.CommandText = "SELECT sqlcipher_export('encrypted');";
                await cmd.ExecuteNonQueryAsync();
            }

            using (var cmd = source.CreateCommand())
            {
                cmd.CommandText = "DETACH DATABASE encrypted;";
                await cmd.ExecuteNonQueryAsync();
            }

            source.Close();

            // Now swap: clear pools again so EF Core releases the live file, then replace it
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            await Task.Delay(500);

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
            if (unlockedCopyPath is null && sourcePath != dbPath)
                try { if (File.Exists(sourcePath)) File.Delete(sourcePath); } catch { }
            try { if (File.Exists(encryptedPath)) File.Delete(encryptedPath); } catch { }
        }
    }
}
