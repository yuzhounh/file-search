namespace FileSearch.Core;

/// <summary>Estimates only a measured stage with a known workload; never assumes a disk-wide total.</summary>
public sealed class IndexProgressTracker
{
    public IndexProgress? Current { get; private set; }
    private TimeSpan started, stopped, stageStarted, sampledAt;
    private long sampledCount;
    private double? rate;
    private int samples;

    public void Update(IndexProgress progress, TimeSpan now)
    {
        var operationChanged = Current is not { Busy: true } || Current.OperationId != progress.OperationId || Current.Scope != progress.Scope;
        if (progress.Busy && operationChanged) started = now;
        if (operationChanged || Current?.Stage != progress.Stage || Current?.Total != progress.Total || progress.Completed < Current?.Completed)
        {
            stageStarted = sampledAt = now;
            sampledCount = progress.Completed ?? 0;
            rate = null; samples = 0;
        }
        else if (progress.Busy && progress.Completed is { } count && count > sampledCount && (now - sampledAt).TotalSeconds >= .25)
        {
            var measured = (count - sampledCount) / (now - sampledAt).TotalSeconds;
            rate = rate is { } previous ? .25 * measured + .75 * previous : measured;
            samples++; sampledCount = count; sampledAt = now;
        }
        if (!progress.Busy) stopped = now;
        Current = progress;
    }

    public TimeSpan Elapsed(TimeSpan now) => Current == null ? TimeSpan.Zero :
        TimeSpan.FromSeconds(Math.Max(0, ((Current.Busy ? now : stopped) - started).TotalSeconds));

    public double? Percentage => Current is { Busy: true, Completed: { } done, Total: > 0 } progress
        ? Math.Clamp(100d * done / progress.Total.Value, 0, 100) : null;

    public TimeSpan? Remaining(TimeSpan now)
    {
        if (Current is not { Busy: true, Completed: { } done, Total: { } total } || total <= done ||
            rate is not > 0 || samples < 2 || (now - stageStarted).TotalSeconds < 3 || (now - sampledAt).TotalSeconds > 15)
            return null;
        var seconds = (total - done) / rate.Value;
        return double.IsFinite(seconds) && seconds < TimeSpan.MaxValue.TotalSeconds ? TimeSpan.FromSeconds(seconds) : null;
    }
}
