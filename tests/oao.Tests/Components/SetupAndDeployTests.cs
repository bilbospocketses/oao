using Bunit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using oao.Web;
using oao.Web.Components.Pages;
using oao.Web.Data;
using oao.Web.Data.Entities;
using oao.Web.Services;

namespace oao.Tests.Components;

public sealed class SetupAndDeployTests : IDisposable
{
    // Only reached when a page hangs.
    private static readonly TimeSpan HangTimeout = TimeSpan.FromMinutes(2);

    private readonly string _folder = Directory.CreateTempSubdirectory("oao-setup-deploy-").FullName;
    private readonly FakeSetupDownloadService _downloads = new();

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task Setup_LetsTheRootAndTheDatabaseNameBeChosen_ButNotTheThreeFolders()
    {
        await using var context = CreateContext();

        var page = context.Render<Setup>();

        var fields = page.FindAll("input");
        Assert.Equal(
            [PlatformDefaults.DataRoot, "oao.db", "Checkpoints", "References", "Output"],
            fields.Select(f => f.GetAttribute("value")));
        Assert.Equal([false, false, true, true, true], fields.Select(f => f.HasAttribute("readonly")));
    }

    [Fact]
    public async Task Setup_OpensTheThreeFoldersToTheirGroupOnLinux()
    {
        await using var context = CreateContext();

        RenderSetupAtStep3(context);

        foreach (var path in new[] { "Checkpoints", "References", "Output" }.Select(f => Path.Combine(_folder, f)))
        {
            Assert.True(Directory.Exists(path));
            if (!OperatingSystem.IsWindows())
                Assert.True(File.GetUnixFileMode(path).HasFlag(UnixFileMode.GroupWrite | UnixFileMode.SetGroup));
        }
    }

    [Fact]
    public async Task Setup_AFolderThatCannotBeCreated_SaysWhichAndStays()
    {
        await using var context = CreateContext();
        var path = Path.Combine(_folder, "References");
        await File.WriteAllTextAsync(path, "a file where the folder should be");
        var page = context.Render<Setup>();
        page.Find("#setup-root-dir").Change(_folder);

        Button(page, "Next").Click();

        page.WaitForAssertion(() => Assert.StartsWith(
            $"Could not create directory '{path}': ", page.Find(".alert-danger").TextContent), HangTimeout);
        Assert.Contains("Step 1 of 7", page.Markup);
    }

    [Fact]
    public async Task Setup_RunOnCpu_DownloadsTheCpuImage()
    {
        await using var context = CreateContext();
        var page = RenderSetupAtStep3(context);
        Assert.Equal([PlatformDefaults.DefaultImageTag], _downloads.LookedUpImages);
        Assert.False(page.Find("#setup-use-cpu").HasAttribute("checked"));

        page.Find("#setup-use-cpu").Change(true);
        page.WaitForAssertion(() => Assert.Equal(
            [PlatformDefaults.DefaultImageTag, PlatformDefaults.DefaultCpuImageTag],
            _downloads.LookedUpImages), HangTimeout);
        Button(page, "Download Docker Image").Click();

        Assert.Equal([PlatformDefaults.DefaultCpuImageTag], _downloads.PulledImages);
        Assert.True(page.Find("#setup-use-cpu").HasAttribute("disabled"));

        _downloads.FinishPull();
        page.WaitForAssertion(() =>
            Assert.False(page.Find("#setup-use-cpu").HasAttribute("disabled")), HangTimeout);
        Assert.Contains("Docker image already available.", page.Markup);
    }

    [Fact]
    public async Task Setup_SwitchingAfterADownload_OffersTheOtherImage()
    {
        await using var context = CreateContext();
        var page = RenderSetupAtStep3(context);
        Button(page, "Download Docker Image").Click();
        _downloads.FinishPull();
        page.WaitForAssertion(() => Assert.Contains("Docker image already available.", page.Markup), HangTimeout);

        page.Find("#setup-use-cpu").Change(true);

        page.WaitForAssertion(() => Button(page, "Download Docker Image"), HangTimeout);
        Assert.DoesNotContain("Docker image already available.", page.Markup);
        Assert.DoesNotContain("Docker image downloaded successfully.", page.Markup);
    }

    [Theory]
    [InlineData(null, PlatformDefaults.DefaultImageTag)]
    [InlineData("", PlatformDefaults.DefaultImageTag)]
    [InlineData("example/fish-speech:other", "example/fish-speech:other")]
    public async Task Deploy_OffersTheConfiguredImage_OrThePinnedOne(string? configured, string expected)
    {
        await using var context = CreateContext(configured);

        var page = context.Render<Deploy>();

        var label = page.FindAll("label").Single(l => l.TextContent == "Image Tag");
        Assert.Equal(expected, label.ParentElement!.QuerySelector("input")!.GetAttribute("value"));
    }

    [Fact]
    public async Task Deploy_RunOnCpu_SwitchesTheImageAndHidesTheGpuFields()
    {
        await using var context = CreateContext();
        var page = context.Render<Deploy>();
        Assert.False(page.Find("#deploy-use-cpu").HasAttribute("checked"));

        page.Find("#deploy-use-cpu").Change(true);

        Assert.Equal(PlatformDefaults.DefaultCpuImageTag, ImageTag(page));
        Assert.Empty(page.FindAll("#deploy-enable-half"));
        Assert.Empty(page.FindAll("#deploy-cuda-alloc-conf"));

        page.Find("#deploy-use-cpu").Change(false);

        Assert.Equal(PlatformDefaults.DefaultImageTag, ImageTag(page));
        Assert.Single(page.FindAll("#deploy-enable-half"));
        Assert.Single(page.FindAll("#deploy-cuda-alloc-conf"));
    }

    [Fact]
    public async Task Deploy_RunOnCpu_KeepsATagTheUserTyped()
    {
        await using var context = CreateContext();
        var page = context.Render<Deploy>();
        page.Find("#deploy-image-tag").Change("example/own:1");

        page.Find("#deploy-use-cpu").Change(true);
        Assert.Equal("example/own:1", ImageTag(page));

        page.Find("#deploy-use-cpu").Change(false);
        Assert.Equal("example/own:1", ImageTag(page));
    }

    [Fact]
    public async Task Deploy_RunOnCpu_IsSavedWithTheModel()
    {
        await using var context = CreateContext();
        _downloads.AddImage(PlatformDefaults.DefaultCpuImageTag);
        var page = RenderDeployWithAName(context);
        page.Find("#deploy-use-cpu").Change(true);

        page.Find("form").Submit();

        page.WaitForAssertion(() =>
        {
            var model = Assert.Single(Models(context));
            Assert.True(model.UseCpu);
            Assert.Equal(PlatformDefaults.DefaultCpuImageTag, model.ImageTag);
        }, HangTimeout);
    }

    [Fact]
    public async Task Deploy_MissingImage_ShowsTheDownload_ThenDeploys()
    {
        await using var context = CreateContext();
        var orchestrator = Mock.Get(context.Services.GetRequiredService<IDockerOrchestratorService>());
        var page = RenderDeployWithAName(context);

        page.Find("form").Submit();
        page.WaitForAssertion(() => Assert.Contains(
            "Downloading the Docker image. Keep this page open.", page.Markup), HangTimeout);
        _downloads.AddPullOutput("v3.0.0-beta: Pulling from fishaudio/fish-speech");
        page.WaitForAssertion(() => Assert.Contains(
            "v3.0.0-beta: Pulling from fishaudio/fish-speech", page.Markup), HangTimeout);
        Assert.True(page.Find("button[type=submit]").HasAttribute("disabled"));
        Assert.Empty(Models(context));
        orchestrator.Verify(o => o.SwapModelAsync(It.IsAny<ModelProfile>()), Times.Never);

        // Too late for this deployment, which keeps the image it was started with.
        page.Find("#deploy-image-tag").Change("example/other:1");
        _downloads.FinishPull();

        page.WaitForAssertion(() => orchestrator.Verify(
            o => o.SwapModelAsync(It.IsAny<ModelProfile>()), Times.Once), HangTimeout);
        Assert.Equal([PlatformDefaults.DefaultImageTag], _downloads.PulledImages);
        Assert.Equal(PlatformDefaults.DefaultImageTag, Assert.Single(Models(context)).ImageTag);
    }

    [Fact]
    public async Task Deploy_FailedDownload_ShowsTheErrorAndCreatesNoModel()
    {
        await using var context = CreateContext();
        var page = RenderDeployWithAName(context);

        page.Find("form").Submit();
        page.WaitForAssertion(() => Assert.Contains("Keep this page open.", page.Markup), HangTimeout);
        _downloads.AddPullOutput("no space left on device");
        _downloads.FinishPull("Docker image pull failed. Check the output for details.");

        page.WaitForAssertion(() => Assert.Equal(
            "Docker image pull failed. Check the output for details.",
            page.Find(".alert-danger").TextContent), HangTimeout);
        Assert.Contains("no space left on device", page.Markup);
        Assert.DoesNotContain("Keep this page open.", page.Markup);
        Assert.False(page.Find("button[type=submit]").HasAttribute("disabled"));
        Assert.Empty(Models(context));
    }

    [Fact]
    public async Task Deploy_ASecondSubmit_WhileTheFirstHasJustBegun_DeploysOnce()
    {
        await using var context = CreateContext();
        var factory = new HeldDbContextFactory(
            context.Services.BuildServiceProvider().GetRequiredService<DbContextOptions<AppDbContext>>());
        context.Services.AddSingleton<IDbContextFactory<AppDbContext>>(factory);
        var orchestrator = Mock.Get(context.Services.GetRequiredService<IDockerOrchestratorService>());
        var page = RenderDeployWithAName(context);
        var firstAwait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Hold = firstAwait.Task;

        var first = page.Find("form").SubmitAsync();
        var second = page.Find("form").SubmitAsync();
        firstAwait.SetResult();
        await _downloads.WhenPullStarts(PlatformDefaults.DefaultImageTag).WaitAsync(HangTimeout);
        _downloads.FinishPull();
        await Task.WhenAll(first, second).WaitAsync(HangTimeout);

        Assert.Equal("narrator", Assert.Single(Models(context)).Name);
        orchestrator.Verify(o => o.SwapModelAsync(It.IsAny<ModelProfile>()), Times.Once);
    }

    [Fact]
    public async Task Deploy_AfterAValidationError_CanBeSubmittedAgain()
    {
        await using var context = CreateContext();
        _downloads.AddImage(PlatformDefaults.DefaultImageTag);
        var page = RenderDeployWithAName(context);
        await page.Find("form").SubmitAsync().WaitAsync(HangTimeout);
        await page.Find("form").SubmitAsync().WaitAsync(HangTimeout);
        Assert.Equal("A model named 'narrator' already exists.", page.Find(".alert-danger").TextContent);

        Assert.False(page.Find("button[type=submit]").HasAttribute("disabled"));
        page.Find("#deploy-model-name").Change("narrator-2");
        await page.Find("form").SubmitAsync().WaitAsync(HangTimeout);

        Assert.Equal(["narrator", "narrator-2"], Models(context).Select(m => m.Name));
    }

    /// <summary>Gives out a database context only once <see cref="Hold"/> has completed.</summary>
    private sealed class HeldDbContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public Task Hold { get; set; } = Task.CompletedTask;

        public AppDbContext CreateDbContext() => new(options);

        public async Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            await Hold;
            return CreateDbContext();
        }
    }

    private IRenderedComponent<Setup> RenderSetupAtStep3(BunitContext context)
    {
        var page = context.Render<Setup>();
        page.Find("#setup-root-dir").Change(_folder);
        Button(page, "Next").Click();
        page.WaitForAssertion(() => Assert.Contains("Step 2 of 7", page.Markup), HangTimeout);
        Button(page, "Next").Click();
        page.WaitForAssertion(() => Button(page, "Download Docker Image"), HangTimeout);
        return page;
    }

    private IRenderedComponent<Deploy> RenderDeployWithAName(BunitContext context)
    {
        Directory.CreateDirectory(Path.Combine(_folder, "Checkpoints", "s2-pro"));
        var page = context.Render<Deploy>();
        page.Find("#deploy-model-name").Change("narrator");
        return page;
    }

    private static AngleSharp.Dom.IElement Button<T>(IRenderedComponent<T> page, string text)
        where T : Microsoft.AspNetCore.Components.IComponent =>
        Assert.Single(page.FindAll("button"), b => b.TextContent.Trim().StartsWith(text));

    private static string? ImageTag(IRenderedComponent<Deploy> page) =>
        page.Find("#deploy-image-tag").GetAttribute("value");

    private static List<ModelProfile> Models(BunitContext context)
    {
        using var db = context.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext();
        return db.ModelProfiles.ToList();
    }

    private BunitContext CreateContext(string? imageTag = null)
    {
        var context = new BunitContext();
        var services = context.Services;
        var database = Guid.NewGuid().ToString();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(database));
        services.AddDbContextFactory<AppDbContext>(o => o.UseInMemoryDatabase(database), ServiceLifetime.Scoped);
        services.AddIdentityCore<AppUser>().AddRoles<IdentityRole>().AddEntityFrameworkStores<AppDbContext>();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["oao:DefaultImageTag"] = imageTag,
                ["oao:DataRoot"] = _folder
            })
            .Build());
        services.AddSingleton(new Mock<IWebHostEnvironment>().Object);
        services.AddSingleton(new Mock<ITotpService>().Object);
        services.AddSingleton(new Mock<IDockerOrchestratorService>().Object);
        services.AddSingleton(new Mock<IContainerConfigService>().Object);
        services.AddSingleton<IDataProtectionProvider, EphemeralDataProtectionProvider>();
        services.AddSingleton<SetupDownloadService>(_downloads);
        services.AddSingleton<SetupSettingsService>();
        return context;
    }
}
