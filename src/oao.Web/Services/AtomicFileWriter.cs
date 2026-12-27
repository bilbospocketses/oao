using System.Text;

namespace oao.Web.Services;

/// <summary>
/// Writes files via a unique temporary sibling in the same directory, flushes to disk,
/// and atomically replaces the target path.
/// </summary>
internal static class AtomicFileWriter
{
    internal static Task WriteAllTextAsync(
        string targetPath,
        string content,
        CancellationToken ct = default,
        UnixFileMode? unixMode = null) =>
        WriteAllBytesAsync(targetPath, Encoding.UTF8.GetBytes(content), writeAction: null, ct, unixMode);

    internal static Task WriteAllBytesAsync(
        string targetPath,
        byte[] bytes,
        CancellationToken ct = default,
        UnixFileMode? unixMode = null) =>
        WriteAllBytesAsync(targetPath, bytes, writeAction: null, ct, unixMode);

    internal static async Task WriteAllBytesAsync(
        string targetPath,
        byte[] bytes,
        Func<FileStream, byte[], CancellationToken, Task>? writeAction,
        CancellationToken ct = default,
        UnixFileMode? unixMode = null)
    {
        var fullTargetPath = Path.GetFullPath(targetPath);
        var dir = Path.GetDirectoryName(fullTargetPath)
            ?? throw new InvalidOperationException($"Cannot determine directory for '{targetPath}'.");
        Directory.CreateDirectory(dir);

        var tempPath = Path.Combine(
            dir,
            $".{Path.GetFileName(fullTargetPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var fs = CreateTempStream(tempPath, unixMode))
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

            File.Move(tempPath, fullTargetPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup of temporary file
            }

            throw;
        }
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
