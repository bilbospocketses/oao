using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using oao.Web;
using oao.Web.Services;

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

    [Theory]
    [InlineData("example/fish-speech@" + Digest)]
    [InlineData("example/fish-speech:wanted@" + Digest)]
    public async Task EnsureDockerImage_ADigest_IsDownloadedAsGiven(string image)
    {
        var service = new ServiceWithDocker();

        Assert.Null(await service.EnsureDockerImageAsync(image, null, default).WaitAsync(HangTimeout));

        Assert.Equal($"docker pull {image}", Assert.Single(service.Started));
    }

    [Fact]
    public async Task EnsureDockerImage_ADigestThatIsPresent_IsNotDownloaded()
    {
        var service = new ServiceWithDocker("example/fish-speech@" + Digest);

        Assert.Null(await service.EnsureDockerImageAsync("example/fish-speech@" + Digest, null, default)
            .WaitAsync(HangTimeout));

        Assert.Empty(service.Started);
    }

    [Fact]
    public async Task IsDockerImagePresent_ANameWithoutATag_MeansLatest()
    {
        Assert.False(await new ServiceWithDocker(Other).IsDockerImagePresentAsync("example/fish-speech"));
        Assert.True(await new ServiceWithDocker("example/fish-speech:latest")
            .IsDockerImagePresentAsync("example/fish-speech"));
    }

    [Fact]
    public async Task IsDockerImagePresent_AnImageId_IsFound()
    {
        Assert.True(await new ServiceWithDocker(Other).IsDockerImagePresentAsync(ServiceWithDocker.ImageId));
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-q")]
    [InlineData("@" + Digest)]
    public async Task AnImageThatIsNoName_IsNeverPassedToDocker(string image)
    {
        var service = new ServiceWithDocker();

        Assert.False(await service.IsDockerImagePresentAsync(image));
        Assert.Throws<ArgumentException>(() => service.StartDockerPull(image));

        Assert.Empty(service.Commands);
        Assert.Empty(service.Started);
    }

    [Fact]
    public async Task ADownloadThatEnds_HandsOverItsLastLinesFirst()
    {
        using var program = new ProgramWithAHelper();
        var ended = program.Start();

        // timing: allow -- an absence window: the end must not be announced while a line is still missing.
        await Task.WhenAny(ended, Task.Delay(TimeSpan.FromSeconds(2)));
        program.EndHelper();

        var (exitCode, output) = await ended.WaitAsync(HangTimeout);
        Assert.Equal(["first line", "last line"], output);
        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task ADownloadWhoseHelperKeepsTheOutputOpen_StillEnds()
    {
        using var program = new ProgramWithAHelper();

        var (exitCode, output) = await program.Start().WaitAsync(HangTimeout);

        Assert.Equal(["first line"], output);
        Assert.Equal(1, exitCode);
    }

    private const string Digest = "sha256:ad88d41eb32904a80f298fce1adf9277dff725d0c42bffeab94561b08fd13472";

    /// <summary>The real service with a stand-in for the docker program, which knows these images.</summary>
    private sealed class ServiceWithDocker(params string[] images)
        : SetupDownloadService(NullLogger<SetupDownloadService>.Instance)
    {
        public const string ImageId = "c0ffeec0ffee";

        public List<string> Commands { get; } = [];
        public List<string> Started { get; } = [];

        internal override Task<(int exitCode, string output)> RunCommandAsync(string fileName, params string[] args)
        {
            Commands.Add($"{fileName} {string.Join(' ', args)}");
            return Task.FromResult(args switch
            {
                ["version", ..] => (0, "29.10.2"),
                // Finds every tag of a name without one, and no IDs.
                ["images", "-q", var image] => (0, images.Any(i => i == image || i.StartsWith(image + ":")) ? ImageId : ""),
                ["image", "inspect", "--format", "{{.Id}}", var image] =>
                    image == ImageId || images.Contains(image.Contains(':') ? image : image + ":latest")
                        ? (0, "sha256:" + ImageId)
                        : (1, ""),
                _ => throw new NotSupportedException($"The stand-in for docker does not know '{Commands[^1]}'.")
            });
        }

        internal override Process StartBackgroundProcess(
            string fileName, string[] args, List<string> outputBuffer, Action? onOutput, Action<int>? onExit,
            string? workingDir = null)
        {
            Started.Add($"{fileName} {string.Join(' ', args)}");
            onExit!(0);
            return new Process();
        }
    }

    /// <summary>
    /// A real program that fails at once and leaves a helper behind, as git and docker can. The helper keeps
    /// the program's output open until <see cref="EndHelper"/>, and writes the last line then.
    /// </summary>
    private sealed class ProgramWithAHelper : IDisposable
    {
        private readonly string _folder = Directory.CreateTempSubdirectory("oao-helper-").FullName;

        private string HoldFile => Path.Combine(_folder, "hold");

        public ProgramWithAHelper()
        {
            File.WriteAllText(HoldFile, "");
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllText(Path.Combine(_folder, "helper.cmd"),
                    "@echo off\r\n:wait\r\nif not exist hold goto end\r\nping -n 2 127.0.0.1 >nul\r\ngoto wait\r\n:end\r\necho last line\r\n");
                File.WriteAllText(Path.Combine(_folder, "program.cmd"),
                    "@echo off\r\necho first line\r\nstart \"\" /b cmd.exe /d /c helper.cmd\r\nexit 1\r\n");
            }
            else
            {
                File.WriteAllText(Path.Combine(_folder, "program.sh"),
                    "echo 'first line'\n(while [ -e hold ]; do sleep 0.1; done; echo 'last line') &\nexit 1\n");
            }
        }

        /// <summary>Completes with the exit code and the output when the service announces the end.</summary>
        public Task<(int exitCode, string[] output)> Start()
        {
            var ended = new TaskCompletionSource<(int, string[])>(TaskCreationOptions.RunContinuationsAsynchronously);
            var output = new List<string>();
            var (program, args) = OperatingSystem.IsWindows()
                ? ("cmd.exe", new[] { "/d", "/c", "program.cmd" })
                : ("/bin/sh", new[] { "program.sh" });
            new SetupDownloadService(NullLogger<SetupDownloadService>.Instance).StartBackgroundProcess(
                program, args, output, onOutput: null,
                exitCode => ended.TrySetResult((exitCode, [.. output])),
                _folder);
            return ended.Task;
        }

        public void EndHelper() => File.Delete(HoldFile);

        public void Dispose()
        {
            EndHelper();
            // Windows keeps the folder until the helper has ended.
            try { Directory.Delete(_folder, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
