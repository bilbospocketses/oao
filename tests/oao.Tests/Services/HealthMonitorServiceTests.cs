using Docker.DotNet;
using Docker.DotNet.Models;
using oao.Web.Data;
using oao.Web.Data.Entities;
using oao.Web.Hubs;
using oao.Web.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace oao.Tests.Services;

public class HealthMonitorServiceTests
{
    private static AppDbContext CreateInMemoryContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var ctx = new AppDbContext(options);
        ctx.Database.EnsureCreated();
        return ctx;
    }

    private static IConfiguration CreateConfig(int intervalSeconds = 1)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["oao:HealthCheckIntervalSeconds"] = intervalSeconds.ToString()
            })
            .Build();
    }

    [Fact]
    public async Task CheckHealthAsync_SetsErrorOnFailure()
    {
        var context = CreateInMemoryContext();
        var model = new ModelProfile
        {
            Name = "unhealthy",
            CheckpointPath = @"D:\path",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            ContainerId = "container-1",
            Status = ModelStatus.Running
        };
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        var mockTts = new Mock<ITtsClientService>();
        mockTts.Setup(t => t.GetHealthAsync(It.IsAny<string>()))
            .ReturnsAsync(false);

        var mockDocker = new Mock<IDockerClient>();
        var scopeFactory = CreateScopeFactory(context, mockTts.Object);
        var (hubMock, gpuState) = CreateHubMocks();
        var service = new HealthMonitorService(
            scopeFactory, mockDocker.Object, CreateConfig(),
            NullLogger<HealthMonitorService>.Instance, hubMock.Object, gpuState, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance));

        // Need 5 consecutive failures to set Error status
        for (int i = 0; i < 5; i++)
            await service.CheckHealthAsync();

        var updated = await context.ModelProfiles.FirstAsync(m => m.Name == "unhealthy");
        Assert.Equal(ModelStatus.Error, updated.Status);
    }

    [Fact]
    public async Task CheckHealthAsync_ConfirmsRunningOnSuccess()
    {
        var context = CreateInMemoryContext();
        var model = new ModelProfile
        {
            Name = "healthy",
            CheckpointPath = @"D:\path",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            ContainerId = "container-1",
            Status = ModelStatus.Running
        };
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        var mockTts = new Mock<ITtsClientService>();
        mockTts.Setup(t => t.GetHealthAsync(It.IsAny<string>()))
            .ReturnsAsync(true);

        var mockDocker = new Mock<IDockerClient>();
        var scopeFactory = CreateScopeFactory(context, mockTts.Object);
        var (hubMock, gpuState) = CreateHubMocks();
        var service = new HealthMonitorService(
            scopeFactory, mockDocker.Object, CreateConfig(),
            NullLogger<HealthMonitorService>.Instance, hubMock.Object, gpuState, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance));

        await service.CheckHealthAsync();

        var updated = await context.ModelProfiles.FirstAsync(m => m.Name == "healthy");
        Assert.Equal(ModelStatus.Running, updated.Status);
    }

    [Fact]
    public async Task CheckHealthAsync_DoesNothingWhenNoRunningModel()
    {
        var context = CreateInMemoryContext();
        var model = new ModelProfile
        {
            Name = "stopped",
            CheckpointPath = @"D:\path",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            Status = ModelStatus.Stopped
        };
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        var mockTts = new Mock<ITtsClientService>();
        var mockDocker = new Mock<IDockerClient>();
        var scopeFactory = CreateScopeFactory(context, mockTts.Object);
        var (hubMock, gpuState) = CreateHubMocks();
        var service = new HealthMonitorService(
            scopeFactory, mockDocker.Object, CreateConfig(),
            NullLogger<HealthMonitorService>.Instance, hubMock.Object, gpuState, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance));

        await service.CheckHealthAsync();

        mockTts.Verify(t => t.GetHealthAsync(It.IsAny<string>()), Times.Never);
    }

    private static IServiceScopeFactory CreateScopeFactory(AppDbContext context, ITtsClientService? ttsClient = null)
    {
        var mockScope = new Mock<IServiceScope>();
        var mockProvider = new Mock<IServiceProvider>();
        mockProvider.Setup(p => p.GetService(typeof(AppDbContext))).Returns(context);
        if (ttsClient is not null)
            mockProvider.Setup(p => p.GetService(typeof(ITtsClientService))).Returns(ttsClient);
        mockScope.Setup(s => s.ServiceProvider).Returns(mockProvider.Object);

        var mockFactory = new Mock<IServiceScopeFactory>();
        mockFactory.Setup(f => f.CreateScope()).Returns(mockScope.Object);
        return mockFactory.Object;
    }

    [Fact]
    public async Task CheckHealthAsync_UsesDockerInspection_WhenActiveJobsExist()
    {
        var context = CreateInMemoryContext();
        var model = new ModelProfile
        {
            Name = "busy-model",
            CheckpointPath = @"D:\path",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            ContainerId = "container-busy",
            Status = ModelStatus.Running
        };
        context.ModelProfiles.Add(model);

        var job = new TtsJob
        {
            ModelProfileId = model.Id,
            InputText = "test",
            Format = "wav",
            OutputFileName = "test.wav",
            Status = TtsJobStatus.Processing
        };
        context.TtsJobs.Add(job);
        await context.SaveChangesAsync();

        var mockTts = new Mock<ITtsClientService>();
        mockTts.Setup(t => t.GetHealthAsync(It.IsAny<string>())).ReturnsAsync(true);

        var mockDocker = new Mock<IDockerClient>();
        var mockContainers = new Mock<Docker.DotNet.IContainerOperations>();
        mockContainers.Setup(c => c.InspectContainerAsync("container-busy", default))
            .ReturnsAsync(new ContainerInspectResponse
            {
                State = new ContainerState { Running = true }
            });
        mockDocker.Setup(d => d.Containers).Returns(mockContainers.Object);

        var scopeFactory = CreateScopeFactory(context, mockTts.Object);
        var (hubMock, gpuState) = CreateHubMocks();
        var service = new HealthMonitorService(
            scopeFactory, mockDocker.Object, CreateConfig(),
            NullLogger<HealthMonitorService>.Instance, hubMock.Object, gpuState, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance));

        await service.CheckHealthAsync();

        mockContainers.Verify(c => c.InspectContainerAsync("container-busy", default), Times.Once);
        mockTts.Verify(t => t.GetHealthAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task CheckHealthAsync_DoesNotSetError_BeforeFiveFailures()
    {
        var context = CreateInMemoryContext();
        var model = new ModelProfile
        {
            Name = "almost-failing",
            CheckpointPath = @"D:\path",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            ContainerId = "container-4",
            Status = ModelStatus.Running
        };
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        var mockTts = new Mock<ITtsClientService>();
        mockTts.Setup(t => t.GetHealthAsync(It.IsAny<string>())).ReturnsAsync(false);

        var mockDocker = new Mock<IDockerClient>();
        var scopeFactory = CreateScopeFactory(context, mockTts.Object);
        var (hubMock, gpuState) = CreateHubMocks();
        var service = new HealthMonitorService(
            scopeFactory, mockDocker.Object, CreateConfig(),
            NullLogger<HealthMonitorService>.Instance, hubMock.Object, gpuState, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance));

        // Only 4 failures — should NOT set Error
        for (int i = 0; i < 4; i++)
            await service.CheckHealthAsync();

        var updated = await context.ModelProfiles.FirstAsync(m => m.Name == "almost-failing");
        Assert.Equal(ModelStatus.Running, updated.Status);
    }

    [Fact]
    public async Task CheckHealthAsync_ResetsConsecutiveFailures_OnSuccess()
    {
        var context = CreateInMemoryContext();
        var model = new ModelProfile
        {
            Name = "intermittent",
            CheckpointPath = @"D:\path",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            ContainerId = "container-int",
            Status = ModelStatus.Running
        };
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        var mockTts = new Mock<ITtsClientService>();
        var mockDocker = new Mock<IDockerClient>();
        var scopeFactory = CreateScopeFactory(context, mockTts.Object);
        var (hubMock, gpuState) = CreateHubMocks();
        var service = new HealthMonitorService(
            scopeFactory, mockDocker.Object, CreateConfig(),
            NullLogger<HealthMonitorService>.Instance, hubMock.Object, gpuState, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance));

        // Fail 3 times
        mockTts.Setup(t => t.GetHealthAsync(It.IsAny<string>())).ReturnsAsync(false);
        for (int i = 0; i < 3; i++)
            await service.CheckHealthAsync();

        // Succeed once — resets the counter
        mockTts.Setup(t => t.GetHealthAsync(It.IsAny<string>())).ReturnsAsync(true);
        await service.CheckHealthAsync();

        // Fail 4 more times — total consecutive is only 4, not 7
        mockTts.Setup(t => t.GetHealthAsync(It.IsAny<string>())).ReturnsAsync(false);
        for (int i = 0; i < 4; i++)
            await service.CheckHealthAsync();

        var updated = await context.ModelProfiles.FirstAsync(m => m.Name == "intermittent");
        Assert.Equal(ModelStatus.Running, updated.Status);
    }

    [Fact]
    public async Task CheckHealthAsync_RecoverFromError_OnSuccessfulHealthCheck()
    {
        var context = CreateInMemoryContext();
        var model = new ModelProfile
        {
            Name = "recovering",
            CheckpointPath = @"D:\path",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            ContainerId = "container-err",
            Status = ModelStatus.Error
        };
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        var mockTts = new Mock<ITtsClientService>();
        mockTts.Setup(t => t.GetHealthAsync(It.IsAny<string>())).ReturnsAsync(true);

        var mockDocker = new Mock<IDockerClient>();
        var scopeFactory = CreateScopeFactory(context, mockTts.Object);
        var (hubMock, gpuState) = CreateHubMocks();
        var service = new HealthMonitorService(
            scopeFactory, mockDocker.Object, CreateConfig(),
            NullLogger<HealthMonitorService>.Instance, hubMock.Object, gpuState, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance));

        await service.CheckHealthAsync();

        var updated = await context.ModelProfiles.FirstAsync(m => m.Name == "recovering");
        Assert.Equal(ModelStatus.Running, updated.Status);
    }

    [Fact]
    public async Task CheckHealth_AnOlderErrorModel_DoesNotHideTheRunningOne()
    {
        var context = CreateInMemoryContext();
        context.ModelProfiles.Add(new ModelProfile
        {
            Name = "failed", CheckpointPath = @"D:\path1",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001, ContainerId = "container-old", Status = ModelStatus.Error
        });
        await context.SaveChangesAsync();
        context.ModelProfiles.Add(new ModelProfile
        {
            Name = "running", CheckpointPath = @"D:\path2",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9002, ContainerId = "container-new", Status = ModelStatus.Running
        });
        await context.SaveChangesAsync();
        var mockTts = new Mock<ITtsClientService>();
        mockTts.Setup(t => t.GetHealthAsync(It.IsAny<string>())).ReturnsAsync(true);
        var (hubMock, gpuState) = CreateHubMocks();
        var service = new HealthMonitorService(
            CreateScopeFactory(context, mockTts.Object), new Mock<IDockerClient>().Object, CreateConfig(),
            NullLogger<HealthMonitorService>.Instance, hubMock.Object, gpuState, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance));

        await service.CheckHealthAsync();

        mockTts.Verify(t => t.GetHealthAsync("http://localhost:9002"), Times.Once);
        mockTts.VerifyNoOtherCalls();
        Assert.Equal(ModelStatus.Error, (await context.ModelProfiles.SingleAsync(m => m.Name == "failed")).Status);
    }

    [Fact]
    public async Task CheckHealth_WhileLoading_DoesNotCountFailures()
    {
        var (service, _, statusAsync) = await CreateUnansweringModelAsync(startedMinutesAgo: 1, containerRunning: true);

        for (int i = 0; i < 6; i++)
            await service.CheckHealthAsync();

        Assert.Equal(ModelStatus.Running, await statusAsync());
    }

    [Fact]
    public async Task CheckHealth_AfterTheAllowance_CountsFailures()
    {
        var (service, containers, statusAsync) = await CreateUnansweringModelAsync(startedMinutesAgo: 11, containerRunning: true);

        for (int i = 0; i < 5; i++)
            await service.CheckHealthAsync();

        Assert.Equal(ModelStatus.Error, await statusAsync());
        containers.Verify(c => c.InspectContainerAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CheckHealth_ContainerExitedWhileLoading_IsAnError()
    {
        var (service, _, statusAsync) = await CreateUnansweringModelAsync(startedMinutesAgo: 1, containerRunning: false);

        for (int i = 0; i < 5; i++)
            await service.CheckHealthAsync();

        Assert.Equal(ModelStatus.Error, await statusAsync());
    }

    [Fact]
    public async Task CheckHealth_WhileLoading_ForgetsEarlierFailures()
    {
        var (service, containers, statusAsync) = await CreateUnansweringModelAsync(startedMinutesAgo: 1, containerRunning: false);
        for (int i = 0; i < 4; i++)
            await service.CheckHealthAsync();

        SetContainerRunning(containers, true);
        await service.CheckHealthAsync();
        SetContainerRunning(containers, false);
        for (int i = 0; i < 4; i++)
            await service.CheckHealthAsync();

        Assert.Equal(ModelStatus.Running, await statusAsync());
    }

    [Fact]
    public void GpuState_NotFound_ClearsWhenMetricsArrive_AndIsIgnoredAfterThem()
    {
        var state = new GpuMetricsState();
        var changes = 0;
        state.OnChange += () => changes++;
        Assert.False(state.NotFound);

        state.MarkNotFound();
        state.MarkNotFound();
        Assert.True(state.NotFound);
        Assert.Equal(1, changes);

        state.Update(new GpuMetricsEvent(4096, 12288, 50));
        Assert.False(state.NotFound);
        Assert.Equal(2, changes);

        state.MarkNotFound();
        Assert.False(state.NotFound);
        Assert.Equal(2, changes);
    }

    private static async Task<(HealthMonitorService service, Mock<IContainerOperations> containers, Func<Task<ModelStatus>> statusAsync)>
        CreateUnansweringModelAsync(int startedMinutesAgo, bool containerRunning)
    {
        var context = CreateInMemoryContext();
        context.ModelProfiles.Add(new ModelProfile
        {
            Name = "loading",
            CheckpointPath = @"D:\path",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            ContainerId = "container-1",
            Status = ModelStatus.Running,
            LastStartedAt = DateTimeOffset.UtcNow.AddMinutes(-startedMinutesAgo)
        });
        await context.SaveChangesAsync();

        var mockTts = new Mock<ITtsClientService>();
        mockTts.Setup(t => t.GetHealthAsync(It.IsAny<string>())).ReturnsAsync(false);

        var containers = new Mock<IContainerOperations>();
        SetContainerRunning(containers, containerRunning);
        var mockDocker = new Mock<IDockerClient>();
        mockDocker.Setup(d => d.Containers).Returns(containers.Object);

        var (hubMock, gpuState) = CreateHubMocks();
        var service = new HealthMonitorService(
            CreateScopeFactory(context, mockTts.Object), mockDocker.Object, CreateConfig(),
            NullLogger<HealthMonitorService>.Instance, hubMock.Object, gpuState, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance));

        return (service, containers, async () => (await context.ModelProfiles.SingleAsync()).Status);
    }

    private static void SetContainerRunning(Mock<IContainerOperations> containers, bool running) =>
        containers.Setup(c => c.InspectContainerAsync("container-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerInspectResponse { State = new ContainerState { Running = running } });

    private static (Mock<IHubContext<OrchestratorHub>> hubMock, GpuMetricsState gpuState) CreateHubMocks()
    {
        var hubMock = new Mock<IHubContext<OrchestratorHub>>();
        var clientsMock = new Mock<IHubClients>();
        var clientProxyMock = new Mock<IClientProxy>();
        clientsMock.Setup(c => c.All).Returns(clientProxyMock.Object);
        hubMock.Setup(h => h.Clients).Returns(clientsMock.Object);
        return (hubMock, new GpuMetricsState());
    }
}
