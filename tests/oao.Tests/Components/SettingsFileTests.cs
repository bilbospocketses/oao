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
    public async Task Setup_FailedEncryption_SavesNoKeyToSettings()
    {
        WriteSettings(CurrentAcme);
        var dbPath = Path.Combine(_folder, "corrupt.db");
        await File.WriteAllTextAsync(dbPath, "this-is-not-a-valid-sqlite-database");

        var (context, page) = await CreateSetupAtStep6Async(dbPath, "super-secret-key-123");
        await using (context)
        {
            await page.Find("button").ClickAsync();

            Assert.Contains("Database encryption failed:", page.Markup);
            Assert.Equal("", (string?)ReadSettings()["oao"]!["DatabaseKey"]);
        }
    }

    [Fact]
    public async Task Setup_MissingDatabase_FailsEncryptionAndSavesNoKey()
    {
        WriteSettings(CurrentAcme);
        var missingDbPath = Path.Combine(_folder, "does-not-exist.db");

        var (context, page) = await CreateSetupAtStep6Async(missingDbPath, "super-secret-key-123");
        await using (context)
        {
            await page.Find("button").ClickAsync();

            Assert.Contains("Database encryption failed:", page.Markup);
            Assert.Equal("", (string?)ReadSettings()["oao"]!["DatabaseKey"]);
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
            Assert.Equal(["encrypt", "save"], callOrder);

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
        SetupSettingsService? settingsService = null)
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
        SetPrivateField(page.Instance, "_databaseKey", databaseKey);
        SetPrivateField(page.Instance, "_createdUser", admin);
        SetPrivateField(page.Instance, "_totpCode", "123456");
        SetPrivateField(page.Instance, "_step", 6);
        page.Render();

        return (context, page);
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
