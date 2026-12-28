using oao.Web;

namespace oao.Tests.Services;

public class SetupDownloadServiceTests
{
    private const string Wanted = "example/fish-speech:wanted";
    private const string Other = "example/fish-speech:other";

    // Only reached when the service hangs.
    private static readonly TimeSpan HangTimeout = TimeSpan.FromMinutes(2);

    [Fact]
    public async Task EnsureDockerImage_PresentImage_IsNotDownloaded()
    {
        var service = new FakeSetupDownloadService();
        service.AddImage(Wanted);

        Assert.Null(await service.EnsureDockerImageAsync(Wanted, null, default).WaitAsync(HangTimeout));

        Assert.Empty(service.PulledImages);
    }

    [Fact]
    public async Task EnsureDockerImage_MissingImage_IsDownloadedOnce()
    {
        var service = new FakeSetupDownloadService();

        var ensure = service.EnsureDockerImageAsync(Wanted, null, default);
        await service.WhenPullStarts(Wanted).WaitAsync(HangTimeout);
        Assert.False(ensure.IsCompleted);
        service.FinishPull();

        Assert.Null(await ensure.WaitAsync(HangTimeout));
        Assert.Equal([Wanted], service.PulledImages);
    }

    [Fact]
    public async Task EnsureDockerImage_WaitsForAnotherDownload_ThenDownloadsItsOwn()
    {
        var service = new FakeSetupDownloadService();
        service.StartDockerPull(Other);

        var ensure = service.EnsureDockerImageAsync(Wanted, null, default);
        Assert.False(ensure.IsCompleted);
        Assert.Equal([Other], service.PulledImages);
        service.FinishPull();
        await service.WhenPullStarts(Wanted).WaitAsync(HangTimeout);
        service.FinishPull();

        Assert.Null(await ensure.WaitAsync(HangTimeout));
        Assert.Equal([Other, Wanted], service.PulledImages);
    }

    [Fact]
    public async Task EnsureDockerImage_TwoAtOnce_EachGetsTheResultOfItsOwnDownload()
    {
        var service = new FakeSetupDownloadService();

        var first = service.EnsureDockerImageAsync(Other, null, default);
        await service.WhenPullStarts(Other).WaitAsync(HangTimeout);
        var second = service.EnsureDockerImageAsync(Wanted, null, default);
        service.FinishPull("no space left on device");
        await service.WhenPullStarts(Wanted).WaitAsync(HangTimeout);
        service.FinishPull();

        Assert.Equal("no space left on device", await first.WaitAsync(HangTimeout));
        Assert.Null(await second.WaitAsync(HangTimeout));
    }

    [Fact]
    public async Task EnsureDockerImage_ReturnsTheDownloadError()
    {
        var service = new FakeSetupDownloadService();

        var ensure = service.EnsureDockerImageAsync(Wanted, null, default);
        await service.WhenPullStarts(Wanted).WaitAsync(HangTimeout);
        service.FinishPull("no space left on device");

        Assert.Equal("no space left on device", await ensure.WaitAsync(HangTimeout));
    }

    [Fact]
    public async Task EnsureDockerImage_ATagDockerCannotUse_ReturnsTheReason()
    {
        var service = new FakeSetupDownloadService();

        var error = await service.EnsureDockerImageAsync("not a tag", null, default).WaitAsync(HangTimeout);

        Assert.Equal("Invalid Docker image tag format: not a tag", error);
    }

    [Fact]
    public async Task EnsureDockerImage_DockerNotRunning_ReturnsTheHint()
    {
        var service = new FakeSetupDownloadService { DockerError = PlatformDefaults.DockerNotRespondingHint };

        var error = await service.EnsureDockerImageAsync(Wanted, null, default).WaitAsync(HangTimeout);

        Assert.Equal(PlatformDefaults.DockerNotRespondingHint, error);
        Assert.Empty(service.PulledImages);
    }
}
