using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace oao.E2E.Tests;

/// <summary>Answers on a free local port as the Fish Speech server in a container does.</summary>
internal sealed class FakeFishSpeech : IAsyncDisposable
{
    private readonly WebApplication _server;
    private readonly TaskCompletionSource _healthChecked =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Port { get; }

    /// <summary>Completes when the app asks whether the model is healthy.</summary>
    public Task HealthChecked => _healthChecked.Task;

    private FakeFishSpeech(WebApplication server)
    {
        _server = server;
        server.MapGet("/v1/health", () =>
        {
            _healthChecked.TrySetResult();
            return Results.Ok();
        });
        server.MapPost("/v1/references/add", () => Results.Ok());
        server.Start();
        Port = new Uri(server.Urls.Single()).Port;
    }

    public static FakeFishSpeech Start()
    {
        var builder = WebApplication.CreateEmptyBuilder(new());
        builder.WebHost.UseKestrelCore().UseUrls("http://127.0.0.1:0");
        builder.Services.AddRoutingCore();
        return new FakeFishSpeech(builder.Build());
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();
}
