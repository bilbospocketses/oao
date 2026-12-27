using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Bunit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using oao.Web;
using oao.Web.Components.Pages;
using oao.Web.Components.Pages.Admin;
using oao.Web.Data;
using oao.Web.Data.Entities;
using oao.Web.Services;

namespace oao.Tests.Components;

/// <summary>What the setup and the settings page write to appsettings.json.</summary>
public sealed class SettingsFileTests : IDisposable
{
    private const string CurrentAcme = """{ "EmailAddress": "" }""";
    private const string OldAcme =
        """{ "AcceptTermsOfService": true, "DomainNames": [ "old.example.com" ], "EmailAddress": "" }""";

    private readonly string _folder = Directory.CreateTempSubdirectory("oao-settings-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task Setup_WritesTheDomainAndTheEmailAddressOnly()
    {
        WriteSettings(CurrentAcme);

        await SaveSetupAsync("new.example.com", "admin@example.com");

        var root = ReadSettings();
        Assert.Equal("new.example.com", (string?)root["oao"]!["Domain"]);
        AssertJson("""{ "EmailAddress": "admin@example.com" }""", root["Acme"]);
    }

    [Fact]
    public async Task Setup_WithoutADomain_LeavesTheEmailAddressEmpty()
    {
        WriteSettings(CurrentAcme);

        await SaveSetupAsync(domain: null, email: null);

        AssertJson(CurrentAcme, ReadSettings()["Acme"]);
    }

    [Fact]
    public async Task Setup_AcceptsAnOlderFile()
    {
        WriteSettings(OldAcme);

        await SaveSetupAsync("new.example.com", "admin@example.com");

        var root = ReadSettings();
        Assert.Equal("new.example.com", (string?)root["oao"]!["Domain"]);
        Assert.Equal("admin@example.com", (string?)root["Acme"]!["EmailAddress"]);
    }

    [Theory]
    [InlineData(CurrentAcme)]
    [InlineData(OldAcme)]
    public async Task SettingsPage_ChangesTheDomainOnly(string acme)
    {
        WriteSettings(acme);
        var expected = ReadSettings();
        expected["oao"]!["Domain"] = "new.example.com";

        await using var context = new BunitContext();
        context.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        context.Services.AddSingleton(CreateEnvironment());
        var page = context.Render<AdminSettings>();
        page.Find("input").Change("new.example.com");
        await page.Find("button").ClickAsync();

        Assert.Contains("Domain saved.", page.Markup);
        AssertJson(expected.ToJsonString(), ReadSettings());
    }

    [Fact]
    public async Task Setup_WritesSettingsAtomically_WithoutTruncatingExistingFile()
    {
        WriteSettings(CurrentAcme);
        var originalContent = File.ReadAllText(SettingsPath);

        if (!OperatingSystem.IsWindows())
        {
            using var existingHandle = new FileStream(
                SettingsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            await SaveSetupAsync("atomic.example.com", "admin@example.com");

            existingHandle.Position = 0;
            using var reader = new StreamReader(existingHandle, Encoding.UTF8);
            var contentFromOldInode = await reader.ReadToEndAsync();
            Assert.Equal(originalContent, contentFromOldInode);
        }
        else
        {
            await SaveSetupAsync("atomic.example.com", "admin@example.com");
        }

        Assert.Equal("atomic.example.com", (string?)ReadSettings()["oao"]!["Domain"]);
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
    }

    [Fact]
    public async Task SettingsPage_WritesSettingsAtomically_WithoutTruncatingExistingFile()
    {
        WriteSettings(CurrentAcme);
        var originalContent = File.ReadAllText(SettingsPath);

        await using var context = new BunitContext();
        context.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        context.Services.AddSingleton(CreateEnvironment());
        var page = context.Render<AdminSettings>();
        page.Find("input").Change("atomic-admin.example.com");

        if (!OperatingSystem.IsWindows())
        {
            using var existingHandle = new FileStream(
                SettingsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            await page.Find("button").ClickAsync();

            existingHandle.Position = 0;
            using var reader = new StreamReader(existingHandle, Encoding.UTF8);
            var contentFromOldInode = await reader.ReadToEndAsync();
            Assert.Equal(originalContent, contentFromOldInode);
        }
        else
        {
            await page.Find("button").ClickAsync();
        }

        Assert.Contains("Domain saved.", page.Markup);
        Assert.Equal("atomic-admin.example.com", (string?)ReadSettings()["oao"]!["Domain"]);
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
    }

    [Fact]
    public async Task Setup_FailedEncryption_SavesChosenSettingsWithoutKey_AndShowsWarningOnStep7()
    {
        WriteSettings(CurrentAcme);
        var dbPath = Path.Combine(_folder, "corrupt.db");
        await File.WriteAllTextAsync(dbPath, "this-is-not-a-valid-sqlite-database");

        var (context, page) = await CreateSetupAtStep6Async(
            dbPath,
            "super-secret-key-123",
            portStart: 9101,
            portEnd: 9199,
            domain: "chosen.example.com",
            email: "ops@chosen.example.com");
        await using (context)
        {
            await page.Find("button").ClickAsync();

            Assert.Contains("Setup Complete", page.Markup);
            Assert.Contains("Database encryption failed:", page.Markup);
            Assert.DoesNotContain("You can retry encryption manually after restarting", page.Markup);
            Assert.DoesNotContain("Enabled (SQLCipher)", page.Markup);

            var root = ReadSettings();
            Assert.Equal("", (string?)root["oao"]!["DatabaseKey"]);
            Assert.Equal(_folder, (string?)root["oao"]!["DataRoot"]);
            Assert.Equal(9101, (int?)root["oao"]!["PortRange"]!["Start"]);
            Assert.Equal(9199, (int?)root["oao"]!["PortRange"]!["End"]);
            Assert.Equal("chosen.example.com", (string?)root["oao"]!["Domain"]);
            Assert.Equal("ops@chosen.example.com", (string?)root["Acme"]!["EmailAddress"]);
            Assert.Equal($"Data Source={Path.GetFullPath(dbPath)}", (string?)root["ConnectionStrings"]!["Default"]);
        }
    }

    [Fact]
    public async Task Setup_MissingDatabase_FailsEncryption_SavesChosenSettingsWithoutKey()
    {
        WriteSettings(CurrentAcme);
        var missingDbPath = Path.Combine(_folder, "does-not-exist.db");

        var (context, page) = await CreateSetupAtStep6Async(
            missingDbPath,
            "super-secret-key-123",
            domain: "missing-db.example.com",
            email: "admin@missing-db.example.com");
        await using (context)
        {
            await page.Find("button").ClickAsync();

            Assert.Contains("Setup Complete", page.Markup);
            Assert.Contains("Database encryption failed:", page.Markup);
            Assert.DoesNotContain("You can retry encryption manually after restarting", page.Markup);

            var root = ReadSettings();
            Assert.Equal("", (string?)root["oao"]!["DatabaseKey"]);
            Assert.Equal("missing-db.example.com", (string?)root["oao"]!["Domain"]);
            Assert.Equal("admin@missing-db.example.com", (string?)root["Acme"]!["EmailAddress"]);
        }
    }

    [Fact]
    public async Task Setup_SaveSettingsFailsAfterEncryption_RestoresPlainDatabaseAndAllowsRetry()
    {
        WriteSettings(CurrentAcme);
        var dbPath = Path.Combine(_folder, "retryable.db");
        const string plainContent = "plain-database-content";
        const string encryptedContent = "encrypted-database-content";
        await File.WriteAllTextAsync(dbPath, plainContent);

        var key = SetupSettingsService.GenerateDatabaseKey();
        var dpProvider = new EphemeralDataProtectionProvider();
        var plainCopyPath = dbPath + ".unencrypted-copy";
        var plainCopyExistedDuringSave = false;
        var saveAttempts = 0;

        var service = new FaultInjectingSetupSettingsService(
            CreateEnvironment(),
            NullLogger<SetupSettingsService>.Instance,
            dpProvider,
            onEncrypt: (path, _, unlockedCopy) =>
            {
                // Real encryption replaces the target file with encrypted bytes while keeping the plain copy.
                File.WriteAllText(path, encryptedContent);
            },
            onSave: () =>
            {
                saveAttempts++;
                plainCopyExistedDuringSave = File.Exists(plainCopyPath);
                if (saveAttempts == 1)
                    throw new IOException("Simulated settings write failure");
            });

        var (context, page) = await CreateSetupAtStep6Async(dbPath, key, dpProvider, service);
        await using (context)
        {
            // First press: encryption succeeds, settings save fails -> plain DB restored
            await page.Find("button").ClickAsync();

            Assert.True(plainCopyExistedDuringSave, "Plain copy must remain beside the database until settings save returns.");
            Assert.Equal(plainContent, await File.ReadAllTextAsync(dbPath));
            Assert.False(File.Exists(plainCopyPath), "Plain copy must be moved back on save failure.");
            Assert.Contains("not encrypted", page.Markup, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("settings were not saved", page.Markup, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Setup Complete", page.Markup);
            Assert.Equal("", (string?)ReadSettings()["oao"]!["DatabaseKey"]);

            // Second press: settings save succeeds -> DB encrypted, key saved, plain copy removed
            await page.Find("button").ClickAsync();

            Assert.Contains("Setup Complete", page.Markup);
            Assert.Equal(encryptedContent, await File.ReadAllTextAsync(dbPath));
            Assert.False(File.Exists(plainCopyPath), "Plain copy must be removed after a successful save.");
            var protectedKey = (string?)ReadSettings()["oao"]!["DatabaseKey"];
            Assert.False(string.IsNullOrWhiteSpace(protectedKey));
            Assert.Equal(key, dpProvider.CreateProtector("DatabaseKey").Unprotect(protectedKey!));
        }
    }

    [Fact]
    public async Task Setup_SaveFailsAndRestoreFails_SecondPressDoesNotOverwritePlainCopy()
    {
        WriteSettings(CurrentAcme);
        var dbPath = Path.Combine(_folder, "double-fail.db");
        const string plainContent = "plain-database-content";
        const string encryptedContent = "encrypted-database-content";
        await File.WriteAllTextAsync(dbPath, plainContent);

        var key = SetupSettingsService.GenerateDatabaseKey();
        var dpProvider = new EphemeralDataProtectionProvider();
        var plainCopyPath = dbPath + ".unencrypted-copy";
        var saveAttempts = 0;
        var restoreAttempts = 0;
        var backupCreates = 0;

        var service = new FaultInjectingSetupSettingsService(
            CreateEnvironment(),
            NullLogger<SetupSettingsService>.Instance,
            dpProvider,
            onEncrypt: (path, _, _) => File.WriteAllText(path, encryptedContent),
            onSave: () =>
            {
                saveAttempts++;
                if (saveAttempts == 1)
                    throw new IOException("Simulated settings write failure");
            },
            onCreatePlainBackup: () => backupCreates++,
            onRestorePlainBackup: () =>
            {
                restoreAttempts++;
                if (restoreAttempts <= 2)
                    throw new IOException("Simulated restore lock failure");
            });

        var (context, page) = await CreateSetupAtStep6Async(dbPath, key, dpProvider, service);
        await using (context)
        {
            // Press 1: encryption succeeds, settings save fails, restore fails -> plain copy still holds plain content
            await page.Find("button").ClickAsync();

            Assert.Equal(1, backupCreates);
            Assert.Equal(1, restoreAttempts);
            Assert.True(File.Exists(plainCopyPath));
            Assert.Equal(plainContent, await File.ReadAllTextAsync(plainCopyPath));
            Assert.Equal(encryptedContent, await File.ReadAllTextAsync(dbPath));
            Assert.Contains(plainCopyPath, page.Markup, StringComparison.Ordinal);
            Assert.Contains("Could not restore the unencrypted database copy", page.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("Setup Complete", page.Markup);

            // Press 2: restore is attempted FIRST and fails again -> stops with same message, plain copy NEVER overwritten
            await page.Find("button").ClickAsync();

            Assert.Equal(1, backupCreates);
            Assert.Equal(2, restoreAttempts);
            Assert.Equal(1, saveAttempts);
            Assert.True(File.Exists(plainCopyPath));
            Assert.Equal(plainContent, await File.ReadAllTextAsync(plainCopyPath));
            Assert.Equal(encryptedContent, await File.ReadAllTextAsync(dbPath));
            Assert.Contains(plainCopyPath, page.Markup, StringComparison.Ordinal);
            Assert.Contains("Could not restore the unencrypted database copy", page.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("Setup Complete", page.Markup);

            // Press 3: restore succeeds, then fresh backup + encrypt + save succeed -> setup completes
            await page.Find("button").ClickAsync();

            Assert.Equal(3, restoreAttempts);
            Assert.Equal(2, backupCreates);
            Assert.Equal(2, saveAttempts);
            Assert.Contains("Setup Complete", page.Markup);
            Assert.Equal(encryptedContent, await File.ReadAllTextAsync(dbPath));
            Assert.False(File.Exists(plainCopyPath));
            var protectedKey = (string?)ReadSettings()["oao"]!["DatabaseKey"];
            Assert.False(string.IsNullOrWhiteSpace(protectedKey));
            Assert.Equal(key, dpProvider.CreateProtector("DatabaseKey").Unprotect(protectedKey!));
        }
    }

    [Fact]
    public async Task Setup_UnrelatedLeftoverPlainCopy_IsNotMovedOverNewerDatabase()
    {
        WriteSettings(CurrentAcme);
        var dbPath = Path.Combine(_folder, "newer-good.db");
        var staleCopyPath = dbPath + ".unencrypted-copy";
        const string newerContent = "newer-good-database-content";
        const string staleContent = "stale-unrelated-copy-from-prior-aborted-setup";
        await File.WriteAllTextAsync(dbPath, newerContent);
        await File.WriteAllTextAsync(staleCopyPath, staleContent);

        var key = SetupSettingsService.GenerateDatabaseKey();
        var dpProvider = new EphemeralDataProtectionProvider();
        string? observedSourceContentAtEncrypt = null;

        var service = new FaultInjectingSetupSettingsService(
            CreateEnvironment(),
            NullLogger<SetupSettingsService>.Instance,
            dpProvider,
            onEncrypt: (path, _, unlockedCopy) =>
            {
                observedSourceContentAtEncrypt = File.ReadAllText(unlockedCopy ?? path);
                File.WriteAllText(path, "encrypted-newer-content");
            },
            onSave: () => { });

        var (context, page) = await CreateSetupAtStep6Async(dbPath, key, dpProvider, service);
        await using (context)
        {
            await page.Find("button").ClickAsync();

            Assert.Contains("Setup Complete", page.Markup);
            Assert.Equal(newerContent, observedSourceContentAtEncrypt);
            Assert.False(File.Exists(staleCopyPath));
        }
    }

    [Fact]
    public async Task Setup_PlainCopyCannotBeRemoved_WarnsOnPageAndInLogWithPath()
    {
        WriteSettings(CurrentAcme);
        var dbDir = Path.Combine(_folder, "db-dir");
        Directory.CreateDirectory(dbDir);
        var dbPath = Path.Combine(dbDir, "oao.db");
        await File.WriteAllTextAsync(dbPath, "plain-database-content");

        var key = SetupSettingsService.GenerateDatabaseKey();
        var dpProvider = new EphemeralDataProtectionProvider();
        var plainCopyPath = dbPath + ".unencrypted-copy";
        var logger = new CapturingLogger<SetupSettingsService>();

        var service = new FaultInjectingSetupSettingsService(
            CreateEnvironment(),
            logger,
            dpProvider,
            onEncrypt: (path, _, _) => File.WriteAllText(path, "encrypted-database-content"),
            onSave: () => { },
            failDeletePlainBackup: true);

        var (context, page) = await CreateSetupAtStep6Async(dbPath, key, dpProvider, service);
        await using (context)
        {
            await page.Find("button").ClickAsync();

            Assert.Contains("Setup Complete", page.Markup);
            Assert.Contains(plainCopyPath, page.Markup, StringComparison.Ordinal);
            Assert.Contains("unencrypted", page.Markup, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(logger.Messages, m => m.Contains(plainCopyPath, StringComparison.Ordinal) && m.Contains("unencrypted", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task SettingsPage_FailedSave_CatchesExceptionAndDisplaysError()
    {
        WriteSettings(CurrentAcme);
        UnixFileMode? originalMode = null;
        UnixFileMode? originalDirMode = null;
        FileAttributes? originalAttrs = null;
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                originalMode = File.GetUnixFileMode(SettingsPath);
                originalDirMode = File.GetUnixFileMode(_folder);
                // Make both file and folder read-only so both atomic write and in-place fallback fail.
                File.SetUnixFileMode(SettingsPath, UnixFileMode.UserRead);
                File.SetUnixFileMode(_folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
            else
            {
                originalAttrs = File.GetAttributes(SettingsPath);
                File.SetAttributes(SettingsPath, originalAttrs.Value | FileAttributes.ReadOnly);
            }

            await using var context = new BunitContext();
            context.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            context.Services.AddSingleton(CreateEnvironment());
            var page = context.Render<AdminSettings>();
            page.Find("input").Change("blocked.example.com");

            await page.Find("button").ClickAsync();

            Assert.Contains("alert-danger", page.Markup);
            Assert.Contains("Failed to save settings", page.Markup);
            Assert.DoesNotContain("Domain saved.", page.Markup);
            Assert.False(page.Find("button").HasAttribute("disabled"));
            Assert.False(context.Renderer.UnhandledException.IsCompleted);
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                if (originalDirMode.HasValue)
                    File.SetUnixFileMode(_folder, originalDirMode.Value);
                if (originalMode.HasValue)
                    File.SetUnixFileMode(SettingsPath, originalMode.Value);
            }
            else if (originalAttrs.HasValue)
            {
                File.SetAttributes(SettingsPath, originalAttrs.Value);
            }
        }
    }

    [Fact]
    public async Task Setup_SuccessfulEncryption_EncryptsDatabaseBeforeSavingKey()
    {
        WriteSettings(CurrentAcme);
        var dbPath = Path.Combine(_folder, "valid.db");
        await File.WriteAllTextAsync(dbPath, "placeholder-db");
        var key = SetupSettingsService.GenerateDatabaseKey();
        var dpProvider = new EphemeralDataProtectionProvider();
        var callOrder = new List<string>();
        var trackingService = new TrackingSetupSettingsService(
            CreateEnvironment(),
            NullLogger<SetupSettingsService>.Instance,
            dpProvider,
            callOrder,
            SettingsPath);

        var (context, page) = await CreateSetupAtStep6Async(dbPath, key, dpProvider, trackingService);
        await using (context)
        {
            await page.Find("button").ClickAsync();

            Assert.Contains("Setup Complete", page.Markup);
            Assert.Contains("Enabled (SQLCipher)", page.Markup);
            Assert.Equal(["encrypt", "save"], callOrder);
            Assert.False(File.Exists(dbPath + ".unencrypted-copy"));

            var protectedKey = (string?)ReadSettings()["oao"]!["DatabaseKey"];
            Assert.False(string.IsNullOrWhiteSpace(protectedKey));
            var unprotected = dpProvider.CreateProtector("DatabaseKey").Unprotect(protectedKey!);
            Assert.Equal(key, unprotected);
        }
    }

    [Fact]
    public async Task SetupMoveDatabase_WithBusyWalReader_PreservesNewlyCommittedRowsWithoutSidecars()
    {
        WriteSettings(CurrentAcme);
        var sourceDir = Path.Combine(_folder, "source-wal");
        var targetDir = Path.Combine(_folder, "target-wal");
        Directory.CreateDirectory(sourceDir);
        var sourceDbPath = Path.Combine(sourceDir, "initial.db");
        var targetDbPath = Path.Combine(targetDir, "moved.db");

        await SeedRealSqliteDatabaseAsync(sourceDbPath, "initial-move-model");

        await using var readerConn = SqliteDatabaseConfig.CreateConnectionForPath(sourceDbPath, pooling: false);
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

        // Commit newer rows from another connection while the old reader snapshot is held open.
        var writerOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(sourceDbPath, password: null, pooling: false))
            .Options;
        await using (var writerDb = new AppDbContext(writerOptions))
        {
            writerDb.ModelProfiles.Add(new ModelProfile
            {
                Name = "committed-wal-move-model",
                CheckpointPath = Path.Combine(_folder, "Checkpoints", "committed-wal-move-model"),
                ImageTag = PlatformDefaults.DefaultImageTag,
                HostPort = 9015,
                Status = ModelStatus.Created
            });
            await writerDb.SaveChangesAsync();
        }

        Assert.True(File.Exists(sourceDbPath + "-wal"));

        var (context, page) = await CreateSetupAtStep6Async(
            sourceDbPath,
            databaseKey: "",
            targetDbPath: targetDbPath);
        await using (context)
        {
            await page.Find("button").ClickAsync();
            Assert.Contains("Setup Complete", page.Markup);
        }

        readerTx.Dispose();
        await readerConn.CloseAsync();
        SqliteConnection.ClearAllPools();

        // Simulate StartupTasks.CleanupOldDatabase removing the old database and its sidecars on restart.
        foreach (var oldFile in new[] { sourceDbPath, sourceDbPath + "-wal", sourceDbPath + "-shm" })
        {
            if (File.Exists(oldFile))
                File.Delete(oldFile);
        }

        Assert.True(File.Exists(targetDbPath));
        Assert.False(File.Exists(targetDbPath + "-wal"), "SQLite backup copy must not need a -wal sidecar.");
        Assert.False(File.Exists(targetDbPath + "-shm"), "SQLite backup copy must not need a -shm sidecar.");

        var reopenedOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(targetDbPath, password: null, pooling: false))
            .Options;
        await using var reopened = new AppDbContext(reopenedOptions);
        var names = await reopened.ModelProfiles.Select(p => p.Name).OrderBy(n => n).ToListAsync();
        Assert.Equal(["committed-wal-move-model", "initial-move-model"], names);
    }

    [Fact]
    public async Task SetupMoveAndEncryptDatabase_WithBusyWalReader_PreservesNewlyCommittedRows()
    {
        WriteSettings(CurrentAcme);
        var sourceDir = Path.Combine(_folder, "source-wal-move-enc");
        var targetDir = Path.Combine(_folder, "target-wal-move-enc");
        Directory.CreateDirectory(sourceDir);
        var sourceDbPath = Path.Combine(sourceDir, "initial.db");
        var targetDbPath = Path.Combine(targetDir, "moved-encrypted.db");

        await SeedRealSqliteDatabaseAsync(sourceDbPath, "initial-move-enc-model");

        await using var readerConn = SqliteDatabaseConfig.CreateConnectionForPath(sourceDbPath, pooling: false);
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
            .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(sourceDbPath, password: null, pooling: false))
            .Options;
        await using (var writerDb = new AppDbContext(writerOptions))
        {
            writerDb.ModelProfiles.Add(new ModelProfile
            {
                Name = "committed-wal-move-enc-model",
                CheckpointPath = Path.Combine(_folder, "Checkpoints", "committed-wal-move-enc-model"),
                ImageTag = PlatformDefaults.DefaultImageTag,
                HostPort = 9016,
                Status = ModelStatus.Created
            });
            await writerDb.SaveChangesAsync();
        }

        var key = SetupSettingsService.GenerateDatabaseKey();
        var (context, page) = await CreateSetupAtStep6Async(
            sourceDbPath,
            databaseKey: key,
            targetDbPath: targetDbPath);
        await using (context)
        {
            await page.Find("button").ClickAsync();
            Assert.Contains("Setup Complete", page.Markup);
            Assert.Contains("Enabled (SQLCipher)", page.Markup);
        }

        readerTx.Dispose();
        await readerConn.CloseAsync();
        SqliteConnection.ClearAllPools();

        Assert.False(SqliteDatabaseConfig.HasPlainSqliteHeader(targetDbPath));
        Assert.False(File.Exists(targetDbPath + "-wal"));
        Assert.False(File.Exists(targetDbPath + "-shm"));
        Assert.False(File.Exists(targetDbPath + ".unencrypted-copy"));

        var reopenedOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(targetDbPath, key, pooling: false))
            .Options;
        await using var reopened = new AppDbContext(reopenedOptions);
        var names = await reopened.ModelProfiles.Select(p => p.Name).OrderBy(n => n).ToListAsync();
        Assert.Equal(["committed-wal-move-enc-model", "initial-move-enc-model"], names);
    }

    [Fact]
    public async Task SetupStep1_OccupiedDestinationFile_RefusesAndPreservesBytes()
    {
        var currentDir = Path.Combine(_folder, "current-step1");
        var occupiedDir = Path.Combine(_folder, "occupied-step1");
        Directory.CreateDirectory(currentDir);
        Directory.CreateDirectory(occupiedDir);
        var currentDbPath = Path.Combine(currentDir, "oao.db");
        var occupiedDbPath = Path.Combine(occupiedDir, "existing.db");
        var existingBytes = Encoding.UTF8.GetBytes("precious-existing-database-bytes-0123456789");
        await File.WriteAllBytesAsync(occupiedDbPath, existingBytes);

        var (context, page) = CreateSetupAtStep1(currentDbPath);
        await using (context)
        {
            page.Find("#setup-root-dir").Change(occupiedDir);
            page.Find("#setup-db-filename").Change("existing.db");
            await page.Find("button").ClickAsync();

            Assert.Contains("Step 1 of 7", page.Markup);
            Assert.Contains(occupiedDbPath, page.Markup, StringComparison.Ordinal);
            Assert.Contains("choose another", page.Markup, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(Path.Combine(occupiedDir, "Checkpoints")));
            Assert.Equal(existingBytes, await File.ReadAllBytesAsync(occupiedDbPath));
        }
    }

    [Theory]
    [InlineData("-wal")]
    [InlineData("-shm")]
    public async Task SetupStep1_OrphanSidecarFile_RefusesAndPreservesBytes(string suffix)
    {
        var currentDir = Path.Combine(_folder, "current-sidecar-" + suffix.TrimStart('-'));
        var occupiedDir = Path.Combine(_folder, "occupied-sidecar-" + suffix.TrimStart('-'));
        Directory.CreateDirectory(currentDir);
        Directory.CreateDirectory(occupiedDir);
        var currentDbPath = Path.Combine(currentDir, "oao.db");
        var targetDbPath = Path.Combine(occupiedDir, "existing.db");
        var sidecarPath = targetDbPath + suffix;
        var sidecarBytes = Encoding.UTF8.GetBytes("orphan-sidecar-bytes-" + suffix);
        await File.WriteAllBytesAsync(sidecarPath, sidecarBytes);

        var (context, page) = CreateSetupAtStep1(currentDbPath);
        await using (context)
        {
            page.Find("#setup-root-dir").Change(occupiedDir);
            page.Find("#setup-db-filename").Change("existing.db");
            await page.Find("button").ClickAsync();

            Assert.Contains("Step 1 of 7", page.Markup);
            Assert.Contains(sidecarPath, page.Markup, StringComparison.Ordinal);
            Assert.Contains("choose another", page.Markup, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(sidecarBytes, await File.ReadAllBytesAsync(sidecarPath));
            Assert.False(File.Exists(targetDbPath));
        }
    }

    [Fact]
    public async Task SetupStep6_OccupiedDestinationBeforeCopy_RefusesAndPreservesBytes()
    {
        WriteSettings(CurrentAcme);
        var sourceDir = Path.Combine(_folder, "source-step6-occ");
        var occupiedDir = Path.Combine(_folder, "occupied-step6-occ");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(occupiedDir);
        var sourceDbPath = Path.Combine(sourceDir, "oao.db");
        var occupiedDbPath = Path.Combine(occupiedDir, "other.db");
        await SeedRealSqliteDatabaseAsync(sourceDbPath, "source-model");
        var existingBytes = Encoding.UTF8.GetBytes("do-not-overwrite-existing-target-db-bytes");
        await File.WriteAllBytesAsync(occupiedDbPath, existingBytes);

        var (context, page) = await CreateSetupAtStep6Async(
            sourceDbPath,
            databaseKey: "",
            targetDbPath: occupiedDbPath);
        await using (context)
        {
            await page.Find("button").ClickAsync();

            Assert.DoesNotContain("Setup Complete", page.Markup);
            Assert.Contains(occupiedDbPath, page.Markup, StringComparison.Ordinal);
            Assert.Contains("choose another", page.Markup, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(existingBytes, await File.ReadAllBytesAsync(occupiedDbPath));
        }
    }

    [Theory]
    [InlineData("-wal")]
    [InlineData("-shm")]
    public async Task SetupStep6_OrphanSidecarBeforeCopy_RefusesAndPreservesBytes(string suffix)
    {
        WriteSettings(CurrentAcme);
        var sourceDir = Path.Combine(_folder, "source-step6-sc-" + suffix.TrimStart('-'));
        var occupiedDir = Path.Combine(_folder, "occupied-step6-sc-" + suffix.TrimStart('-'));
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(occupiedDir);
        var sourceDbPath = Path.Combine(sourceDir, "oao.db");
        var targetDbPath = Path.Combine(occupiedDir, "other.db");
        var sidecarPath = targetDbPath + suffix;
        await SeedRealSqliteDatabaseAsync(sourceDbPath, "source-model");
        var sidecarBytes = Encoding.UTF8.GetBytes("do-not-touch-sidecar-" + suffix);
        await File.WriteAllBytesAsync(sidecarPath, sidecarBytes);

        var (context, page) = await CreateSetupAtStep6Async(
            sourceDbPath,
            databaseKey: "",
            targetDbPath: targetDbPath);
        await using (context)
        {
            await page.Find("button").ClickAsync();

            Assert.DoesNotContain("Setup Complete", page.Markup);
            Assert.Contains(sidecarPath, page.Markup, StringComparison.Ordinal);
            Assert.Equal(sidecarBytes, await File.ReadAllBytesAsync(sidecarPath));
            Assert.False(File.Exists(targetDbPath));
        }
    }

    [Fact]
    public async Task SetupMoveDatabase_SecondPressAfterFailedSave_Succeeds_WhileFreshInstanceRefuses()
    {
        WriteSettings(CurrentAcme);
        var sourceDir = Path.Combine(_folder, "source-retry-move");
        var targetDir = Path.Combine(_folder, "target-retry-move");
        Directory.CreateDirectory(sourceDir);
        var sourceDbPath = Path.Combine(sourceDir, "oao.db");
        var targetDbPath = Path.Combine(targetDir, "relocated.db");
        await SeedRealSqliteDatabaseAsync(sourceDbPath, "retry-move-model");

        var saveAttempts = 0;
        var service = new SaveFailingOnceSetupSettingsService(
            CreateEnvironment(),
            NullLogger<SetupSettingsService>.Instance,
            new EphemeralDataProtectionProvider(),
            onSave: () =>
            {
                saveAttempts++;
                if (saveAttempts == 1)
                    throw new IOException("Simulated settings save failure after move");
            });

        var (context, page) = await CreateSetupAtStep6Async(
            sourceDbPath,
            databaseKey: "",
            settingsService: service,
            targetDbPath: targetDbPath);
        await using (context)
        {
            // First press: copies to targetDbPath, then SaveSettingsAsync fails.
            await page.Find("button").ClickAsync();

            Assert.DoesNotContain("Setup Complete", page.Markup);
            Assert.Contains("Failed to save settings", page.Markup);
            Assert.True(File.Exists(targetDbPath));

            // A fresh Setup instance (simulating a restart in between) must refuse the now-occupied target.
            var (freshContext, freshPage) = CreateSetupAtStep1(sourceDbPath);
            await using (freshContext)
            {
                freshPage.Find("#setup-root-dir").Change(targetDir);
                freshPage.Find("#setup-db-filename").Change("relocated.db");
                await freshPage.Find("button").ClickAsync();

                Assert.Contains("Step 1 of 7", freshPage.Markup);
                Assert.Contains(targetDbPath, freshPage.Markup, StringComparison.Ordinal);
            }

            // Second press on the SAME setup instance succeeds because it remembers its own copy.
            await page.Find("button").ClickAsync();

            Assert.Contains("Setup Complete", page.Markup);
            Assert.Equal($"Data Source={Path.GetFullPath(targetDbPath)}", (string?)ReadSettings()["ConnectionStrings"]!["Default"]);
        }

        SqliteConnection.ClearAllPools();
        var reopenedOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(targetDbPath, password: null, pooling: false))
            .Options;
        await using var reopened = new AppDbContext(reopenedOptions);
        var profile = await reopened.ModelProfiles.SingleAsync();
        Assert.Equal("retry-move-model", profile.Name);
    }

    [Fact]
    public async Task SetupMoveDatabase_OrdinaryMove_CopiesDatabaseWithoutSidecars()
    {
        WriteSettings(CurrentAcme);
        var sourceDir = Path.Combine(_folder, "source-ordinary-move");
        var targetDir = Path.Combine(_folder, "target-ordinary-move");
        Directory.CreateDirectory(sourceDir);
        var sourceDbPath = Path.Combine(sourceDir, "oao.db");
        var targetDbPath = Path.Combine(targetDir, "moved-ordinary.db");
        await SeedRealSqliteDatabaseAsync(sourceDbPath, "ordinary-move-model");

        var (context, page) = await CreateSetupAtStep6Async(
            sourceDbPath,
            databaseKey: "",
            targetDbPath: targetDbPath);
        await using (context)
        {
            await page.Find("button").ClickAsync();

            Assert.Contains("Setup Complete", page.Markup);
            Assert.Equal($"Data Source={Path.GetFullPath(targetDbPath)}", (string?)ReadSettings()["ConnectionStrings"]!["Default"]);
        }

        SqliteConnection.ClearAllPools();
        Assert.True(File.Exists(targetDbPath));
        Assert.False(File.Exists(targetDbPath + "-wal"));
        Assert.False(File.Exists(targetDbPath + "-shm"));

        var reopenedOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(targetDbPath, password: null, pooling: false))
            .Options;
        await using var reopened = new AppDbContext(reopenedOptions);
        var profile = await reopened.ModelProfiles.SingleAsync();
        Assert.Equal("ordinary-move-model", profile.Name);
    }

    [Fact]
    public async Task SetupStep5_SecondOpenPageAfterFirstCompletes_IsRefusedAndLeavesSingleAdmin()
    {
        WriteSettings(CurrentAcme);
        var dbDir = Path.Combine(_folder, "shared-two-tabs");
        Directory.CreateDirectory(dbDir);
        var dbPath = Path.Combine(dbDir, "oao.db");
        await InitializeRealIdentityDatabaseAsync(dbPath);

        var sharedSettings = new SetupSettingsService(
            CreateEnvironment(),
            NullLogger<SetupSettingsService>.Instance,
            new EphemeralDataProtectionProvider());

        // Both setup pages are opened while no users exist; both pass OnInitializedAsync.
        var (context1, page1) = CreateSharedSetupPage(dbPath, sharedSettings);
        var (context2, page2) = CreateSharedSetupPage(dbPath, sharedSettings);
        await using (context1)
        await using (context2)
        {
            Assert.Contains("Step 1 of 7", page1.Markup);
            Assert.Contains("Step 1 of 7", page2.Markup);

            AdvanceSetupToStep5(page1, dbDir, "oao.db");
            AdvanceSetupToStep5(page2, dbDir, "oao.db");

            // First page creates its administrator and completes setup through Step 7.
            FillStep5Form(page1, "first-admin", "First Admin", "Str0ng!Pass#1");
            await page1.Find("form").SubmitAsync();

            Assert.Contains("Step 6 of 7", page1.Markup);
            Assert.True(sharedSettings.IsInteractiveSetupInProgress);

            page1.Find("#setup-totp-code").Change("123456");
            await page1.Find("button").ClickAsync();

            Assert.Contains("Setup Complete", page1.Markup);
            Assert.False(sharedSettings.IsInteractiveSetupInProgress);

            // Second pre-opened page now submits Step 5 after the mark was cleared.
            FillStep5Form(page2, "second-admin", "Second Admin", "Str0ng!Pass#2");
            await page2.Find("form").SubmitAsync();

            Assert.Contains("Step 5 of 7", page2.Markup);
            Assert.Contains("Setup has already been completed. Reload this page to sign in.", page2.Markup, StringComparison.Ordinal);
            Assert.False(sharedSettings.IsInteractiveSetupInProgress);
            Assert.False(context2.Renderer.UnhandledException.IsCompleted);

            var verifyUserManager = context2.Services.GetRequiredService<UserManager<AppUser>>();
            var users = await verifyUserManager.Users.AsNoTracking().ToListAsync();
            var singleUser = Assert.Single(users);
            Assert.Equal("first-admin", singleUser.UserName);
            Assert.True(await verifyUserManager.IsInRoleAsync(singleUser, "Admin"));
        }
    }

    [Fact]
    public async Task SetupStep5_UserExistenceLookFails_CreatesNoUserAndReleasesMark()
    {
        WriteSettings(CurrentAcme);
        var dbDir = Path.Combine(_folder, "shared-look-fails");
        Directory.CreateDirectory(dbDir);
        var dbPath = Path.Combine(dbDir, "oao.db");
        await InitializeRealIdentityDatabaseAsync(dbPath);

        var sharedSettings = new SetupSettingsService(
            CreateEnvironment(),
            NullLogger<SetupSettingsService>.Instance,
            new EphemeralDataProtectionProvider());
        var faults = new UserManagerFaultController();

        var (context, page) = CreateSharedSetupPage(dbPath, sharedSettings, faults);
        await using (context)
        {
            AdvanceSetupToStep5(page, dbDir, "oao.db");
            faults.OnUsersAccess = () => throw new InvalidOperationException("Simulated user lookup failure");

            FillStep5Form(page, "blocked-admin", "Blocked Admin", "Str0ng!Pass#1");
            await page.Find("form").SubmitAsync();

            Assert.Contains("Step 5 of 7", page.Markup);
            Assert.Contains("alert-danger", page.Markup);
            Assert.Equal(0, faults.CreateCalls);
            Assert.False(sharedSettings.IsInteractiveSetupInProgress);
            Assert.False(context.Renderer.UnhandledException.IsCompleted);

            faults.OnUsersAccess = null;
            var userManager = context.Services.GetRequiredService<UserManager<AppUser>>();
            Assert.Empty(await userManager.Users.AsNoTracking().ToListAsync());
        }
    }

    [Fact]
    public async Task SetupStep5_AddToRoleRefusedOnce_DeletesUserAndSamePageRetrySucceeds()
    {
        WriteSettings(CurrentAcme);
        var dbDir = Path.Combine(_folder, "shared-role-refused");
        Directory.CreateDirectory(dbDir);
        var dbPath = Path.Combine(dbDir, "oao.db");
        await InitializeRealIdentityDatabaseAsync(dbPath);

        var sharedSettings = new SetupSettingsService(
            CreateEnvironment(),
            NullLogger<SetupSettingsService>.Instance,
            new EphemeralDataProtectionProvider());
        var faults = new UserManagerFaultController
        {
            OnAddToRoleAsync = (callNumber, _, _) =>
                callNumber == 1
                    ? Task.FromResult<IdentityResult?>(IdentityResult.Failed(new IdentityError
                    {
                        Code = "RoleAssignRefused",
                        Description = "Role assignment temporarily refused."
                    }))
                    : Task.FromResult<IdentityResult?>(null)
        };

        var (context, page) = CreateSharedSetupPage(dbPath, sharedSettings, faults);
        await using (context)
        {
            AdvanceSetupToStep5(page, dbDir, "oao.db");
            FillStep5Form(page, "retry-admin", "Retry Admin", "Str0ng!Pass#1");

            // First press: AddToRoleAsync returns failure -> created user is deleted, mark released, error shown.
            await page.Find("form").SubmitAsync();

            Assert.Contains("Step 5 of 7", page.Markup);
            Assert.Contains("Role assignment temporarily refused.", page.Markup, StringComparison.Ordinal);
            Assert.False(sharedSettings.IsInteractiveSetupInProgress);
            Assert.False(context.Renderer.UnhandledException.IsCompleted);
            Assert.Equal(1, faults.DeleteCalls);

            var userManager = context.Services.GetRequiredService<UserManager<AppUser>>();
            Assert.Empty(await userManager.Users.AsNoTracking().ToListAsync());

            // Second press on the same page succeeds and leaves one user with the Admin role.
            await page.Find("form").SubmitAsync();

            Assert.Contains("Step 6 of 7", page.Markup);
            Assert.True(sharedSettings.IsInteractiveSetupInProgress);
            var users = await userManager.Users.AsNoTracking().ToListAsync();
            var singleUser = Assert.Single(users);
            Assert.Equal("retry-admin", singleUser.UserName);
            Assert.True(await userManager.IsInRoleAsync(singleUser, "Admin"));
        }
    }

    [Fact]
    public async Task SetupStep5_AddToRoleThrowsOnce_DeletesUserAndSamePageRetrySucceeds()
    {
        WriteSettings(CurrentAcme);
        var dbDir = Path.Combine(_folder, "shared-role-throws");
        Directory.CreateDirectory(dbDir);
        var dbPath = Path.Combine(dbDir, "oao.db");
        await InitializeRealIdentityDatabaseAsync(dbPath);

        var sharedSettings = new SetupSettingsService(
            CreateEnvironment(),
            NullLogger<SetupSettingsService>.Instance,
            new EphemeralDataProtectionProvider());
        var faults = new UserManagerFaultController
        {
            OnAddToRoleAsync = (callNumber, _, _) =>
                callNumber == 1
                    ? Task.FromException<IdentityResult?>(new InvalidOperationException("Simulated role write exception"))
                    : Task.FromResult<IdentityResult?>(null)
        };

        var (context, page) = CreateSharedSetupPage(dbPath, sharedSettings, faults);
        await using (context)
        {
            AdvanceSetupToStep5(page, dbDir, "oao.db");
            FillStep5Form(page, "throw-retry-admin", "Throw Retry Admin", "Str0ng!Pass#1");

            await page.Find("form").SubmitAsync();

            Assert.Contains("Step 5 of 7", page.Markup);
            Assert.Contains("Simulated role write exception", page.Markup, StringComparison.Ordinal);
            Assert.False(sharedSettings.IsInteractiveSetupInProgress);
            Assert.False(context.Renderer.UnhandledException.IsCompleted);
            Assert.Equal(1, faults.DeleteCalls);

            var userManager = context.Services.GetRequiredService<UserManager<AppUser>>();
            Assert.Empty(await userManager.Users.AsNoTracking().ToListAsync());

            await page.Find("form").SubmitAsync();

            Assert.Contains("Step 6 of 7", page.Markup);
            Assert.True(sharedSettings.IsInteractiveSetupInProgress);
            var users = await userManager.Users.AsNoTracking().ToListAsync();
            var singleUser = Assert.Single(users);
            Assert.Equal("throw-retry-admin", singleUser.UserName);
            Assert.True(await userManager.IsInRoleAsync(singleUser, "Admin"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetupStep5_AddToRoleAndRollbackDeleteBothFail_ReportsDeleteFailureAndNamesUsername(bool deleteThrows)
    {
        WriteSettings(CurrentAcme);
        var dbDir = Path.Combine(_folder, "shared-role-delete-fails-" + (deleteThrows ? "throw" : "fail"));
        Directory.CreateDirectory(dbDir);
        var dbPath = Path.Combine(dbDir, "oao.db");
        await InitializeRealIdentityDatabaseAsync(dbPath);

        var sharedSettings = new SetupSettingsService(
            CreateEnvironment(),
            NullLogger<SetupSettingsService>.Instance,
            new EphemeralDataProtectionProvider());
        var faults = new UserManagerFaultController
        {
            OnAddToRoleAsync = (_, _, _) =>
                Task.FromResult<IdentityResult?>(IdentityResult.Failed(new IdentityError
                {
                    Code = "RoleFailed",
                    Description = "Role assignment failed."
                })),
            OnDeleteAsync = (_, _) =>
                deleteThrows
                    ? Task.FromException<IdentityResult?>(new IOException("Simulated delete exception"))
                    : Task.FromResult<IdentityResult?>(IdentityResult.Failed(new IdentityError
                    {
                        Code = "DeleteFailed",
                        Description = "User deletion was rejected."
                    }))
        };

        var (context, page) = CreateSharedSetupPage(dbPath, sharedSettings, faults);
        await using (context)
        {
            AdvanceSetupToStep5(page, dbDir, "oao.db");
            FillStep5Form(page, "orphan-admin", "Orphan Admin", "Str0ng!Pass#1");

            await page.Find("form").SubmitAsync();

            Assert.Contains("Step 5 of 7", page.Markup);
            Assert.Contains("orphan-admin", page.Markup, StringComparison.Ordinal);
            Assert.Contains("delete", page.Markup, StringComparison.OrdinalIgnoreCase);
            Assert.False(sharedSettings.IsInteractiveSetupInProgress);
            Assert.False(context.Renderer.UnhandledException.IsCompleted);
        }
    }

    [Fact]
    public async Task SetupStep5_AuthenticatorSetupFailsOnce_SecondPressReachesStep6WithSameUserAndUnbrokenMark()
    {
        WriteSettings(CurrentAcme);
        var dbDir = Path.Combine(_folder, "shared-totp-fails-once");
        Directory.CreateDirectory(dbDir);
        var dbPath = Path.Combine(dbDir, "oao.db");
        await InitializeRealIdentityDatabaseAsync(dbPath);

        var sharedSettings = new SetupSettingsService(
            CreateEnvironment(),
            NullLogger<SetupSettingsService>.Instance,
            new EphemeralDataProtectionProvider());
        var faults = new UserManagerFaultController();

        var totpCalls = 0;
        var seenUserIds = new List<string>();
        var markStatesDuringTotp = new List<bool>();
        var totpMock = new Mock<ITotpService>();
        totpMock
            .Setup(t => t.GenerateSetupInfoAsync(It.IsAny<AppUser>(), It.IsAny<string>()))
            .ReturnsAsync((AppUser user, string _) =>
            {
                totpCalls++;
                seenUserIds.Add(user.Id);
                markStatesDuringTotp.Add(sharedSettings.IsInteractiveSetupInProgress);
                if (totpCalls == 1)
                    throw new InvalidOperationException("Simulated authenticator setup failure");
                return ("MANUALKEY123", "data:image/png;base64,AA==");
            });
        totpMock.Setup(t => t.VerifyCodeAsync(It.IsAny<AppUser>(), It.IsAny<string>())).ReturnsAsync(true);

        var (context, page) = CreateSharedSetupPage(dbPath, sharedSettings, faults, totpMock.Object);
        await using (context)
        {
            AdvanceSetupToStep5(page, dbDir, "oao.db");
            FillStep5Form(page, "totp-retry-admin", "TOTP Retry Admin", "Str0ng!Pass#1");

            // First press: user is created and given Admin role, then GenerateSetupInfoAsync fails.
            await page.Find("form").SubmitAsync();

            Assert.Contains("Step 5 of 7", page.Markup);
            Assert.Contains("Simulated authenticator setup failure", page.Markup, StringComparison.Ordinal);
            Assert.True(sharedSettings.IsInteractiveSetupInProgress, "Interactive setup mark must stay held.");
            Assert.False(page.Find("button[type='submit']").HasAttribute("disabled"));
            Assert.False(context.Renderer.UnhandledException.IsCompleted);

            // Second press: reuses the already-created user without creating another or releasing the mark.
            await page.Find("form").SubmitAsync();

            Assert.Contains("Step 6 of 7", page.Markup);
            Assert.True(sharedSettings.IsInteractiveSetupInProgress, "Interactive setup mark must still be held at Step 6.");
            Assert.Equal(1, faults.CreateCalls);
            Assert.Equal(1, faults.AddToRoleCalls);
            Assert.Equal(2, totpCalls);
            Assert.Equal([true, true], markStatesDuringTotp);
            Assert.Equal(seenUserIds[0], seenUserIds[1]);

            var userManager = context.Services.GetRequiredService<UserManager<AppUser>>();
            var users = await userManager.Users.AsNoTracking().ToListAsync();
            var singleUser = Assert.Single(users);
            Assert.Equal("totp-retry-admin", singleUser.UserName);
            Assert.Equal(seenUserIds[0], singleUser.Id);
            Assert.True(await userManager.IsInRoleAsync(singleUser, "Admin"));
        }
    }

    [Fact]
    public async Task SetupStep5_TwoPressesAtOnce_DisablesButtonCreatesOneUserAndKeepsMarkHeld()
    {
        WriteSettings(CurrentAcme);
        var dbDir = Path.Combine(_folder, "shared-double-press");
        Directory.CreateDirectory(dbDir);
        var dbPath = Path.Combine(dbDir, "oao.db");
        await InitializeRealIdentityDatabaseAsync(dbPath);

        var sharedSettings = new SetupSettingsService(
            CreateEnvironment(),
            NullLogger<SetupSettingsService>.Instance,
            new EphemeralDataProtectionProvider());

        var firstCreateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var faults = new UserManagerFaultController
        {
            OnBeforeCreateAsync = async (callNumber, _) =>
            {
                if (callNumber == 1)
                {
                    firstCreateEntered.TrySetResult();
                    await releaseFirstCreate.Task;
                }
            }
        };

        var (context, page) = CreateSharedSetupPage(dbPath, sharedSettings, faults);
        await using (context)
        {
            AdvanceSetupToStep5(page, dbDir, "oao.db");
            FillStep5Form(page, "single-press-admin", "Single Press Admin", "Str0ng!Pass#1");

            // Start first submit and wait until CreateAsync is in-flight.
            var firstSubmit = page.Find("form").SubmitAsync();
            await firstCreateEntered.Task;

            // While CreateAdmin is working, the submit button must be disabled and the mark held.
            Assert.True(page.Find("button[type='submit']").HasAttribute("disabled"));
            Assert.True(sharedSettings.IsInteractiveSetupInProgress);

            // Second submit arrives before the first finishes: must be a no-op and must not release the mark.
            await page.Find("form").SubmitAsync();
            Assert.Equal(1, faults.CreateCalls);
            Assert.True(sharedSettings.IsInteractiveSetupInProgress);

            releaseFirstCreate.TrySetResult();
            await firstSubmit;

            Assert.Contains("Step 6 of 7", page.Markup);
            Assert.Equal(1, faults.CreateCalls);
            Assert.Equal(1, faults.AddToRoleCalls);
            Assert.True(sharedSettings.IsInteractiveSetupInProgress);
            Assert.False(page.Find("button").HasAttribute("disabled"));

            var userManager = context.Services.GetRequiredService<UserManager<AppUser>>();
            var users = await userManager.Users.AsNoTracking().ToListAsync();
            var singleUser = Assert.Single(users);
            Assert.Equal("single-press-admin", singleUser.UserName);
            Assert.True(await userManager.IsInRoleAsync(singleUser, "Admin"));
        }
    }

    private async Task InitializeRealIdentityDatabaseAsync(string dbPath)
    {
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o =>
            o.UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(dbPath, password: null, pooling: false)));
        services.AddIdentityCore<AppUser>()
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>();
        services.AddLogging();

        await using var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();
        var roleMgr = sp.GetRequiredService<RoleManager<IdentityRole>>();
        if (!await roleMgr.RoleExistsAsync("Admin"))
            Assert.True((await roleMgr.CreateAsync(new IdentityRole("Admin"))).Succeeded);
        SqliteConnection.ClearAllPools();
    }

    private (BunitContext Context, IRenderedComponent<Setup> Page) CreateSharedSetupPage(
        string dbPath,
        SetupSettingsService sharedSettings,
        UserManagerFaultController? faults = null,
        ITotpService? totpService = null)
    {
        var context = new BunitContext();
        var services = context.Services;
        services.AddDbContext<AppDbContext>(o =>
            o.UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(dbPath, password: null, pooling: false)));
        services.AddSingleton(faults ?? new UserManagerFaultController());
        services.AddIdentityCore<AppUser>()
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddUserManager<FaultInjectingUserManager>();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = $"Data Source={dbPath}"
            })
            .Build());
        services.AddSingleton(CreateEnvironment());

        if (totpService is null)
        {
            var totp = new Mock<ITotpService>();
            totp.Setup(t => t.GenerateSetupInfoAsync(It.IsAny<AppUser>(), It.IsAny<string>()))
                .ReturnsAsync(("MANUALKEY123", "data:image/png;base64,AA=="));
            totp.Setup(t => t.VerifyCodeAsync(It.IsAny<AppUser>(), It.IsAny<string>())).ReturnsAsync(true);
            totpService = totp.Object;
        }

        services.AddSingleton(totpService);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<SetupDownloadService>();
        services.AddSingleton(sharedSettings);

        var page = context.Render<Setup>();
        return (context, page);
    }

    private static void AdvanceSetupToStep5(IRenderedComponent<Setup> page, string rootDir, string dbFileName)
    {
        SetPrivateField(page.Instance, "_rootDir", rootDir);
        SetPrivateField(page.Instance, "_dbFileName", dbFileName);
        SetPrivateField(page.Instance, "_step", 5);
        page.Render();
    }

    private static void FillStep5Form(
        IRenderedComponent<Setup> page,
        string username,
        string displayName,
        string password)
    {
        page.Find("#setup-admin-username").Change(username);
        page.Find("#setup-admin-display-name").Change(displayName);
        page.Find("#setup-admin-password").Change(password);
        page.Find("#setup-admin-confirm-password").Change(password);
    }

    private sealed class UserManagerFaultController
    {
        public int CreateCalls { get; set; }
        public int AddToRoleCalls { get; set; }
        public int DeleteCalls { get; set; }
        public Action? OnUsersAccess { get; set; }
        public Func<int, AppUser, Task>? OnBeforeCreateAsync { get; set; }
        public Func<int, AppUser, string, Task<IdentityResult?>>? OnAddToRoleAsync { get; set; }
        public Func<int, AppUser, Task<IdentityResult?>>? OnDeleteAsync { get; set; }
    }

    private sealed class FaultInjectingUserManager : UserManager<AppUser>
    {
        private readonly UserManagerFaultController _faults;

        public FaultInjectingUserManager(
            IUserStore<AppUser> store,
            IOptions<IdentityOptions> optionsAccessor,
            IPasswordHasher<AppUser> passwordHasher,
            IEnumerable<IUserValidator<AppUser>> userValidators,
            IEnumerable<IPasswordValidator<AppUser>> passwordValidators,
            ILookupNormalizer keyNormalizer,
            IdentityErrorDescriber errors,
            IServiceProvider services,
            ILogger<UserManager<AppUser>> logger,
            UserManagerFaultController faults)
            : base(store, optionsAccessor, passwordHasher, userValidators, passwordValidators, keyNormalizer, errors, services, logger)
        {
            _faults = faults;
        }

        public override IQueryable<AppUser> Users
        {
            get
            {
                _faults.OnUsersAccess?.Invoke();
                return base.Users;
            }
        }

        public override async Task<IdentityResult> CreateAsync(AppUser user, string password)
        {
            var call = ++_faults.CreateCalls;
            if (_faults.OnBeforeCreateAsync is not null)
                await _faults.OnBeforeCreateAsync(call, user);
            return await base.CreateAsync(user, password);
        }

        public override async Task<IdentityResult> AddToRoleAsync(AppUser user, string role)
        {
            var call = ++_faults.AddToRoleCalls;
            if (_faults.OnAddToRoleAsync is not null)
            {
                var overrideResult = await _faults.OnAddToRoleAsync(call, user, role);
                if (overrideResult is not null)
                    return overrideResult;
            }

            return await base.AddToRoleAsync(user, role);
        }

        public override async Task<IdentityResult> DeleteAsync(AppUser user)
        {
            var call = ++_faults.DeleteCalls;
            if (_faults.OnDeleteAsync is not null)
            {
                var overrideResult = await _faults.OnDeleteAsync(call, user);
                if (overrideResult is not null)
                    return overrideResult;
            }

            return await base.DeleteAsync(user);
        }
    }

    private async Task<(BunitContext Context, IRenderedComponent<Setup> Page)> CreateSetupAtStep6Async(
        string dbPath,
        string databaseKey,
        IDataProtectionProvider? dataProtectionProvider = null,
        SetupSettingsService? settingsService = null,
        int portStart = 9001,
        int portEnd = 9099,
        string domain = "",
        string email = "",
        string? targetDbPath = null)
    {
        var context = new BunitContext();
        var services = context.Services;
        var inMemoryDbName = Guid.NewGuid().ToString();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(inMemoryDbName));
        services.AddIdentityCore<AppUser>().AddRoles<IdentityRole>().AddEntityFrameworkStores<AppDbContext>();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = $"Data Source={dbPath}"
            })
            .Build());
        services.AddSingleton(CreateEnvironment());

        var totp = new Mock<ITotpService>();
        totp.Setup(t => t.VerifyCodeAsync(It.IsAny<AppUser>(), It.IsAny<string>())).ReturnsAsync(true);
        services.AddSingleton(totp.Object);
        services.AddSingleton<IDataProtectionProvider>(dataProtectionProvider ?? new EphemeralDataProtectionProvider());
        services.AddSingleton<SetupDownloadService>();
        if (settingsService is not null)
            services.AddSingleton(settingsService);
        else
            services.AddSingleton<SetupSettingsService>();

        var userManager = services.GetRequiredService<UserManager<AppUser>>();
        var admin = new AppUser
        {
            UserName = "admin",
            DisplayName = "Administrator",
            MustSetupTotp = true,
            CreatedAt = DateTimeOffset.UtcNow
        };
        var createResult = await userManager.CreateAsync(admin, "Str0ng!Pass#1");
        Assert.True(createResult.Succeeded);

        var chosenTargetPath = targetDbPath ?? dbPath;
        var page = context.Render<Setup>();
        SetPrivateField(page.Instance, "_rootDir", Path.GetDirectoryName(chosenTargetPath)!);
        SetPrivateField(page.Instance, "_dbFileName", Path.GetFileName(chosenTargetPath));
        SetPrivateField(page.Instance, "_portStart", portStart);
        SetPrivateField(page.Instance, "_portEnd", portEnd);
        SetPrivateField(page.Instance, "_domain", domain);
        SetPrivateField(page.Instance, "_email", email);
        SetPrivateField(page.Instance, "_databaseKey", databaseKey);
        SetPrivateField(page.Instance, "_createdUser", admin);
        SetPrivateField(page.Instance, "_totpCode", "123456");
        SetPrivateField(page.Instance, "_step", 6);
        page.Render();

        return (context, page);
    }

    private (BunitContext Context, IRenderedComponent<Setup> Page) CreateSetupAtStep1(string currentDbPath)
    {
        var context = new BunitContext();
        var services = context.Services;
        var inMemoryDbName = Guid.NewGuid().ToString();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(inMemoryDbName));
        services.AddIdentityCore<AppUser>().AddRoles<IdentityRole>().AddEntityFrameworkStores<AppDbContext>();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = $"Data Source={currentDbPath}"
            })
            .Build());
        services.AddSingleton(CreateEnvironment());
        services.AddSingleton(new Mock<ITotpService>().Object);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<SetupDownloadService>();
        services.AddSingleton<SetupSettingsService>();

        var page = context.Render<Setup>();
        return (context, page);
    }

    private async Task SeedRealSqliteDatabaseAsync(string dbPath, string modelName)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(SqliteDatabaseConfig.BuildConnectionStringForPath(dbPath, password: null, pooling: false))
            .Options;

        await using var db = new AppDbContext(options);
        await db.Database.MigrateAsync();
        db.ModelProfiles.Add(new ModelProfile
        {
            Name = modelName,
            CheckpointPath = Path.Combine(_folder, "Checkpoints", modelName),
            ImageTag = PlatformDefaults.DefaultImageTag,
            HostPort = 9001,
            Status = ModelStatus.Created
        });
        await db.SaveChangesAsync();
        SqliteConnection.ClearAllPools();
    }

    private sealed class SaveFailingOnceSetupSettingsService : SetupSettingsService
    {
        private readonly Action _onSave;

        public SaveFailingOnceSetupSettingsService(
            IWebHostEnvironment env,
            ILogger<SetupSettingsService> logger,
            IDataProtectionProvider dataProtection,
            Action onSave)
            : base(env, logger, dataProtection)
        {
            _onSave = onSave;
        }

        public override Task SaveSettingsAsync(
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
            _onSave();
            return base.SaveSettingsAsync(
                databasePath, checkpointsDir, referencesDir, outputDir,
                portStart, portEnd, domain, email, databaseKey);
        }
    }

    private sealed class FaultInjectingSetupSettingsService : SetupSettingsService
    {
        private readonly Action<string, string, string?> _onEncrypt;
        private readonly Action _onSave;
        private readonly bool _failDeletePlainBackup;
        private readonly Action? _onCreatePlainBackup;
        private readonly Action? _onRestorePlainBackup;

        public FaultInjectingSetupSettingsService(
            IWebHostEnvironment env,
            Microsoft.Extensions.Logging.ILogger<SetupSettingsService> logger,
            IDataProtectionProvider dataProtection,
            Action<string, string, string?> onEncrypt,
            Action onSave,
            bool failDeletePlainBackup = false,
            Action? onCreatePlainBackup = null,
            Action? onRestorePlainBackup = null)
            : base(env, logger, dataProtection)
        {
            _onEncrypt = onEncrypt;
            _onSave = onSave;
            _failDeletePlainBackup = failDeletePlainBackup;
            _onCreatePlainBackup = onCreatePlainBackup;
            _onRestorePlainBackup = onRestorePlainBackup;
        }

        public override Task<IAsyncDisposable> AcquireDatabaseWriteLockAsync(string dbPath, CancellationToken ct = default) =>
            Task.FromResult<IAsyncDisposable>(NoOpAsyncDisposable.Instance);

        public override Task<string> CreatePlainDatabaseBackupAsync(string dbPath)
        {
            _onCreatePlainBackup?.Invoke();
            if (!File.Exists(dbPath))
                throw new FileNotFoundException($"Database file not found at '{dbPath}'.", dbPath);
            var backupPath = dbPath + ".unencrypted-copy";
            File.Copy(dbPath, backupPath, overwrite: true);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(backupPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return Task.FromResult(backupPath);
        }

        public override Task RestorePlainDatabaseBackupAsync(string dbPath, string backupPath)
        {
            _onRestorePlainBackup?.Invoke();
            return base.RestorePlainDatabaseBackupAsync(dbPath, backupPath);
        }

        public override Task EncryptDatabaseAsync(string dbPath, string key, string? unlockedCopyPath = null)
        {
            _onEncrypt(dbPath, key, unlockedCopyPath);
            return Task.CompletedTask;
        }

        public override Task SaveSettingsAsync(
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
            _onSave();
            return base.SaveSettingsAsync(
                databasePath, checkpointsDir, referencesDir, outputDir,
                portStart, portEnd, domain, email, databaseKey);
        }

        protected override void DeleteFileCore(string path)
        {
            if (_failDeletePlainBackup)
                throw new UnauthorizedAccessException("Simulated read-only delete failure");
            base.DeleteFileCore(path);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    private sealed class TrackingSetupSettingsService : SetupSettingsService
    {
        private readonly List<string> _callOrder;
        private readonly string _settingsPath;

        public TrackingSetupSettingsService(
            IWebHostEnvironment env,
            Microsoft.Extensions.Logging.ILogger<SetupSettingsService> logger,
            IDataProtectionProvider dataProtection,
            List<string> callOrder,
            string settingsPath)
            : base(env, logger, dataProtection)
        {
            _callOrder = callOrder;
            _settingsPath = settingsPath;
        }

        public override Task<IAsyncDisposable> AcquireDatabaseWriteLockAsync(string dbPath, CancellationToken ct = default) =>
            Task.FromResult<IAsyncDisposable>(NoOpAsyncDisposable.Instance);

        public override Task<string> CreatePlainDatabaseBackupAsync(string dbPath)
        {
            if (!File.Exists(dbPath))
                throw new FileNotFoundException($"Database file not found at '{dbPath}'.", dbPath);
            var backupPath = dbPath + ".unencrypted-copy";
            File.Copy(dbPath, backupPath, overwrite: true);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(backupPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return Task.FromResult(backupPath);
        }

        public override Task EncryptDatabaseAsync(string dbPath, string key, string? unlockedCopyPath = null)
        {
            // Verify key has not yet been written to appsettings.json when encryption starts
            var currentKey = (string?)JsonNode.Parse(File.ReadAllText(_settingsPath))!["oao"]!["DatabaseKey"];
            Assert.Equal("", currentKey);
            _callOrder.Add("encrypt");
            return Task.CompletedTask;
        }

        public override Task SaveSettingsAsync(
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
            _callOrder.Add("save");
            return base.SaveSettingsAsync(
                databasePath, checkpointsDir, referencesDir, outputDir,
                portStart, portEnd, domain, email, databaseKey);
        }
    }

    private sealed class NoOpAsyncDisposable : IAsyncDisposable
    {
        public static readonly NoOpAsyncDisposable Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static void SetPrivateField(object target, string fieldName, object? value)
    {
        var field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Field '{fieldName}' not found on {target.GetType().Name}.");
        field.SetValue(target, value);
    }

    private static void AssertJson(string expected, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"Expected {expected} but got {actual}");

    private Task SaveSetupAsync(string? domain, string? email) =>
        new SetupSettingsService(
                CreateEnvironment(), NullLogger<SetupSettingsService>.Instance, new EphemeralDataProtectionProvider())
            .SaveSettingsAsync(
                Path.Combine(_folder, "oao.db"), Path.Combine(_folder, "Checkpoints"),
                Path.Combine(_folder, "References"), Path.Combine(_folder, "Output"),
                9001, 9099, domain, email);

    private IWebHostEnvironment CreateEnvironment()
    {
        var environment = new Mock<IWebHostEnvironment>();
        environment.Setup(e => e.ContentRootPath).Returns(_folder);
        return environment.Object;
    }

    private string SettingsPath => Path.Combine(_folder, "appsettings.json");

    private JsonNode ReadSettings() => JsonNode.Parse(File.ReadAllText(SettingsPath))!;

    private void WriteSettings(string acme) => File.WriteAllText(SettingsPath, $$"""
        {
          "ConnectionStrings": { "Default": "" },
          "oao": { "DataRoot": "", "PortRange": { "Start": 9001, "End": 9099 }, "Domain": "", "DatabaseKey": "" },
          "Acme": {{acme}}
        }
        """);
}
