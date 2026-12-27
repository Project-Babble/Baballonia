using Baballonia.Contracts;
using Microsoft.Extensions.Logging;
using OscCore;
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.Services;

/// <summary>
/// OscSendService encodes OSC messages and sends them over UDP. The consumer (VRChat / VRCFT module /
/// DFR) can start, stop, or restart at any time relative to us; the socket is (re)established lazily
/// and a send failure never tears the path down, so output resumes automatically when the consumer
/// comes back.
/// </summary>
public abstract class OscSendService : IDisposable
{
    public event Action<int> OnMessagesDispatched = _ => { };
    protected readonly IOscTarget OscTarget;

    private readonly ILogger<OscSendService> _logger;
    private readonly object _socketLock = new();
    private Socket? _sendSocket;
    private IPEndPoint? _endpoint;
    private long _nextConnectTick;
    private long _lastErrorLogTick;
    private const int ConnectBackoffMs = 1000;
    private const int ErrorLogIntervalMs = 5000;
    private const int SioUdpConnReset = unchecked((int)0x9800000C);

    protected OscSendService(ILogger<OscSendService> logger, IOscTarget oscTarget)
    {
        _logger = logger;
        OscTarget = oscTarget;
    }

    protected void UpdateTarget(IPEndPoint? endpoint)
    {
        lock (_socketLock)
        {
            if (Equals(_endpoint, endpoint)) return;
            Volatile.Write(ref _endpoint, endpoint);
            _nextConnectTick = 0;
            CloseSocketLocked();
            TryConnectLocked();
        }
    }

    public virtual void Dispose() => UpdateTarget(null);

    private void CloseSocketLocked()
    {
        if (_sendSocket is { } socket)
        {
            Volatile.Write(ref _sendSocket, null);
            try { socket.Close(); } catch { /* ignored */ }
            socket.Dispose();
        }
        OscTarget.IsConnected = false;
    }

    // Lock-free fast path for steady-state UDP sends. Only acquires _socketLock when a socket
    // needs to be lazily (re)created.
    private Socket? GetSocketFast()
    {
        if (Volatile.Read(ref _sendSocket) is { } existing)
            return existing;
        if (Volatile.Read(ref _endpoint) is null)
            return null;
        lock (_socketLock)
            return EnsureSocketLocked();
    }

    // Connectionless UDP: Connect() only records the destination, so it succeeds whether or not the
    // consumer is up. Rebuilds at most once per backoff window when the socket is missing.
    private Socket? EnsureSocketLocked()
    {
        if (_sendSocket is { } existing)
            return existing;
        if (_endpoint is null)
            return null;

        var now = Environment.TickCount64;
        if (now < _nextConnectTick)
            return null;
        _nextConnectTick = now + ConnectBackoffMs;
        TryConnectLocked();
        return _sendSocket;
    }

    private void TryConnectLocked()
    {
        if (_endpoint is null)
            return;

        Socket? socket = null;
        try
        {
            socket = new Socket(_endpoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            // On Windows a missing consumer's ICMP port-unreachable would otherwise fault the next
            // send; suppress it so sends silently no-op until the consumer (re)starts.
            if (OperatingSystem.IsWindows())
                socket.IOControl(SioUdpConnReset, new byte[4], null);
            socket.Connect(_endpoint);
            Volatile.Write(ref _sendSocket, socket);
            OscTarget.IsConnected = true;
        }
        catch (Exception ex)
        {
            socket?.Dispose();
            Volatile.Write(ref _sendSocket, null);
            OscTarget.IsConnected = false;
            LogThrottled("Failed to connect OSC sender to {Endpoint}: {Message}", _endpoint, ex.Message);
        }
    }

    public Task Send(OscMessage message, CancellationToken ct) => Send(message, ct, null);

    internal async Task Send(OscMessage message, CancellationToken ct, IPEndPoint? expectedEndpoint)
    {
        Socket? socket;
        lock (_socketLock)
        {
            // Never send a local control request to a different consumer during a route change.
            if (expectedEndpoint != null && !expectedEndpoint.Equals(_endpoint)) return;
            socket = EnsureSocketLocked();
        }
        if (socket is null)
            return;

        try
        {
            await socket.SendAsync(message.ToByteArray(), SocketFlags.None, ct);
            OnMessagesDispatched(1);
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            OnSendFailed(socket, ex);
        }
    }

    public Task Send(OscMessage[] messages, CancellationToken ct) =>
        SendBatch<OscMessage>(messages, static message => message.ToByteArray(), ct);

    // Callers own the encoded packets and may reuse their storage once the batch completes.
    internal Task SendPackets(ArraySegment<byte[]> packets, CancellationToken ct)
    {
        if (packets.Count == 0 || packets.Array is not { } array)
            return Task.CompletedTask;

        var socket = GetSocketFast();
        if (socket is null)
            return Task.CompletedTask;

        var sent = 0;
        var end = packets.Offset + packets.Count;
        try
        {
            for (var i = packets.Offset; i < end; i++)
            {
                if (ct.IsCancellationRequested)
                    break;
                socket.Send(array[i], SocketFlags.None);
                sent++;
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            OnSendFailed(socket, ex);
        }

        if (sent > 0)
            OnMessagesDispatched(sent);
        return Task.CompletedTask;
    }

    internal void SendPacket(ReadOnlySpan<byte> packet, CancellationToken ct)
    {
        if (packet.IsEmpty || ct.IsCancellationRequested)
            return;

        var socket = GetSocketFast();
        if (socket is null)
            return;

        try
        {
            socket.Send(packet, SocketFlags.None);
            OnMessagesDispatched(1);
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            OnSendFailed(socket, ex);
        }
    }

    private async Task SendBatch<T>(ArraySegment<T> messages, Func<T, byte[]> encode, CancellationToken ct)
    {
        var socket = GetSocketFast();
        if (socket is null)
            return;

        var sent = 0;
        try
        {
            foreach (var message in messages)
            {
                await socket.SendAsync(encode(message), SocketFlags.None, ct);
                sent++;
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            OnSendFailed(socket, ex);
        }

        if (sent > 0)
            OnMessagesDispatched(sent);
    }

    // A connected UDP socket stays usable across a consumer restart, so transient send errors are
    // logged (rate-limited) and swallowed; only a disposed socket is torn down so the next send rebuilds.
    private void OnSendFailed(Socket socket, Exception ex)
    {
        if (ex is ObjectDisposedException ||
            (ex is SocketException && !ReferenceEquals(Volatile.Read(ref _sendSocket), socket)))
        {
            lock (_socketLock)
                if (ReferenceEquals(_sendSocket, socket))
                    CloseSocketLocked();
            return;
        }

        LogThrottled("Error sending OSC message: {Message}", ex.Message);
    }

    private void LogThrottled(string template, params object?[] args)
    {
        var now = Environment.TickCount64;
        if (now - _lastErrorLogTick < ErrorLogIntervalMs)
            return;
        _lastErrorLogTick = now;
        _logger.LogWarning(template, args);
    }
}
