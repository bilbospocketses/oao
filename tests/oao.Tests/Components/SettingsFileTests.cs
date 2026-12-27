using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Bunit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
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

    public void Dispose() => Directory.Delete(_folder, recursive: true);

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

    private async Task<(BunitContext Context, IRenderedComponent<Setup> Page)> CreateSetupAtStep6Async(
        string dbPath,
        string databaseKey,
        IDataProtectionProvider? dataProtectionProvider = null,
        SetupSettingsService? settingsService = null,
        int portStart = 9001,
        int portEnd = 9099,
        string domain = "",
        string email = "")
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

        var page = context.Render<Setup>();
        SetPrivateField(page.Instance, "_rootDir", Path.GetDirectoryName(dbPath)!);
        SetPrivateField(page.Instance, "_dbFileName", Path.GetFileName(dbPath));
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

        public override Task<string> CreatePlainDatabaseBackupAsync(string dbPath)
        {
            _onCreatePlainBackup?.Invoke();
            return base.CreatePlainDatabaseBackupAsync(dbPath);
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
