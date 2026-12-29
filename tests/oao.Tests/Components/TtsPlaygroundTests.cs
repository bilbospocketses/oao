using Bunit;
using Docker.DotNet;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using oao.Web.Components.Pages;
using oao.Web.Data;
using oao.Web.Data.Entities;
using oao.Web.Hubs;
using oao.Web.Services;

namespace oao.Tests.Components;

public sealed class TtsPlaygroundTests
{
    // Only reached when the page hangs.
    private static readonly TimeSpan HangTimeout = TimeSpan.FromMinutes(2);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACanceledRunningJob_StaysAndSaysSo(bool pageHearsOfIt)
    {
        await using var context = await CreateContextAsync(TtsJobStatus.Processing, pageHearsOfIt);
        var page = context.Render<TtsPlayground>();

        Button(page, "Cancel").Click();

        page.WaitForAssertion(() => Assert.Contains("Canceled by user", page.Markup), timeout: HangTimeout);
        Button(page, "Retry");
        Assert.Equal(TtsJobStatus.Failed, Assert.Single(Jobs(context)).Status);
    }

    [Fact]
    public async Task CancelingAJobThatFailedFirst_ShowsWhyItFailed()
    {
        await using var context = await CreateContextAsync(TtsJobStatus.Processing);
        var page = context.Render<TtsPlayground>();
        ChangeJobs(context, db =>
        {
            var job = db.TtsJobs.Single();
            job.Status = TtsJobStatus.Failed;
            job.ErrorMessage = "The model ran out of memory";
        });

        Button(page, "Cancel").Click();

        page.WaitForAssertion(() => Assert.Contains("The model ran out of memory", page.Markup), timeout: HangTimeout);
        Assert.DoesNotContain("Canceled by user", page.Markup);
    }

    [Fact]
    public async Task CancelingAJobThatFinishedFirst_TakesItOffTheList()
    {
        await using var context = await CreateContextAsync(TtsJobStatus.Processing);
        var page = context.Render<TtsPlayground>();
        // A finished job moves to the history.
        ChangeJobs(context, db => db.TtsJobs.Remove(db.TtsJobs.Single()));

        Button(page, "Cancel").Click();

        page.WaitForAssertion(() => Assert.Empty(page.FindAll("tbody tr")), timeout: HangTimeout);
    }

    [Fact]
    public async Task CancelingAQueuedJob_DeletesIt()
    {
        await using var context = await CreateContextAsync(TtsJobStatus.Queued);
        var page = context.Render<TtsPlayground>();

        Button(page, "Cancel").Click();

        page.WaitForAssertion(() => Assert.Empty(page.FindAll("tbody tr")), timeout: HangTimeout);
        Assert.Empty(Jobs(context));
    }

    [Fact]
    public async Task ALateProcessingEvent_DoesNotHideTheCancel()
    {
        await using var context = await CreateContextAsync(TtsJobStatus.Processing);
        var page = context.Render<TtsPlayground>();
        Button(page, "Cancel").Click();
        page.WaitForAssertion(() => Assert.Contains("Canceled by user", page.Markup), timeout: HangTimeout);

        context.Services.GetRequiredService<OrchestratorEventBus>()
            .RaiseTtsJobStatus(new TtsJobStatusEvent(Jobs(context).Single().Id, "Processing", null));

        // The page handles the event before this returns.
        await page.InvokeAsync(() => { });
        Button(page, "Retry");
        Assert.Contains("Canceled by user", page.Markup);
    }

    [Fact]
    public async Task DismissingAJobThatAnotherTabDismissed_TakesItOffTheList()
    {
        await using var context = await CreateContextAsync(TtsJobStatus.Failed);
        var first = context.Render<TtsPlayground>();
        var second = context.Render<TtsPlayground>();
        Button(first, "Dismiss").Click();
        Assert.Empty(first.FindAll("tbody tr"));
        Assert.Empty(Jobs(context));

        Button(second, "Dismiss").Click();

        second.WaitForAssertion(() => Assert.Empty(second.FindAll("tbody tr")), timeout: HangTimeout);
    }

    [Fact]
    public async Task RetryingAJobThatAnotherTabDismissed_TakesItOffTheList()
    {
        await using var context = await CreateContextAsync(TtsJobStatus.Failed);
        var first = context.Render<TtsPlayground>();
        var second = context.Render<TtsPlayground>();
        Button(first, "Dismiss").Click();
        Assert.Empty(Jobs(context));

        Button(second, "Retry").Click();

        second.WaitForAssertion(() => Assert.Empty(second.FindAll("tbody tr")), timeout: HangTimeout);
        Assert.Empty(Jobs(context));
    }

    [Fact]
    public async Task DismissingAJobWhoseModelWasRemoved_TakesItOffTheList()
    {
        // SQLite, because the database itself deletes the jobs of a removed model.
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await using var context = await CreateContextAsync(TtsJobStatus.Failed, database: o => o.UseSqlite(connection));
        var page = context.Render<TtsPlayground>();
        ChangeJobs(context, db => db.ModelProfiles.Remove(db.ModelProfiles.Single()));
        Assert.Empty(Jobs(context));

        Button(page, "Dismiss").Click();

        page.WaitForAssertion(() => Assert.Empty(page.FindAll("tbody tr")), timeout: HangTimeout);
    }

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<TtsPlayground> page, string text) =>
        Assert.Single(page.FindAll("tbody button"), b => b.TextContent.Trim() == text);

    private static List<TtsJob> Jobs(BunitContext context)
    {
        using var db = context.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext();
        return db.TtsJobs.ToList();
    }

    private static void ChangeJobs(BunitContext context, Action<AppDbContext> change)
    {
        using var db = context.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext();
        change(db);
        db.SaveChanges();
    }

    /// <summary>One job on the page, and a processor that can cancel it.</summary>
    private static async Task<BunitContext> CreateContextAsync(
        TtsJobStatus status, bool pageHearsOfIt = true, Action<DbContextOptionsBuilder>? database = null)
    {
        var context = new BunitContext();
        context.AddAuthorization().SetAuthorized("visitor");
        var services = context.Services;
        var name = Guid.NewGuid().ToString();
        database ??= o => o.UseInMemoryDatabase(name);
        services.AddDbContext<AppDbContext>(database);
        services.AddDbContextFactory<AppDbContext>(database, ServiceLifetime.Scoped);
        services.AddIdentityCore<AppUser>().AddRoles<IdentityRole>().AddEntityFrameworkStores<AppDbContext>();
        var voices = new Mock<IVoiceLibraryService>();
        voices.Setup(v => v.ListVoicesAsync()).ReturnsAsync([]);
        services.AddSingleton(voices.Object);
        services.AddSingleton(new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance));
        services.AddSingleton<TtsJobSignal>();
        services.AddSingleton(provider => new TtsJobProcessor(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new Mock<IDockerClient>().Object,
            pageHearsOfIt
                ? provider.GetRequiredService<OrchestratorEventBus>()
                : new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance),
            NullLogger<TtsJobProcessor>.Instance,
            new ConfigurationBuilder().Build(),
            provider.GetRequiredService<TtsJobSignal>()));

        var factory = services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        db.TtsJobs.Add(new TtsJob
        {
            ModelProfile = new ModelProfile
            {
                Name = "narrator", CheckpointPath = "/checkpoints/s2-pro",
                ImageTag = "fishaudio/fish-speech:server-cuda",
                HostPort = 9001, Status = ModelStatus.Running
            },
            InputText = "Good morning.", Format = "wav",
            OutputFileName = $"{Guid.NewGuid()}.wav", Status = status
        });
        await db.SaveChangesAsync();
        return context;
    }
}
