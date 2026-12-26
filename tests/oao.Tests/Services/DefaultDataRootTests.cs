using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using oao.Web;
using oao.Web.Data;
using oao.Web.Data.Entities;
using oao.Web.Services;

namespace oao.Tests.Services;

/// <summary>
/// appsettings.json ships with an empty <c>oao:DataRoot</c>, so every service has to fall back to the
/// platform's default folder. Nothing here writes to that folder.
/// </summary>
public class DefaultDataRootTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ContainerConfig_MountsTheDefaultFolders(string? dataRoot)
    {
        using var context = CreateContext();
        var service = new ContainerConfigService(CreateConfig(dataRoot), context);

        var result = service.BuildCreateParams(new ModelProfile
        {
            Name = "s2-pro",
            CheckpointPath = Path.Combine(PlatformDefaults.DataRoot, "Checkpoints", "s2-pro"),
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001
        });

        Assert.Equal(
            [
                $"{Path.Combine(PlatformDefaults.DataRoot, "Checkpoints")}:/app/checkpoints",
                $"{Path.Combine(PlatformDefaults.DataRoot, "References")}:/app/references",
                $"{Path.Combine(PlatformDefaults.DataRoot, "Output")}:/app/output"
            ],
            result.HostConfig.Binds);
        Assert.Contains("LLAMA_CHECKPOINT_PATH=checkpoints/s2-pro", result.Env);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task VoiceLibrary_LooksInTheDefaultReferencesFolder(string? dataRoot)
    {
        using var context = CreateContext();
        var service = new VoiceLibraryService(CreateConfig(dataRoot), context, new Mock<IHttpClientFactory>().Object);

        // A voice is only deleted when its folder lies in the library's own. This folder does not exist,
        // so the call deletes the record and touches no file.
        var voice = new ReferenceVoice
        {
            VoiceId = Path.Combine(PlatformDefaults.DataRoot, "References", Guid.NewGuid().ToString()),
            DisplayName = "voice", AudioFileName = "sample.wav", TranscriptText = "text"
        };
        context.ReferenceVoices.Add(voice);
        await context.SaveChangesAsync();

        await service.DeleteVoiceAsync(voice.Id);

        Assert.Empty(context.ReferenceVoices);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task AcmeCertificate_StartsWithTheDefaultFolder(string? dataRoot)
    {
        using var service = new AcmeCertificateService(
            CreateConfig(dataRoot), NullLogger<AcmeCertificateService>.Instance);

        // Canceled before it starts, so the request loop ends before its first pass: no network.
        await service.StartAsync(new CancellationToken(canceled: true));

        Assert.NotNull(service.GetCertificate());
        await service.StopAsync(CancellationToken.None);
    }

    private static AppDbContext CreateContext() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    private static IConfiguration CreateConfig(string? dataRoot) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["oao:DataRoot"] = dataRoot })
        .Build();
}
