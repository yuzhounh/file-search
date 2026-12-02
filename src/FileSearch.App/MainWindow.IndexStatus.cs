using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using FileSearch.Core;

namespace FileSearch.App;

public partial class MainWindow
{
    private readonly IndexProgressTracker nameProgress = new(), bodyProgress = new();
    private readonly Stopwatch indexStatusClock = Stopwatch.StartNew();
    private readonly DispatcherTimer indexStatusTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Dictionary<string, string> indexIssues = new(StringComparer.OrdinalIgnoreCase);
    internal IndexProgress? NameIndexProgress => nameProgress.Current;
    internal IndexProgress? NameCountProgress { get; private set; }
    internal bool ContentIndexBusy => bodyProgress.Current?.Busy == true;

    private void InitializeIndexStatus()
    {
        indexStatusTimer.Tick += (_, _) => RenderIndexStatus();
        SizeChanged += (_, _) => RenderIndexStatus();
    }

    private void UpdateIndexStatus(IndexProgress progress)
    {
        if (progress.Busy && NameCountProgress?.OperationId != progress.OperationId) NameCountProgress = null;
        if (progress.Completed != null) NameCountProgress = progress;
        nameProgress.Update(progress, indexStatusClock.Elapsed);
        if (!progress.Busy && progress.Scope is { } scope)
        {
            if (progress.HasIssues) indexIssues[scope] = progress.Message;
            else if (progress.Stage == "完成") indexIssues.Remove(scope);
        }
        RenderIndexStatus();
    }

    private void UpdateContentStatus(IndexProgress progress)
    {
        bodyProgress.Update(progress, indexStatusClock.Elapsed);
        RenderIndexStatus();
        IndexStateChanged?.Invoke();
    }

    private void RenderIndexStatus()
    {
        if (IndexStatus == null || closing) return;
        var now = indexStatusClock.Elapsed;
        var tracker = nameProgress.Current?.Busy == true ? nameProgress : bodyProgress.Current?.Busy == true ? bodyProgress : nameProgress;
        var progress = tracker.Current;
        IndexStatus.Text = "";
        IndexStatus.ToolTip = null;
        IndexStatus.Visibility = Visibility.Collapsed;
        IndexProgressBar.Visibility = Visibility.Collapsed;
        IndexTiming.Text = "";
        IndexTiming.ToolTip = null;
        IndexTiming.Visibility = Visibility.Collapsed;
        if (nameProgress.Current?.Busy == true || bodyProgress.Current?.Busy == true) indexStatusTimer.Start();
        else indexStatusTimer.Stop();
        if (progress?.Busy == true)
        {
            IndexStatus.Text = progress.Stage == null ? progress.Message : $"{progress.Scope} · {progress.Stage}";
            if (progress.Completed is { } done)
                IndexStatus.Text += progress.Total is > 0 ? $" · {tracker.Percentage:0}%（{done:N0}/{progress.Total:N0} 项）" : $" · 已处理 {done:N0} {progress.Unit}";
            var elapsed = tracker.Elapsed(now);
            // Routine USN polls remain text-only; they do not flash a progress animation.
            if (!progress.Background)
            {
                IndexProgressBar.Visibility = Visibility.Visible;
                IndexProgressBar.IsIndeterminate = tracker.Percentage == null;
                IndexProgressBar.Value = tracker.Percentage ?? 0;
            }
            if (!progress.Background || elapsed.TotalSeconds >= 2)
            {
                var estimate = tracker.Remaining(now);
                var remaining = estimate is { } value ? $"本阶段剩余约 {ApproximateDuration(value)}" :
                    tracker.Percentage == null ? "剩余暂无法估算" : "本阶段剩余估算中";
                IndexTiming.Text = $"已用 {ElapsedDuration(elapsed)} · {remaining}";
                if (ActualWidth < 850) IndexTiming.Text = estimate is { } shortValue ? $"约剩 {ApproximateDuration(shortValue)}" : $"已用 {ElapsedDuration(elapsed)}";
            }
        }
        else
        {
            var issues = new List<string>();
            if (progress is { Stage: "失败" } or { HasIssues: true }) issues.Add(progress.Message);
            else if (indexIssues.Count > 0) issues.Add($"{indexIssues.Count} 个范围需查看索引设置");
            if (bodyProgress.Current is { Stage: "失败" } or { HasIssues: true })
                issues.Add("正文索引有未完成项，请查看索引设置");
            IndexStatus.Text = string.Join(" · ", issues);
        }
        IndexStatus.Visibility = IndexStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        IndexTiming.Visibility = IndexTiming.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string ElapsedDuration(TimeSpan value) => value.TotalHours >= 1
        ? $"{(int)value.TotalHours}时{value.Minutes:00}分{value.Seconds:00}秒" : $"{(int)value.TotalMinutes}分{value.Seconds:00}秒";

    private static string ApproximateDuration(TimeSpan value) => value.TotalMinutes < 1 ? "不足 1 分钟" :
        value.TotalHours < 1 ? $"{Math.Ceiling(value.TotalMinutes):0} 分钟" : $"{Math.Ceiling(value.TotalHours * 10) / 10:0.#} 小时";
}
