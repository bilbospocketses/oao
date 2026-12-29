using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using oao.Web;
using oao.Web.Data;
using oao.Web.Data.Entities;
using oao.Web.Services;

namespace oao.Tests.Services;

/// <summary>
/// End-to-end verification of real SQLite database encryption via SQLite3 Multiple Ciphers
/// in SQLCipher 4 format, backward compatibility with legacy SQLCipher 4 databases,
/// plain-database operation without a key, clear key-failure messages, and single-provider enforcement.
/// </summary>
[Collection(SqlitePoolCollection.Name)]
public sealed class DatabaseEncryptionTests : IDisposable
{
    private const string LegacyFixtureRelativePath = "TestData/sqlcipher4-legacy-fixture.db";
    private const string LegacyFixturePassphrase = "fixture-sqlcipher4-passphrase";

    private readonly string _folder = Directory.CreateTempSubdirectory("oao-db-enc-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void BuildContainsExactlyOneSqliteProvider_Sqlite3MultipleCiphers()
    {
        var depsPath = Path.Combine(AppContext.BaseDirectory, "oao.Tests.deps.json");
        Assert.True(File.Exists(depsPath), $"Expected deps.json at '{depsPath}'.");

        using var doc = JsonDocument.Parse(File.ReadAllText(depsPath));
        var audit = AuditSqliteProviders(doc);

        Assert.Equal(["SQLite3MC.PCLRaw.bundle/2.8.0"], audit.Bundles);
        Assert.Equal(["SQLite3MC.PCLRaw.provider/2.8.0"], audit.Providers);
        Assert.Equal(["SQLite3MC.PCLRaw.lib/2.8.0"], audit.NativeLibs);
        Assert.Empty(audit.UnexpectedSqlitePackages);
        Assert.Empty(audit.UnexpectedNativeLibraries);

        // Verify the live loaded native engine is SQLite3 Multiple Ciphers 2.8.0 on SQLite 3.54.1
        using var conn = SqliteDatabaseConfig.CreateConnection("Data Source=:memory:");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT sqlite_version(), sqlite3mc_version();";
        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal("3.54.1", reader.GetString(0));
        Assert.Equal("SQLite3 Multiple Ciphers 2.8.0", reader.GetString(1));
    }

    [Fact]
    public void SingleProviderAudit_FlagsWhenSecondSqliteProviderEntersBuild()
    {
        const string syntheticDepsJson = """
            {
              "targets": {
                ".NETCoreApp,Version=v10.0": {
                  "SQLite3MC.PCLRaw.lib/2.8.0": {
                    "runtimeTargets": {
                      "runtimes/linux-x64/native/libsqlite3mc.so": { "assetType": "native" }
                    }
                  },
                  "SQLitePCLRaw.lib.e_sqlite3/2.1.14": {
                    "runtimeTargets": {
                      "runtimes/linux-x64/native/libe_sqlite3.so": { "assetType": "native" }
                    }
                  }
                }
              },
              "libraries": {
                "SQLite3MC.PCLRaw.bundle/2.8.0": { "type": "package" },
                "SQLite3MC.PCLRaw.provider/2.8.0": { "type": "package" },
                "SQLite3MC.PCLRaw.lib/2.8.0": { "type": "package" },
                "SQLitePCLRaw.bundle_e_sqlite3/2.1.14": { "type": "package" },
                "SQLitePCLRaw.lib.e_sqlite3/2.1.14": { "type": "package" }
              }
            }
            """;

        using var doc = JsonDocument.Parse(syntheticDepsJson);
        var audit = AuditSqliteProviders(doc);

        Assert.Contains("SQLitePCLRaw.bundle_e_sqlite3/2.1.14", audit.Bundles);
        Assert.Contains("SQLitePCLRaw.lib.e_sqlite3/2.1.14", audit.NativeLibs);
        Assert.Contains("SQLitePCLRaw.bundle_e_sqlite3/2.1.14", audit.UnexpectedSqlitePackages);
        Assert.Contains("SQLitePCLRaw.lib.e_sqlite3/2.1.14", audit.UnexpectedSqlitePackages);
        Assert.Contains("runtimes/linux-x64/native/libe_sqlite3.so", audit.UnexpectedNativeLibraries);
    }

    [Fact]
    public async Task EncryptDatabase_RealDatabase_EncryptsHeaderAndReopensWithKey()
    {
        var dbPath = Path.Combine(_folder, "real-app.db");
        await SeedRealAppDatabaseAsync(dbPath);
        Assert.True(SqliteDatabaseConfig.HasPlainSqliteHeader(dbPath));

        var key = SetupSettingsService.GenerateDatabaseKey();
        var service = CreateSettingsService();
        var plainBackupPath = await service.CreatePlainDatabaseBackupAsync(dbPath);

        await service.EncryptDatabaseAsync(dbPath, key, unlockedCopyPath: plainBackupPath);
        await service.DeletePlainDatabaseBackupAsync(plainBackupPath);
        SqliteConnection.ClearAllPools();

        // First 16 bytes must NOT be the plain SQLite header ("SQLite format 3\0")
        Assert.False(SqliteDatabaseConfig.HasPlainSqliteHeader(dbPath));

        // Reopen with the key through EF Core using the shared SQLCipher 4 config and read the old rows
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(dbPath, key, pooling: false))
            .Options;
        await using var reopened = new AppDbContext(options);

        var profile = await reopened.ModelProfiles.SingleAsync();
        Assert.Equal("fixture-model", profile.Name);
        Assert.Equal(9001, profile.HostPort);

        var user = await reopened.Users.SingleAsync();
        Assert.Equal("seed-admin", user.UserName);
        Assert.Equal("Seed Administrator", user.DisplayName);
    }

    [Fact]
    public async Task EncryptedDatabase_WithoutKey_DoesNotOpenAndGivesClearMessage()
    {
        var dbPath = Path.Combine(_folder, "requires-key.db");
        await SeedRealAppDatabaseAsync(dbPath);

        var key = SetupSettingsService.GenerateDatabaseKey();
        var service = CreateSettingsService();
        await service.EncryptDatabaseAsync(dbPath, key);
        SqliteConnection.ClearAllPools();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SqliteDatabaseConfig.OpenVerifiedConnectionAsync(dbPath, password: null, pooling: false));

        Assert.Contains("no encryption key was provided", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("oao:DatabaseKey", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(key, ex.Message, StringComparison.Ordinal);
        if (ex.InnerException is not null)
            Assert.DoesNotContain(key, ex.InnerException.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EncryptedDatabase_WithWrongKey_DoesNotOpenAndGivesClearMessage()
    {
        var dbPath = Path.Combine(_folder, "wrong-key.db");
        await SeedRealAppDatabaseAsync(dbPath);

        var realKey = SetupSettingsService.GenerateDatabaseKey();
        var wrongKey = SetupSettingsService.GenerateDatabaseKey();
        var service = CreateSettingsService();
        await service.EncryptDatabaseAsync(dbPath, realKey);
        SqliteConnection.ClearAllPools();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SqliteDatabaseConfig.OpenVerifiedConnectionAsync(dbPath, password: wrongKey, pooling: false));

        Assert.Contains("encryption key is incorrect", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(realKey, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(wrongKey, ex.Message, StringComparison.Ordinal);
        if (ex.InnerException is not null)
        {
            Assert.DoesNotContain(realKey, ex.InnerException.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(wrongKey, ex.InnerException.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task OldSqlCipher4Fixture_OpensWithNewLibraryAndReadsRows()
    {
        var sourceFixture = Path.Combine(AppContext.BaseDirectory, LegacyFixtureRelativePath);
        Assert.True(File.Exists(sourceFixture), $"Missing legacy SQLCipher 4 fixture at '{sourceFixture}'.");

        var copyPath = Path.Combine(_folder, "legacy-copy.db");
        File.Copy(sourceFixture, copyPath, overwrite: true);

        // Confirm the legacy fixture is genuinely encrypted (not plain SQLite header)
        Assert.False(SqliteDatabaseConfig.HasPlainSqliteHeader(copyPath));

        // Must open with the new library using the shared SQLCipher 4 configuration
        await using (var conn = await SqliteDatabaseConfig.OpenVerifiedConnectionAsync(
            copyPath, LegacyFixturePassphrase, pooling: false))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Id, Label, Note FROM SampleEntries ORDER BY Id;";
            using var reader = await cmd.ExecuteReaderAsync();

            var rows = new List<(int Id, string Label, string Note)>();
            while (await reader.ReadAsync())
                rows.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));

            Assert.Equal(
                [(1, "alpha", "first made-up row"), (2, "beta", "second made-up row")],
                rows);
        }

        // Without key and with wrong key, the legacy fixture must also refuse to open with clear messages
        var noKeyEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SqliteDatabaseConfig.OpenVerifiedConnectionAsync(copyPath, password: null, pooling: false));
        Assert.Contains("no encryption key was provided", noKeyEx.Message, StringComparison.OrdinalIgnoreCase);

        var wrongKey = SetupSettingsService.GenerateDatabaseKey();
        var wrongKeyEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SqliteDatabaseConfig.OpenVerifiedConnectionAsync(copyPath, password: wrongKey, pooling: false));
        Assert.Contains("encryption key is incorrect", wrongKeyEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(wrongKey, wrongKeyEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlainDatabase_WithoutKey_ContinuesWorkingAsBefore()
    {
        var dbPath = Path.Combine(_folder, "plain-app.db");
        await SeedRealAppDatabaseAsync(dbPath);
        SqliteConnection.ClearAllPools();

        Assert.True(SqliteDatabaseConfig.HasPlainSqliteHeader(dbPath));

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(dbPath, password: null, pooling: false))
            .Options;
        await using var reopened = new AppDbContext(options);

        var profile = await reopened.ModelProfiles.SingleAsync();
        Assert.Equal("fixture-model", profile.Name);

        reopened.ModelProfiles.Add(new ModelProfile
        {
            Name = "second-model",
            CheckpointPath = Path.Combine(_folder, "Checkpoints", "second-model"),
            ImageTag = PlatformDefaults.DefaultImageTag,
            HostPort = 9002,
            Status = ModelStatus.Created
        });
        await reopened.SaveChangesAsync();

        Assert.Equal(2, await reopened.ModelProfiles.CountAsync());
        SqliteConnection.ClearAllPools();
        Assert.True(SqliteDatabaseConfig.HasPlainSqliteHeader(dbPath));
    }

    [Fact]
    public async Task EncryptDatabase_WithBusyWalReader_PreservesNewlyCommittedRows()
    {
        var dbPath = Path.Combine(_folder, "wal-busy-encrypt.db");
        await SeedRealAppDatabaseAsync(dbPath);

        // Put the database into WAL mode and hold an older read snapshot open so
        // PRAGMA wal_checkpoint(TRUNCATE) returns busy=1.
        await using var readerConn = SqliteDatabaseConfig.CreateConnectionForPath(dbPath, pooling: false);
        await readerConn.OpenAsync();
        using (var walCmd = readerConn.CreateCommand())
        {
            walCmd.CommandText = "PRAGMA journal_mode = WAL;";
            var mode = (string?)await walCmd.ExecuteScalarAsync();
            Assert.Equal("wal", mode, ignoreCase: true);
        }

        using var readerTx = readerConn.BeginTransaction(deferred: true);
        using (var readCmd = readerConn.CreateCommand())
        {
            readCmd.Transaction = readerTx;
            readCmd.CommandText = "SELECT count(*) FROM ModelProfiles;";
            Assert.Equal(1L, Convert.ToInt64(await readCmd.ExecuteScalarAsync()));
        }

        // Commit newer rows from another connection while the reader holds its old snapshot.
        var writerOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(dbPath, password: null, pooling: false))
            .Options;
        await using (var writerDb = new AppDbContext(writerOptions))
        {
            writerDb.ModelProfiles.Add(new ModelProfile
            {
                Name = "committed-wal-model",
                CheckpointPath = Path.Combine(_folder, "Checkpoints", "committed-wal-model"),
                ImageTag = PlatformDefaults.DefaultImageTag,
                HostPort = 9010,
                Status = ModelStatus.Created
            });
            writerDb.Users.Add(new AppUser
            {
                UserName = "wal-admin",
                NormalizedUserName = "WAL-ADMIN",
                DisplayName = "WAL Admin",
                CreatedAt = DateTimeOffset.UtcNow
            });
            await writerDb.SaveChangesAsync();
        }

        Assert.True(File.Exists(dbPath + "-wal"), "Expected uncommitted-to-main WAL frames while reader snapshot is open.");

        var key = SetupSettingsService.GenerateDatabaseKey();
        var service = CreateSettingsService();
        var plainBackupPath = await service.CreatePlainDatabaseBackupAsync(dbPath);

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(plainBackupPath));
        }

        if (OperatingSystem.IsWindows())
        {
            var refusal = await Assert.ThrowsAnyAsync<Exception>(
                () => service.EncryptDatabaseAsync(dbPath, key, unlockedCopyPath: plainBackupPath));
            Assert.True(
                refusal is IOException or UnauthorizedAccessException,
                $"Expected IOException or UnauthorizedAccessException on Windows while reader is open, got {refusal.GetType().FullName}: {refusal.Message}");

            Assert.True(SqliteDatabaseConfig.HasPlainSqliteHeader(dbPath));
            Assert.False(File.Exists(dbPath + ".encrypted"));
            Assert.True(File.Exists(plainBackupPath));

            var intactOptions = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(dbPath, password: null, pooling: false))
                .Options;
            await using (var intact = new AppDbContext(intactOptions))
            {
                var intactProfiles = await intact.ModelProfiles.Select(p => p.Name).OrderBy(n => n).ToListAsync();
                Assert.Equal(["committed-wal-model", "fixture-model"], intactProfiles);

                var intactUsers = await intact.Users.Select(u => u.UserName).OrderBy(n => n).ToListAsync();
                Assert.Equal(["seed-admin", "wal-admin"], intactUsers);
            }

            readerTx.Dispose();
            await readerConn.CloseAsync();
            SqliteConnection.ClearAllPools();

            await service.EncryptDatabaseAsync(dbPath, key, unlockedCopyPath: plainBackupPath);
            await service.DeletePlainDatabaseBackupAsync(plainBackupPath);
        }
        else
        {
            await service.EncryptDatabaseAsync(dbPath, key, unlockedCopyPath: plainBackupPath);
            await service.DeletePlainDatabaseBackupAsync(plainBackupPath);

            readerTx.Dispose();
            await readerConn.CloseAsync();
        }

        SqliteConnection.ClearAllPools();

        Assert.False(SqliteDatabaseConfig.HasPlainSqliteHeader(dbPath));

        var reopenedOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(dbPath, key, pooling: false))
            .Options;
        await using var reopened = new AppDbContext(reopenedOptions);

        var profileNames = await reopened.ModelProfiles.Select(p => p.Name).OrderBy(n => n).ToListAsync();
        Assert.Equal(["committed-wal-model", "fixture-model"], profileNames);

        var userNames = await reopened.Users.Select(u => u.UserName).OrderBy(n => n).ToListAsync();
        Assert.Equal(["seed-admin", "wal-admin"], userNames);
    }

    [Fact]
    public async Task EncryptDatabase_DirectCallWithBusyWalReader_PreservesNewlyCommittedRows()
    {
        var dbPath = Path.Combine(_folder, "wal-busy-direct-encrypt.db");
        await SeedRealAppDatabaseAsync(dbPath);

        await using var readerConn = SqliteDatabaseConfig.CreateConnectionForPath(dbPath, pooling: false);
        await readerConn.OpenAsync();
        using (var walCmd = readerConn.CreateCommand())
        {
            walCmd.CommandText = "PRAGMA journal_mode = WAL;";
            var mode = (string?)await walCmd.ExecuteScalarAsync();
            Assert.Equal("wal", mode, ignoreCase: true);
        }

        using var readerTx = readerConn.BeginTransaction(deferred: true);
        using (var readCmd = readerConn.CreateCommand())
        {
            readCmd.Transaction = readerTx;
            readCmd.CommandText = "SELECT count(*) FROM ModelProfiles;";
            Assert.Equal(1L, Convert.ToInt64(await readCmd.ExecuteScalarAsync()));
        }

        var writerOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(dbPath, password: null, pooling: false))
            .Options;
        await using (var writerDb = new AppDbContext(writerOptions))
        {
            writerDb.ModelProfiles.Add(new ModelProfile
            {
                Name = "committed-direct-wal-model",
                CheckpointPath = Path.Combine(_folder, "Checkpoints", "committed-direct-wal-model"),
                ImageTag = PlatformDefaults.DefaultImageTag,
                HostPort = 9011,
                Status = ModelStatus.Created
            });
            await writerDb.SaveChangesAsync();
        }

        var key = SetupSettingsService.GenerateDatabaseKey();
        var service = CreateSettingsService();

        if (OperatingSystem.IsWindows())
        {
            var refusal = await Assert.ThrowsAnyAsync<Exception>(
                () => service.EncryptDatabaseAsync(dbPath, key));
            Assert.True(
                refusal is IOException or UnauthorizedAccessException,
                $"Expected IOException or UnauthorizedAccessException on Windows while reader is open, got {refusal.GetType().FullName}: {refusal.Message}");

            Assert.True(SqliteDatabaseConfig.HasPlainSqliteHeader(dbPath));
            Assert.False(File.Exists(dbPath + ".encrypted"));

            var intactOptions = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(dbPath, password: null, pooling: false))
                .Options;
            await using (var intact = new AppDbContext(intactOptions))
            {
                var intactProfiles = await intact.ModelProfiles.Select(p => p.Name).OrderBy(n => n).ToListAsync();
                Assert.Equal(["committed-direct-wal-model", "fixture-model"], intactProfiles);

                var intactUsers = await intact.Users.Select(u => u.UserName).OrderBy(n => n).ToListAsync();
                Assert.Equal(["seed-admin"], intactUsers);
            }

            readerTx.Dispose();
            await readerConn.CloseAsync();
            SqliteConnection.ClearAllPools();

            await service.EncryptDatabaseAsync(dbPath, key);
        }
        else
        {
            await service.EncryptDatabaseAsync(dbPath, key);

            readerTx.Dispose();
            await readerConn.CloseAsync();
        }

        SqliteConnection.ClearAllPools();

        Assert.False(SqliteDatabaseConfig.HasPlainSqliteHeader(dbPath));

        var reopenedOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(dbPath, key, pooling: false))
            .Options;
        await using var reopened = new AppDbContext(reopenedOptions);

        var profileNames = await reopened.ModelProfiles.Select(p => p.Name).OrderBy(n => n).ToListAsync();
        Assert.Equal(["committed-direct-wal-model", "fixture-model"], profileNames);
    }

    [Fact]
    public async Task DatabaseWriteLock_BlocksConcurrentWritersWhilePermittingWalReadersAndBackup()
    {
        var dbPath = Path.Combine(_folder, "wal-write-lock.db");
        await SeedRealAppDatabaseAsync(dbPath);

        await using var readerConn = SqliteDatabaseConfig.CreateConnectionForPath(dbPath, pooling: false);
        await readerConn.OpenAsync();
        using (var walCmd = readerConn.CreateCommand())
        {
            walCmd.CommandText = "PRAGMA journal_mode = WAL;";
            await walCmd.ExecuteScalarAsync();
        }

        using var readerTx = readerConn.BeginTransaction(deferred: true);
        using (var readCmd = readerConn.CreateCommand())
        {
            readCmd.Transaction = readerTx;
            readCmd.CommandText = "SELECT count(*) FROM ModelProfiles;";
            Assert.Equal(1L, Convert.ToInt64(await readCmd.ExecuteScalarAsync()));
        }

        var service = CreateSettingsService();
        await using (await service.AcquireDatabaseWriteLockAsync(dbPath))
        {
            // Backup succeeds even while the write lock and WAL reader are both active.
            var backupPath = await service.CreatePlainDatabaseBackupAsync(dbPath);
            Assert.True(File.Exists(backupPath));
            await service.DeletePlainDatabaseBackupAsync(backupPath);

            // A concurrent writer on another connection cannot start a write transaction while locked.
            await using var competingWriter = SqliteDatabaseConfig.CreateConnectionForPath(dbPath, pooling: false);
            await competingWriter.OpenAsync();
            var rc = SQLitePCL.raw.sqlite3_exec(competingWriter.Handle!, "BEGIN IMMEDIATE;");
            Assert.Equal(SQLitePCL.raw.SQLITE_BUSY, rc);
        }
    }

    [Fact]
    public async Task CopyDatabaseToNewPath_RefusesOccupiedTargetAndOrphanSidecar_WithoutModifyingBytes()
    {
        var sourcePath = Path.Combine(_folder, "copy-src.db");
        await SeedRealAppDatabaseAsync(sourcePath);

        var occupiedTarget = Path.Combine(_folder, "copy-occupied.db");
        var occupiedBytes = System.Text.Encoding.UTF8.GetBytes("existing-db-must-stay-untouched");
        await File.WriteAllBytesAsync(occupiedTarget, occupiedBytes);

        var service = CreateSettingsService();
        var ex = await Assert.ThrowsAsync<IOException>(
            () => service.CopyDatabaseToNewPathAsync(sourcePath, occupiedTarget, allowOverwriteOwnCopy: false));
        Assert.Contains(occupiedTarget, ex.Message, StringComparison.Ordinal);
        Assert.Equal(occupiedBytes, await File.ReadAllBytesAsync(occupiedTarget));

        var orphanBase = Path.Combine(_folder, "copy-orphan-sidecar.db");
        var orphanWal = orphanBase + "-wal";
        var walBytes = System.Text.Encoding.UTF8.GetBytes("orphan-wal-bytes");
        await File.WriteAllBytesAsync(orphanWal, walBytes);

        var walEx = await Assert.ThrowsAsync<IOException>(
            () => service.CopyDatabaseToNewPathAsync(sourcePath, orphanBase, allowOverwriteOwnCopy: false));
        Assert.Contains(orphanWal, walEx.Message, StringComparison.Ordinal);
        Assert.Equal(walBytes, await File.ReadAllBytesAsync(orphanWal));
        Assert.False(File.Exists(orphanBase));
    }

    [Theory]
    [InlineData("-wal")]
    [InlineData("-shm")]
    public async Task CopyDatabaseToNewPath_SidecarAppearsAfterReservation_RefusesAndPreservesSidecarBytes(string suffix)
    {
        var sourcePath = Path.Combine(_folder, "copy-race-src-" + suffix.TrimStart('-') + ".db");
        await SeedRealAppDatabaseAsync(sourcePath);

        var targetBase = Path.Combine(_folder, "copy-race-target-" + suffix.TrimStart('-') + ".db");
        var sidecarPath = targetBase + suffix;
        var sidecarBytes = System.Text.Encoding.UTF8.GetBytes("foreign-sidecar-bytes-" + suffix + "-0123456789");

        var service = CreateSettingsService();
        service.OnAfterReserveCopyTarget = reservedPath =>
            File.WriteAllBytes(reservedPath + suffix, sidecarBytes);

        var ex = await Assert.ThrowsAsync<IOException>(
            () => service.CopyDatabaseToNewPathAsync(sourcePath, targetBase, allowOverwriteOwnCopy: false));

        Assert.Contains(sidecarPath, ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(targetBase), "The empty file reserved by this call must be removed.");
        Assert.True(File.Exists(sidecarPath), "A foreign sidecar that appeared after reservation must not be deleted.");
        Assert.Equal(sidecarBytes, await File.ReadAllBytesAsync(sidecarPath));
    }

    [Fact]
    public async Task EfCoreMigrationOnEncryptedDatabase_WithoutOrWithWrongKey_TranslatesToClearFailure()
    {
        var dbPath = Path.Combine(_folder, "ef-migrate-locked.db");
        await SeedRealAppDatabaseAsync(dbPath);

        var realKey = SetupSettingsService.GenerateDatabaseKey();
        var wrongKey = SetupSettingsService.GenerateDatabaseKey();
        var service = CreateSettingsService();
        await service.EncryptDatabaseAsync(dbPath, realKey);
        SqliteConnection.ClearAllPools();

        // Missing key through StartupTasks.MigrateDatabaseAsync
        var noKeyOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(dbPath, password: null, pooling: false))
            .Options;
        await using (var noKeyDb = new AppDbContext(noKeyOptions))
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => StartupTasks.MigrateDatabaseAsync(noKeyDb, hasKey: false));
            Assert.Contains("no encryption key was provided", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(realKey, ex.Message, StringComparison.Ordinal);
            if (ex.InnerException is not null)
                Assert.DoesNotContain(realKey, ex.InnerException.Message, StringComparison.Ordinal);
        }

        // Wrong key through StartupTasks.MigrateDatabaseAsync
        var wrongKeyOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(dbPath, password: wrongKey, pooling: false))
            .Options;
        await using (var wrongKeyDb = new AppDbContext(wrongKeyOptions))
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => StartupTasks.MigrateDatabaseAsync(wrongKeyDb, hasKey: true));
            Assert.Contains("encryption key is incorrect", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(realKey, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(wrongKey, ex.Message, StringComparison.Ordinal);
            if (ex.InnerException is not null)
            {
                Assert.DoesNotContain(realKey, ex.InnerException.Message, StringComparison.Ordinal);
                Assert.DoesNotContain(wrongKey, ex.InnerException.Message, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task EncryptDatabase_ClearsPooledConnectionsBeforeEachMoveRetry()
    {
        var dbPath = Path.Combine(_folder, "pool-retry-encrypt.db");
        await SeedRealAppDatabaseAsync(dbPath);

        var key = SetupSettingsService.GenerateDatabaseKey();
        var attempts = 0;
        var fdsOnSecondAttempt = -1;

        var service = CreateMoveInterceptingSettingsService((src, dst, overwrite, baseMove) =>
        {
            attempts++;
            if (attempts == 1)
            {
                using (var pooled = SqliteDatabaseConfig.CreateConnectionForPath(dbPath, pooling: true))
                {
                    pooled.Open();
                    using var cmd = pooled.CreateCommand();
                    cmd.CommandText = "SELECT count(*) FROM sqlite_master;";
                    _ = cmd.ExecuteScalar();
                }

                if (OperatingSystem.IsLinux())
                {
                    Assert.True(
                        CountOpenProcessFdsForFile(dbPath) > 0,
                        "Expected pooled SQLite connection to keep an open handle to the database file.");
                }

                throw new IOException("Simulated transient sharing violation on first move attempt.");
            }

            if (OperatingSystem.IsLinux())
            {
                fdsOnSecondAttempt = CountOpenProcessFdsForFile(dbPath);
                Assert.Equal(0, fdsOnSecondAttempt);
            }

            baseMove(src, dst, overwrite);
        });

        var plainBackupPath = await service.CreatePlainDatabaseBackupAsync(dbPath);
        await service.EncryptDatabaseAsync(dbPath, key, unlockedCopyPath: plainBackupPath);
        await service.DeletePlainDatabaseBackupAsync(plainBackupPath);
        SqliteConnection.ClearAllPools();

        Assert.Equal(2, attempts);
        if (OperatingSystem.IsLinux())
            Assert.Equal(0, fdsOnSecondAttempt);

        Assert.False(SqliteDatabaseConfig.HasPlainSqliteHeader(dbPath));
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(dbPath, key, pooling: false))
            .Options;
        await using var reopened = new AppDbContext(options);
        Assert.Equal("fixture-model", (await reopened.ModelProfiles.SingleAsync()).Name);
        Assert.Equal("seed-admin", (await reopened.Users.SingleAsync()).UserName);
    }

    [Fact]
    public async Task RestorePlainDatabaseBackup_ClearsPooledConnectionsBeforeEachMoveRetry()
    {
        var dbPath = Path.Combine(_folder, "pool-retry-restore.db");
        await SeedRealAppDatabaseAsync(dbPath);

        var key = SetupSettingsService.GenerateDatabaseKey();
        var setupService = CreateSettingsService();
        var plainBackupPath = await setupService.CreatePlainDatabaseBackupAsync(dbPath);
        await setupService.EncryptDatabaseAsync(dbPath, key, unlockedCopyPath: plainBackupPath);
        SqliteConnection.ClearAllPools();
        Assert.False(SqliteDatabaseConfig.HasPlainSqliteHeader(dbPath));

        var attempts = 0;
        var fdsOnSecondAttempt = -1;

        var restoreService = CreateMoveInterceptingSettingsService((src, dst, overwrite, baseMove) =>
        {
            attempts++;
            if (attempts == 1)
            {
                using (var pooled = SqliteDatabaseConfig.CreateConnectionForPath(dbPath, key, pooling: true))
                {
                    pooled.Open();
                    using var cmd = pooled.CreateCommand();
                    cmd.CommandText = "SELECT count(*) FROM sqlite_master;";
                    _ = cmd.ExecuteScalar();
                }

                if (OperatingSystem.IsLinux())
                {
                    Assert.True(
                        CountOpenProcessFdsForFile(dbPath) > 0,
                        "Expected pooled SQLite connection to keep an open handle to the database file.");
                }

                throw new IOException("Simulated transient sharing violation on first restore attempt.");
            }

            if (OperatingSystem.IsLinux())
            {
                fdsOnSecondAttempt = CountOpenProcessFdsForFile(dbPath);
                Assert.Equal(0, fdsOnSecondAttempt);
            }

            baseMove(src, dst, overwrite);
        });

        await restoreService.RestorePlainDatabaseBackupAsync(dbPath, plainBackupPath);
        SqliteConnection.ClearAllPools();

        Assert.Equal(2, attempts);
        if (OperatingSystem.IsLinux())
            Assert.Equal(0, fdsOnSecondAttempt);

        Assert.True(SqliteDatabaseConfig.HasPlainSqliteHeader(dbPath));
        Assert.False(File.Exists(plainBackupPath));
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(dbPath, password: null, pooling: false))
            .Options;
        await using var reopened = new AppDbContext(options);
        Assert.Equal("fixture-model", (await reopened.ModelProfiles.SingleAsync()).Name);
        Assert.Equal("seed-admin", (await reopened.Users.SingleAsync()).UserName);
    }

    private async Task SeedRealAppDatabaseAsync(string dbPath)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(dbPath, password: null, pooling: false))
            .Options;

        await using var db = new AppDbContext(options);
        await db.Database.MigrateAsync();

        db.ModelProfiles.Add(new ModelProfile
        {
            Name = "fixture-model",
            CheckpointPath = Path.Combine(_folder, "Checkpoints", "fixture-model"),
            ImageTag = PlatformDefaults.DefaultImageTag,
            HostPort = 9001,
            Status = ModelStatus.Created
        });
        db.Users.Add(new AppUser
        {
            UserName = "seed-admin",
            NormalizedUserName = "SEED-ADMIN",
            DisplayName = "Seed Administrator",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        SqliteConnection.ClearAllPools();
    }

    private SetupSettingsService CreateSettingsService()
    {
        var env = new Mock<IWebHostEnvironment>();
        env.Setup(e => e.ContentRootPath).Returns(_folder);
        return new SetupSettingsService(
            env.Object,
            NullLogger<SetupSettingsService>.Instance,
            new EphemeralDataProtectionProvider());
    }

    private SetupSettingsService CreateMoveInterceptingSettingsService(
        Action<string, string, bool, Action<string, string, bool>> onMove)
    {
        var env = new Mock<IWebHostEnvironment>();
        env.Setup(e => e.ContentRootPath).Returns(_folder);
        return new MoveInterceptingSetupSettingsService(
            env.Object,
            NullLogger<SetupSettingsService>.Instance,
            new EphemeralDataProtectionProvider(),
            onMove);
    }

    private static int CountOpenProcessFdsForFile(string targetPath)
    {
        var fullTarget = Path.GetFullPath(targetPath);
        var resolved = File.ResolveLinkTarget(fullTarget, returnFinalTarget: true);
        var expectedPath = resolved is not null ? Path.GetFullPath(resolved.FullName) : fullTarget;

        var count = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
        {
            try
            {
                var linkTarget = new FileInfo(entry).LinkTarget;
                if (string.IsNullOrEmpty(linkTarget))
                    continue;

                if (string.Equals(linkTarget, expectedPath, StringComparison.Ordinal))
                    count++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ephemeral file descriptors (including the enumerator handle) may close mid-scan.
            }
        }

        return count;
    }

    private sealed class MoveInterceptingSetupSettingsService : SetupSettingsService
    {
        private readonly Action<string, string, bool, Action<string, string, bool>> _onMove;

        public MoveInterceptingSetupSettingsService(
            IWebHostEnvironment env,
            Microsoft.Extensions.Logging.ILogger<SetupSettingsService> logger,
            IDataProtectionProvider dataProtection,
            Action<string, string, bool, Action<string, string, bool>> onMove)
            : base(env, logger, dataProtection)
        {
            _onMove = onMove;
        }

        protected override void MoveFileCore(string sourcePath, string destinationPath, bool overwrite)
        {
            _onMove(sourcePath, destinationPath, overwrite, base.MoveFileCore);
        }
    }

    private sealed record SqliteProviderAudit(
        List<string> Bundles,
        List<string> Providers,
        List<string> NativeLibs,
        List<string> UnexpectedSqlitePackages,
        List<string> UnexpectedNativeLibraries);

    private static SqliteProviderAudit AuditSqliteProviders(JsonDocument depsDoc)
    {
        var bundles = new List<string>();
        var providers = new List<string>();
        var nativeLibs = new List<string>();
        var unexpectedPackages = new List<string>();
        var unexpectedNative = new List<string>();

        if (depsDoc.RootElement.TryGetProperty("libraries", out var libraries))
        {
            foreach (var lib in libraries.EnumerateObject())
            {
                var name = lib.Name;
                var pkgId = name.Split('/')[0];

                var isBundle = pkgId.StartsWith("SQLitePCLRaw.bundle_", StringComparison.OrdinalIgnoreCase)
                    || pkgId.Equals("SQLite3MC.PCLRaw.bundle", StringComparison.OrdinalIgnoreCase);
                var isProvider = pkgId.StartsWith("SQLitePCLRaw.provider.", StringComparison.OrdinalIgnoreCase)
                    || pkgId.Equals("SQLite3MC.PCLRaw.provider", StringComparison.OrdinalIgnoreCase);
                var isNativeLib = pkgId.StartsWith("SQLitePCLRaw.lib.", StringComparison.OrdinalIgnoreCase)
                    || pkgId.Equals("SQLite3MC.PCLRaw.lib", StringComparison.OrdinalIgnoreCase);

                if (isBundle)
                {
                    bundles.Add(name);
                    if (!pkgId.Equals("SQLite3MC.PCLRaw.bundle", StringComparison.OrdinalIgnoreCase))
                        unexpectedPackages.Add(name);
                }
                else if (isProvider)
                {
                    providers.Add(name);
                    if (!pkgId.Equals("SQLite3MC.PCLRaw.provider", StringComparison.OrdinalIgnoreCase))
                        unexpectedPackages.Add(name);
                }
                else if (isNativeLib)
                {
                    nativeLibs.Add(name);
                    if (!pkgId.Equals("SQLite3MC.PCLRaw.lib", StringComparison.OrdinalIgnoreCase))
                        unexpectedPackages.Add(name);
                }
            }
        }

        if (depsDoc.RootElement.TryGetProperty("targets", out var targets))
        {
            foreach (var target in targets.EnumerateObject())
            {
                foreach (var pkg in target.Value.EnumerateObject())
                {
                    if (!pkg.Value.TryGetProperty("runtimeTargets", out var runtimeTargets))
                        continue;

                    foreach (var rt in runtimeTargets.EnumerateObject())
                    {
                        var assetPath = rt.Name;
                        if (assetPath.Contains("e_sqlite3", StringComparison.OrdinalIgnoreCase) ||
                            assetPath.Contains("e_sqlcipher", StringComparison.OrdinalIgnoreCase) ||
                            (assetPath.Contains("sqlite", StringComparison.OrdinalIgnoreCase) &&
                             !assetPath.Contains("sqlite3mc", StringComparison.OrdinalIgnoreCase)))
                        {
                            unexpectedNative.Add(assetPath);
                        }
                    }
                }
            }
        }

        return new SqliteProviderAudit(bundles, providers, nativeLibs, unexpectedPackages, unexpectedNative);
    }
}

/// <summary>
/// Tests that expect a pooled connection to keep its file open. They run with no other class beside them,
/// because <see cref="SqliteConnection.ClearAllPools"/>, which other classes call, empties every pool of the process.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SqlitePoolCollection
{
    public const string Name = "SQLite connection pools";
}
