namespace oao.Web;

public static class PlatformDefaults
{
    public static string DataRoot =>
        OperatingSystem.IsWindows() ? @"C:\ProgramData\oao" : "/var/lib/oao";

    public static string DbFileName => "oao.db";

    public static string DbPath =>
        Path.Combine(DataRoot, DbFileName);

    public static string DockerEndpoint =>
        OperatingSystem.IsWindows()
            ? "npipe://./pipe/docker_engine"
            : "unix:///var/run/docker.sock";

    public static string GitInstallHint =>
        OperatingSystem.IsWindows()
            ? "Git is not installed. Install it from PowerShell:\nwinget install Git.Git\nThen click Retry."
            : "Git is not installed. Install it with your package manager:\n  Debian/Ubuntu: sudo apt install git\n  RHEL/Fedora: sudo dnf install git\n  Alpine: sudo apk add git\nThen click Retry.";

    public static string GitLfsInstallHint =>
        OperatingSystem.IsWindows()
            ? "Git LFS is not installed. Run the following in PowerShell:\ngit lfs install\nThen click Retry."
            : "Git LFS is not installed. Install it with your package manager:\n  Debian/Ubuntu: sudo apt install git-lfs && git lfs install\n  RHEL/Fedora: sudo dnf install git-lfs && git lfs install\n  Alpine: sudo apk add git-lfs && git lfs install\nThen click Retry.";

    public static string DockerInstallHint =>
        OperatingSystem.IsWindows()
            ? "Docker is not installed or not in PATH. Install Docker Desktop from docker.com and ensure it is running."
            : "Docker is not installed or not in PATH. Install Docker Engine (https://docs.docker.com/engine/install/) and start its service.";

    public static string DockerNotRespondingHint =>
        OperatingSystem.IsWindows()
            ? "Docker is not responding. Ensure Docker Desktop is installed and running."
            : "Docker is not responding. Ensure its service is running and the user that runs this app is in the docker group.";

    /// <summary>The Fish Speech image the app is built for.</summary>
    public const string DefaultImageTag = "fishaudio/fish-speech:server-cuda-v3.0.0-beta"; // docker-keep: fishaudio/fish-speech:server-cuda-v3.0.0-beta

    /// <summary>The Fish Speech image for models that run on the CPU.</summary>
    public const string DefaultCpuImageTag = "fishaudio/fish-speech:server-cpu-v3.0.0-beta"; // docker-keep: fishaudio/fish-speech:server-cpu-v3.0.0-beta

    /// <summary>
    /// Returns the config value if non-empty, otherwise returns the platform default.
    /// Use this instead of ?? when reading from IConfiguration, since empty strings
    /// are returned as "" (not null) and won't trigger the null-coalescing operator.
    /// </summary>
    public static string ConfigValueOrDefault(string? configValue, string defaultValue) =>
        string.IsNullOrWhiteSpace(configValue) ? defaultValue : configValue;
}
