using oao.Web.Hubs;

namespace oao.Web.Services;

public class GpuMetricsState
{
    private volatile GpuMetricsEvent? _current;
    private volatile bool _notFound;

    public int MemoryUsedMb => _current?.MemoryUsedMb ?? 0;
    public int MemoryTotalMb => _current?.MemoryTotalMb ?? 0;
    public int UtilizationPercent => _current?.UtilizationPercent ?? 0;
    public DateTimeOffset LastUpdated { get; private set; }

    /// <summary>True when no NVIDIA graphics card answered and none has reported figures since the start.</summary>
    public bool NotFound => _notFound && _current is null;

    public event Action? OnChange;

    public void MarkNotFound()
    {
        if (_notFound || _current is not null) return;
        _notFound = true;
        OnChange?.Invoke();
    }

    public void Update(GpuMetricsEvent metrics)
    {
        _current = metrics;
        LastUpdated = DateTimeOffset.UtcNow;
        OnChange?.Invoke();
    }
}
