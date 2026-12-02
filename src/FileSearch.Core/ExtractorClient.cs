using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FileSearch.Contracts;

namespace FileSearch.Core;

public interface IExtractorClient : IAsyncDisposable
{
    Task<ExtractionResult> ExtractAsync(ExtractionRequest request, CancellationToken token);
}

public sealed class ExtractorClient(string executable, TimeSpan? timeout = null, long memoryLimit = 512L * 1024 * 1024,
    IReadOnlyList<string>? arguments = null) : IExtractorClient
{
    private Process? process;
    private Task? stderrDrain;
    private CancellationTokenSource? processLifetime;

    public async Task<ExtractionResult> ExtractAsync(ExtractionRequest request, CancellationToken token)
    {
        using var duration = CancellationTokenSource.CreateLinkedTokenSource(token);
        duration.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));
        Task<string>? response = null;
        try
        {
            EnsureProcess();
            await process!.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), duration.Token);
            await process.StandardInput.FlushAsync(duration.Token);
            response = ReadResponseAsync(process.StandardOutput.BaseStream, duration.Token);
            while (!response.IsCompleted)
            {
                await Task.WhenAny(response, Task.Delay(150, duration.Token));
                duration.Token.ThrowIfCancellationRequested();
                process.Refresh();
                if (!process.HasExited && process.WorkingSet64 > memoryLimit)
                { await StopAsync(); return new("failed", Reason: "提取进程超过内存软阈值，已停止此文件。"); }
            }
            var result = JsonSerializer.Deserialize<ExtractionResponse>(await response);
            if (result == null || result.RequestId != request.RequestId) throw new InvalidDataException("提取进程响应编号不匹配。");
            return result.Result;
        }
        catch (OperationCanceledException)
        {
            await StopAsync();
            if (token.IsCancellationRequested) throw;
            return new("failed", Reason: "文件提取超时，已终止解析进程并继续其他文件。");
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or Win32Exception)
        {
            await StopAsync();
            return new("failed", Reason: $"提取进程失败：{ex.Message}");
        }
        finally
        {
            if (response != null && !response.IsCompleted)
            {
                duration.Cancel();
                try { await response; } catch { }
            }
        }
    }

    private void EnsureProcess()
    {
        if (process is { HasExited: false }) return;
        process?.Dispose();
        processLifetime?.Dispose();
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false, true)
        };
        if (arguments != null) foreach (var argument in arguments) start.ArgumentList.Add(argument);
        process = Process.Start(start) ?? throw new IOException("无法启动提取进程。");
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
        processLifetime = new();
        stderrDrain = DrainAsync(process.StandardError, processLifetime.Token);
    }

    private static async Task DrainAsync(StreamReader reader, CancellationToken token)
    {
        try { var buffer = new char[2048]; while (await reader.ReadAsync(buffer.AsMemory(), token) > 0) { } }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private static async Task<string> ReadResponseAsync(Stream stream, CancellationToken token)
    {
        using var message = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, token);
            if (read == 0) throw new IOException("提取进程异常退出，没有返回结果。");
            var newline = Array.IndexOf(buffer, (byte)'\n', 0, read);
            var count = newline >= 0 ? newline : read;
            if (message.Length + count > 32 * 1024 * 1024) throw new InvalidDataException("提取进程返回的正文超过上限。");
            message.Write(buffer, 0, count);
            if (newline >= 0) return new UTF8Encoding(false, true).GetString(message.GetBuffer(), 0, (int)message.Length);
        }
    }

    private async Task StopAsync()
    {
        if (process == null) return;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        processLifetime?.Cancel();
        if (stderrDrain != null) await stderrDrain;
        process.Dispose(); process = null;
        processLifetime?.Dispose(); processLifetime = null;
    }
    public async ValueTask DisposeAsync() => await StopAsync();
}
