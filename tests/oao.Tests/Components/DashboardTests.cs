using Bunit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using oao.Web.Components.Layout;
using oao.Web.Components.Pages;
using oao.Web.Data;
using oao.Web.Data.Entities;
using oao.Web.Hubs;
using oao.Web.Services;

namespace oao.Tests.Components;

public class DashboardTests
{
    [Fact]
    public async Task Admin_SeesTheActionsOfEveryModel()
    {
        await using var context = await CreateContextAsync("Admin", withModels: true);

        var page = context.Render<Dashboard>();

        Assert.Contains("Actions", Texts(page, "th"));
        Assert.Equal(["Stop", "Start", "Remove"], Texts(page, "table button"));
    }

    [Fact]
    public async Task User_SeesTheModelsButNoActions()
    {
        await using var context = await CreateContextAsync("User", withModels: true);

        var page = context.Render<Dashboard>();

        Assert.Equal(["Status", "Name", "Checkpoint", "Port"], Texts(page, "th"));
        Assert.Equal(2, page.FindAll("tbody tr").Count);
        Assert.Equal(8, page.FindAll("tbody td").Count);
        Assert.Empty(page.FindAll("button"));
        Assert.Single(page.FindAll("a[href='/logs']"));
    }

    [Theory]
    [InlineData("Admin", 1)]
    [InlineData("User", 0)]
    public async Task WithNoModels_OnlyAnAdminIsSentToTheDeployPage(string role, int links)
    {
        await using var context = await CreateContextAsync(role, withModels: false);

        var page = context.Render<Dashboard>();

        Assert.Contains("No models registered.", page.Markup);
        Assert.Equal(links, page.FindAll("a[href='/deploy']").Count);
    }

    [Fact]
    public async Task Dashboard_ACpuModel_SaysCpuInsteadOfFp16()
    {
        await using var context = await CreateContextAsync("User", withModels: true);
        var factory = context.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
        {
            (await db.ModelProfiles.SingleAsync(m => m.Name == "active")).UseCpu = true;
            await db.SaveChangesAsync();
        }

        var page = context.Render<Dashboard>();

        Assert.Equal("CPU", Assert.Single(Texts(page, "td:nth-child(2) small")));
        Assert.DoesNotContain("FP16", page.Markup);
    }

    [Fact]
    public async Task Dashboard_WithoutAGpu_SaysSo()
    {
        await using var context = await CreateContextAsync("User", withModels: false);
        var page = context.Render<Dashboard>();
        Assert.Contains("loading...", page.Markup);

        context.Services.GetRequiredService<GpuMetricsState>().MarkNotFound();

        page.WaitForAssertion(
            () => Assert.Contains("No NVIDIA graphics card found", page.Markup),
            timeout: TimeSpan.FromMinutes(2));
        Assert.DoesNotContain("loading...", page.Markup);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Menu_WithoutAGpu_SaysSo(bool knownBeforeTheMenuOpens)
    {
        await using var context = await CreateContextAsync("User", withModels: false);
        var gpuState = context.Services.GetRequiredService<GpuMetricsState>();
        if (knownBeforeTheMenuOpens)
            gpuState.MarkNotFound();

        var menu = context.Render<NavMenu>();
        gpuState.MarkNotFound();

        menu.WaitForAssertion(
            () => Assert.Equal("GPU: none found", menu.Find("#gpu-indicator").TextContent),
            timeout: TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task StartingAModelThatAnotherSessionRemoved_SaysSoAndTakesItOffTheList()
    {
        await using var context = await CreateContextAsync("Admin", withModels: true);
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        Mock.Get(context.Services.GetRequiredService<IDockerOrchestratorService>())
            .Setup(o => o.SwapModelAsync(It.Is<ModelProfile>(m => m.Name == "idle")))
            .ThrowsAsync(new InvalidOperationException("The model 'idle' was removed."));
        var logs = Mock.Get(context.Services.GetRequiredService<IContainerLogService>());
        var page = context.Render<Dashboard>();
        await using (var db = await context.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            db.ModelProfiles.Remove(await db.ModelProfiles.SingleAsync(m => m.Name == "idle"));
            await db.SaveChangesAsync();
        }

        page.FindAll("table button").Single(b => b.TextContent == "Start").Click();
        page.FindAll("[role=dialog] button").Single(b => b.TextContent == "Start").Click();

        page.WaitForAssertion(() => Assert.Equal(
            "Failed to start model: The model 'idle' was removed.",
            page.Find(".alert-danger").TextContent), timeout: TimeSpan.FromMinutes(2));
        Assert.Contains("active", Assert.Single(page.FindAll("tbody tr")).TextContent);
        // The model that goes on running keeps its log on the page.
        logs.Verify(l => l.SubscribeCallback("abc123def456", It.IsAny<string>(), It.IsAny<Action<LogLineEvent>>()), Times.Once);
        logs.VerifyNoOtherCalls();
        Assert.Contains("Latest TTS Model Output", page.Markup);
    }

    private static string[] Texts(IRenderedComponent<Dashboard> page, string selector) =>
        page.FindAll(selector).Select(e => e.TextContent.Trim()).ToArray();

    private static async Task<BunitContext> CreateContextAsync(string role, bool withModels)
    {
        var context = new BunitContext();
        context.AddAuthorization().SetAuthorized("visitor").SetRoles(role);

        var database = Guid.NewGuid().ToString();
        context.Services.AddDbContextFactory<AppDbContext>(o => o.UseInMemoryDatabase(database));
        context.Services.AddSingleton(new Mock<IDockerOrchestratorService>().Object);
        context.Services.AddSingleton(new Mock<IContainerLogService>().Object);
        context.Services.AddSingleton<GpuMetricsState>();
        context.Services.AddSingleton(new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance));

        if (withModels)
        {
            var factory = context.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var db = await factory.CreateDbContextAsync();
            db.ModelProfiles.AddRange(
                Model("active", ModelStatus.Running, "abc123def456"),
                Model("idle", ModelStatus.Stopped, "aabbccddeeff"));
            await db.SaveChangesAsync();
        }

        return context;
    }

    private static ModelProfile Model(string name, ModelStatus status, string containerId) => new()
    {
        Name = name, CheckpointPath = $"/checkpoints/{name}",
        ImageTag = "fishaudio/fish-speech:server-cuda",
        HostPort = 9001, ContainerId = containerId, Status = status
    };
}
