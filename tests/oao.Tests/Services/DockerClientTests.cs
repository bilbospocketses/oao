using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace oao.Tests.Services;

/// <summary>What the app relies on in the Docker client library.</summary>
public class DockerClientTests
{
    // Only reached when the client hangs.
    private static readonly TimeSpan HangTimeout = TimeSpan.FromMinutes(2);

    [Fact]
    public async Task AStartAnsweredWithNotFound_LooksLikeAMissingContainer_WhateverIsMissing()
    {
        string? request = null;
        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        server.Run(async context =>
        {
            request = $"{context.Request.Method} {context.Request.Path}";
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(new { message = "network oao-network not found" });
        });
        await server.StartAsync();
        using var client = new DockerClientConfiguration(new Uri(server.Urls.Single())).CreateClient();

        var error = await Record.ExceptionAsync(() => client.Containers
            .StartContainerAsync("abc123def456", new ContainerStartParameters()).WaitAsync(HangTimeout));

        Assert.EndsWith("/containers/abc123def456/start", request);
        Assert.Contains("network oao-network not found", Assert.IsType<DockerContainerNotFoundException>(error).Message);
    }
}
