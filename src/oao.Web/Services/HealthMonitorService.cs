using Docker.DotNet;
using oao.Web.Data;
using oao.Web.Data.Entities;
using oao.Web.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace oao.Web.Services;

public class HealthMonitorService : BackgroundService
{
    /// <summary>How long a model may take to load before failed checks count. The Fish Speech image allows the same.</summary>
    internal static readonly TimeSpan LoadingAllowance = TimeSpan.FromMinutes(10);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IDockerClient _docker;
    private readonly int _intervalSeconds;
    private readonly ILogger<HealthMonitorService> _logger;
    private readonly IHubContext<OrchestratorHub> _hub;
    private readonly GpuMetricsState _gpuState;
    private readonly OrchestratorEventBus _eventBus;
    private volatile int _consecutiveFailures;

    public HealthMonitorService(
        IServiceScopeFactory scopeFactory,
        IDockerClient docker,
        IConfiguration config,
        ILogger<HealthMonitorService> logger,
        IHubContext<OrchestratorHub> hub,
        GpuMetricsState gpuState,
        OrchestratorEventBus eventBus)
    {
        _scopeFactory = scopeFactory;
        _docker = docker;
        _intervalSeconds = int.Parse(
            config["oao:HealthCheckIntervalSeconds"] ?? "30");
        _logger = logger;
        _hub = hub;
        _gpuState = gpuState;
        _eventBus = eventBus;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Run health checks and GPU metrics on separate intervals
        var healthTask = RunHealthChecksAsync(stoppingToken);
        var gpuTask = RunGpuMetricsAsync(stoppingToken);
        await Task.WhenAll(healthTask, gpuTask);
    }

    private async Task RunHealthChecksAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await CheckHealthAsync();
            try { await Task.Delay(TimeSpan.FromSeconds(_intervalSeconds), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private async Task RunGpuMetricsAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CollectGpuMetricsAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "GPU metrics collection failed");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private async Task CollectGpuMetricsAsync()
    {
        var gpuMetrics = await GpuMetricsParser.CollectAsync();
        if (gpuMetrics is not null)
        {
            _gpuState.Update(gpuMetrics);
            await _hub.Clients.All.SendAsync("ReceiveGpuMetrics", gpuMetrics);
            _eventBus.RaiseGpuMetrics(gpuMetrics);
        }
        else
        {
            _gpuState.MarkNotFound();
        }
    }

    public async Task CheckHealthAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var ttsClient = scope.ServiceProvider.GetRequiredService<ITtsClientService>();

        // A model in Error is checked only when none is running; that is how it recovers.
        var running = await context.ModelProfiles
            .Where(m => m.Status == ModelStatus.Running || m.Status == ModelStatus.Error)
            .OrderByDescending(m => m.Status == ModelStatus.Running)
            .ThenBy(m => m.Id)
            .FirstOrDefaultAsync();

        if (running is null || running.ContainerId is null)
        {
            Interlocked.Exchange(ref _consecutiveFailures, 0);
            return;
        }

        // If TTS jobs are active, just check Docker container status instead of
        // hitting the HTTP health endpoint (which won't respond during generation)
        var hasActiveJobs = await context.TtsJobs
            .AnyAsync(j => j.Status == TtsJobStatus.Processing || j.Status == TtsJobStatus.Queued);

        bool healthy;
        if (hasActiveJobs && running.ContainerId is not null)
        {
            try
            {
                var inspect = await _docker.Containers.InspectContainerAsync(running.ContainerId);
                healthy = inspect.State.Running;
            }
            catch
            {
                healthy = false;
            }
        }
        else
        {
            var baseUrl = $"http://localhost:{running.HostPort}";
            healthy = await ttsClient.GetHealthAsync(baseUrl);
        }

        if (healthy)
        {
            Interlocked.Exchange(ref _consecutiveFailures, 0);
            if (running.Status != ModelStatus.Running)
            {
                running.Status = ModelStatus.Running;
                await context.SaveChangesAsync();
            }
        }
        else if (await IsLoadingAsync(running))
        {
            Interlocked.Exchange(ref _consecutiveFailures, 0);
            _logger.LogInformation("{ModelName} does not answer yet; it is still loading", running.Name);
        }
        else
        {
            var failures = Interlocked.Increment(ref _consecutiveFailures);
            _logger.LogWarning(
                "Health check failed for {ModelName} ({Failures} consecutive)",
                running.Name, failures);

            if (failures >= 5)
            {
                running.Status = ModelStatus.Error;
                await context.SaveChangesAsync();
            }
        }

        // Push container status for all models
        var allModels = await context.ModelProfiles.ToListAsync();
        var statusEvents = allModels.Select(m => new ContainerStatusEvent(
            m.Id, m.Name, m.Status.ToString(), m.HostPort, m.LastStartedAt)).ToList();
        await _hub.Clients.All.SendAsync("ReceiveContainerStatus", statusEvents);
        _eventBus.RaiseContainerStatus(statusEvents);
    }

    // A container that has exited is not loading, however recently it was started.
    private async Task<bool> IsLoadingAsync(ModelProfile model)
    {
        if (model.LastStartedAt is not { } startedAt || DateTimeOffset.UtcNow - startedAt >= LoadingAllowance)
            return false;

        try
        {
            var inspect = await _docker.Containers.InspectContainerAsync(model.ContainerId!);
            return inspect.State.Running;
        }
        catch
        {
            return false;
        }
    }
}
