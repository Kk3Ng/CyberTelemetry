using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CyberTelemetry.Models;

namespace CyberTelemetry.Services;

public sealed class CodexAppServerClient : IAsyncDisposable
{
    private readonly string _executablePath;
    private readonly TimeSpan _refreshInterval;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private Process? _process;
    private CancellationToken _runToken;
    private long _nextRequestId;

    public CodexAppServerClient(string configuredExecutable, int refreshMinutes)
    {
        _executablePath = CodexExecutableLocator.Find(configuredExecutable);
        _refreshInterval = TimeSpan.FromMinutes(Math.Max(1, refreshMinutes));
    }

    public event Action<CodexQuotaSnapshot>? SnapshotReceived;
    public event Action<string>? StatusChanged;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _runToken = linkedCancellation.Token;

        try
        {
            StatusChanged?.Invoke("STARTING");
            _process = StartProcess();

            try
            {
                _process.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch
            {
                // 优先级设置失败不会影响额度读取。
            }

            var readerTask = ReadLoopAsync(_runToken);
            var errorDrainTask = DrainErrorAsync(_runToken);

            StatusChanged?.Invoke("HANDSHAKE");
            await SendRequestAsync(
                "initialize",
                new
                {
                    clientInfo = new
                    {
                        name = "cyber_telemetry_panel",
                        title = "Cyber Telemetry Panel",
                        version = "1.0.0"
                    }
                },
                _runToken);

            await SendNotificationAsync("initialized", new { }, _runToken);
            await RefreshAsync(_runToken);
            StatusChanged?.Invoke("ONLINE");

            var refreshTask = RefreshLoopAsync(_runToken);
            var exitTask = _process.WaitForExitAsync(_runToken);
            var completed = await Task.WhenAny(refreshTask, exitTask);

            if (completed == exitTask && !cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException($"Codex App Server 已退出，代码 {_process.ExitCode}。");
            }

            await completed;
            linkedCancellation.Cancel();
            await IgnoreCancellationAsync(readerTask);
            await IgnoreCancellationAsync(errorDrainTask);
        }
        finally
        {
            linkedCancellation.Cancel();
            CompletePendingRequests(new OperationCanceledException("Codex App Server 已停止。"));
            StopProcess();
        }
    }

    public async ValueTask DisposeAsync()
    {
        CompletePendingRequests(new ObjectDisposedException(nameof(CodexAppServerClient)));
        StopProcess();
        _writeLock.Dispose();
        _refreshLock.Dispose();
        await Task.CompletedTask;
    }

    private Process StartProcess()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            WorkingDirectory = AppContext.BaseDirectory
        };
        startInfo.ArgumentList.Add("app-server");

        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };

        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("无法启动 Codex App Server。");
        }

        return process;
    }

    private async Task RefreshLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_refreshInterval);
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            await RefreshAsync(cancellationToken);
        }
    }

    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        if (!await _refreshLock.WaitAsync(0, cancellationToken))
        {
            return;
        }

        try
        {
            var result = await SendRequestAsync("account/rateLimits/read", null, cancellationToken);
            SnapshotReceived?.Invoke(ParseQuotaSnapshot(result));
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        if (_process is null)
        {
            return;
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await _process.StandardOutput.ReadLineAsync(cancellationToken);
                if (line is null)
                {
                    break;
                }

                using var document = JsonDocument.Parse(line);
                var message = document.RootElement;

                if (message.TryGetProperty("id", out var idElement) &&
                    idElement.ValueKind == JsonValueKind.Number &&
                    idElement.TryGetInt64(out var id) &&
                    _pending.TryRemove(id, out var completion))
                {
                    completion.TrySetResult(message.Clone());
                    continue;
                }

                if (message.TryGetProperty("method", out var methodElement) &&
                    methodElement.ValueKind == JsonValueKind.String &&
                    string.Equals(methodElement.GetString(), "account/rateLimits/updated", StringComparison.Ordinal))
                {
                    _ = RefreshAfterNotificationAsync(cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 正常关闭。
        }
        catch (Exception exception)
        {
            CompletePendingRequests(exception);
            throw;
        }
    }

    private async Task RefreshAfterNotificationAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(350, cancellationToken);
            await RefreshAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 正常关闭。
        }
        catch
        {
            StatusChanged?.Invoke("SYNC ERROR");
        }
    }

    private async Task DrainErrorAsync(CancellationToken cancellationToken)
    {
        if (_process is null)
        {
            return;
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested &&
                   await _process.StandardError.ReadLineAsync(cancellationToken) is not null)
            {
                // 主动排空 stderr，避免缓冲区阻塞；不保存内容，防止记录敏感信息。
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 正常关闭。
        }
    }

    private async Task<JsonElement> SendRequestAsync(
        string method,
        object? parameters,
        CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextRequestId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, completion))
        {
            throw new InvalidOperationException("无法登记 Codex 请求。");
        }

        try
        {
            var message = new Dictionary<string, object?>
            {
                ["method"] = method,
                ["id"] = id
            };
            if (parameters is not null)
            {
                message["params"] = parameters;
            }

            await WriteLineAsync(JsonSerializer.Serialize(message), cancellationToken);
            var response = await completion.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);

            if (response.TryGetProperty("error", out var error))
            {
                var errorMessage = error.TryGetProperty("message", out var messageElement)
                    ? messageElement.GetString()
                    : "未知错误";
                throw new InvalidOperationException($"Codex 返回错误：{errorMessage}");
            }

            if (!response.TryGetProperty("result", out var result))
            {
                throw new InvalidOperationException("Codex 响应缺少 result 字段。");
            }

            return result.Clone();
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task SendNotificationAsync(string method, object parameters, CancellationToken cancellationToken)
    {
        var message = new Dictionary<string, object?>
        {
            ["method"] = method,
            ["params"] = parameters
        };
        await WriteLineAsync(JsonSerializer.Serialize(message), cancellationToken);
    }

    private async Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        if (_process is null || _process.HasExited)
        {
            throw new InvalidOperationException("Codex App Server 未运行。");
        }

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await _process.StandardInput.WriteLineAsync(line.AsMemory(), cancellationToken);
            await _process.StandardInput.FlushAsync(cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static CodexQuotaSnapshot ParseQuotaSnapshot(JsonElement result)
    {
        JsonElement rateLimits = default;
        var hasRateLimits = false;
        var hasRateLimitsById = result.TryGetProperty("rateLimitsByLimitId", out var byId) &&
                                byId.ValueKind == JsonValueKind.Object;

        if (hasRateLimitsById &&
            byId.TryGetProperty("codex", out var codexLimits) &&
            codexLimits.ValueKind == JsonValueKind.Object)
        {
            rateLimits = codexLimits;
            hasRateLimits = true;
        }
        else if (result.TryGetProperty("rateLimits", out var legacyLimits) &&
                 legacyLimits.ValueKind == JsonValueKind.Object)
        {
            rateLimits = legacyLimits;
            hasRateLimits = true;
        }

        var planType = hasRateLimits ? ReadString(rateLimits, "planType") : null;
        var primary = hasRateLimits ? ReadWindow(rateLimits, "primary") : null;
        var secondary = hasRateLimits ? ReadWindow(rateLimits, "secondary") : null;

        // 不把 Spark 等独立额度桶冒充 Codex 的 5h 窗口。

        int? resetCredits = null;

        if (result.TryGetProperty("rateLimitResetCredits", out var credits) &&
            credits.ValueKind == JsonValueKind.Object &&
            credits.TryGetProperty("availableCount", out var count) &&
            count.TryGetInt32(out var availableCount))
        {
            resetCredits = availableCount;
        }

        return new CodexQuotaSnapshot(planType, primary, secondary, resetCredits, DateTimeOffset.Now);
    }

    private static QuotaWindow? ReadWindow(JsonElement parent, string name, string? bucketName = null)
    {
        if (!parent.TryGetProperty(name, out var window) || window.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!window.TryGetProperty("usedPercent", out var usedElement) ||
            !usedElement.TryGetDouble(out var usedPercent))
        {
            return null;
        }

        var duration = window.TryGetProperty("windowDurationMins", out var durationElement) &&
                       durationElement.TryGetInt32(out var minutes)
            ? minutes
            : 0;

        DateTimeOffset? resetsAt = null;
        if (window.TryGetProperty("resetsAt", out var resetElement) &&
            resetElement.ValueKind == JsonValueKind.Number &&
            resetElement.TryGetInt64(out var resetSeconds))
        {
            resetsAt = DateTimeOffset.FromUnixTimeSeconds(resetSeconds);
        }

        return new QuotaWindow(usedPercent, duration, resetsAt, bucketName);
    }

    private static string? ReadString(JsonElement parent, string name)
    {
        return parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private void CompletePendingRequests(Exception exception)
    {
        foreach (var pair in _pending)
        {
            if (_pending.TryRemove(pair.Key, out var completion))
            {
                completion.TrySetException(exception);
            }
        }
    }

    private void StopProcess()
    {
        if (_process is null)
        {
            return;
        }

        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(2000);
            }
        }
        catch
        {
            // 进程可能已经自行结束。
        }
        finally
        {
            _process.Dispose();
            _process = null;
        }
    }

    private static async Task IgnoreCancellationAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
            // 正常关闭。
        }
    }
}
