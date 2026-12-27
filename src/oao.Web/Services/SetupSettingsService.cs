using System.Collections.Concurrent;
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
    private const UnixFileMode PrivateUnixMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static StringComparison PathComparison =>
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private readonly IWebHostEnvironment _env;
    private readonly ILogger<SetupSettingsService> _logger;
    private readonly IDataProtectionProvider _dataProtection;
    private readonly SemaphoreSlim _setupCompletionGate = new(1, 1);
    private readonly ConcurrentDictionary<string, DatabaseWriteLock> _activeWriteLocks = new(
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
    private int _interactiveSetupInProgress;

    internal Action<string>? OnAfterReserveCopyTarget { get; set; }

    public SetupSettingsService(
        IWebHostEnvironment env,
        ILogger<SetupSettingsService> logger,
        IDataProtectionProvider dataProtection)
    {
        _env = env;
        _logger = logger;
        _dataProtection = dataProtection;
    }

    public bool IsInteractiveSetupInProgress => Volatile.Read(ref _interactiveSetupInProgress) != 0;

    public bool TryBeginInteractiveSetup() =>
        Interlocked.CompareExchange(ref _interactiveSetupInProgress, 1, 0) == 0;

    public void EndInteractiveSetup() =>
        Interlocked.Exchange(ref _interactiveSetupInProgress, 0);

    internal async Task<IDisposable> AcquireSetupCompletionGateAsync(CancellationToken ct = default)
    {
        await _setupCompletionGate.WaitAsync(ct);
        return new SemaphoreLease(_setupCompletionGate);
    }

    public static bool AreSameDatabasePath(string pathA, string pathB)
    {
        var fullA = ResolveComparablePath(pathA);
        var fullB = ResolveComparablePath(pathB);
        return string.Equals(fullA, fullB, PathComparison);
    }

    /// <summary>
    /// Returns the first existing path occupying <paramref name="targetDbPath"/> or its SQLite
    /// sidecar files (<c>-wal</c>, <c>-shm</c>), or <c>null</c> if the destination is unoccupied.
    /// </summary>
    public static string? FindOccupiedDestinationPath(string targetDbPath)
    {
        var fullTarget = Path.GetFullPath(targetDbPath);
        foreach (var candidate in new[] { fullTarget, fullTarget + "-wal", fullTarget + "-shm" })
        {
            if (PathExistsOrIsLink(candidate))
                return candidate;
        }

        return null;
    }

    public static string FormatOccupiedDestinationMessage(string occupiedPath) =>
        $"A file already exists at '{occupiedPath}'. Choose another database filename or root folder so existing data is not overwritten.";

    public static string GenerateDatabaseKey()
    {
        return Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    }

    /// <summary>
    /// Holds a SQLite <c>BEGIN IMMEDIATE</c> write lock on <paramref name="dbPath"/> so no other
    /// connection can commit writes between taking a backup and replacing the database file.
    /// Readers holding older WAL snapshots do not block this lock.
    /// </summary>
    public virtual async Task<IAsyncDisposable> AcquireDatabaseWriteLockAsync(
        string dbPath,
        CancellationToken ct = default)
    {
        if (!File.Exists(dbPath))
        {
            throw new FileNotFoundException($"Database file not found at '{dbPath}'.", dbPath);
        }

        var fullPath = Path.GetFullPath(dbPath);
        var connection = SqliteDatabaseConfig.CreateConnectionForPath(fullPath, pooling: false);
        connection.DefaultTimeout = 30;
        try
        {
            await connection.OpenAsync(ct);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "BEGIN IMMEDIATE;";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }

        var writeLock = new DatabaseWriteLock(fullPath, connection, _activeWriteLocks);
        _activeWriteLocks[fullPath] = writeLock;
        return writeLock;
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

        var fullDbPath = Path.GetFullPath(dbPath);
        var backupPath = fullDbPath + ".unencrypted-copy";
        var tempPath = backupPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            // Create with mode 0600 on Unix from the moment the file is created.
            CreatePrivateEmptyFile(tempPath, FileMode.CreateNew);
            await BackupDatabaseIntoExistingFileAsync(fullDbPath, tempPath);
            File.Move(tempPath, backupPath, overwrite: true);
            return backupPath;
        }
        catch
        {
            TryDeleteFileAndSidecarsQuietly(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Copies <paramref name="sourceDbPath"/> to <paramref name="targetDbPath"/> using SQLite's
    /// online backup interface so all committed rows (including WAL frames) are included without
    /// needing sidecar files. Never overwrites an existing destination unless
    /// <paramref name="allowOverwriteOwnCopy"/> is explicitly set for a same-setup retry.
    /// </summary>
    public virtual async Task CopyDatabaseToNewPathAsync(
        string sourceDbPath,
        string targetDbPath,
        bool allowOverwriteOwnCopy = false)
    {
        if (!File.Exists(sourceDbPath))
        {
            throw new FileNotFoundException($"Database file not found at '{sourceDbPath}'.", sourceDbPath);
        }

        var fullSource = Path.GetFullPath(sourceDbPath);
        var fullTarget = Path.GetFullPath(targetDbPath);

        if (!allowOverwriteOwnCopy)
        {
            var occupied = FindOccupiedDestinationPath(fullTarget);
            if (occupied is not null)
                throw new IOException(FormatOccupiedDestinationMessage(occupied));

            var targetDir = Path.GetDirectoryName(fullTarget);
            if (targetDir is not null && !Directory.Exists(targetDir))
                Directory.CreateDirectory(targetDir);

            var createdTarget = false;
            var backupStarted = false;
            try
            {
                // Atomically reserve the destination (O_CREAT | O_EXCL) with mode 0600 on Unix
                // so the copy itself can never overwrite an unrelated file.
                CreatePrivateEmptyFile(fullTarget, FileMode.CreateNew);
                createdTarget = true;

                OnAfterReserveCopyTarget?.Invoke(fullTarget);

                foreach (var sidecar in new[] { fullTarget + "-wal", fullTarget + "-shm" })
                {
                    if (PathExistsOrIsLink(sidecar))
                        throw new IOException(FormatOccupiedDestinationMessage(sidecar));
                }

                backupStarted = true;
                await BackupDatabaseIntoExistingFileAsync(fullSource, fullTarget);
            }
            catch
            {
                if (backupStarted)
                    TryDeleteFileAndSidecarsQuietly(fullTarget);
                else if (createdTarget)
                    TryDeleteQuietly(fullTarget);
                throw;
            }

            return;
        }

        var dir = Path.GetDirectoryName(fullTarget);
        if (dir is not null && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        var tempPath = fullTarget + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            CreatePrivateEmptyFile(tempPath, FileMode.CreateNew);
            await BackupDatabaseIntoExistingFileAsync(fullSource, tempPath);
            File.Move(tempPath, fullTarget, overwrite: true);
            TryDeleteQuietly(fullTarget + "-wal");
            TryDeleteQuietly(fullTarget + "-shm");
        }
        catch
        {
            TryDeleteFileAndSidecarsQuietly(tempPath);
            throw;
        }
    }

    public virtual async Task RestorePlainDatabaseBackupAsync(string dbPath, string backupPath)
    {
        await FileRetry.ExecuteAsync(
            () =>
            {
                SqliteConnection.ClearAllPools();
                MoveFileCore(backupPath, dbPath, overwrite: true);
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

    protected virtual void MoveFileCore(string sourcePath, string destinationPath, bool overwrite)
    {
        File.Move(sourcePath, destinationPath, overwrite);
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

        var fullDbPath = Path.GetFullPath(dbPath);
        var encryptedPath = fullDbPath + ".encrypted";
        IAsyncDisposable? ownedWriteLock = null;

        try
        {
            if (unlockedCopyPath is null && !_activeWriteLocks.ContainsKey(fullDbPath))
            {
                ownedWriteLock = await AcquireDatabaseWriteLockAsync(fullDbPath);
            }

            // Prepare the working copy with mode 0600 on Unix from the moment it is created,
            // so neither the live DB nor the caller's plain backup is mutated in place.
            TryDeleteFileAndSidecarsQuietly(encryptedPath);
            CreatePrivateEmptyFile(encryptedPath, FileMode.CreateNew);

            if (unlockedCopyPath is null)
            {
                await BackupDatabaseIntoExistingFileAsync(fullDbPath, encryptedPath);
            }
            else
            {
                await using var src = new FileStream(
                    unlockedCopyPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 81920, useAsync: true);
                await using var dst = new FileStream(
                    encryptedPath, FileMode.Truncate, FileAccess.Write, FileShare.None,
                    bufferSize: 81920, useAsync: true);
                await src.CopyToAsync(dst);
                await dst.FlushAsync();
                dst.Flush(flushToDisk: true);
            }

            // Open the working copy through the ONE shared SQLCipher 4 config, ensure rollback
            // journal mode (required before encrypting a plain DB), and rekey directly via
            // SQLitePCL.raw so key bytes never enter any SQL text or URI.
            await using (var working = SqliteDatabaseConfig.CreateConnectionForPath(encryptedPath, pooling: false))
            {
                await working.OpenAsync();

                using (var cmd = working.CreateCommand())
                {
                    cmd.CommandText = "PRAGMA journal_mode = DELETE;";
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

            // On Windows, an open SQLite handle blocks File.Move, so release the write lock
            // right before replacing. On Unix, keep the write lock held across File.Move so
            // zero writes can commit to the old inode between backup and replacement.
            if (OperatingSystem.IsWindows())
            {
                await ReleaseActiveWriteLockAsync(fullDbPath);
            }

            await FileRetry.ExecuteAsync(
                () =>
                {
                    SqliteConnection.ClearAllPools();
                    MoveFileCore(encryptedPath, fullDbPath, overwrite: true);
                    return Task.CompletedTask;
                },
                ex => ex is IOException or UnauthorizedAccessException);

            // Release the old-inode write lock before removing journal sidecars.
            await ReleaseActiveWriteLockAsync(fullDbPath);

            // Remove WAL/SHM journal files (best effort after the encrypted DB is in place)
            var walPath = fullDbPath + "-wal";
            var shmPath = fullDbPath + "-shm";
            try
            {
                if (File.Exists(walPath)) File.Delete(walPath);
                if (File.Exists(shmPath)) File.Delete(shmPath);
            }
            catch (Exception walEx)
            {
                _logger.LogWarning(walEx, "Could not remove SQLite journal files for {Path}", fullDbPath);
            }

            _logger.LogInformation("Database encrypted successfully at {Path}", fullDbPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to encrypt database at {Path}", fullDbPath);
            throw;
        }
        finally
        {
            if (ownedWriteLock is not null)
                await ownedWriteLock.DisposeAsync();

            TryDeleteFileAndSidecarsQuietly(encryptedPath);
        }
    }

    private async Task ReleaseActiveWriteLockAsync(string fullDbPath)
    {
        if (_activeWriteLocks.TryRemove(fullDbPath, out var activeLock))
        {
            await activeLock.DisposeAsync();
        }
    }

    private static async Task BackupDatabaseIntoExistingFileAsync(
        string sourceDbPath,
        string destinationPath,
        CancellationToken ct = default)
    {
        await using (var source = SqliteDatabaseConfig.CreateConnectionForPath(sourceDbPath, pooling: false))
        await using (var destination = SqliteDatabaseConfig.CreateConnectionForPath(destinationPath, pooling: false))
        {
            source.DefaultTimeout = 30;
            destination.DefaultTimeout = 30;
            await source.OpenAsync(ct);
            await destination.OpenAsync(ct);
            source.BackupDatabase(destination);

            // Ensure the standalone backup uses rollback journal mode so reopening it never
            // expects or depends on WAL sidecar files.
            using var modeCmd = destination.CreateCommand();
            modeCmd.CommandText = "PRAGMA journal_mode = DELETE;";
            await modeCmd.ExecuteNonQueryAsync(ct);

            await destination.CloseAsync();
            await source.CloseAsync();
        }

        TryDeleteQuietly(destinationPath + "-wal");
        TryDeleteQuietly(destinationPath + "-shm");
        TryDeleteQuietly(destinationPath + "-journal");
    }

    private static void CreatePrivateEmptyFile(string path, FileMode mode)
    {
        var dir = Path.GetDirectoryName(path);
        if (dir is not null && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        if (!OperatingSystem.IsWindows())
        {
            using var fs = new FileStream(path, new FileStreamOptions
            {
                Mode = mode,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = PrivateUnixMode
            });
        }
        else
        {
            using var fs = new FileStream(path, mode, FileAccess.Write, FileShare.None);
        }
    }

    private static string ResolveComparablePath(string path)
    {
        var full = Path.GetFullPath(path);
        try
        {
            if (PathExistsOrIsLink(full))
            {
                var resolved = File.ResolveLinkTarget(full, returnFinalTarget: true);
                if (resolved is not null)
                    return Path.GetFullPath(resolved.FullName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Fall back to normalized full path if link resolution is unavailable.
        }

        return full;
    }

    private static bool PathExistsOrIsLink(string path)
    {
        if (Path.Exists(path))
            return true;

        try
        {
            return new FileInfo(path).LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static void TryDeleteFileAndSidecarsQuietly(string path)
    {
        foreach (var candidate in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
            TryDeleteQuietly(candidate);
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup of temporary files.
        }
    }

    private sealed class SemaphoreLease : IDisposable
    {
        private SemaphoreSlim? _semaphore;

        public SemaphoreLease(SemaphoreSlim semaphore) => _semaphore = semaphore;

        public void Dispose() => Interlocked.Exchange(ref _semaphore, null)?.Release();
    }

    private sealed class DatabaseWriteLock : IAsyncDisposable
    {
        private readonly string _path;
        private readonly ConcurrentDictionary<string, DatabaseWriteLock> _registry;
        private SqliteConnection? _connection;

        public DatabaseWriteLock(
            string path,
            SqliteConnection connection,
            ConcurrentDictionary<string, DatabaseWriteLock> registry)
        {
            _path = path;
            _connection = connection;
            _registry = registry;
        }

        public async ValueTask DisposeAsync()
        {
            var conn = Interlocked.Exchange(ref _connection, null);
            if (conn is null)
                return;

            _registry.TryRemove(new KeyValuePair<string, DatabaseWriteLock>(_path, this));

            try
            {
                if (conn.State == System.Data.ConnectionState.Open)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "ROLLBACK;";
                    await cmd.ExecuteNonQueryAsync();
                }
            }
            catch
            {
                // Best-effort rollback before closing the lock connection.
            }
            finally
            {
                await conn.DisposeAsync();
            }
        }
    }
}
