using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace oao.Web.Services;

/// <summary>
/// Manages pre-flight checks and background downloads for the setup wizard.
/// Registered as a singleton to persist download state across requests.
/// </summary>
public partial class SetupDownloadService
{
    private readonly ILogger<SetupDownloadService> _logger;
    private Process? _modelDownloadProcess;
    private volatile bool _dockerPulling;
    private readonly List<string> _modelDownloadOutput = new();
    private readonly List<string> _dockerPullOutput = new();
    private readonly object _lock = new();
    private readonly SemaphoreSlim _ensureImageGate = new(1, 1);
    private static readonly TimeSpan DockerPullPollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan LastLinesWait = TimeSpan.FromSeconds(10);

    public bool IsModelDownloading => _modelDownloadProcess is not null;
    public virtual bool IsDockerPulling => _dockerPulling;
    public bool ModelDownloadCompleted { get; private set; }
    public virtual bool DockerPullCompleted { get; private set; }
    public string? ModelDownloadError { get; private set; }
    public virtual string? DockerPullError { get; private set; }
    public bool HasActiveDownloads => IsModelDownloading || IsDockerPulling;

    // Docker images: [registry/]name[:tag][@digest] — alphanumeric, dots, hyphens, underscores, slashes, colons, @
    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9._/:@-]*$")]
    private static partial Regex ValidImageTagRegex();

    // Characters that could enable shell injection when interpolated into process arguments
    [GeneratedRegex(@"[`$|;&<>!""'\x00]")]
    private static partial Regex UnsafePathCharsRegex();

    public SetupDownloadService(ILogger<SetupDownloadService> logger)
    {
        _logger = logger;
    }

    internal static void ValidateImageTag(string imageTag)
    {
        if (string.IsNullOrWhiteSpace(imageTag) || !ValidImageTagRegex().IsMatch(imageTag))
            throw new ArgumentException($"Invalid Docker image tag format: {imageTag}");
    }

    internal static void ValidatePath(string path, string paramName)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException($"{paramName} cannot be empty.");
        if (UnsafePathCharsRegex().IsMatch(path))
            throw new ArgumentException($"{paramName} contains unsafe characters: {path}");
    }

    // --- Pre-checks ---

    public async Task<(bool available, string? error)> CheckGitAsync()
    {
        try
        {
            var (exitCode, _) = await RunCommandAsync("git", "--version");
            if (exitCode != 0)
                return (false, PlatformDefaults.GitInstallHint);
            return (true, null);
        }
        catch
        {
            return (false, PlatformDefaults.GitInstallHint);
        }
    }

    public async Task<(bool available, string? error)> CheckGitLfsAsync()
    {
        try
        {
            var (exitCode, _) = await RunCommandAsync("git", "lfs", "version");
            if (exitCode != 0)
                return (false, PlatformDefaults.GitLfsInstallHint);
            return (true, null);
        }
        catch
        {
            return (false, PlatformDefaults.GitLfsInstallHint);
        }
    }

    public virtual async Task<(bool available, string? error)> CheckDockerAsync()
    {
        try
        {
            var (exitCode, _) = await RunCommandAsync("docker", "version", "--format", "{{.Server.Version}}");
            if (exitCode != 0)
                return (false, PlatformDefaults.DockerNotRespondingHint);
            return (true, null);
        }
        catch
        {
            return (false, PlatformDefaults.DockerInstallHint);
        }
    }

    public virtual async Task<bool> IsDockerImagePresentAsync(string imageTag)
    {
        try
        {
            ValidateImageTag(imageTag);
            // Finds the same image as a new container would, by tag, digest or ID
            var (exitCode, output) = await RunCommandAsync(
                "docker", "image", "inspect", "--format", "{{.Id}}", imageTag);
            return exitCode == 0 && !string.IsNullOrWhiteSpace(output);
        }
        catch
        {
            return false;
        }
    }

    public virtual bool IsModelPresent(string checkpointsDir)
    {
        var s2ProPath = Path.Combine(checkpointsDir, "s2-pro");
        return Directory.Exists(s2ProPath) && Directory.GetFiles(s2ProPath).Length > 0;
    }

    /// <summary>
    /// Validates local s2-pro model files against the HuggingFace repository.
    /// Returns a result indicating whether all files are present and the correct size.
    /// </summary>
    public virtual async Task<ModelValidationResult> ValidateModelAsync(string checkpointsDir)
    {
        var s2ProPath = Path.Combine(checkpointsDir, "s2-pro");

        if (!Directory.Exists(s2ProPath))
            return new ModelValidationResult(false, "Model folder not found.");

        List<HuggingFaceFileEntry> remoteFiles;
        try
        {
            using var http = new HttpClient();
            http.Timeout = TimeSpan.FromSeconds(15);
            var json = await http.GetStringAsync("https://huggingface.co/api/models/fishaudio/s2-pro/tree/main");
            remoteFiles = JsonSerializer.Deserialize<List<HuggingFaceFileEntry>>(json) ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not reach HuggingFace API for model validation");
            // Fall back to basic check when offline
            return IsModelPresent(checkpointsDir)
                ? new ModelValidationResult(true, "Model folder present (offline — could not verify against HuggingFace).")
                : new ModelValidationResult(false, "Model folder not found.");
        }

        var missing = new List<string>();
        var sizeMismatch = new List<string>();

        foreach (var remote in remoteFiles.Where(f => f.Type == "file"))
        {
            var localPath = Path.Combine(s2ProPath, remote.Path);
            if (!File.Exists(localPath))
            {
                missing.Add(remote.Path);
                continue;
            }

            var localSize = new FileInfo(localPath).Length;
            if (localSize != remote.Size)
                sizeMismatch.Add($"{remote.Path} (expected {FormatBytes(remote.Size)}, found {FormatBytes(localSize)})");
        }

        if (missing.Count == 0 && sizeMismatch.Count == 0)
            return new ModelValidationResult(true, "All model files verified.");

        var problems = new List<string>();
        if (missing.Count > 0)
            problems.Add($"Missing files: {string.Join(", ", missing)}");
        if (sizeMismatch.Count > 0)
            problems.Add($"Size mismatch: {string.Join("; ", sizeMismatch)}");

        return new ModelValidationResult(false, string.Join("\n", problems));
    }

    private static string FormatBytes(long bytes)
    {
        return bytes switch
        {
            >= 1_073_741_824 => $"{bytes / 1_073_741_824.0:F2} GB",
            >= 1_048_576 => $"{bytes / 1_048_576.0:F1} MB",
            >= 1_024 => $"{bytes / 1_024.0:F0} KB",
            _ => $"{bytes} B"
        };
    }

    public record ModelValidationResult(bool IsValid, string Message);

    private record HuggingFaceFileEntry(
        [property: System.Text.Json.Serialization.JsonPropertyName("type")] string Type,
        [property: System.Text.Json.Serialization.JsonPropertyName("path")] string Path,
        [property: System.Text.Json.Serialization.JsonPropertyName("size")] long Size);

    // --- Background downloads ---

    public void StartModelDownload(string checkpointsDir, Action? onOutput = null)
    {
        if (IsModelDownloading) return;

        ValidatePath(checkpointsDir, nameof(checkpointsDir));

        ModelDownloadCompleted = false;
        ModelDownloadError = null;
        lock (_lock) { _modelDownloadOutput.Clear(); }

        var targetPath = Path.Combine(checkpointsDir, "s2-pro");

        // If the directory already exists as a git repo (partial download),
        // run "git lfs pull" to fetch missing LFS files instead of re-cloning.
        string fileName;
        string[] args;
        string? workingDir = null;

        if (Directory.Exists(Path.Combine(targetPath, ".git")))
        {
            fileName = "git";
            args = new[] { "lfs", "pull" };
            workingDir = targetPath;
        }
        else
        {
            fileName = "git";
            args = new[] { "clone", "https://huggingface.co/fishaudio/s2-pro", targetPath };
        }

        _modelDownloadProcess = StartBackgroundProcess(
            fileName, args,
            _modelDownloadOutput,
            onOutput,
            exitCode =>
            {
                if (exitCode == 0)
                    ModelDownloadCompleted = true;
                else
                    ModelDownloadError = "Model download failed. Check the output for details.";
                _modelDownloadProcess = null;
            },
            workingDir: workingDir);
    }

    public virtual void StartDockerPull(string imageTag, Action? onOutput = null)
    {
        if (IsDockerPulling) return;

        ValidateImageTag(imageTag);

        DockerPullCompleted = false;
        DockerPullError = null;
        lock (_lock) { _dockerPullOutput.Clear(); }

        // Set before the start: a download that ends at once clears it from another thread.
        _dockerPulling = true;
        try
        {
            StartBackgroundProcess(
                "docker", new[] { "pull", imageTag },
                _dockerPullOutput,
                onOutput,
                exitCode =>
                {
                    if (exitCode == 0)
                        DockerPullCompleted = true;
                    else
                        DockerPullError = "Docker image pull failed. Check the output for details.";
                    _dockerPulling = false;
                });
        }
        catch
        {
            _dockerPulling = false;
            throw;
        }
    }

    /// <summary>
    /// Downloads the image unless it is present, waiting for a download that is already running.
    /// Returns null when the image is present or was downloaded, otherwise the error to show.
    /// </summary>
    public virtual async Task<string?> EnsureDockerImageAsync(
        string imageTag, Action? onOutput, CancellationToken ct)
    {
        var (available, dockerError) = await CheckDockerAsync();
        if (!available)
            return dockerError ?? PlatformDefaults.DockerNotRespondingHint;

        // One caller at a time, so the result read at the end belongs to this caller's download.
        while (!await _ensureImageGate.WaitAsync(DockerPullPollInterval, ct))
            onOutput?.Invoke();
        try
        {
            await WaitForDockerPullAsync(onOutput, ct);
            if (await IsDockerImagePresentAsync(imageTag))
                return null;

            try
            {
                StartDockerPull(imageTag, onOutput);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not start the download of Docker image {ImageTag}", imageTag);
                return ex.Message;
            }

            await WaitForDockerPullAsync(onOutput, ct);
            return DockerPullCompleted
                ? null
                : DockerPullError ?? "Docker image pull failed. Check the output for details.";
        }
        finally
        {
            _ensureImageGate.Release();
        }
    }

    private async Task WaitForDockerPullAsync(Action? onOutput, CancellationToken ct)
    {
        while (IsDockerPulling)
        {
            onOutput?.Invoke();
            await Task.Delay(DockerPullPollInterval, ct);
        }
    }

    public List<string> GetModelDownloadOutput()
    {
        lock (_lock) { return _modelDownloadOutput.ToList(); }
    }

    public virtual List<string> GetDockerPullOutput()
    {
        lock (_lock) { return _dockerPullOutput.ToList(); }
    }

    // --- Internals ---

    internal virtual Process StartBackgroundProcess(
        string fileName, string[] args,
        List<string> outputBuffer,
        Action? onOutput,
        Action<int>? onExit,
        string? workingDir = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (workingDir is not null)
            psi.WorkingDirectory = workingDir;
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };

        // Null data marks the end of a stream.
        var outputRead = new TaskCompletionSource();
        var errorRead = new TaskCompletionSource();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) { outputRead.TrySetResult(); return; }
            lock (_lock) { outputBuffer.Add(e.Data); }
            onOutput?.Invoke();
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) { errorRead.TrySetResult(); return; }
            lock (_lock) { outputBuffer.Add(e.Data); }
            onOutput?.Invoke();
        };

        process.Exited += (_, _) =>
        {
            // The last lines can still be on their way, and they hold the reason of a failure. The program has
            // ended and its exit code decides the result, so this wait only collects them. It has a limit,
            // because a helper of git or docker may outlive the program and keep its output open.
            Task.WaitAll([outputRead.Task, errorRead.Task], LastLinesWait);

            var exitCode = process.ExitCode;
            process.Dispose();
            onExit?.Invoke(exitCode);
            onOutput?.Invoke();
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        return process;
    }

    internal virtual async Task<(int exitCode, string output)> RunCommandAsync(string fileName, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, output.Trim());
    }
}
