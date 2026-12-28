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
    private string? _pullingImage;
    private Action? _onOutput;
    private bool _pullCompleted;
    private string? _pullError;

    public string[] LookedUpImages { get { lock (_lock) return [.. _lookedUpImages]; } }
    public string[] PulledImages { get { lock (_lock) return [.. _pulledImages]; } }

    public override bool IsDockerPulling { get { lock (_lock) return _pullingImage is not null; } }
    public override bool DockerPullCompleted { get { lock (_lock) return _pullCompleted; } }
    public override string? DockerPullError { get { lock (_lock) return _pullError; } }

    public void AddImage(string imageTag)
    {
        lock (_lock) _presentImages.Add(imageTag);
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
        Task.FromResult<(bool, string?)>((true, null));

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
            _pulledImages.Add(imageTag);
            _pullingImage = imageTag;
            _pullCompleted = false;
            _pullError = null;
            _onOutput = onOutput;
        }
    }

    public override bool IsModelPresent(string checkpointsDir) => true;

    public override Task<ModelValidationResult> ValidateModelAsync(string checkpointsDir) =>
        Task.FromResult(new ModelValidationResult(true, "All model files verified."));
}
