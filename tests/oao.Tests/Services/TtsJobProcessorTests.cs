using Docker.DotNet;
using Docker.DotNet.Models;
using oao.Web.Data;
using oao.Web.Data.Entities;
using oao.Web.Hubs;
using oao.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace oao.Tests.Services;

public class TtsJobProcessorTests : IDisposable
{
    private readonly string _testDataRoot;
    private readonly string _outputPath;

    public TtsJobProcessorTests()
    {
        _testDataRoot = Path.Combine(Path.GetTempPath(), $"oao-test-{Guid.NewGuid()}");
        _outputPath = Path.Combine(_testDataRoot, "Output");
        Directory.CreateDirectory(_outputPath);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDataRoot))
            Directory.Delete(_testDataRoot, true);
    }

    private static AppDbContext CreateInMemoryContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var ctx = new AppDbContext(options);
        ctx.Database.EnsureCreated();
        return ctx;
    }

    private IConfiguration CreateConfig()
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["oao:DataRoot"] = _testDataRoot
            })
            .Build();
    }

    private static IServiceScopeFactory CreateScopeFactory(AppDbContext context)
    {
        var mockScope = new Mock<IServiceScope>();
        var mockProvider = new Mock<IServiceProvider>();
        mockProvider.Setup(p => p.GetService(typeof(AppDbContext))).Returns(context);
        mockScope.Setup(s => s.ServiceProvider).Returns(mockProvider.Object);

        var mockFactory = new Mock<IServiceScopeFactory>();
        mockFactory.Setup(f => f.CreateScope()).Returns(mockScope.Object);
        return mockFactory.Object;
    }

    private TtsJobProcessor CreateProcessor(
        AppDbContext context, OrchestratorEventBus? eventBus = null, IDockerClient? docker = null)
    {
        var scopeFactory = CreateScopeFactory(context);
        eventBus ??= new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        return new TtsJobProcessor(
            scopeFactory,
            docker ?? new Mock<IDockerClient>().Object,
            eventBus,
            NullLogger<TtsJobProcessor>.Instance,
            CreateConfig(),
            new TtsJobSignal());
    }

    private static ModelProfile CreateRunningModel(string containerId = "abcdef123456")
    {
        return new ModelProfile
        {
            Name = "test-model",
            CheckpointPath = @"D:\models\test",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            ContainerId = containerId,
            Status = ModelStatus.Running
        };
    }

    private static TtsJob CreateJob(
        int modelProfileId,
        TtsJobStatus status = TtsJobStatus.Queued,
        string? outputFileName = null,
        DateTimeOffset? createdAt = null)
    {
        return new TtsJob
        {
            ModelProfileId = modelProfileId,
            InputText = "Hello, this is a test generation.",
            Format = "wav",
            OutputFileName = outputFileName ?? $"output-{Guid.NewGuid()}.wav",
            Status = status,
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow
        };
    }

    // A hang guard only: a healthy run reaches its event in well under a second.
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(120);

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Runs the processor until <paramref name="reached"/> completes, then stops it.
    /// The processor's stopping token is never canceled early, so a slow box only
    /// makes the test slower; it never cuts recovery or a job short. The stop waits
    /// for ExecuteAsync to finish, so every save after the event lands before the
    /// caller's asserts. Both waits are hang-guarded, so a stuck processor fails as
    /// HUNG instead of hanging the run. The event handler that completes
    /// <paramref name="reached"/> must capture a test local used after this call:
    /// the event bus holds handlers by weak reference, and that keeps the closure alive.
    /// </summary>
    private static async Task RunUntilAsync(TtsJobProcessor processor, Task reached, string what)
    {
        await processor.StartAsync(CancellationToken.None);

        Task? first = null;
        try { first = await Task.WhenAny(reached, processor.ExecuteTask!).WaitAsync(HangGuard); }
        catch (TimeoutException) { }

        var stopped = true;
        try { await processor.StopAsync(CancellationToken.None).WaitAsync(HangGuard); }
        catch (TimeoutException) { stopped = false; }

        if (first is null)
            Assert.Fail($"HUNG: waited {HangGuard.TotalSeconds} s for {what}"
                + (stopped ? "" : ", and the processor then did not stop"));
        if (!stopped)
            Assert.Fail($"HUNG: waited {HangGuard.TotalSeconds} s for the processor to stop after {what}");
        if (first != reached)
        {
            await processor.ExecuteTask!; // rethrows a fault
            Assert.Fail($"The processor stopped before {what}");
        }
    }

    // -------------------------------------------------------------------
    // RecoverInterruptedJobs tests
    // -------------------------------------------------------------------

    [Fact]
    public async Task RecoverInterruptedJobs_PromotesCompletedJob_WhenOutputFileExists()
    {
        // Arrange
        var context = CreateInMemoryContext();
        var model = CreateRunningModel();
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        var job = CreateJob(model.Id, TtsJobStatus.Processing, "completed-output.wav");
        job.StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        context.TtsJobs.Add(job);
        await context.SaveChangesAsync();

        // Create a fake output file > 1000 bytes
        var filePath = Path.Combine(_outputPath, "completed-output.wav");
        await File.WriteAllBytesAsync(filePath, new byte[2000]);

        var eventBus = new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        TtsJobStatusEvent? receivedEvent = null;
        TtsNotificationEvent? receivedNotification = null;
        var promoted = NewSignal();
        eventBus.OnTtsJobStatus += evt => receivedEvent = evt;
        eventBus.OnTtsNotification += evt =>
        {
            receivedNotification = evt;
            promoted.TrySetResult();
        };

        var processor = CreateProcessor(context, eventBus);

        // Act — ExecuteAsync calls RecoverInterruptedJobsAsync, then loops.
        // The notification is the last thing promotion raises.
        await RunUntilAsync(processor, promoted.Task, "the completion notification");

        // Assert — job should be promoted to GenerationLog and removed from TtsJobs
        Assert.False(await context.TtsJobs.AnyAsync(j => j.Id == job.Id));
        var log = await context.GenerationLogs.FirstOrDefaultAsync();
        Assert.NotNull(log);
        Assert.Equal(job.InputText, log.InputText);
        Assert.Equal(job.OutputFileName, log.OutputFileName);
        Assert.Equal(job.Format, log.Format);
        Assert.Equal(job.ModelProfileId, log.ModelProfileId);
        Assert.Equal(job.ReferenceVoiceId, log.ReferenceVoiceId);
        Assert.Equal(job.UserId, log.UserId);
        Assert.Equal(job.CreatedAt, log.CreatedAt);

        // Events should have fired
        Assert.NotNull(receivedEvent);
        Assert.Equal(job.Id, receivedEvent.JobId);
        Assert.Equal("Completed", receivedEvent.Status);

        Assert.NotNull(receivedNotification);
        Assert.True(receivedNotification.Success);
        Assert.Equal(job.OutputFileName, receivedNotification.OutputFileName);
    }

    [Fact]
    public async Task RecoverInterruptedJobs_RequeuesJob_WhenNoOutputFile()
    {
        // Arrange — use a model with no ContainerId so IsCurlRunningAsync is skipped
        var context = CreateInMemoryContext();
        var model = new ModelProfile
        {
            Name = "no-container-model",
            CheckpointPath = @"D:\models\test",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            ContainerId = null,
            Status = ModelStatus.Stopped
        };
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        var job = CreateJob(model.Id, TtsJobStatus.Processing, "missing-output.wav");
        job.StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        context.TtsJobs.Add(job);
        await context.SaveChangesAsync();

        // No output file exists — job should be re-queued during recovery.
        // After recovery, the process loop picks it up again and fails it
        // (no running model), which proves it was re-queued first.

        var eventBus = new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        var statusEvents = new List<TtsJobStatusEvent>();
        var failed = NewSignal();
        eventBus.OnTtsJobStatus += evt =>
        {
            statusEvents.Add(evt);
            if (evt.Status == "Failed" && evt.JobId == job.Id) failed.TrySetResult();
        };

        var processor = CreateProcessor(context, eventBus);

        // Act
        await RunUntilAsync(processor, failed.Task, $"job {job.Id} to fail");

        // Assert — job was NOT promoted to GenerationLog (key: it was re-queued, not completed)
        Assert.False(await context.GenerationLogs.AnyAsync());

        // Job was re-queued then picked up by ProcessNextJobAsync which failed it
        // (no running model). The "Processing" event proves it was re-queued and re-picked.
        var finalJob = await context.TtsJobs.FirstAsync(j => j.Id == job.Id);
        Assert.Equal(TtsJobStatus.Failed, finalJob.Status);
        Assert.Contains("No running model", finalJob.ErrorMessage!);
        Assert.Contains(statusEvents, e => e.Status == "Processing" && e.JobId == job.Id);
    }

    [Fact]
    public async Task RecoverInterruptedJobs_RequeuesJob_WhenOutputFileTooSmall()
    {
        // Arrange — use a model with no ContainerId so IsCurlRunningAsync is skipped
        var context = CreateInMemoryContext();
        var model = new ModelProfile
        {
            Name = "no-container-model",
            CheckpointPath = @"D:\models\test",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            ContainerId = null,
            Status = ModelStatus.Stopped
        };
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        var job = CreateJob(model.Id, TtsJobStatus.Processing, "small-output.wav");
        job.StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        context.TtsJobs.Add(job);
        await context.SaveChangesAsync();

        // Create a file that is too small (< 1000 bytes) — should not promote
        var filePath = Path.Combine(_outputPath, "small-output.wav");
        await File.WriteAllBytesAsync(filePath, new byte[500]);

        var eventBus = new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        var statusEvents = new List<TtsJobStatusEvent>();
        var failed = NewSignal();
        eventBus.OnTtsJobStatus += evt =>
        {
            statusEvents.Add(evt);
            if (evt.Status == "Failed" && evt.JobId == job.Id) failed.TrySetResult();
        };

        var processor = CreateProcessor(context, eventBus);

        // Act
        await RunUntilAsync(processor, failed.Task, $"job {job.Id} to fail");

        // Assert — job should NOT be promoted to GenerationLog
        Assert.False(await context.GenerationLogs.AnyAsync());

        // Job was re-queued then picked up and failed (no running model)
        var finalJob = await context.TtsJobs.FirstAsync(j => j.Id == job.Id);
        Assert.Equal(TtsJobStatus.Failed, finalJob.Status);
        Assert.Contains("No running model", finalJob.ErrorMessage!);
    }

    [Fact]
    public async Task RecoverInterruptedJobs_IgnoresQueuedJobs()
    {
        // Arrange — recovery only acts on Processing jobs, not Queued ones.
        // We verify by having a Queued job alongside a Processing job with
        // a valid output file. Only the Processing job should be promoted.
        var context = CreateInMemoryContext();
        var model = CreateRunningModel();
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        // Processing job with valid output — will be promoted
        var processingJob = CreateJob(model.Id, TtsJobStatus.Processing, "recovery-target.wav");
        processingJob.StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5);

        // Queued job — recovery should NOT touch this
        var queuedJob = CreateJob(model.Id, TtsJobStatus.Queued, "queued-job.wav",
            DateTimeOffset.UtcNow.AddMinutes(-1));

        context.TtsJobs.AddRange(processingJob, queuedJob);
        await context.SaveChangesAsync();

        var filePath = Path.Combine(_outputPath, "recovery-target.wav");
        await File.WriteAllBytesAsync(filePath, new byte[2000]);

        // Recovery runs before the job loop, so the queued job's "Processing"
        // event means recovery is over.
        var eventBus = new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        var queuedPicked = NewSignal();
        eventBus.OnTtsJobStatus += evt =>
        {
            if (evt.Status == "Processing" && evt.JobId == queuedJob.Id) queuedPicked.TrySetResult();
        };

        var processor = CreateProcessor(context, eventBus);

        // Act
        await RunUntilAsync(processor, queuedPicked.Task, $"queued job {queuedJob.Id} to be picked up");

        // Assert — only the Processing job was promoted
        Assert.False(await context.TtsJobs.AnyAsync(j => j.Id == processingJob.Id));
        Assert.True(await context.GenerationLogs.AnyAsync(g => g.OutputFileName == "recovery-target.wav"));

        // Queued job should still exist in TtsJobs (recovery didn't touch it)
        Assert.True(await context.TtsJobs.AnyAsync(j => j.Id == queuedJob.Id));
    }

    // -------------------------------------------------------------------
    // ProcessNextJob tests
    // -------------------------------------------------------------------

    [Fact]
    public async Task ProcessNextJob_FailsJob_WhenNoRunningModel()
    {
        // Arrange — no model at all in the database
        var context = CreateInMemoryContext();

        // Need a model to satisfy the FK, but make it Stopped
        var model = new ModelProfile
        {
            Name = "stopped-model",
            CheckpointPath = @"D:\models\test",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            ContainerId = null,
            Status = ModelStatus.Stopped
        };
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        var job = CreateJob(model.Id, TtsJobStatus.Queued);
        context.TtsJobs.Add(job);
        await context.SaveChangesAsync();

        var eventBus = new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        var receivedEvents = new List<TtsJobStatusEvent>();
        var failed = NewSignal();
        eventBus.OnTtsJobStatus += evt =>
        {
            receivedEvents.Add(evt);
            if (evt.Status == "Failed" && evt.JobId == job.Id) failed.TrySetResult();
        };

        var processor = CreateProcessor(context, eventBus);

        // Act — run until one ProcessNextJobAsync cycle has failed the job
        await RunUntilAsync(processor, failed.Task, $"job {job.Id} to fail");

        // Assert
        var failedJob = await context.TtsJobs.FirstAsync(j => j.Id == job.Id);
        Assert.Equal(TtsJobStatus.Failed, failedJob.Status);
        Assert.Equal("No running model available", failedJob.ErrorMessage);
        Assert.NotNull(failedJob.CompletedAt);

        // Should have raised Processing then Failed events
        Assert.Contains(receivedEvents, e => e.Status == "Processing" && e.JobId == job.Id);
        Assert.Contains(receivedEvents, e => e.Status == "Failed" && e.JobId == job.Id);
    }

    [Fact]
    public async Task ProcessNextJob_AnOlderErrorModel_DoesNotTakeTheRunningModelsJob()
    {
        var context = CreateInMemoryContext();
        var errorModel = CreateRunningModel("aaaaaaaaaaaa");
        errorModel.Name = "failed";
        errorModel.Status = ModelStatus.Error;
        context.ModelProfiles.Add(errorModel);
        await context.SaveChangesAsync();
        var model = CreateRunningModel("bbbbbbbbbbbb");
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();
        var job = CreateJob(model.Id);
        context.TtsJobs.Add(job);
        await context.SaveChangesAsync();

        // The exec is refused, so the job ends right after the call this test is about.
        var exec = new Mock<IExecOperations>();
        exec.Setup(e => e.ExecCreateContainerAsync(
                It.IsAny<string>(), It.IsAny<ContainerExecCreateParameters>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("exec refused by the test"));
        var docker = new Mock<IDockerClient>();
        docker.Setup(d => d.Exec).Returns(exec.Object);
        var eventBus = new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        var failed = NewSignal();
        eventBus.OnTtsJobStatus += evt =>
        {
            if (evt.Status == "Failed" && evt.JobId == job.Id) failed.TrySetResult();
        };

        await RunUntilAsync(CreateProcessor(context, eventBus, docker.Object), failed.Task, $"job {job.Id} to end");

        exec.Verify(e => e.ExecCreateContainerAsync(
            "bbbbbbbbbbbb", It.IsAny<ContainerExecCreateParameters>(), It.IsAny<CancellationToken>()), Times.Once);
        exec.VerifyNoOtherCalls();
        Assert.Equal("exec refused by the test", (await context.TtsJobs.SingleAsync(j => j.Id == job.Id)).ErrorMessage);
    }

    [Fact]
    public async Task ProcessNextJob_PicksOldestQueuedJob()
    {
        // Arrange
        var context = CreateInMemoryContext();
        var model = new ModelProfile
        {
            Name = "stopped-model",
            CheckpointPath = @"D:\models\test",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            Status = ModelStatus.Stopped // No running model, so both will fail — but we can check which fails first
        };
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        // Older job (should be picked first)
        var olderJob = CreateJob(model.Id, TtsJobStatus.Queued, "older.wav",
            DateTimeOffset.UtcNow.AddMinutes(-10));
        // Newer job
        var newerJob = CreateJob(model.Id, TtsJobStatus.Queued, "newer.wav",
            DateTimeOffset.UtcNow);

        context.TtsJobs.AddRange(olderJob, newerJob);
        await context.SaveChangesAsync();

        var eventBus = new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        var processingJobIds = new List<int>();
        var picked = NewSignal();
        eventBus.OnTtsJobStatus += evt =>
        {
            if (evt.Status == "Processing")
            {
                processingJobIds.Add(evt.JobId);
                picked.TrySetResult();
            }
        };

        var processor = CreateProcessor(context, eventBus);

        // Act — run until the first job is picked up
        await RunUntilAsync(processor, picked.Task, "the first job to be picked up");

        // Assert — older job should have been picked first
        Assert.NotEmpty(processingJobIds);
        Assert.Equal(olderJob.Id, processingJobIds[0]);
    }

    [Fact]
    public async Task ProcessNextJob_MarksJobAsProcessing()
    {
        // Arrange
        var context = CreateInMemoryContext();
        var model = new ModelProfile
        {
            Name = "stopped-model",
            CheckpointPath = @"D:\models\test",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            Status = ModelStatus.Stopped
        };
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        var job = CreateJob(model.Id, TtsJobStatus.Queued);
        context.TtsJobs.Add(job);
        await context.SaveChangesAsync();

        var eventBus = new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        var receivedEvents = new List<TtsJobStatusEvent>();
        var picked = NewSignal();
        eventBus.OnTtsJobStatus += evt =>
        {
            receivedEvents.Add(evt);
            if (evt.Status == "Processing" && evt.JobId == job.Id) picked.TrySetResult();
        };

        var processor = CreateProcessor(context, eventBus);

        // Act
        await RunUntilAsync(processor, picked.Task, $"job {job.Id} to be picked up");

        // Assert — the first event should be "Processing"
        Assert.Contains(receivedEvents, e => e.Status == "Processing" && e.JobId == job.Id);
    }

    // -------------------------------------------------------------------
    // CancelJobAsync tests
    // -------------------------------------------------------------------

    [Fact]
    public async Task CancelJobAsync_MarksJobAsFailed()
    {
        // Arrange
        var context = CreateInMemoryContext();
        var model = CreateRunningModel();
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        var job = CreateJob(model.Id, TtsJobStatus.Processing);
        job.StartedAt = DateTimeOffset.UtcNow;
        context.TtsJobs.Add(job);
        await context.SaveChangesAsync();

        var eventBus = new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        TtsJobStatusEvent? receivedEvent = null;
        eventBus.OnTtsJobStatus += evt => receivedEvent = evt;

        var processor = CreateProcessor(context, eventBus);

        // Act
        await processor.CancelJobAsync(job.Id);

        // Assert
        var canceled = await context.TtsJobs.FirstAsync(j => j.Id == job.Id);
        Assert.Equal(TtsJobStatus.Failed, canceled.Status);
        Assert.Equal("Canceled by user", canceled.ErrorMessage);
        Assert.NotNull(canceled.CompletedAt);

        Assert.NotNull(receivedEvent);
        Assert.Equal(job.Id, receivedEvent.JobId);
        Assert.Equal("Failed", receivedEvent.Status);
        Assert.Equal("Canceled by user", receivedEvent.ErrorMessage);
    }

    [Fact]
    public async Task CancelJobAsync_CleansUpPartialOutputFile()
    {
        // Arrange
        var context = CreateInMemoryContext();
        var model = CreateRunningModel();
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        var outputFileName = "partial-output.wav";
        var job = CreateJob(model.Id, TtsJobStatus.Processing, outputFileName);
        job.StartedAt = DateTimeOffset.UtcNow;
        context.TtsJobs.Add(job);
        await context.SaveChangesAsync();

        // Create a partial output file
        var filePath = Path.Combine(_outputPath, outputFileName);
        await File.WriteAllBytesAsync(filePath, new byte[500]);
        Assert.True(File.Exists(filePath));

        var processor = CreateProcessor(context);

        // Act
        await processor.CancelJobAsync(job.Id);

        // Assert — partial file should be deleted
        Assert.False(File.Exists(filePath));

        var canceled = await context.TtsJobs.FirstAsync(j => j.Id == job.Id);
        Assert.Equal(TtsJobStatus.Failed, canceled.Status);
    }

    [Fact]
    public async Task CancelJobAsync_DoesNothingForMissingJob()
    {
        // Arrange
        var context = CreateInMemoryContext();
        var processor = CreateProcessor(context);

        // Act — should not throw
        await processor.CancelJobAsync(9999);

        // Assert — no jobs exist, nothing happened
        Assert.False(await context.TtsJobs.AnyAsync());
    }

    [Fact]
    public async Task CancelJobAsync_DoesNotThrowWhenOutputFileDoesNotExist()
    {
        // Arrange
        var context = CreateInMemoryContext();
        var model = CreateRunningModel();
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        var job = CreateJob(model.Id, TtsJobStatus.Processing, "nonexistent-file.wav");
        job.StartedAt = DateTimeOffset.UtcNow;
        context.TtsJobs.Add(job);
        await context.SaveChangesAsync();

        var processor = CreateProcessor(context);

        // Act — should not throw even though file doesn't exist
        await processor.CancelJobAsync(job.Id);

        // Assert
        var canceled = await context.TtsJobs.FirstAsync(j => j.Id == job.Id);
        Assert.Equal(TtsJobStatus.Failed, canceled.Status);
        Assert.Equal("Canceled by user", canceled.ErrorMessage);
    }

    // -------------------------------------------------------------------
    // FailJob tests (via CancelJobAsync which calls same status-setting pattern)
    // -------------------------------------------------------------------

    [Fact]
    public async Task FailJob_SetsStatusAndError()
    {
        // FailJob is private, so we test via ProcessNextJob with no running model,
        // which triggers FailJob("No running model available")
        var context = CreateInMemoryContext();
        var model = new ModelProfile
        {
            Name = "stopped",
            CheckpointPath = @"D:\models\test",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            Status = ModelStatus.Stopped
        };
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        var job = CreateJob(model.Id, TtsJobStatus.Queued);
        context.TtsJobs.Add(job);
        await context.SaveChangesAsync();

        var eventBus = new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        var failedEvents = new List<TtsJobStatusEvent>();
        var failed = NewSignal();
        eventBus.OnTtsJobStatus += evt =>
        {
            if (evt.Status == "Failed")
            {
                failedEvents.Add(evt);
                if (evt.JobId == job.Id) failed.TrySetResult();
            }
        };

        var processor = CreateProcessor(context, eventBus);

        // Act
        await RunUntilAsync(processor, failed.Task, $"job {job.Id} to fail");

        // Assert
        var failedJob = await context.TtsJobs.FirstAsync(j => j.Id == job.Id);
        Assert.Equal(TtsJobStatus.Failed, failedJob.Status);
        Assert.NotNull(failedJob.ErrorMessage);
        Assert.Contains("No running model", failedJob.ErrorMessage);
        Assert.NotNull(failedJob.CompletedAt);

        Assert.Single(failedEvents);
        Assert.Equal("No running model available", failedEvents[0].ErrorMessage);
    }

    // -------------------------------------------------------------------
    // PromoteToGenerationLog tests (via recovery path)
    // -------------------------------------------------------------------

    [Fact]
    public async Task PromoteToGenerationLog_CreatesLogAndRemovesJob()
    {
        // PromoteToGenerationLog is private, so we test via recovery
        // where an output file > 1000 bytes exists for a Processing job
        var context = CreateInMemoryContext();
        var model = CreateRunningModel();
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        var job = CreateJob(model.Id, TtsJobStatus.Processing, "promote-test.wav");
        job.StartedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
        job.UserId = "user-123";
        job.ReferenceVoiceId = null;
        job.ReferenceId = "ref-abc";
        context.TtsJobs.Add(job);
        await context.SaveChangesAsync();
        var originalJobId = job.Id;
        var originalCreatedAt = job.CreatedAt;

        // Create a valid-sized output file
        var filePath = Path.Combine(_outputPath, "promote-test.wav");
        await File.WriteAllBytesAsync(filePath, new byte[5000]);

        var eventBus = new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        TtsJobStatusEvent? statusEvent = null;
        TtsNotificationEvent? notificationEvent = null;
        var promoted = NewSignal();
        eventBus.OnTtsJobStatus += evt => statusEvent = evt;
        eventBus.OnTtsNotification += evt =>
        {
            notificationEvent = evt;
            promoted.TrySetResult();
        };

        var processor = CreateProcessor(context, eventBus);

        // Act
        await RunUntilAsync(processor, promoted.Task, "the completion notification");

        // Assert — TtsJob removed
        Assert.False(await context.TtsJobs.AnyAsync(j => j.Id == originalJobId));

        // GenerationLog created with correct fields
        var log = await context.GenerationLogs.FirstOrDefaultAsync();
        Assert.NotNull(log);
        Assert.Equal(model.Id, log.ModelProfileId);
        Assert.Equal(job.UserId, log.UserId);
        Assert.Equal(job.InputText, log.InputText);
        Assert.Equal("promote-test.wav", log.OutputFileName);
        Assert.Equal("wav", log.Format);
        Assert.Equal(originalCreatedAt, log.CreatedAt);

        // Events
        Assert.NotNull(statusEvent);
        Assert.Equal(originalJobId, statusEvent.JobId);
        Assert.Equal("Completed", statusEvent.Status);
        Assert.Null(statusEvent.ErrorMessage);

        Assert.NotNull(notificationEvent);
        Assert.True(notificationEvent.Success);
        Assert.Equal("promote-test.wav", notificationEvent.OutputFileName);
        Assert.Equal("user-123", notificationEvent.UserId);
    }

    [Fact]
    public async Task PromoteToGenerationLog_SavesBeforeItAnnounces()
    {
        // A page that hears of the finished job reads the database at once.
        var context = CreateInMemoryContext();
        var model = CreateRunningModel();
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();
        context.TtsJobs.Add(CreateJob(model.Id, TtsJobStatus.Processing, "saved-first.wav"));
        await context.SaveChangesAsync();
        await File.WriteAllBytesAsync(Path.Combine(_outputPath, "saved-first.wav"), new byte[5000]);

        var eventBus = new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        var unsavedAt = new List<string>();
        var promoted = NewSignal();
        eventBus.OnTtsJobStatus += evt =>
        {
            if (context.ChangeTracker.HasChanges()) unsavedAt.Add(evt.Status);
        };
        eventBus.OnTtsNotification += _ =>
        {
            if (context.ChangeTracker.HasChanges()) unsavedAt.Add("notification");
            promoted.TrySetResult();
        };

        await RunUntilAsync(CreateProcessor(context, eventBus), promoted.Task, "the completion notification");

        Assert.Empty(unsavedAt);
        Assert.Single(context.GenerationLogs);
    }

    [Fact]
    public async Task PromoteToGenerationLog_TruncatesLongInputTextInNotification()
    {
        // Arrange
        var context = CreateInMemoryContext();
        var model = CreateRunningModel();
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        var longText = new string('A', 100); // > 50 chars
        var job = new TtsJob
        {
            ModelProfileId = model.Id,
            InputText = longText,
            Format = "wav",
            OutputFileName = "long-text.wav",
            Status = TtsJobStatus.Processing,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        context.TtsJobs.Add(job);
        await context.SaveChangesAsync();

        var filePath = Path.Combine(_outputPath, "long-text.wav");
        await File.WriteAllBytesAsync(filePath, new byte[2000]);

        var eventBus = new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        TtsNotificationEvent? notification = null;
        var promoted = NewSignal();
        eventBus.OnTtsNotification += evt =>
        {
            notification = evt;
            promoted.TrySetResult();
        };

        var processor = CreateProcessor(context, eventBus);

        // Act
        await RunUntilAsync(processor, promoted.Task, "the completion notification");

        // Assert — notification text should be truncated to 50 chars + "..."
        Assert.NotNull(notification);
        Assert.Equal(53, notification.Text.Length); // 50 + "..."
        Assert.EndsWith("...", notification.Text);
    }

    // -------------------------------------------------------------------
    // Multiple interrupted jobs recovery
    // -------------------------------------------------------------------

    [Fact]
    public async Task RecoverInterruptedJobs_HandlesMultipleJobs()
    {
        // Arrange — model with no ContainerId so IsCurlRunningAsync is skipped
        // and Stopped so ProcessNextJobAsync will fail re-queued jobs
        var context = CreateInMemoryContext();
        var model = new ModelProfile
        {
            Name = "no-container-model",
            CheckpointPath = @"D:\models\test",
            ImageTag = "fishaudio/fish-speech:server-cuda",
            HostPort = 9001,
            ContainerId = null,
            Status = ModelStatus.Stopped
        };
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        // Job 1: has a valid output file — should be promoted
        var completedJob = CreateJob(model.Id, TtsJobStatus.Processing, "multi-completed.wav");
        completedJob.StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5);

        // Job 2: no output file — should be re-queued (then failed by process loop)
        var stuckJob = CreateJob(model.Id, TtsJobStatus.Processing, "multi-stuck.wav");
        stuckJob.StartedAt = DateTimeOffset.UtcNow.AddMinutes(-3);

        context.TtsJobs.AddRange(completedJob, stuckJob);
        await context.SaveChangesAsync();

        var completedFilePath = Path.Combine(_outputPath, "multi-completed.wav");
        await File.WriteAllBytesAsync(completedFilePath, new byte[3000]);

        var eventBus = new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        var stuckFailed = NewSignal();
        eventBus.OnTtsJobStatus += evt =>
        {
            if (evt.Status == "Failed" && evt.JobId == stuckJob.Id) stuckFailed.TrySetResult();
        };

        var processor = CreateProcessor(context, eventBus);

        // Act
        await RunUntilAsync(processor, stuckFailed.Task, $"stuck job {stuckJob.Id} to fail");

        // Assert
        // Completed job should be promoted (removed from TtsJobs, added to GenerationLogs)
        Assert.False(await context.TtsJobs.AnyAsync(j => j.Id == completedJob.Id));
        Assert.True(await context.GenerationLogs.AnyAsync(g => g.OutputFileName == "multi-completed.wav"));

        // Stuck job was re-queued, then picked up by process loop and failed
        // (no running model). The key assertion: it was NOT promoted.
        Assert.False(await context.GenerationLogs.AnyAsync(g => g.OutputFileName == "multi-stuck.wav"));
        var stuckFinal = await context.TtsJobs.FirstAsync(j => j.Id == stuckJob.Id);
        Assert.Equal(TtsJobStatus.Failed, stuckFinal.Status);
        Assert.Contains("No running model", stuckFinal.ErrorMessage!);
    }

    // -------------------------------------------------------------------
    // Edge case: CancelJobAsync on a Queued job
    // -------------------------------------------------------------------

    [Fact]
    public async Task CancelJobAsync_WorksOnQueuedJob()
    {
        // Arrange
        var context = CreateInMemoryContext();
        var model = CreateRunningModel();
        context.ModelProfiles.Add(model);
        await context.SaveChangesAsync();

        var job = CreateJob(model.Id, TtsJobStatus.Queued);
        context.TtsJobs.Add(job);
        await context.SaveChangesAsync();

        var eventBus = new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance);
        TtsJobStatusEvent? receivedEvent = null;
        eventBus.OnTtsJobStatus += evt => receivedEvent = evt;

        var processor = CreateProcessor(context, eventBus);

        // Act
        await processor.CancelJobAsync(job.Id);

        // Assert — even queued jobs can be canceled
        var canceled = await context.TtsJobs.FirstAsync(j => j.Id == job.Id);
        Assert.Equal(TtsJobStatus.Failed, canceled.Status);
        Assert.Equal("Canceled by user", canceled.ErrorMessage);
        Assert.NotNull(canceled.CompletedAt);
        Assert.NotNull(receivedEvent);
    }

    // -------------------------------------------------------------------
    // Canceling a job while the processor works on it
    // -------------------------------------------------------------------

    /// <summary>
    /// A container whose commands do nothing. <paramref name="at"/> is told of each step ("curl started",
    /// "curl inspected"), so a test decides what happens at which point, and nothing depends on time.
    /// </summary>
    private static IDockerClient ContainerWith(Func<string, Task> at, bool findsCurl = false)
    {
        var exec = new Mock<IExecOperations>();
        exec.Setup(e => e.ExecCreateContainerAsync(
                It.IsAny<string>(), It.IsAny<ContainerExecCreateParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, ContainerExecCreateParameters p, CancellationToken _) =>
                new ContainerExecCreateResponse { ID = p.Cmd[0] });
        exec.Setup(e => e.StartAndAttachContainerExecAsync(It.IsAny<string>(), false, It.IsAny<CancellationToken>()))
            .Returns(async (string command, bool _, CancellationToken _) =>
            {
                await at($"{command} started");
                return new MultiplexedStream(new MemoryStream(), multiplexed: false);
            });
        exec.Setup(e => e.InspectContainerExecAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string command, CancellationToken _) =>
            {
                await at($"{command} inspected");
                return new ContainerExecInspectResponse
                {
                    Running = false,
                    ExitCode = command == "pgrep" ? (findsCurl ? 0 : 1) : 143
                };
            });
        var docker = new Mock<IDockerClient>();
        docker.Setup(d => d.Exec).Returns(exec.Object);
        return docker.Object;
    }

    /// <summary>Reports the message with which the processor starts to finish a job.</summary>
    private sealed class OutputFoundLogger(Action outputFound) : ILogger<TtsJobProcessor>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains("output file found")) outputFound();
        }
    }

    /// <summary>A processor that gets a database context of its own in each scope, as in the app.</summary>
    private TtsJobProcessor CreateProcessor(
        DbContextOptions<AppDbContext> database, IDockerClient docker, ILogger<TtsJobProcessor>? logger = null)
    {
        var scopes = new Mock<IServiceScopeFactory>();
        scopes.Setup(f => f.CreateScope())
            .Returns(() => CreateScopeFactory(new AppDbContext(database)).CreateScope());
        return new TtsJobProcessor(
            scopes.Object, docker, new OrchestratorEventBus(NullLogger<OrchestratorEventBus>.Instance),
            logger ?? NullLogger<TtsJobProcessor>.Instance, CreateConfig(), new TtsJobSignal());
    }

    private static DbContextOptionsBuilder<AppDbContext> NewDatabase() =>
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString());

    /// <summary>Saves a job, and writes its output file when a size is given.</summary>
    private async Task<TtsJob> AddJobAsync(
        DbContextOptions<AppDbContext> database, TtsJobStatus status, int outputBytes = 0)
    {
        await using var db = new AppDbContext(database);
        var model = CreateRunningModel();
        db.ModelProfiles.Add(model);
        await db.SaveChangesAsync();
        var job = CreateJob(model.Id, status);
        db.TtsJobs.Add(job);
        await db.SaveChangesAsync();
        if (outputBytes > 0)
            await File.WriteAllBytesAsync(OutputFile(job), new byte[outputBytes]);
        return job;
    }

    private string OutputFile(TtsJob job) => Path.Combine(_outputPath, job.OutputFileName);

    /// <summary>
    /// Cancels a job at one step of the processor's work and lets the processor finish that work.
    /// The job must then still be recorded as canceled, and nothing may be in the history.
    /// With <paramref name="findsCurl"/>, recovery finds the request still running, and it writes its file then.
    /// </summary>
    private async Task AssertCancelIsKeptAsync(string cancelAt, TtsJobStatus status, int outputBytes = 0,
        int bytesWrittenAfterCancel = 0, bool findsCurl = false, bool thenThrow = false)
    {
        var database = NewDatabase().Options;
        var job = await AddJobAsync(database, status, outputBytes);
        var canceled = NewSignal();
        TtsJobProcessor processor = null!;
        async Task At(string step)
        {
            if (findsCurl && step == "pgrep inspected")
                await File.WriteAllBytesAsync(OutputFile(job), new byte[5000]);
            if (step != cancelAt || canceled.Task.IsCompleted) return;
            await processor.CancelJobAsync(job.Id);
            if (bytesWrittenAfterCancel > 0)
                await File.WriteAllBytesAsync(OutputFile(job), new byte[bytesWrittenAfterCancel]);
            canceled.TrySetResult();
            if (thenThrow) throw new InvalidOperationException("Docker closed the connection");
        }
        processor = CreateProcessor(database, ContainerWith(At, findsCurl),
            new OutputFoundLogger(() => At("output found").GetAwaiter().GetResult()));

        await RunUntilAsync(processor, canceled.Task, $"the cancel at '{cancelAt}'");

        await using var db = new AppDbContext(database);
        Assert.Empty(db.GenerationLogs);
        var kept = await db.TtsJobs.SingleAsync();
        Assert.Equal(TtsJobStatus.Failed, kept.Status);
        Assert.Equal("Canceled by user", kept.ErrorMessage);
    }

    [Fact]
    public async Task CancelJobAsync_SavesTheCancel_BeforeItStopsTheRequestAndDeletesTheFile()
    {
        var database = NewDatabase().Options;
        var job = await AddJobAsync(database, TtsJobStatus.Processing, outputBytes: 5000);
        (TtsJobStatus Status, bool FileExists)? atStop = null;
        var processor = CreateProcessor(database, ContainerWith(async step =>
        {
            if (step != "pkill started") return;
            await using var db = new AppDbContext(database);
            atStop = ((await db.TtsJobs.SingleAsync()).Status, File.Exists(OutputFile(job)));
        }));

        await processor.CancelJobAsync(job.Id);

        Assert.Equal((TtsJobStatus.Failed, true), atStop);
        Assert.False(File.Exists(OutputFile(job)));
    }

    [Fact]
    public Task Cancel_WhenTheRequestHasEnded_IsNotReplacedByAnExecError() =>
        AssertCancelIsKeptAsync("curl inspected", TtsJobStatus.Queued);

    [Fact]
    public Task Cancel_WhenAPartialFileIsLeft_IsNotReplacedByAHistoryEntry() =>
        AssertCancelIsKeptAsync("curl inspected", TtsJobStatus.Queued, bytesWrittenAfterCancel: 5000);

    [Fact]
    public Task Cancel_JustBeforeTheJobIsFinished_IsKept() =>
        AssertCancelIsKeptAsync("output found", TtsJobStatus.Queued, outputBytes: 5000);

    [Fact]
    public Task Cancel_WhenDockerThrows_IsNotReplacedByTheException() =>
        AssertCancelIsKeptAsync("curl started", TtsJobStatus.Queued, thenThrow: true);

    [Fact]
    public Task Cancel_DuringRecovery_JustBeforeTheJobIsFinished_IsKept() =>
        AssertCancelIsKeptAsync("output found", TtsJobStatus.Processing, findsCurl: true);

    [Fact]
    public Task Cancel_DuringRecovery_DoesNotQueueTheJobAgain() =>
        AssertCancelIsKeptAsync("pgrep started", TtsJobStatus.Processing);

    [Fact]
    public async Task Cancel_BeforeTheRequestStarts_LeavesNoFileBehind()
    {
        var database = NewDatabase().Options;
        var job = await AddJobAsync(database, TtsJobStatus.Queued);
        var inspected = NewSignal();
        TtsJobProcessor processor = null!;
        processor = CreateProcessor(database, ContainerWith(async step =>
        {
            if (step == "curl started")
            {
                // The cancel finds no curl to stop. Curl then starts all the same, and writes its file.
                await processor.CancelJobAsync(job.Id);
                await File.WriteAllBytesAsync(OutputFile(job), new byte[5000]);
            }
            if (step == "curl inspected") inspected.TrySetResult();
        }));

        await RunUntilAsync(processor, inspected.Task, "the first look at the request");

        Assert.False(File.Exists(OutputFile(job)), "The file of a canceled job must not stay.");
        await using var db = new AppDbContext(database);
        Assert.Equal("Canceled by user", (await db.TtsJobs.SingleAsync()).ErrorMessage);
        Assert.Empty(db.GenerationLogs);
    }

    [Fact]
    public async Task Cancel_WhileTheJobIsBeingFinished_LeavesItsAudioAndHistory()
    {
        // The cancel starts when the finished job is about to be saved.
        TtsJobProcessor processor = null!;
        Task? cancel = null;
        TtsJob job = null!;
        var started = NewSignal();
        var beforeSave = new BeforeHistoryIsSaved(() =>
        {
            cancel = processor.CancelJobAsync(job.Id);
            started.TrySetResult();
        });
        var database = NewDatabase().AddInterceptors(beforeSave).Options;
        job = await AddJobAsync(database, TtsJobStatus.Processing, outputBytes: 5000);
        processor = CreateProcessor(database, ContainerWith(_ => Task.CompletedTask));

        await RunUntilAsync(processor, started.Task, "the cancel during the save");
        await cancel!.WaitAsync(HangGuard);

        await using var db = new AppDbContext(database);
        Assert.Equal(job.OutputFileName, (await db.GenerationLogs.SingleAsync()).OutputFileName);
        Assert.Empty(db.TtsJobs);
        Assert.True(File.Exists(OutputFile(job)), "The finished audio must stay.");
    }

    private sealed class BeforeHistoryIsSaved(Action action) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<GenerationLog>().Any(e => e.State == EntityState.Added))
                action();
            return ValueTask.FromResult(result);
        }
    }
}
