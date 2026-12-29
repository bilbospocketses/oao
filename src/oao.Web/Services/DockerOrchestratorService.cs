using Docker.DotNet;
using Docker.DotNet.Models;
using oao.Web.Data;
using oao.Web.Data.Entities;
using oao.Web.Hubs;
using oao.Web.Proxy;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace oao.Web.Services;

public class DockerOrchestratorService : IDockerOrchestratorService
{
    private readonly IDockerClient _docker;
    private readonly IContainerConfigService _configService;
    private readonly AppDbContext _context;
    private readonly ProxyConfigProvider _proxyProvider;
    private readonly IDockerNetworkService _networkService;
    private readonly IHubContext<OrchestratorHub> _hub;
    private readonly OrchestratorEventBus _eventBus;
    private readonly AuthenticationStateProvider _authState;
    private readonly ILogger<DockerOrchestratorService> _logger;

    public DockerOrchestratorService(
        IDockerClient docker,
        IContainerConfigService configService,
        AppDbContext context,
        ProxyConfigProvider proxyProvider,
        IDockerNetworkService networkService,
        IHubContext<OrchestratorHub> hub,
        OrchestratorEventBus eventBus,
        AuthenticationStateProvider authState,
        ILogger<DockerOrchestratorService> logger)
    {
        _docker = docker;
        _configService = configService;
        _context = context;
        _proxyProvider = proxyProvider;
        _networkService = networkService;
        _hub = hub;
        _eventBus = eventBus;
        _authState = authState;
        _logger = logger;
    }

    private async Task PushStatusUpdateAsync()
    {
        // This session may hold older values of models that another session changed.
        var allModels = await _context.ModelProfiles.AsNoTracking().ToListAsync();
        var statusEvents = allModels.Select(m => new ContainerStatusEvent(
            m.Id, m.Name, m.Status.ToString(), m.HostPort, m.LastStartedAt)).ToList();
        await _hub.Clients.All.SendAsync("ReceiveContainerStatus", statusEvents);
        _eventBus.RaiseContainerStatus(statusEvents);
    }

    /// <summary>
    /// The model as the database holds it now, tracked by this session. Null when it was removed meanwhile.
    /// This session may hold older values, and saving a status that looks unchanged writes nothing.
    /// The reload drops what is not saved yet, so a caller saves its changes before it calls Stop.
    /// </summary>
    private async Task<ModelProfile?> FindSavedAsync(int id)
    {
        var tracked = await _context.ModelProfiles.FindAsync(id);
        if (tracked is null) return null;

        var entry = _context.Entry(tracked);
        await entry.ReloadAsync();
        return entry.State == EntityState.Detached ? null : tracked;
    }

    public async Task CreateAndStartModelAsync(ModelProfile profile)
    {
        await ThrowIfNotAdminAsync();

        var tracked = await FindSavedAsync(profile.Id);
        if (tracked is null) return;

        // If we already have a container ID, try to start the existing container
        if (tracked.ContainerId is not null)
        {
            if (!ContainerIdValidator.IsValid(tracked.ContainerId))
            {
                _logger.LogWarning(
                    "Skipping start for profile {ProfileId}: invalid container ID format '{ContainerId}'",
                    tracked.Id, tracked.ContainerId);
                return;
            }

            ContainerInspectResponse? inspect = null;
            try
            {
                inspect = await _docker.Containers.InspectContainerAsync(tracked.ContainerId);
            }
            catch (DockerContainerNotFoundException)
            {
                // Container was removed externally — fall through to create a new one
                tracked.ContainerId = null;
            }

            if (inspect is not null)
            {
                // Container exists — start it if not already running. A "not found" from the start means
                // something else is missing, such as the network, so it goes to the caller.
                if (inspect.State.Status != "running")
                {
                    await _docker.Containers.StartContainerAsync(
                        tracked.ContainerId, new ContainerStartParameters());
                }

                tracked.Status = ModelStatus.Running;
                tracked.LastStartedAt = DateTimeOffset.UtcNow;
                await _context.SaveChangesAsync();
                await UpdateProxyAsync(tracked);
                await PushStatusUpdateAsync();
                return;
            }
        }

        _configService.PrepareSharedFolders();
        var createParams = _configService.BuildCreateParams(tracked);
        var response = await _docker.Containers.CreateContainerAsync(createParams);
        tracked.ContainerId = response.ID;
        // Saved before the start: if that fails, Docker keeps the container and its name.
        await _context.SaveChangesAsync();

        await _docker.Containers.StartContainerAsync(
            response.ID, new ContainerStartParameters());

        tracked.Status = ModelStatus.Running;
        tracked.LastStartedAt = DateTimeOffset.UtcNow;
        await _context.SaveChangesAsync();
        await UpdateProxyAsync(tracked);
        await PushStatusUpdateAsync();
    }

    private async Task UpdateProxyAsync(ModelProfile profile)
    {
        var containerIp = await _networkService.GetContainerIpAsync(profile.ContainerId!);
        if (containerIp is not null)
        {
            _proxyProvider.UpdateDestination($"http://{containerIp}:8080");
        }
        else
        {
            _proxyProvider.UpdateDestination($"http://localhost:{profile.HostPort}");
        }
    }

    public async Task StopModelAsync(ModelProfile profile)
    {
        await ThrowIfNotAdminAsync();

        var tracked = await FindSavedAsync(profile.Id);
        if (tracked is null || tracked.ContainerId is null) return;

        if (!ContainerIdValidator.IsValid(tracked.ContainerId))
        {
            _logger.LogWarning(
                "Skipping stop for profile {ProfileId}: invalid container ID format '{ContainerId}'",
                tracked.Id, tracked.ContainerId);
            return;
        }

        await ThrowIfJobProcessingAsync();

        try
        {
            await _docker.Containers.StopContainerAsync(
                tracked.ContainerId,
                new ContainerStopParameters { WaitBeforeKillSeconds = 30 });
        }
        catch (DockerContainerNotFoundException)
        {
            _logger.LogWarning("The container of {ModelName} is gone; treating the model as stopped", tracked.Name);
            tracked.ContainerId = null;
        }

        await MarkStoppedAsync(tracked);
    }

    private async Task MarkStoppedAsync(ModelProfile tracked)
    {
        tracked.Status = ModelStatus.Stopped;
        await _context.SaveChangesAsync();

        _proxyProvider.ClearDestination();

        await PushStatusUpdateAsync();
    }

    public async Task RemoveModelAsync(ModelProfile profile)
    {
        await ThrowIfNotAdminAsync();

        var tracked = await FindSavedAsync(profile.Id);
        if (tracked is null) return;

        if (tracked.ContainerId is not null)
        {
            if (!ContainerIdValidator.IsValid(tracked.ContainerId))
            {
                _logger.LogWarning(
                    "Skipping Docker removal for profile {ProfileId}: invalid container ID format '{ContainerId}'",
                    tracked.Id, tracked.ContainerId);
            }
            else
            {
                if (tracked.Status == ModelStatus.Running)
                {
                    await StopModelAsync(tracked);
                }

                // The stop clears the ID when the container is already gone.
                if (tracked.ContainerId is not null)
                {
                    try
                    {
                        await _docker.Containers.RemoveContainerAsync(
                            tracked.ContainerId,
                            new ContainerRemoveParameters { Force = true });
                    }
                    catch (DockerContainerNotFoundException)
                    {
                        _logger.LogWarning("The container of {ModelName} is gone; treating it as removed", tracked.Name);
                    }
                }
            }
        }

        _context.ModelProfiles.Remove(tracked);
        await _context.SaveChangesAsync();

        await PushStatusUpdateAsync();
    }

    public async Task SwapModelAsync(ModelProfile newModel)
    {
        await ThrowIfNotAdminAsync();

        await ThrowIfJobProcessingAsync();

        // Checked before anything is stopped
        if (await FindSavedAsync(newModel.Id) is null)
            throw new InvalidOperationException($"The model '{newModel.Name}' was removed.");

        // The container of a model in Error may still be running and hold the graphics card's memory.
        // Those come first: if one cannot be stopped, the running model goes on.
        var others = await _context.ModelProfiles
            .Where(m => m.Id != newModel.Id
                && (m.Status == ModelStatus.Running || m.Status == ModelStatus.Error))
            .OrderByDescending(m => m.Status == ModelStatus.Error)
            .ThenBy(m => m.Id)
            .ToListAsync();

        foreach (var other in others)
        {
            await StopModelAsync(other);
        }

        await CreateAndStartModelAsync(newModel);
    }

    // The dashboard is open to every signed-in user, so the check is here and not only on the page.
    private async Task ThrowIfNotAdminAsync()
    {
        var state = await _authState.GetAuthenticationStateAsync();
        if (!state.User.IsInRole("Admin"))
            throw new UnauthorizedAccessException("Only an admin can start, stop, swap or remove a model.");
    }

    private async Task ThrowIfJobProcessingAsync()
    {
        var hasActiveJob = await _context.TtsJobs
            .AnyAsync(j => j.Status == TtsJobStatus.Processing);

        if (hasActiveJob)
            throw new InvalidOperationException(
                "Cannot change models while a TTS job is processing. Wait for the job to finish or cancel it first.");
    }

    public async Task<string> GetContainerStatusAsync(string containerId)
    {
        var inspect = await _docker.Containers.InspectContainerAsync(containerId);
        return inspect.State.Status;
    }
}
