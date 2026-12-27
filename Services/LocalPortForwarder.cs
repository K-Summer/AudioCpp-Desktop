using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace AudioCppDesktop.Services;

/// <summary>
/// 本地双栈 TCP 转发器：对公网监听 IPv4+IPv6（IPv6Any 双栈，失败时回退 IPv4 Any），
/// 转发到仅支持 IPv4 的 audio.cpp 后端内部回环端口，从而为后端提供 IPv6 接入能力。
/// </summary>
public sealed class LocalPortForwarder : IDisposable
{
    private readonly Socket _listener;
    private readonly IPEndPoint _target;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<Socket, byte> _sockets = new();
    private readonly Task _acceptTask;
    private bool _disposed;

    public int Port { get; }
    public bool DualStack { get; }

    public LocalPortForwarder(int port, IPEndPoint target, Action<string>? log = null)
    {
        _target = target;
        _log = log;
        _listener = CreateListener(port, out var dualStack);
        DualStack = dualStack;
        try
        {
            _listener.Listen(128);
            Port = ((IPEndPoint)_listener.LocalEndPoint!).Port;
        }
        catch
        {
            try { _listener.Dispose(); } catch { }
            throw;
        }
        _acceptTask = Task.Run(AcceptLoopAsync);
    }

    private static Socket CreateListener(int port, out bool dualStack)
    {
        // 优先创建 IPv6 双栈套接字（Windows 下同时接受 IPv4 映射地址）
        try
        {
            var ipv6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp)
            {
                DualMode = true
            };
            ipv6.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
            dualStack = true;
            return ipv6;
        }
        catch (Exception ex) when (ex is SocketException or NotSupportedException)
        {
            // 系统未启用 IPv6 时回退到 IPv4 任意地址监听
        }

        var ipv4 = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            ipv4.Bind(new IPEndPoint(IPAddress.Any, port));
        }
        catch
        {
            try { ipv4.Dispose(); } catch { }
            throw;
        }
        dualStack = false;
        return ipv4;
    }

    private async Task AcceptLoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await _listener.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(50, ct).ConfigureAwait(false); } catch { break; }
                continue;
            }

            LogConnection(client);
            _ = HandleClientAsync(client, ct);
        }
    }

    private void LogConnection(Socket client)
    {
        if (_log is null) return;
        try
        {
            // 记录传入连接的来源客户端地址、被连接的服务监听地址以及转发目标地址
            _log($"[NET] 新连接: 客户端 {FormatEndpoint(client.RemoteEndPoint)} -> 被连接地址 {FormatEndpoint(client.LocalEndPoint)} -> 转发目标 {FormatEndpoint(_target)}");
        }
        catch
        {
            // 获取端点信息失败时不影响连接转发
        }
    }

    private static string FormatEndpoint(EndPoint? endpoint)
    {
        if (endpoint is not IPEndPoint ip) return endpoint?.ToString() ?? "未知";
        var address = ip.Address;
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        return $"{address}:{ip.Port}";
    }

    private async Task HandleClientAsync(Socket client, CancellationToken ct)
    {
        Track(client);
        Socket? upstream = null;
        try
        {
            upstream = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            Track(upstream);
            await upstream.ConnectAsync(_target, ct).ConfigureAwait(false);

            var forward = PumpAsync(client, upstream, ct);
            var backward = PumpAsync(upstream, client, ct);
            await Task.WhenAny(forward, backward).ConfigureAwait(false);

            // 任一方向结束即关闭双向连接，避免半开连接长期占用
            try { client.Shutdown(SocketShutdown.Both); } catch { }
            try { upstream.Shutdown(SocketShutdown.Both); } catch { }
            await Task.WhenAll(forward, backward).ConfigureAwait(false);
        }
        catch
        {
            // 客户端提前断开或后端未就绪时静默关闭连接
        }
        finally
        {
            Untrack(client);
            try { client.Dispose(); } catch { }
            if (upstream is not null)
            {
                Untrack(upstream);
                try { upstream.Dispose(); } catch { }
            }
        }
    }

    private static async Task PumpAsync(Socket source, Socket destination, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int read;
                try
                {
                    read = await source.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, ct).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
                if (read <= 0) break;

                var offset = 0;
                while (offset < read && !ct.IsCancellationRequested)
                {
                    try
                    {
                        var sent = await destination.SendAsync(
                            buffer.AsMemory(offset, read - offset), SocketFlags.None, ct).ConfigureAwait(false);
                        if (sent <= 0) return;
                        offset += sent;
                    }
                    catch
                    {
                        return;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void Track(Socket socket) => _sockets.TryAdd(socket, 0);

    private void Untrack(Socket socket) => _sockets.TryRemove(socket, out _);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        try { _listener.Dispose(); } catch { }
        foreach (var socket in _sockets.Keys)
        {
            try { socket.Dispose(); } catch { }
        }
        _sockets.Clear();
        try { _acceptTask.Wait(300); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}
