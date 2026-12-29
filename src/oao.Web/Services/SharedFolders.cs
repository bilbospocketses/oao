using System.Diagnostics;

namespace oao.Web.Services;

/// <summary>
/// The data folders a model container shares with this app. On Linux the container runs under an account
/// of its own, so both sides reach the folders through their group. Windows needs none of this.
/// </summary>
public static class SharedFolders
{
    private const UnixFileMode SharedWithGroup =
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.SetGroup;

    /// <summary>
    /// Creates the folder and, on Linux, opens it to its group. What cannot be done is logged, not thrown.
    /// </summary>
    public static void Prepare(string path, ILogger logger)
    {
        try
        {
            Directory.CreateDirectory(path);
            if (OperatingSystem.IsWindows())
                return;

            var mode = File.GetUnixFileMode(path);
            if ((mode & SharedWithGroup) != SharedWithGroup)
                File.SetUnixFileMode(path, mode | SharedWithGroup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex,
                "Could not prepare the folder {Path}. The model container may not be able to use it", path);
        }
    }

    /// <summary>The folder's numeric group on Linux. Null on Windows, or when it cannot be read.</summary>
    public static string? GroupId(string path)
    {
        if (OperatingSystem.IsWindows() || !Directory.Exists(path))
            return null;

        try
        {
            // -L: for a link, Docker mounts the folder it points to.
            var psi = new ProcessStartInfo("stat")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false
            };
            foreach (var arg in new[] { "-L", "-c", "%g", path }) psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi)!;
            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return process.ExitCode == 0 && output.Length > 0 ? output : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
