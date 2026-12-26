using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using oao.Web.Data;
using oao.Web.Data.Entities;
using oao.Web.Hubs;
using oao.Web.Proxy;
using oao.Web.Services;

namespace oao.Tests.Services;

/// <summary>
/// The service itself keeps start, stop, swap and remove to admins, whatever page calls it.
/// </summary>
public class DockerOrchestratorAccessTests
{
    private const string ContainerId = "abc123def456";

    public static TheoryData<string> Operations => new() { "start", "stop", "swap", "remove" };

    [Theory]
    [MemberData(nameof(Operations))]
    public Task User_IsRefused_AndNothingChanges(string operation) =>
        AssertRefusedAsync(operation, TestAuthenticationStateProvider.User);

    [Theory]
    [MemberData(nameof(Operations))]
    public Task SignedOutVisitor_IsRefused_AndNothingChanges(string operation) =>
        AssertRefusedAsync(operation, TestAuthenticationStateProvider.SignedOut);

    private static async Task AssertRefusedAsync(string operation, TestAuthenticationStateProvider visitor)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        using var context = new AppDbContext(options);

        // Stop acts on a running model, the other three on a stopped one, as on the dashboard.
        var status = operation == "stop" ? ModelStatus.Running : ModelStatus.Stopped;
        var model = new ModelProfile
        {
            Name = "narrator", CheckpointPath = "/checkpoints/narrator",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001, ContainerId = ContainerId, Status = status
        };
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        var containers = new Mock<IContainerOperations>();
        containers.Setup(c => c.InspectContainerAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerInspectResponse { State = new ContainerState { Status = "exited" } });
        var docker = new Mock<IDockerClient>();
        docker.Setup(d => d.Containers).Returns(containers.Object);

        var clients = new Mock<IHubClients>();
        clients.Setup(c => c.All).Returns(new Mock<IClientProxy>().Object);
        var hub = new Mock<IHubContext<OrchestratorHub>>();
        hub.Setup(h => h.Clients).Returns(clients.Object);

        var service = new DockerOrchestratorService(
            docker.Object, new Mock<IContainerConfigService>().Object, context,
            new Mock<ProxyConfigProvider>().Object, new Mock<IDockerNetworkService>().Object, hub.Object,
            new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance), visitor,
            NullLogger<DockerOrchestratorService>.Instance);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => operation switch
        {
            "start" => service.CreateAndStartModelAsync(model),
            "stop" => service.StopModelAsync(model),
            "swap" => service.SwapModelAsync(model),
            "remove" => service.RemoveModelAsync(model),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null)
        });

        Assert.Empty(containers.Invocations);
        var stored = await context.ModelProfiles.AsNoTracking().SingleAsync();
        Assert.Equal(status, stored.Status);
        Assert.Equal(ContainerId, stored.ContainerId);
    }
}
