using System.Text.Json.Nodes;
using Docker.DotNet;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using oao.Tests;
using oao.Web.Data.Entities;
using oao.Web.Services;

namespace oao.E2E.Tests;

/// <summary>A temporary folder that holds one install: the app's own folder and its data.</summary>
internal sealed class InstallFolder : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"oao-e2e-{Guid.NewGuid():N}");

    public string App => Path.Combine(_root, "app");
    public string Data => Path.Combine(_root, "data");
    public string FirstDatabase => Path.Combine(_root, "first", "oao.db");
    public string SettingsFile => Path.Combine(App, "appsettings.json");

    public InstallFolder()
    {
        Directory.CreateDirectory(App);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), SettingsFile);
        ChangeSettings(settings =>
        {
            settings["ConnectionStrings"]!["Default"] = $"Data Source={FirstDatabase}";
            settings["oao"]!["HealthCheckIntervalSeconds"] = 1;
        });
    }

    public JsonNode ReadSettings() => JsonNode.Parse(File.ReadAllText(SettingsFile))!;

    public void ChangeSettings(Action<JsonNode> change)
    {
        var settings = ReadSettings();
        change(settings);
        File.WriteAllText(SettingsFile, settings.ToJsonString());
    }

    public void Dispose()
    {
        try{ Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>
/// The real app on a free local port, with its hosted services. Only Docker and the downloads are stand-ins.
/// </summary>
internal sealed class AppHost : WebApplicationFactory<Program>
{
    private readonly InstallFolder _folder;

    public FakeDocker Docker { get; } = new();
    public FakeSetupDownloadService Downloads { get; } = new();
    public string Address => ClientOptions.BaseAddress.ToString();

    public AppHost(InstallFolder folder)
    {
        _folder = folder;
        UseKestrel(0);
        StartServer();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseContentRoot(_folder.App);
        builder.UseStaticWebAssets();
        // At startup the app deletes the database at its default path once another one is in use.
        builder.UseSetting("oao:DefaultDbPath", _folder.FirstDatabase);
        // Without this, warnings also go to the Windows event log.
        builder.ConfigureLogging(logging => logging.ClearProviders().AddConsole());
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IDockerClient>();
            services.AddSingleton(Docker.Client);
            services.RemoveAll<SetupDownloadService>();
            services.AddSingleton<SetupDownloadService>(Downloads);
        });
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        // The end of a process closes these too. Windows does not delete a file that is still open.
        SqliteConnection.ClearAllPools();
    }

    /// <summary>Adds an admin who signs in with a password and a code. Returns the key for the codes.</summary>
    public async Task<string> AddAdminAsync(string name, string password)
    {
        await using var scope = Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var admin = new AppUser { UserName = name, DisplayName = name, CreatedAt = DateTimeOffset.UtcNow };
        Assert.True((await users.CreateAsync(admin, password)).Succeeded);
        Assert.True((await users.AddToRoleAsync(admin, "Admin")).Succeeded);
        Assert.True((await users.ResetAuthenticatorKeyAsync(admin)).Succeeded);
        Assert.True((await users.SetTwoFactorEnabledAsync(admin, true)).Succeeded);
        return (await users.GetAuthenticatorKeyAsync(admin))!;
    }
}
