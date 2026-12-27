using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Text;
using Microsoft.Extensions.Logging;

namespace oao.Web.Services;

/// <summary>
/// Writes files via a unique temporary sibling in the same directory, flushes to disk,
/// preserves existing file permissions/ACLs and symlink targets, retries transient locks,
/// and falls back to an in-place write only when the folder or mount refuses temp creation or rename.
/// </summary>
internal static class AtomicFileWriter
{
    private const UnixFileMode PrivateUnixMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    // POSIX errno values surfaced in IOException.HResult on Linux/macOS
    private const int PosixEperm = 1;
    private const int PosixEacces = 13;
    private const int PosixEbusy = 16;
    private const int PosixExdev = 18;
    private const int PosixErofs = 30;

    // Windows HRESULT_FROM_WIN32 values
    private const int WinErrorAccessDenied = unchecked((int)0x80070005);
    private const int WinErrorNotSameDevice = unchecked((int)0x80070011);
    private const int WinErrorWriteProtect = unchecked((int)0x80070013);

    internal static Task WriteAllTextAsync(
        string targetPath,
        string content,
        CancellationToken ct = default,
        UnixFileMode? unixMode = null,
        ILogger? logger = null) =>
        WriteAllBytesAsync(targetPath, Encoding.UTF8.GetBytes(content), writeAction: null, ct, unixMode, logger);

    internal static Task WriteAllBytesAsync(
        string targetPath,
        byte[] bytes,
        CancellationToken ct = default,
        UnixFileMode? unixMode = null,
        ILogger? logger = null) =>
        WriteAllBytesAsync(targetPath, bytes, writeAction: null, ct, unixMode, logger);

    internal static async Task WriteAllBytesAsync(
        string targetPath,
        byte[] bytes,
        Func<FileStream, byte[], CancellationToken, Task>? writeAction,
        CancellationToken ct = default,
        UnixFileMode? unixMode = null,
        ILogger? logger = null,
        Action<string, string>? moveAction = null,
        Func<int, CancellationToken, Task>? retryDelayAsync = null,
        Action<string, UnixFileMode>? setUnixModeAction = null)
    {
        var fullTargetPath = Path.GetFullPath(targetPath);
        var resolvedTargetPath = ResolveTargetPath(fullTargetPath);
        var dir = Path.GetDirectoryName(resolvedTargetPath)
            ?? throw new InvalidOperationException($"Cannot determine directory for '{targetPath}'.");

        if (!Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        var targetExisted = File.Exists(resolvedTargetPath);
        UnixFileMode? existingUnixMode = null;
        byte[]? existingWindowsDacl = null;

        if (targetExisted)
        {
            if (!OperatingSystem.IsWindows())
                existingUnixMode = File.GetUnixFileMode(resolvedTargetPath);
            else
                existingWindowsDacl = ReadWindowsDaclBinaryForm(resolvedTargetPath);
        }

        // On Unix, never create a temp file for an existing target wider than 0600 even for a moment;
        // if an explicit unixMode was given (e.g. ACME 0600), use it directly.
        UnixFileMode? createUnixMode = unixMode
            ?? (targetExisted && !OperatingSystem.IsWindows() ? PrivateUnixMode : null);

        var tempPath = Path.Combine(
            dir,
            $".{Path.GetFileName(resolvedTargetPath)}.{Guid.NewGuid():N}.tmp");

        FileStream fs;
        try
        {
            fs = CreateTempStream(tempPath, createUnixMode);
        }
        catch (Exception ex) when (targetExisted && IsFolderRefusalOnCreate(ex))
        {
            await WriteInPlaceFallbackAsync(resolvedTargetPath, bytes, writeAction, ex, unixMode, logger, ct, setUnixModeAction);
            return;
        }

        try
        {
            await using (fs)
            {
                if (writeAction is not null)
                {
                    await writeAction(fs, bytes, ct);
                }
                else
                {
                    await fs.WriteAsync(bytes, ct);
                }

                await fs.FlushAsync(ct);
                fs.Flush(flushToDisk: true);
            }

            // Apply the existing file's mode (Unix) or DACL (Windows) BEFORE it takes the target name.
            if (!OperatingSystem.IsWindows())
            {
                if (!unixMode.HasValue && existingUnixMode.HasValue && existingUnixMode.Value != PrivateUnixMode)
                {
                    File.SetUnixFileMode(tempPath, existingUnixMode.Value);
                }
            }
            else if (existingWindowsDacl is not null)
            {
                ApplyWindowsDaclBinaryForm(tempPath, existingWindowsDacl);
            }

            var doMove = moveAction ?? DefaultMove;
            try
            {
                await FileRetry.ExecuteAsync(
                    () =>
                    {
                        doMove(tempPath, resolvedTargetPath);
                        return Task.CompletedTask;
                    },
                    shouldRetry: IsTransientMoveFailure,
                    ct: ct,
                    delayAsync: retryDelayAsync);
            }
            catch (Exception ex) when (targetExisted && IsFolderOrMountRefusalOnMove(ex))
            {
                TryDeleteQuietly(tempPath);
                await WriteInPlaceFallbackAsync(resolvedTargetPath, bytes, writeAction, ex, unixMode, logger, ct, setUnixModeAction);
                return;
            }
        }
        catch
        {
            TryDeleteQuietly(tempPath);
            throw;
        }
    }

    private static string ResolveTargetPath(string fullTargetPath)
    {
        if (File.Exists(fullTargetPath) || new FileInfo(fullTargetPath).LinkTarget is not null)
        {
            var resolved = File.ResolveLinkTarget(fullTargetPath, returnFinalTarget: true);
            if (resolved is not null)
                return resolved.FullName;
        }

        return fullTargetPath;
    }

    private static void DefaultMove(string sourcePath, string destinationPath) =>
        File.Move(sourcePath, destinationPath, overwrite: true);

    private static bool IsFolderRefusalOnCreate(Exception ex)
    {
        if (ex is UnauthorizedAccessException)
            return true;

        if (ex is IOException ioEx)
        {
            if (!OperatingSystem.IsWindows())
                return ioEx.HResult is PosixEperm or PosixEacces or PosixErofs;

            return ioEx.HResult is WinErrorAccessDenied or WinErrorWriteProtect;
        }

        return false;
    }

    private static bool IsFolderOrMountRefusalOnMove(Exception ex)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (ex is UnauthorizedAccessException)
                return true;

            if (ex is IOException ioEx)
                return ioEx.HResult is PosixEperm or PosixEacces or PosixEbusy or PosixExdev or PosixErofs;

            return false;
        }

        if (ex is IOException winIoEx)
            return winIoEx.HResult is WinErrorNotSameDevice or WinErrorWriteProtect;

        return false;
    }

    private static bool IsTransientMoveFailure(Exception ex) =>
        !IsFolderOrMountRefusalOnMove(ex) && ex is IOException or UnauthorizedAccessException;

    private static async Task WriteInPlaceFallbackAsync(
        string resolvedTargetPath,
        byte[] bytes,
        Func<FileStream, byte[], CancellationToken, Task>? writeAction,
        Exception cause,
        UnixFileMode? unixMode,
        ILogger? logger,
        CancellationToken ct,
        Action<string, UnixFileMode>? setUnixModeAction)
    {
        if (unixMode.HasValue && !OperatingSystem.IsWindows())
        {
            try
            {
                (setUnixModeAction ?? File.SetUnixFileMode)(resolvedTargetPath, unixMode.Value);
            }
            catch (Exception modeEx) when (modeEx is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                logger?.LogWarning(
                    modeEx,
                    "Could not set Unix file mode {Mode} on {Path} before writing in place; writing file anyway.",
                    unixMode.Value,
                    resolvedTargetPath);
            }
        }

        await using (var fs = new FileStream(
            resolvedTargetPath,
            FileMode.Open,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            useAsync: true))
        {
            fs.SetLength(0);
            if (writeAction is not null)
            {
                await writeAction(fs, bytes, ct);
            }
            else
            {
                await fs.WriteAsync(bytes, ct);
            }

            await fs.FlushAsync(ct);
            fs.Flush(flushToDisk: true);
        }

        logger?.LogWarning(
            cause,
            "Atomic write unavailable for {Path} (folder or mount refused temporary file or move); wrote in place.",
            resolvedTargetPath);
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup of temporary file
        }
    }

    [SupportedOSPlatform("windows")]
    private static byte[] ReadWindowsDaclBinaryForm(string path)
    {
        var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
        return security.GetSecurityDescriptorBinaryForm();
    }

    [SupportedOSPlatform("windows")]
    private static void ApplyWindowsDaclBinaryForm(string path, byte[] daclBinaryForm)
    {
        var security = new FileSecurity();
        security.SetSecurityDescriptorBinaryForm(daclBinaryForm, AccessControlSections.Access);
        new FileInfo(path).SetAccessControl(security);
    }

    private static FileStream CreateTempStream(string tempPath, UnixFileMode? unixMode)
    {
        if (unixMode.HasValue && !OperatingSystem.IsWindows())
        {
            return new FileStream(tempPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
                UnixCreateMode = unixMode.Value
            });
        }

        return new FileStream(
            tempPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            useAsync: true);
    }
}
