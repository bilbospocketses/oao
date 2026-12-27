namespace oao.Web.Services;

/// <summary>
/// Shared bounded retry helper for transient file-system contention (such as antivirus
/// scanners or concurrent test hosts briefly holding a freshly written file).
/// </summary>
internal static class FileRetry
{
    internal const int DefaultMaxAttempts = 8;
    internal const int BaseDelayMs = 40;

    internal static T Execute<T>(
        Func<T> action,
        Func<Exception, bool> shouldRetry,
        int maxAttempts = DefaultMaxAttempts,
        Action<int>? delay = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception ex) when (attempt < maxAttempts && shouldRetry(ex))
            {
                (delay ?? System.Threading.Thread.Sleep)(BaseDelayMs * attempt);
            }
        }
    }

    internal static async Task ExecuteAsync(
        Func<Task> action,
        Func<Exception, bool> shouldRetry,
        CancellationToken ct = default,
        int maxAttempts = DefaultMaxAttempts,
        Func<int, CancellationToken, Task>? delayAsync = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await action();
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && shouldRetry(ex))
            {
                if (delayAsync is not null)
                    await delayAsync(BaseDelayMs * attempt, ct);
                else
                    await Task.Delay(BaseDelayMs * attempt, ct);
            }
        }
    }
}
