using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using oao.Web.Services;

namespace oao.Tests;

/// <summary>Docker and the model files as a test sets them. No program runs, and nothing is downloaded.</summary>
internal sealed class FakeSetupDownloadService()
    : SetupDownloadService(NullLogger<SetupDownloadService>.Instance)
{
    private readonly object _lock = new();
    private readonly HashSet<string> _presentImages = [];
    private readonly List<string> _lookedUpImages = [];
    private readonly List<string> _pulledImages = [];
    private readonly List<string> _pullOutput = [];
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _pullStarts = new();
    private string? _pullingImage;
    private Action? _onOutput;
    private bool _pullCompleted;
    private string? _pullError;

    /// <summary>What the Docker check reports, or null when Docker answers.</summary>
    public string? DockerError { get; init; }

    public string[] LookedUpImages{ get { lock (_lock) return [.. _lookedUpImages]; } }
    public string[] PulledImages { get { lock (_lock) return [.. _pulledImages]; } }

    public override bool IsDockerPulling { get { lock (_lock) return _pullingImage is not null; } }
    public override bool DockerPullCompleted { get { lock (_lock) return _pullCompleted; } }
    public override string? DockerPullError { get { lock (_lock) return _pullError; } }

    public void AddImage(string imageTag)
    {
        lock (_lock) _presentImages.Add(imageTag);
    }

    /// <summary>Completes when the download of <paramref name="imageTag"/> starts.</summary>
    public Task WhenPullStarts(string imageTag) => PullStart(imageTag).Task;

    private TaskCompletionSource PullStart(string imageTag) =>
        _pullStarts.GetOrAdd(imageTag, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    public void AddPullOutput(string line)
    {
        Action? onOutput;
        lock (_lock)
        {
            _pullOutput.Add(line);
            onOutput = _onOutput;
        }
        onOutput?.Invoke();
    }

    public override List<string> GetDockerPullOutput()
    {
        lock (_lock) return [.. _pullOutput];
    }

    /// <summary>Ends the download that is running, with an error or, without one, with the image present.</summary>
    public void FinishPull(string? error = null)
    {
        Action? onOutput;
        lock (_lock)
        {
            if (error is null)
                _presentImages.Add(_pullingImage!);
            _pullCompleted = error is null;
            _pullError = error;
            _pullingImage = null;
            onOutput = _onOutput;
        }
        onOutput?.Invoke();
    }

    public override Task<(bool available, string? error)> CheckDockerAsync() =>
        Task.FromResult((DockerError is null, DockerError));

    public override Task<bool> IsDockerImagePresentAsync(string imageTag)
    {
        lock (_lock)
        {
            _lookedUpImages.Add(imageTag);
            return Task.FromResult(_presentImages.Contains(imageTag));
        }
    }

    public override void StartDockerPull(string imageTag, Action? onOutput = null)
    {
        lock (_lock)
        {
            if (_pullingImage is not null) return;
            ValidateImageTag(imageTag);
            _pulledImages.Add(imageTag);
            _pullingImage = imageTag;
            _pullCompleted = false;
            _pullError = null;
            _pullOutput.Clear();
            _onOutput = onOutput;
        }
        PullStart(imageTag).TrySetResult();
    }

    public override bool IsModelPresent(string checkpointsDir) => true;

    public override Task<ModelValidationResult> ValidateModelAsync(string checkpointsDir) =>
        Task.FromResult(new ModelValidationResult(true, "All model files verified."));
}
