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
/// platform's default folder. Nothing here reads or writes a file in that folder.
/// </summary>
public class DefaultDataRootTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ContainerConfig_MountsTheDefaultFolders(string? dataRoot)
    {
        using var context = CreateContext();
        var service = new ContainerConfigService(CreateConfig(dataRoot), context, NullLogger<ContainerConfigService>.Instance);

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
    public void AcmeCertificate_LiesInTheDefaultFolder(string? dataRoot)
    {
        // Not started: starting opens the certificate, and an installed oao keeps its real one here.
        using var service = new AcmeCertificateService(
            CreateConfig(dataRoot), NullLogger<AcmeCertificateService>.Instance);

        Assert.Equal(Path.Combine(PlatformDefaults.DataRoot, "acme-cert.pfx"), service.CertificatePath);
    }

    [Fact]
    public async Task AcmeCertificate_StartsWithACertificateOfItsOwn()
    {
        var folder = Directory.CreateTempSubdirectory("oao-acme-").FullName;
        try
        {
            using var service = new AcmeCertificateService(
                CreateConfig(folder), NullLogger<AcmeCertificateService>.Instance);
            Assert.Equal(Path.Combine(folder, "acme-cert.pfx"), service.CertificatePath);

            // Canceled before it starts, so the request loop ends before its first pass: no network.
            await service.StartAsync(new CancellationToken(canceled: true));

            Assert.Equal("CN=localhost", service.GetCertificate()?.Subject);
            await service.StopAsync(CancellationToken.None);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static AppDbContext CreateContext() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    private static IConfiguration CreateConfig(string? dataRoot) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["oao:DataRoot"] = dataRoot })
        .Build();
}
