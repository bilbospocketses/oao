using System.Net;
using Bunit;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using oao.Web.Components.Layout;
using oao.Web.Components.Pages;
using oao.Web.Data;
using oao.Web.Data.Entities;
using oao.Web.Hubs;
using oao.Web.Proxy;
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

    [Theory]
    [InlineData(null)]
    [InlineData(DeletedContainer)]
    [InlineData(NewContainer)]
    public async Task StartingAModel_ShowsTheLogOfItsContainer(string? containerId)
    {
        await using var context = CreateContext(out var options);
        await SaveAsync(options, db => db.ModelProfiles.Add(
            Model("narrator", containerId is null ? ModelStatus.Created : ModelStatus.Stopped, containerId)));
        using var session = new AppDbContext(options);
        Orchestrator(context).Setup(o => o.SwapModelAsync(It.IsAny<ModelProfile>()))
            .Returns(CreateOrchestrator(context, session).SwapModelAsync);
        var page = context.Render<Dashboard>();

        page.FindAll("table button").Single(b => b.TextContent == "Start").Click();
        page.FindAll("[role=dialog] button").Single(b => b.TextContent == "Start").Click();

        page.WaitForAssertion(() => Assert.Contains("Latest TTS Model Output", page.Markup), timeout: HangTimeout);
        Assert.Empty(page.FindAll(".alert-danger"));
        Assert.Equal([$"SubscribeCallback {NewContainer}"], LogCalls(context));
    }

    [Fact]
    public async Task AModelDeployedInAnotherTab_IsOnTheList()
    {
        await using var context = CreateContext(out var options);
        await SaveAsync(options, db => db.ModelProfiles.Add(Model("first", ModelStatus.Running, DeletedContainer)));
        var page = context.Render<Dashboard>();

        var second = Model("second", ModelStatus.Created, null);
        await SaveAsync(options, db => db.ModelProfiles.Add(second));
        using (var otherTab = new AppDbContext(options))
            await CreateOrchestrator(context, otherTab).SwapModelAsync(second);

        page.WaitForAssertion(() => Assert.Contains(page.FindAll("tbody tr"),
            row => row.TextContent.Contains("second") && row.TextContent.Contains("Running")), timeout: HangTimeout);
        page.FindAll("table button").Single(b => b.TextContent == "Start").Click();
        Assert.Equal("This will stop 'second' before starting 'first'. Continue?",
            page.Find("[role=dialog] .modal-body").TextContent.Trim());
    }

    [Fact]
    public async Task AStatusEvent_KeepsTheRowsInPlace_AndTheLogOfTheSameContainer()
    {
        await using var context = CreateContext(out var options);
        await SaveAsync(options, db => db.ModelProfiles.AddRange(
            Model("b", ModelStatus.Running, "bbbbbbbbbbbb"),
            Model("c", ModelStatus.Stopped, "cccccccccccc"),
            Model("d", ModelStatus.Stopped, "dddddddddddd")));
        Action<LogLineEvent>? log = null;
        Mock.Get(context.Services.GetRequiredService<IContainerLogService>())
            .Setup(l => l.SubscribeCallback("bbbbbbbbbbbb", It.IsAny<string>(), It.IsAny<Action<LogLineEvent>>()))
            .Callback((string _, string _, Action<LogLineEvent> callback) => log = callback);
        var page = context.Render<Dashboard>();
        log!(new LogLineEvent("bbbbbbbbbbbb", DateTimeOffset.UtcNow, "The model is ready"));
        Assert.Equal(["b", "c", "d"], RowNames(page));

        await SaveAsync(options, db =>
        {
            db.ModelProfiles.Remove(db.ModelProfiles.Single(m => m.Name == "c"));
            db.ModelProfiles.Add(Model("a", ModelStatus.Created, null));
        });
        RaiseStatus(context, options);

        page.WaitForAssertion(() => Assert.Equal(["b", "d", "a"], RowNames(page)), timeout: HangTimeout);
        Assert.Contains("The model is ready", page.Markup);
        Assert.Equal(["SubscribeCallback bbbbbbbbbbbb"], LogCalls(context));

        await SaveAsync(options, db =>
        {
            db.ModelProfiles.Single(m => m.Name == "b").Status = ModelStatus.Stopped;
            db.ModelProfiles.Single(m => m.Name == "d").Status = ModelStatus.Running;
        });
        RaiseStatus(context, options);

        page.WaitForAssertion(() => Assert.Contains(page.FindAll("tbody tr"),
            row => row.TextContent.Contains("/checkpoints/d") && row.TextContent.Contains("Running")), timeout: HangTimeout);
        Assert.Equal(["b", "d", "a"], RowNames(page));
        Assert.Equal(
            ["SubscribeCallback bbbbbbbbbbbb", "UnsubscribeCallback bbbbbbbbbbbb", "SubscribeCallback dddddddddddd"],
            LogCalls(context));
    }

    [Fact]
    public async Task AnOlderReadThatEndsLast_DoesNotReplaceTheNewerOne()
    {
        await using var context = CreateContext(out var options);
        var reads = Reads(context);
        await SaveAsync(options, db => db.ModelProfiles.Add(Model("narrator", ModelStatus.Running, "bbbbbbbbbbbb")));
        var page = context.Render<Dashboard>();
        // What a read that began earlier found: the model in its previous container.
        var older = NewOptions();
        await SaveAsync(older, db => db.ModelProfiles.Add(Model("narrator", ModelStatus.Running, "aaaaaaaaaaaa")));
        await SaveAsync(options, db =>
        {
            var model = db.ModelProfiles.Single();
            model.Status = ModelStatus.Stopped;
            model.ContainerId = null;
        });

        reads.Hold = true;
        RaiseStatus(context, options);
        RaiseStatus(context, options);
        Assert.Equal(2, reads.Held.Count);
        await reads.EndAsync(1, options).WaitAsync(HangTimeout);
        await reads.EndAsync(0, older).WaitAsync(HangTimeout);

        page.Render();
        Assert.Contains("Stopped", Assert.Single(page.FindAll("tbody tr")).TextContent);
        Assert.DoesNotContain("Latest TTS Model Output", page.Markup);
        Assert.Equal(["SubscribeCallback bbbbbbbbbbbb", "UnsubscribeCallback bbbbbbbbbbbb"], LogCalls(context));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReadThatEndsOnAClosedPage_FollowsNoLog(bool firstRead)
    {
        await using var context = CreateContext(out var options);
        var reads = Reads(context);
        await SaveAsync(options, db => db.ModelProfiles.Add(Model("narrator", ModelStatus.Stopped, "bbbbbbbbbbbb")));
        reads.Hold = firstRead;
        context.Render<Dashboard>();
        await SaveAsync(options, db => db.ModelProfiles.Single().Status = ModelStatus.Running);
        reads.Hold = true;
        if (!firstRead)
            RaiseStatus(context, options);
        Assert.Single(reads.Held);

        await context.DisposeComponentsAsync();
        var started = reads.Started;
        reads.Hold = false;
        await reads.EndAsync(0, options).WaitAsync(HangTimeout);
        // The page takes its last steps on this thread's dispatcher before this returns.
        await context.Renderer.Dispatcher.InvokeAsync(() => { });

        Assert.Empty(LogCalls(context));
        Assert.Equal(started, reads.Started);
    }

    [Fact]
    public async Task AnEventThatArrivesOnAClosedPage_ReadsNothing()
    {
        await using var context = CreateContext(out var options);
        var reads = Reads(context);
        await SaveAsync(options, db => db.ModelProfiles.Add(Model("narrator", ModelStatus.Running, "bbbbbbbbbbbb")));
        var page = context.Render<Dashboard>();
        reads.Hold = true;

        await page.InvokeAsync(() =>
        {
            // Sent while the page is busy, so the page gets it only after it has closed.
            Assert.True(Task.Run(() => RaiseStatus(context, options)).Wait(HangTimeout));
            return page.Instance.DisposeAsync().AsTask();
        });
        await page.InvokeAsync(() => { });

        Assert.Empty(reads.Held);
        Assert.Equal(["SubscribeCallback bbbbbbbbbbbb", "UnsubscribeCallback bbbbbbbbbbbb"], LogCalls(context));
    }

    // Only reached when the page hangs.
    private static readonly TimeSpan HangTimeout = TimeSpan.FromMinutes(2);

    private const string DeletedContainer = "aaaaaaaaaaaa";
    private const string NewContainer = "abc123def456";

    /// <summary>What an admin's dashboard needs.</summary>
    private static BunitContext CreateContext(out DbContextOptions<AppDbContext> options)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.AddAuthorization().SetAuthorized("visitor").SetRoles("Admin");
        var current = options = NewOptions();
        context.Services.AddSingleton<IDbContextFactory<AppDbContext>>(new HeldReads(current));
        context.Services.AddSingleton(new Mock<IDockerOrchestratorService>().Object);
        context.Services.AddSingleton(new Mock<IContainerLogService>().Object);
        context.Services.AddSingleton<GpuMetricsState>();
        context.Services.AddSingleton(new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance));
        return context;
    }

    private static DbContextOptions<AppDbContext> NewOptions() =>
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    private static async Task SaveAsync(DbContextOptions<AppDbContext> options, Action<AppDbContext> change)
    {
        using var db = new AppDbContext(options);
        change(db);
        await db.SaveChangesAsync();
    }

    /// <summary>The real orchestrator. Docker creates <see cref="NewContainer"/> and knows no other one.</summary>
    private static DockerOrchestratorService CreateOrchestrator(BunitContext context, AppDbContext session)
    {
        var containers = new Mock<IContainerOperations>();
        containers.Setup(c => c.InspectContainerAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DockerContainerNotFoundException(HttpStatusCode.NotFound, "No such container"));
        containers.Setup(c => c.InspectContainerAsync(NewContainer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerInspectResponse { State = new ContainerState { Status = "exited" } });
        containers.Setup(c => c.CreateContainerAsync(It.IsAny<CreateContainerParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreateContainerResponse { ID = NewContainer });
        var docker = new Mock<IDockerClient>();
        docker.Setup(d => d.Containers).Returns(containers.Object);
        var clients = new Mock<IHubClients>();
        clients.Setup(c => c.All).Returns(new Mock<IClientProxy>().Object);
        var hub = new Mock<IHubContext<OrchestratorHub>>();
        hub.Setup(h => h.Clients).Returns(clients.Object);
        return new DockerOrchestratorService(
            docker.Object, new Mock<IContainerConfigService>().Object, session,
            new Mock<ProxyConfigProvider>().Object, new Mock<IDockerNetworkService>().Object, hub.Object,
            context.Services.GetRequiredService<OrchestratorEventBus>(),
            TestAuthenticationStateProvider.Admin, NullLogger<DockerOrchestratorService>.Instance);
    }

    /// <summary>Sends the saved models to the pages, as the app does.</summary>
    private static void RaiseStatus(BunitContext context, DbContextOptions<AppDbContext> options)
    {
        using var db = new AppDbContext(options);
        context.Services.GetRequiredService<OrchestratorEventBus>().RaiseContainerStatus(db.ModelProfiles
            .Select(m => new ContainerStatusEvent(m.Id, m.Name, m.Status.ToString(), m.HostPort, m.LastStartedAt))
            .ToList());
    }

    private static string[] LogCalls(BunitContext context) =>
        Mock.Get(context.Services.GetRequiredService<IContainerLogService>())
            .Invocations.Select(i => $"{i.Method.Name} {i.Arguments[0]}").ToArray();

    private static string[] RowNames(IRenderedComponent<Dashboard> page) =>
        Texts(page, "tbody td:nth-child(3)").Select(path => path.Split('/')[^1]).ToArray();

    private static Mock<IDockerOrchestratorService> Orchestrator(BunitContext context) =>
        Mock.Get(context.Services.GetRequiredService<IDockerOrchestratorService>());

    private static HeldReads Reads(BunitContext context) =>
        (HeldReads)context.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();

    /// <summary>The page's database, whose reads a test can hold and then end in any order.</summary>
    private sealed class HeldReads(DbContextOptions<AppDbContext> current) : IDbContextFactory<AppDbContext>
    {
        public bool Hold { get; set; }
        public int Started { get; private set; }
        public List<TaskCompletionSource<AppDbContext>> Held { get; } = [];

        public AppDbContext CreateDbContext() => new(current);

        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            Started++;
            if (!Hold) return Task.FromResult(CreateDbContext());

            var read = new TaskCompletionSource<AppDbContext>(TaskCreationOptions.RunContinuationsAsynchronously);
            Held.Add(read);
            return read.Task;
        }

        /// <summary>Lets a held read find this database. Completes when the page is done with the read.</summary>
        public Task EndAsync(int index, DbContextOptions<AppDbContext> found)
        {
            var db = new ReadContext(found);
            Held[index].SetResult(db);
            return db.Done;
        }

        private sealed class ReadContext(DbContextOptions<AppDbContext> options) : AppDbContext(options)
        {
            private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task Done => _done.Task;

            public override async ValueTask DisposeAsync()
            {
                await base.DisposeAsync();
                _done.TrySetResult();
            }
        }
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

    private static ModelProfile Model(string name, ModelStatus status, string? containerId) => new()
    {
        Name = name, CheckpointPath = $"/checkpoints/{name}",
        ImageTag = "fishaudio/fish-speech:server-cuda",
        HostPort = 9001, ContainerId = containerId, Status = status
    };
}
