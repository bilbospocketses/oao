using Bunit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using oao.Web;
using oao.Web.Components.Pages;
using oao.Web.Data;
using oao.Web.Data.Entities;
using oao.Web.Services;

namespace oao.Tests.Components;

public class SetupAndDeployTests
{
    [Fact]
    public async Task Setup_LetsTheRootAndTheDatabaseNameBeChosen_ButNotTheThreeFolders()
    {
        await using var context = CreateContext();

        var page = context.Render<Setup>();

        var fields = page.FindAll("input");
        Assert.Equal(
            [PlatformDefaults.DataRoot, "oao.db", "Checkpoints", "References", "Output"],
            fields.Select(f => f.GetAttribute("value")));
        Assert.Equal([false, false, true, true, true], fields.Select(f => f.HasAttribute("readonly")));
    }

    [Theory]
    [InlineData(null, PlatformDefaults.DefaultImageTag)]
    [InlineData("", PlatformDefaults.DefaultImageTag)]
    [InlineData("example/fish-speech:other", "example/fish-speech:other")]
    public async Task Deploy_OffersTheConfiguredImage_OrThePinnedOne(string? configured, string expected)
    {
        await using var context = CreateContext(configured);

        var page = context.Render<Deploy>();

        var label = page.FindAll("label").Single(l => l.TextContent == "Image Tag");
        Assert.Equal(expected, label.ParentElement!.QuerySelector("input")!.GetAttribute("value"));
    }

    private static BunitContext CreateContext(string? imageTag = null)
    {
        var context = new BunitContext();
        var services = context.Services;
        var database = Guid.NewGuid().ToString();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(database));
        services.AddDbContextFactory<AppDbContext>(o => o.UseInMemoryDatabase(database), ServiceLifetime.Scoped);
        services.AddIdentityCore<AppUser>().AddRoles<IdentityRole>().AddEntityFrameworkStores<AppDbContext>();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["oao:DefaultImageTag"] = imageTag })
            .Build());
        services.AddSingleton(new Mock<IWebHostEnvironment>().Object);
        services.AddSingleton(new Mock<ITotpService>().Object);
        services.AddSingleton(new Mock<IDockerOrchestratorService>().Object);
        services.AddSingleton(new Mock<IContainerConfigService>().Object);
        services.AddSingleton<IDataProtectionProvider, EphemeralDataProtectionProvider>();
        services.AddSingleton<SetupDownloadService>();
        services.AddSingleton<SetupSettingsService>();
        return context;
    }
}
