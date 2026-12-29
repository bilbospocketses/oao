using System.Net;
using Docker.DotNet;
using Docker.DotNet.Models;
using oao.Web.Data;
using oao.Web.Data.Entities;
using oao.Web.Hubs;
using oao.Web.Proxy;
using oao.Web.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace oao.Tests.Services;

public class DockerOrchestratorServiceTests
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

    private static Mock<IHubContext<OrchestratorHub>> CreateHubMock()
    {
        var hubMock = new Mock<IHubContext<OrchestratorHub>>();
        var clientsMock = new Mock<IHubClients>();
        var clientProxyMock = new Mock<IClientProxy>();
        clientsMock.Setup(c => c.All).Returns(clientProxyMock.Object);
        hubMock.Setup(h => h.Clients).Returns(clientsMock.Object);
        return hubMock;
    }

    private static Mock<IDockerClient> CreateMockDockerClient()
    {
        var mock = new Mock<IDockerClient>();
        var containerOps = new Mock<IContainerOperations>();

        containerOps.Setup(c => c.CreateContainerAsync(
                It.IsAny<CreateContainerParameters>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreateContainerResponse { ID = "abc123def456" });

        containerOps.Setup(c => c.StartContainerAsync(
                It.IsAny<string>(),
                It.IsAny<ContainerStartParameters>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        containerOps.Setup(c => c.StopContainerAsync(
                It.IsAny<string>(),
                It.IsAny<ContainerStopParameters>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        containerOps.Setup(c => c.RemoveContainerAsync(
                It.IsAny<string>(),
                It.IsAny<ContainerRemoveParameters>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        containerOps.Setup(c => c.InspectContainerAsync(
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerInspectResponse
            {
                State = new ContainerState { Status = "running", Running = true }
            });

        mock.Setup(d => d.Containers).Returns(containerOps.Object);
        return mock;
    }

    [Fact]
    public async Task CreateAndStartModelAsync_CreatesContainerAndUpdatesProfile()
    {
        using var context = CreateInMemoryContext();
        var mockDocker = CreateMockDockerClient();
        var mockConfig = new Mock<IContainerConfigService>();
        mockConfig.Setup(c => c.BuildCreateParams(It.IsAny<ModelProfile>()))
            .Returns(new CreateContainerParameters { Image = "test" });

        var mockProxy = new Mock<ProxyConfigProvider>();
        var mockNetwork = new Mock<IDockerNetworkService>();
        mockNetwork.Setup(n => n.GetContainerIpAsync(It.IsAny<string>()))
            .ReturnsAsync("172.18.0.5");

        var profile = new ModelProfile
        {
            Name = "test", CheckpointPath = @"D:\path",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001, Status = ModelStatus.Created
        };
        context.ModelProfiles.Add(profile);
        await context.SaveChangesAsync();

        var service = new DockerOrchestratorService(mockDocker.Object, mockConfig.Object, context, mockProxy.Object, mockNetwork.Object, CreateHubMock().Object, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance), TestAuthenticationStateProvider.Admin, NullLogger<DockerOrchestratorService>.Instance);
        await service.CreateAndStartModelAsync(profile);

        Assert.Equal("abc123def456", profile.ContainerId);
        Assert.Equal(ModelStatus.Running, profile.Status);
        Assert.NotNull(profile.LastStartedAt);
    }

    [Fact]
    public async Task CreateAndStart_PreparesTheFoldersBeforeTheContainerIsCreated()
    {
        using var context = CreateInMemoryContext();
        var createParams = new CreateContainerParameters { Image = "test" };
        var mockConfig = new Mock<IContainerConfigService>(MockBehavior.Strict);
        var containerOps = new Mock<IContainerOperations>(MockBehavior.Strict);
        var sequence = new MockSequence();
        mockConfig.InSequence(sequence).Setup(c => c.PrepareSharedFolders());
        mockConfig.InSequence(sequence).Setup(c => c.BuildCreateParams(It.IsAny<ModelProfile>()))
            .Returns(createParams);
        containerOps.InSequence(sequence)
            .Setup(c => c.CreateContainerAsync(createParams, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreateContainerResponse { ID = "abc123def456" });
        containerOps.InSequence(sequence)
            .Setup(c => c.StartContainerAsync(
                "abc123def456", It.IsAny<ContainerStartParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var mockDocker = new Mock<IDockerClient>();
        mockDocker.Setup(d => d.Containers).Returns(containerOps.Object);

        var profile = new ModelProfile
        {
            Name = "test", CheckpointPath = @"D:\path",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001, Status = ModelStatus.Created
        };
        context.ModelProfiles.Add(profile);
        await context.SaveChangesAsync();

        var service = new DockerOrchestratorService(mockDocker.Object, mockConfig.Object, context, new Mock<ProxyConfigProvider>().Object, new Mock<IDockerNetworkService>().Object, CreateHubMock().Object, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance), TestAuthenticationStateProvider.Admin, NullLogger<DockerOrchestratorService>.Instance);
        await service.CreateAndStartModelAsync(profile);

        mockConfig.Verify(c => c.PrepareSharedFolders(), Times.Once);
        Assert.Equal(ModelStatus.Running, profile.Status);
    }

    [Fact]
    public async Task StopModelAsync_StopsContainerAndUpdatesStatus()
    {
        using var context = CreateInMemoryContext();
        var mockDocker = CreateMockDockerClient();
        var mockConfig = new Mock<IContainerConfigService>();
        var mockProxy = new Mock<ProxyConfigProvider>();
        var mockNetwork = new Mock<IDockerNetworkService>();

        var profile = new ModelProfile
        {
            Name = "running-model", CheckpointPath = @"D:\path",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001, ContainerId = "abc123def456", Status = ModelStatus.Running
        };
        context.ModelProfiles.Add(profile);
        await context.SaveChangesAsync();

        var service = new DockerOrchestratorService(mockDocker.Object, mockConfig.Object, context, mockProxy.Object, mockNetwork.Object, CreateHubMock().Object, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance), TestAuthenticationStateProvider.Admin, NullLogger<DockerOrchestratorService>.Instance);
        await service.StopModelAsync(profile);

        Assert.Equal(ModelStatus.Stopped, profile.Status);
        mockDocker.Verify(d => d.Containers.StopContainerAsync(
            "abc123def456", It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RemoveModelAsync_DeletesProfileAndRemovesContainer()
    {
        using var context = CreateInMemoryContext();
        var mockDocker = CreateMockDockerClient();
        var mockConfig = new Mock<IContainerConfigService>();
        var mockProxy = new Mock<ProxyConfigProvider>();
        var mockNetwork = new Mock<IDockerNetworkService>();

        var profile = new ModelProfile
        {
            Name = "to-remove", CheckpointPath = @"D:\path",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001, ContainerId = "abc123def456", Status = ModelStatus.Stopped
        };
        context.ModelProfiles.Add(profile);
        await context.SaveChangesAsync();
        var profileId = profile.Id;

        var service = new DockerOrchestratorService(mockDocker.Object, mockConfig.Object, context, mockProxy.Object, mockNetwork.Object, CreateHubMock().Object, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance), TestAuthenticationStateProvider.Admin, NullLogger<DockerOrchestratorService>.Instance);
        await service.RemoveModelAsync(profile);

        // Entity should be deleted from the database
        var deleted = await context.ModelProfiles.FindAsync(profileId);
        Assert.Null(deleted);

        // Docker container removal should have been called
        mockDocker.Verify(d => d.Containers.RemoveContainerAsync(
            "abc123def456", It.IsAny<ContainerRemoveParameters>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task StopModelAsync_WhenTheContainerIsGone_MarksTheModelStopped()
    {
        using var context = CreateInMemoryContext();
        var model = SwapModel("gone", ModelStatus.Running, "aaaaaaaaaaaa");
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();
        var docker = CreateMockDockerClient();
        SetStopError(docker, new DockerContainerNotFoundException(HttpStatusCode.NotFound, "No such container"));

        await CreateSwapService(context, docker).StopModelAsync(model);

        docker.Verify(d => d.Containers.StopContainerAsync(
            "aaaaaaaaaaaa", It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(ModelStatus.Stopped, model.Status);
        Assert.Null(model.ContainerId);
    }

    [Theory]
    [InlineData(ModelStatus.Running)]
    [InlineData(ModelStatus.Stopped)]
    public async Task RemoveModelAsync_WhenTheContainerIsGone_DeletesTheProfileAndSaysSo(ModelStatus status)
    {
        using var context = CreateInMemoryContext();
        var model = SwapModel("gone", status, "aaaaaaaaaaaa");
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();
        var docker = CreateMockDockerClient();
        var gone = new DockerContainerNotFoundException(HttpStatusCode.NotFound, "No such container");
        SetStopError(docker, gone);
        SetRemoveError(docker, gone);
        var eventBus = new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        var updates = new List<List<ContainerStatusEvent>>();
        eventBus.OnContainerStatus += updates.Add;

        await CreateSwapService(context, docker, eventBus).RemoveModelAsync(model);

        Assert.Empty(await context.ModelProfiles.ToListAsync());
        Assert.Empty(updates[^1]);
        // A Running model's container was already found gone at the stop.
        docker.Verify(d => d.Containers.RemoveContainerAsync(
            It.IsAny<string>(), It.IsAny<ContainerRemoveParameters>(), It.IsAny<CancellationToken>()),
            status == ModelStatus.Running ? Times.Never : Times.Once);
    }

    [Theory]
    [InlineData(ModelStatus.Running)]
    [InlineData(ModelStatus.Stopped)]
    public async Task RemoveModelAsync_AnotherDockerError_KeepsTheProfile(ModelStatus status)
    {
        using var context = CreateInMemoryContext();
        var model = SwapModel("kept", status, "aaaaaaaaaaaa");
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();
        var docker = CreateMockDockerClient();
        var error = new DockerApiException(HttpStatusCode.InternalServerError, "docker failed");
        SetStopError(docker, error);
        SetRemoveError(docker, error);

        await Assert.ThrowsAsync<DockerApiException>(
            () => CreateSwapService(context, docker).RemoveModelAsync(model));

        var kept = Assert.Single(await context.ModelProfiles.ToListAsync());
        Assert.Equal(status, kept.Status);
        Assert.Equal("aaaaaaaaaaaa", kept.ContainerId);
    }

    [Fact]
    public async Task SwapModelAsync_StopsCurrentBeforeStartingNew()
    {
        using var context = CreateInMemoryContext();
        var mockDocker = CreateMockDockerClient();
        var mockConfig = new Mock<IContainerConfigService>();
        mockConfig.Setup(c => c.BuildCreateParams(It.IsAny<ModelProfile>()))
            .Returns(new CreateContainerParameters { Image = "test" });

        var mockProxy = new Mock<ProxyConfigProvider>();
        var mockNetwork = new Mock<IDockerNetworkService>();
        mockNetwork.Setup(n => n.GetContainerIpAsync(It.IsAny<string>()))
            .ReturnsAsync("172.18.0.5");

        var running = new ModelProfile
        {
            Name = "current", CheckpointPath = @"D:\path1",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001, ContainerId = "aabbccddeeff", Status = ModelStatus.Running
        };
        var newModel = new ModelProfile
        {
            Name = "new-model", CheckpointPath = @"D:\path2",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9002, Status = ModelStatus.Created
        };
        context.ModelProfiles.AddRange(running, newModel);
        await context.SaveChangesAsync();

        var service = new DockerOrchestratorService(mockDocker.Object, mockConfig.Object, context, mockProxy.Object, mockNetwork.Object, CreateHubMock().Object, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance), TestAuthenticationStateProvider.Admin, NullLogger<DockerOrchestratorService>.Instance);
        await service.SwapModelAsync(newModel);

        Assert.Equal(ModelStatus.Stopped, running.Status);
        Assert.Equal(ModelStatus.Running, newModel.Status);
        Assert.Equal("abc123def456", newModel.ContainerId);
    }

    [Fact]
    public async Task SwapModelAsync_StopsErrorAndRunningModels_BeforeTheNewContainerStarts()
    {
        using var context = CreateInMemoryContext();
        var failed = SwapModel("failed", ModelStatus.Error, "aaaaaaaaaaaa");
        var running = SwapModel("running", ModelStatus.Running, "bbbbbbbbbbbb");
        var next = SwapModel("next", ModelStatus.Created, null);
        context.ModelProfiles.AddRange(failed, running, next);
        await context.SaveChangesAsync();
        var docker = CreateMockDockerClient();
        var calls = new List<string>();
        var containers = Mock.Get(docker.Object.Containers);
        containers.Setup(c => c.StopContainerAsync(
                It.IsAny<string>(), It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()))
            .Callback((string id, ContainerStopParameters _, CancellationToken _) => calls.Add($"stop {id}"))
            .ReturnsAsync(true);
        containers.Setup(c => c.StartContainerAsync(
                It.IsAny<string>(), It.IsAny<ContainerStartParameters>(), It.IsAny<CancellationToken>()))
            .Callback((string id, ContainerStartParameters _, CancellationToken _) => calls.Add($"start {id}"))
            .ReturnsAsync(true);

        await CreateSwapService(context, docker).SwapModelAsync(next);

        Assert.Equal(["stop aaaaaaaaaaaa", "stop bbbbbbbbbbbb", "start abc123def456"], calls);
        Assert.Equal(ModelStatus.Stopped, failed.Status);
        Assert.Equal(ModelStatus.Stopped, running.Status);
        Assert.Equal(ModelStatus.Running, next.Status);
    }

    [Fact]
    public async Task SwapModelAsync_GoesOn_WhenTheErrorModelsContainerIsGone()
    {
        using var context = CreateInMemoryContext();
        var failed = SwapModel("failed", ModelStatus.Error, "aaaaaaaaaaaa");
        var next = SwapModel("next", ModelStatus.Created, null);
        context.ModelProfiles.AddRange(failed, next);
        await context.SaveChangesAsync();
        var docker = CreateMockDockerClient();
        SetStopError(docker, new DockerContainerNotFoundException(HttpStatusCode.NotFound, "No such container"));

        await CreateSwapService(context, docker).SwapModelAsync(next);

        docker.Verify(d => d.Containers.StopContainerAsync(
            "aaaaaaaaaaaa", It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(ModelStatus.Stopped, failed.Status);
        Assert.Null(failed.ContainerId);
        Assert.Equal(ModelStatus.Running, next.Status);
    }

    [Fact]
    public async Task SwapModelAsync_AnotherDockerError_StopsTheSwap()
    {
        using var context = CreateInMemoryContext();
        var failed = SwapModel("failed", ModelStatus.Error, "aaaaaaaaaaaa");
        var next = SwapModel("next", ModelStatus.Created, null);
        context.ModelProfiles.AddRange(failed, next);
        await context.SaveChangesAsync();
        var docker = CreateMockDockerClient();
        SetStopError(docker, new DockerApiException(HttpStatusCode.InternalServerError, "cannot stop container"));

        await Assert.ThrowsAsync<DockerApiException>(
            () => CreateSwapService(context, docker).SwapModelAsync(next));

        Assert.Equal(ModelStatus.Error, failed.Status);
        Assert.Equal(ModelStatus.Created, next.Status);
        docker.Verify(d => d.Containers.CreateContainerAsync(
            It.IsAny<CreateContainerParameters>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-hex!")]
    public async Task SwapModelAsync_AnErrorModelWithoutAUsableContainer_DoesNotBlock(string? containerId)
    {
        using var context = CreateInMemoryContext();
        var next = SwapModel("next", ModelStatus.Created, null);
        context.ModelProfiles.AddRange(SwapModel("failed", ModelStatus.Error, containerId), next);
        await context.SaveChangesAsync();
        var docker = CreateMockDockerClient();

        await CreateSwapService(context, docker).SwapModelAsync(next);

        Assert.Equal(ModelStatus.Running, next.Status);
        docker.Verify(d => d.Containers.StopContainerAsync(
            It.IsAny<string>(), It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SwapModelAsync_WhenAnErrorModelCannotBeStopped_LeavesTheRunningModelAlone()
    {
        using var context = CreateInMemoryContext();
        var running = SwapModel("running", ModelStatus.Running, "aaaaaaaaaaaa");
        context.ModelProfiles.Add(running);
        await context.SaveChangesAsync();
        var failed = SwapModel("failed", ModelStatus.Error, "bbbbbbbbbbbb");
        var next = SwapModel("next", ModelStatus.Created, null);
        context.ModelProfiles.AddRange(failed, next);
        await context.SaveChangesAsync();
        var docker = CreateMockDockerClient();
        Mock.Get(docker.Object.Containers).Setup(c => c.StopContainerAsync(
                "bbbbbbbbbbbb", It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DockerApiException(HttpStatusCode.InternalServerError, "cannot stop container"));

        await Assert.ThrowsAsync<DockerApiException>(
            () => CreateSwapService(context, docker).SwapModelAsync(next));

        docker.Verify(d => d.Containers.StopContainerAsync(
            "aaaaaaaaaaaa", It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(ModelStatus.Running, running.Status);
    }

    [Fact]
    public async Task SwapModelAsync_StopsAModelThatChangedInAnotherSession()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        using var context = new AppDbContext(options);
        var failed = SwapModel("failed", ModelStatus.Stopped, "aaaaaaaaaaaa");
        var next = SwapModel("next", ModelStatus.Created, null);
        context.ModelProfiles.AddRange(failed, next);
        await context.SaveChangesAsync();
        using (var otherSession = new AppDbContext(options))
        {
            (await otherSession.ModelProfiles.SingleAsync(m => m.Name == "failed")).Status = ModelStatus.Error;
            await otherSession.SaveChangesAsync();
        }

        await CreateSwapService(context, CreateMockDockerClient()).SwapModelAsync(next);

        using var saved = new AppDbContext(options);
        Assert.Equal(ModelStatus.Stopped, (await saved.ModelProfiles.SingleAsync(m => m.Name == "failed")).Status);
    }

    [Fact]
    public async Task CreateAndStart_AfterAnErrorSavedByAnotherSession_SavesRunning()
    {
        var options = CreateOptions();
        using var context = new AppDbContext(options);
        var model = await AddModelAsync(context, ModelStatus.Running, "aaaaaaaaaaaa");
        await ChangeInAnotherSessionAsync(options, m => m.Status = ModelStatus.Error);

        await CreateSwapService(context, CreateMockDockerClient()).CreateAndStartModelAsync(model);

        Assert.Equal(ModelStatus.Running, (await SavedModelAsync(options))!.Status);
    }

    [Fact]
    public async Task Stop_OfAModelStartedInAnotherSession_SavesStopped()
    {
        var options = CreateOptions();
        using var context = new AppDbContext(options);
        var model = await AddModelAsync(context, ModelStatus.Stopped, "aaaaaaaaaaaa");
        await ChangeInAnotherSessionAsync(options, m => m.Status = ModelStatus.Running);

        await CreateSwapService(context, CreateMockDockerClient()).StopModelAsync(model);

        Assert.Equal(ModelStatus.Stopped, (await SavedModelAsync(options))!.Status);
    }

    [Fact]
    public async Task Remove_OfAModelStartedInAnotherSession_RemovesItsContainer()
    {
        var options = CreateOptions();
        using var context = new AppDbContext(options);
        var model = await AddModelAsync(context, ModelStatus.Created, null);
        await ChangeInAnotherSessionAsync(options, m =>
        {
            m.Status = ModelStatus.Running;
            m.ContainerId = "bbbbbbbbbbbb";
        });
        var docker = CreateMockDockerClient();

        await CreateSwapService(context, docker).RemoveModelAsync(model);

        docker.Verify(d => d.Containers.RemoveContainerAsync(
            "bbbbbbbbbbbb", It.IsAny<ContainerRemoveParameters>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Null(await SavedModelAsync(options));
    }

    [Fact]
    public async Task Remove_OfARunningModelWhoseContainerIsGone_KeepsWhatTheStopFound()
    {
        var options = CreateOptions();
        using var context = new AppDbContext(options);
        var model = await AddModelAsync(context, ModelStatus.Stopped, "aaaaaaaaaaaa");
        await ChangeInAnotherSessionAsync(options, m => m.Status = ModelStatus.Running);
        var docker = CreateMockDockerClient();
        SetStopError(docker, new DockerContainerNotFoundException(HttpStatusCode.NotFound, "No such container"));

        await CreateSwapService(context, docker).RemoveModelAsync(model);

        docker.Verify(d => d.Containers.StopContainerAsync(
            "aaaaaaaaaaaa", It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()), Times.Once);
        docker.Verify(d => d.Containers.RemoveContainerAsync(
            It.IsAny<string>(), It.IsAny<ContainerRemoveParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Null(await SavedModelAsync(options));
    }

    [Theory]
    [InlineData("start")]
    [InlineData("stop")]
    [InlineData("remove")]
    public async Task AModelRemovedInAnotherSession_IsNotFound(string action)
    {
        var options = CreateOptions();
        using var context = new AppDbContext(options);
        var model = await AddModelAsync(context, ModelStatus.Running, "aaaaaaaaaaaa");
        using (var otherSession = new AppDbContext(options))
        {
            otherSession.ModelProfiles.Remove(await otherSession.ModelProfiles.SingleAsync());
            await otherSession.SaveChangesAsync();
        }
        var docker = CreateMockDockerClient();
        var service = CreateSwapService(context, docker);

        await (action switch
        {
            "start" => service.CreateAndStartModelAsync(model),
            "stop" => service.StopModelAsync(model),
            _ => service.RemoveModelAsync(model)
        });

        Assert.Empty(Mock.Get(docker.Object.Containers).Invocations);
        Assert.Null(await SavedModelAsync(options));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SwapModelAsync_ToAModelRemovedInAnotherSession_StopsNothingAndSaysSo(bool sessionKnowsTheModel)
    {
        var options = CreateOptions();
        var removed = SwapModel("removed", ModelStatus.Stopped, "aaaaaaaaaaaa");
        using (var otherSession = new AppDbContext(options))
        {
            otherSession.ModelProfiles.AddRange(removed, SwapModel("running", ModelStatus.Running, "bbbbbbbbbbbb"));
            await otherSession.SaveChangesAsync();
        }
        using var context = new AppDbContext(options);
        if (sessionKnowsTheModel)
            await context.ModelProfiles.LoadAsync();
        using (var otherSession = new AppDbContext(options))
        {
            otherSession.ModelProfiles.Remove(await otherSession.ModelProfiles.SingleAsync(m => m.Name == "removed"));
            await otherSession.SaveChangesAsync();
        }
        var docker = CreateMockDockerClient();

        var error = await Record.ExceptionAsync(() => CreateSwapService(context, docker).SwapModelAsync(removed));

        Assert.Empty(Mock.Get(docker.Object.Containers).Invocations);
        Assert.Equal(ModelStatus.Running, (await SavedModelAsync(options))!.Status);
        Assert.Equal("The model 'removed' was removed.", Assert.IsType<InvalidOperationException>(error).Message);
    }

    [Fact]
    public async Task TheStatusSentToThePages_IsTheSavedOneOfEveryModel()
    {
        var options = CreateOptions();
        var one = SwapModel("one", ModelStatus.Created, null);
        var two = SwapModel("two", ModelStatus.Created, null);
        using (var setup = new AppDbContext(options))
        {
            setup.ModelProfiles.AddRange(one, two);
            await setup.SaveChangesAsync();
        }
        var docker = CreateMockDockerClient();
        var eventBus = new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        var updates = new List<List<ContainerStatusEvent>>();
        eventBus.OnContainerStatus += updates.Add;
        using var first = new AppDbContext(options);
        using var second = new AppDbContext(options);
        await CreateSwapService(first, docker, eventBus).SwapModelAsync(one);
        await CreateSwapService(second, docker, eventBus).SwapModelAsync(two);

        await CreateSwapService(first, docker, eventBus).StopModelAsync(two);

        Assert.Equal(["one=Stopped", "two=Stopped"], updates[^1].Select(e => $"{e.Name}={e.Status}").Order());
    }

    [Fact]
    public async Task AStartThatFindsNoNetwork_KeepsTheContainer_AndShowsDockersError()
    {
        var options = CreateOptions();
        using var context = new AppDbContext(options);
        var model = await AddModelAsync(context, ModelStatus.Stopped, "aaaaaaaaaaaa");
        var other = SwapModel("other", ModelStatus.Created, null);
        context.ModelProfiles.Add(other);
        await context.SaveChangesAsync();
        var docker = CreateMockDockerClient();
        var containers = Mock.Get(docker.Object.Containers);
        containers.Setup(c => c.InspectContainerAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerInspectResponse { State = new ContainerState { Status = "exited" } });
        // The client library reports every 404 to a start this way. See DockerClientTests.
        var noNetwork = new DockerContainerNotFoundException(HttpStatusCode.NotFound, "network oao-network not found");
        SetStartError(docker, noNetwork);
        containers.Setup(c => c.CreateContainerAsync(It.IsAny<CreateContainerParameters>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DockerApiException(HttpStatusCode.Conflict, "The container name is already in use"));
        var service = CreateSwapService(context, docker);

        var error = await Record.ExceptionAsync(() => service.CreateAndStartModelAsync(model));
        // Saves this session's changes, which must not hold a cleared container ID of the first model.
        await Record.ExceptionAsync(() => service.RemoveModelAsync(other));

        Assert.Same(noNetwork, error);
        containers.Verify(c => c.CreateContainerAsync(
            It.IsAny<CreateContainerParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal("aaaaaaaaaaaa", (await SavedModelAsync(options))!.ContainerId);
    }

    [Fact]
    public async Task CreateAndStart_WhenTheContainerIsGone_CreatesAnother()
    {
        var options = CreateOptions();
        using var context = new AppDbContext(options);
        var model = await AddModelAsync(context, ModelStatus.Stopped, "aaaaaaaaaaaa");
        var docker = CreateMockDockerClient();
        Mock.Get(docker.Object.Containers)
            .Setup(c => c.InspectContainerAsync("aaaaaaaaaaaa", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DockerContainerNotFoundException(HttpStatusCode.NotFound, "No such container"));

        await CreateSwapService(context, docker).CreateAndStartModelAsync(model);

        var saved = (await SavedModelAsync(options))!;
        Assert.Equal("abc123def456", saved.ContainerId);
        Assert.Equal(ModelStatus.Running, saved.Status);
    }

    [Fact]
    public async Task AFailedStart_SavesTheContainer_AndRemoveDeletesIt()
    {
        var options = CreateOptions();
        var docker = CreateMockDockerClient();
        SetStartError(docker, new DockerApiException(HttpStatusCode.InternalServerError, "no such device"));
        ModelProfile model;
        using (var context = new AppDbContext(options))
        {
            model = await AddModelAsync(context, ModelStatus.Created, null);
            await Assert.ThrowsAsync<DockerApiException>(
                () => CreateSwapService(context, docker).CreateAndStartModelAsync(model));
        }

        var saved = await SavedModelAsync(options);
        Assert.Equal("abc123def456", saved!.ContainerId);
        Assert.Equal(ModelStatus.Created, saved.Status);

        using (var nextSession = new AppDbContext(options))
            await CreateSwapService(nextSession, docker).RemoveModelAsync(model);

        docker.Verify(d => d.Containers.RemoveContainerAsync(
            "abc123def456", It.IsAny<ContainerRemoveParameters>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Null(await SavedModelAsync(options));
    }

    [Fact]
    public async Task AFailedStart_IsTriedAgainWithTheSameContainer()
    {
        var options = CreateOptions();
        var docker = CreateMockDockerClient();
        var containers = Mock.Get(docker.Object.Containers);
        containers.Setup(c => c.InspectContainerAsync("abc123def456", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerInspectResponse { State = new ContainerState { Status = "created" } });
        SetStartError(docker, new DockerApiException(HttpStatusCode.InternalServerError, "no such device"));
        ModelProfile model;
        using (var context = new AppDbContext(options))
        {
            model = await AddModelAsync(context, ModelStatus.Created, null);
            await Assert.ThrowsAsync<DockerApiException>(
                () => CreateSwapService(context, docker).CreateAndStartModelAsync(model));
        }
        containers.Setup(c => c.StartContainerAsync(
                "abc123def456", It.IsAny<ContainerStartParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        using (var nextSession = new AppDbContext(options))
            await CreateSwapService(nextSession, docker).CreateAndStartModelAsync(model);

        containers.Verify(c => c.StartContainerAsync(
            "abc123def456", It.IsAny<ContainerStartParameters>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        containers.Verify(c => c.CreateContainerAsync(
            It.IsAny<CreateContainerParameters>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(ModelStatus.Running, (await SavedModelAsync(options))!.Status);
    }

    private static DbContextOptions<AppDbContext> CreateOptions() =>
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    private static async Task<ModelProfile> AddModelAsync(AppDbContext context, ModelStatus status, string? containerId)
    {
        var model = SwapModel("model", status, containerId);
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();
        return model;
    }

    private static async Task ChangeInAnotherSessionAsync(
        DbContextOptions<AppDbContext> options, Action<ModelProfile> change)
    {
        using var context = new AppDbContext(options);
        change(await context.ModelProfiles.SingleAsync());
        await context.SaveChangesAsync();
    }

    private static async Task<ModelProfile?> SavedModelAsync(DbContextOptions<AppDbContext> options)
    {
        using var context = new AppDbContext(options);
        return await context.ModelProfiles.SingleOrDefaultAsync();
    }

    private static void SetStartError(Mock<IDockerClient> docker, Exception error) =>
        Mock.Get(docker.Object.Containers).Setup(c => c.StartContainerAsync(
                It.IsAny<string>(), It.IsAny<ContainerStartParameters>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(error);

    private static ModelProfile SwapModel(string name, ModelStatus status, string? containerId) => new()
    {
        Name = name, CheckpointPath = $"/checkpoints/{name}",
        ImageTag = "fishaudio/fish-speech:server-cuda",
        HostPort = 9001, ContainerId = containerId, Status = status
    };

    private static void SetStopError(Mock<IDockerClient> docker, Exception error) =>
        Mock.Get(docker.Object.Containers).Setup(c => c.StopContainerAsync(
                It.IsAny<string>(), It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(error);

    private static void SetRemoveError(Mock<IDockerClient> docker, Exception error) =>
        Mock.Get(docker.Object.Containers).Setup(c => c.RemoveContainerAsync(
                It.IsAny<string>(), It.IsAny<ContainerRemoveParameters>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(error);

    private static DockerOrchestratorService CreateSwapService(
        AppDbContext context, Mock<IDockerClient> docker, OrchestratorEventBus? eventBus = null)
    {
        eventBus ??= new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        var config = new Mock<IContainerConfigService>();
        config.Setup(c => c.BuildCreateParams(It.IsAny<ModelProfile>()))
            .Returns(new CreateContainerParameters { Image = "test" });
        return new DockerOrchestratorService(docker.Object, config.Object, context, new Mock<ProxyConfigProvider>().Object, new Mock<IDockerNetworkService>().Object, CreateHubMock().Object, eventBus, TestAuthenticationStateProvider.Admin, NullLogger<DockerOrchestratorService>.Instance);
    }

    [Fact]
    public async Task GetContainerStatusAsync_ReturnsDockerState()
    {
        using var context = CreateInMemoryContext();
        var mockDocker = CreateMockDockerClient();
        var mockConfig = new Mock<IContainerConfigService>();
        var mockProxy = new Mock<ProxyConfigProvider>();
        var mockNetwork = new Mock<IDockerNetworkService>();

        var service = new DockerOrchestratorService(mockDocker.Object, mockConfig.Object, context, mockProxy.Object, mockNetwork.Object, CreateHubMock().Object, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance), TestAuthenticationStateProvider.Admin, NullLogger<DockerOrchestratorService>.Instance);
        var status = await service.GetContainerStatusAsync("abc123def456");

        Assert.Equal("running", status);
    }

    [Fact]
    public async Task CreateAndStartModelAsync_NotifiesProxyWithContainerIp()
    {
        using var context = CreateInMemoryContext();
        var mockDocker = CreateMockDockerClient();
        var mockConfig = new Mock<IContainerConfigService>();
        mockConfig.Setup(c => c.BuildCreateParams(It.IsAny<ModelProfile>()))
            .Returns(new CreateContainerParameters { Image = "test" });

        var mockProxy = new Mock<ProxyConfigProvider>();
        var mockNetwork = new Mock<IDockerNetworkService>();
        mockNetwork.Setup(n => n.GetContainerIpAsync("abc123def456"))
            .ReturnsAsync("172.18.0.5");

        var profile = new ModelProfile
        {
            Name = "proxy-test",
            CheckpointPath = @"D:\path",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            Status = ModelStatus.Created
        };
        context.ModelProfiles.Add(profile);
        await context.SaveChangesAsync();

        var service = new DockerOrchestratorService(
            mockDocker.Object, mockConfig.Object, context, mockProxy.Object, mockNetwork.Object, CreateHubMock().Object, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance), TestAuthenticationStateProvider.Admin, NullLogger<DockerOrchestratorService>.Instance);

        await service.CreateAndStartModelAsync(profile);

        Assert.Equal("abc123def456", profile.ContainerId);
        mockProxy.Verify(p => p.UpdateDestination("http://172.18.0.5:8080"), Times.Once);
    }

    [Fact]
    public async Task StopModelAsync_ClearsProxyDestination()
    {
        using var context = CreateInMemoryContext();
        var mockDocker = CreateMockDockerClient();
        var mockConfig = new Mock<IContainerConfigService>();
        var mockProxy = new Mock<ProxyConfigProvider>();
        var mockNetwork = new Mock<IDockerNetworkService>();

        var profile = new ModelProfile
        {
            Name = "stop-proxy-test",
            CheckpointPath = @"D:\path",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            ContainerId = "abc123def456",
            Status = ModelStatus.Running
        };
        context.ModelProfiles.Add(profile);
        await context.SaveChangesAsync();

        var service = new DockerOrchestratorService(
            mockDocker.Object, mockConfig.Object, context, mockProxy.Object, mockNetwork.Object, CreateHubMock().Object, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance), TestAuthenticationStateProvider.Admin, NullLogger<DockerOrchestratorService>.Instance);

        await service.StopModelAsync(profile);

        mockProxy.Verify(p => p.ClearDestination(), Times.Once);
    }

    [Fact]
    public async Task StopModelAsync_InvalidContainerId_ReturnsEarlyWithoutCallingDocker()
    {
        using var context = CreateInMemoryContext();
        var mockDocker = CreateMockDockerClient();
        var mockConfig = new Mock<IContainerConfigService>();
        var mockProxy = new Mock<ProxyConfigProvider>();
        var mockNetwork = new Mock<IDockerNetworkService>();

        var profile = new ModelProfile
        {
            Name = "bad-id-model",
            CheckpointPath = @"D:\path",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            ContainerId = "not-a-valid-container-id!",
            Status = ModelStatus.Running
        };
        context.ModelProfiles.Add(profile);
        await context.SaveChangesAsync();

        var service = new DockerOrchestratorService(
            mockDocker.Object, mockConfig.Object, context, mockProxy.Object, mockNetwork.Object, CreateHubMock().Object, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance), TestAuthenticationStateProvider.Admin, NullLogger<DockerOrchestratorService>.Instance);

        await service.StopModelAsync(profile);

        // Status should be unchanged — we returned early without calling Docker
        Assert.Equal(ModelStatus.Running, profile.Status);
        mockDocker.Verify(d => d.Containers.StopContainerAsync(
            It.IsAny<string>(), It.IsAny<ContainerStopParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task RemoveModelAsync_InvalidContainerId_SkipsDockerCallButDeletesProfile()
    {
        using var context = CreateInMemoryContext();
        var mockDocker = CreateMockDockerClient();
        var mockConfig = new Mock<IContainerConfigService>();
        var mockProxy = new Mock<ProxyConfigProvider>();
        var mockNetwork = new Mock<IDockerNetworkService>();

        var profile = new ModelProfile
        {
            Name = "bad-id-remove",
            CheckpointPath = @"D:\path",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            ContainerId = "INVALID_ID",
            Status = ModelStatus.Stopped
        };
        context.ModelProfiles.Add(profile);
        await context.SaveChangesAsync();
        var profileId = profile.Id;

        var service = new DockerOrchestratorService(
            mockDocker.Object, mockConfig.Object, context, mockProxy.Object, mockNetwork.Object, CreateHubMock().Object, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance), TestAuthenticationStateProvider.Admin, NullLogger<DockerOrchestratorService>.Instance);

        await service.RemoveModelAsync(profile);

        // Profile should still be removed from DB
        var deleted = await context.ModelProfiles.FindAsync(profileId);
        Assert.Null(deleted);

        // Docker removal should NOT have been called
        mockDocker.Verify(d => d.Containers.RemoveContainerAsync(
            It.IsAny<string>(), It.IsAny<ContainerRemoveParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task CreateAndStartModelAsync_InvalidExistingContainerId_ReturnsEarlyWithoutCallingDocker()
    {
        using var context = CreateInMemoryContext();
        var mockDocker = CreateMockDockerClient();
        var mockConfig = new Mock<IContainerConfigService>();
        var mockProxy = new Mock<ProxyConfigProvider>();
        var mockNetwork = new Mock<IDockerNetworkService>();

        var profile = new ModelProfile
        {
            Name = "bad-existing-id",
            CheckpointPath = @"D:\path",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            ContainerId = "not-hex!",
            Status = ModelStatus.Stopped
        };
        context.ModelProfiles.Add(profile);
        await context.SaveChangesAsync();

        var service = new DockerOrchestratorService(
            mockDocker.Object, mockConfig.Object, context, mockProxy.Object, mockNetwork.Object, CreateHubMock().Object, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance), TestAuthenticationStateProvider.Admin, NullLogger<DockerOrchestratorService>.Instance);

        await service.CreateAndStartModelAsync(profile);

        // Status should be unchanged — we returned early without calling Docker
        Assert.Equal(ModelStatus.Stopped, profile.Status);
        mockDocker.Verify(d => d.Containers.InspectContainerAsync(
            It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        mockDocker.Verify(d => d.Containers.StartContainerAsync(
            It.IsAny<string>(), It.IsAny<ContainerStartParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
