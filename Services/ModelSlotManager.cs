using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace AudioCppDesktop.Services;

/// <summary>
/// 分类型常驻模型控制器：后端自身只支持全局 max_loaded_models 与空闲卸载，
/// 这里通过轮询 /v1/models 并在超过 TTS/ASR 各自上限时调用 /v1/models/unload，
/// 卸载同类型中最早加载的已常驻模型。
/// </summary>
public sealed class ModelSlotManager : IDisposable
{
    private readonly HttpClient _http;
    private readonly Action<string>? _log;
    private readonly object _lock = new();
    // 当前启用的监控任务及其轮询参数；Stop 时只清理引用，取消令牌由任务自身释放
    private CancellationTokenSource? _cts;
    private int _port;
    private int _ttsLimit;
    private int _asrLimit;

    public ModelSlotManager(HttpClient http, Action<string>? log)
    {
        _http = http;
        _log = log;
    }

    public void Start(int port, int ttsLimit, int asrLimit)
    {
        Stop();
        // 两类上限都为 0（不限制）时无需轮询服务
        if (ttsLimit <= 0 && asrLimit <= 0) return;

        lock (_lock)
        {
            _port = port;
            _ttsLimit = ttsLimit;
            _asrLimit = asrLimit;
            _cts = new CancellationTokenSource();
            var source = _cts;
            _ = Task.Run(() => RunAsync(source));
        }

        _log?.Invoke(L10n.Format("msg.slot_enabled", ttsLimit, asrLimit));
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            cts = _cts;
            _cts = null;
        }
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
    }

    private async Task RunAsync(CancellationTokenSource source)
    {
        var ct = source.Token;
        // 记录每个模型首次被观察到 loaded=true 的时间，用作同类型超限时的近似 LRU 淘汰顺序
        var firstSeen = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(1200, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                int port, ttsLimit, asrLimit;
                lock (_lock)
                {
                    port = _port;
                    ttsLimit = _ttsLimit;
                    asrLimit = _asrLimit;
                }
                if (port <= 0) continue;

                try
                {
                    using var resp = await _http.GetAsync($"http://127.0.0.1:{port}/v1/models", ct);
                    if (!resp.IsSuccessStatusCode) continue;
                    var json = await resp.Content.ReadAsStringAsync(ct);
                    var loaded = ParseLoadedModels(json);
                    if (loaded.Count == 0)
                    {
                        // 后端空闲卸载后清空记录，重新加载时重新计时
                        firstSeen.Clear();
                        continue;
                    }

                    // 同步已加载集合：已卸载的模型移除记录，新加载的模型记录当前时间
                    var loadedIds = new HashSet<string>(loaded.Select(e => e.Id), StringComparer.OrdinalIgnoreCase);
                    foreach (var stale in firstSeen.Keys.Where(id => !loadedIds.Contains(id)).ToList())
                    {
                        firstSeen.Remove(stale);
                    }
                    var now = DateTime.UtcNow;
                    foreach (var model in loaded)
                    {
                        if (!firstSeen.ContainsKey(model.Id)) firstSeen[model.Id] = now;
                    }

                    await EnforceLimitAsync(port, loaded, "tts", ttsLimit, firstSeen, ct);
                    await EnforceLimitAsync(port, loaded, "asr", asrLimit, firstSeen, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // 服务可能仍在启动或短暂不可达，下一轮继续重试
                }
            }
        }
        finally
        {
            source.Dispose();
        }
    }

    private async Task EnforceLimitAsync(
        int port,
        List<LoadedEntry> loaded,
        string type,
        int limit,
        Dictionary<string, DateTime> firstSeen,
        CancellationToken ct)
    {
        if (limit <= 0) return;

        // 按首次加载时间从旧到新排序，超限部分优先卸载最早的模型
        var targets = loaded
            .Where(e => IsOfType(e.Task, type))
            .OrderBy(e => firstSeen.TryGetValue(e.Id, out var seen) ? seen : DateTime.MinValue)
            .ToList();

        while (targets.Count > limit)
        {
            var victim = targets[0];
            targets.RemoveAt(0);

            try
            {
                // 卸载接口在后端忙时会等待当前推理结束；设置超时避免阻塞监控线程过久
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                var payload = JsonSerializer.Serialize(new Dictionary<string, object> { ["id"] = victim.Id });
                var url = $"http://127.0.0.1:{port}/v1/models/unload";
                _log?.Invoke($"[HTTP->] POST {url} payload={payload}");
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var resp = await _http.PostAsync(url, content, timeout.Token);
                var respBody = (await resp.Content.ReadAsStringAsync(timeout.Token)).Replace("\r", "").Replace("\n", " ");
                if (respBody.Length > 1000) respBody = respBody[..1000] + "…";
                if (resp.IsSuccessStatusCode)
                {
                    _log?.Invoke($"[HTTP<-] {(int)resp.StatusCode} {resp.ReasonPhrase} body={respBody}");
                    firstSeen.Remove(victim.Id);
                    _log?.Invoke(L10n.Format("msg.slot_unloaded", victim.Id, type.ToUpperInvariant(), limit));
                }
                else
                {
                    _log?.Invoke($"[HTTP<-] {(int)resp.StatusCode} {resp.ReasonPhrase} error={respBody}");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 模型可能正忙或已被后端卸载，下一轮按最新状态重试
            }
        }
    }

    private static bool IsOfType(string task, string type)
    {
        // 将后端任务标识归类：asr 为 ASR，tts/clon/vdes 均归入 TTS 常驻计数
        var normalized = task.Trim().ToLowerInvariant();
        if (type == "asr")
        {
            return normalized == "asr";
        }
        return normalized is "tts" or "clon" or "vdes";
    }

    private static List<LoadedEntry> ParseLoadedModels(string json)
    {
        // 解析 /v1/models 响应，仅收集 loaded=true 的模型及其 task 字段
        var result = new List<LoadedEntry>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                return result;
            }
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("loaded", out var loadedProp) || loadedProp.ValueKind != JsonValueKind.True)
                {
                    continue;
                }
                var id = item.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                    ? idProp.GetString()
                    : null;
                var task = item.TryGetProperty("task", out var taskProp) && taskProp.ValueKind == JsonValueKind.String
                    ? taskProp.GetString()
                    : null;
                if (!string.IsNullOrWhiteSpace(id))
                {
                    result.Add(new LoadedEntry(id, task ?? string.Empty));
                }
            }
        }
        catch
        {
            // 响应格式异常时跳过本轮
        }
        return result;
    }

    public void Dispose()
    {
        Stop();
    }

    // 后端 /v1/models 中已加载模型的最简描述
    private sealed record LoadedEntry(string Id, string Task);
}
