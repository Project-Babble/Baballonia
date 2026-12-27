using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace VRCFaceTracking.Baballonia;

/// <summary>
/// BFR Link, protocol v1: lets a Babble Frame Runtime headset find this module over the network, keeps a heartbeat
/// with it, and receives its tracking data.
///
/// Everything arrives on UDP <c>LinkPort</c> (6767). Control messages are small JSON datagrams, each with
/// "proto":"bfr-link","v":1:
///   beacon  headset -> broadcast   {sid, name, version, eye, face}   answered with an offer
///   query   module  -> broadcast   {mid}                      on start and when a session ends; headsets beacon back
///   offer   module  -> beacon      {mid, name, busy, eye, face, restart}
///   ping    headset -> module      {sid, seq, path, active, eye, face}   1 Hz on every path; answered with a pong
///   pong    module  -> ping        {mid, seq, rx, eye, face, restart}   rx: data datagrams received so far
///   bye     either side            {sid} / {mid}
/// eye and face (optional; older headsets leave them out) say whether the headset's eye and mouth tracking are on,
/// so this module can claim only those in VRCFaceTracking. In an offer or a pong, eye and face say what this module
/// claims now, and restart says whether a module reinitialization is underway to change that.
/// Data is OSC (bundles of single-float messages), told apart from control by its first byte, and comes from the
/// same headset socket as that path's pings. Our pongs go back to that socket, which keeps the pair open in the PC's
/// firewall, so the data needs no inbound rule. The headset compares rx with what it sent to see whether data arrives.
/// The headset can reach the PC over several paths at once (its streaming dongle, USB, the home LAN). Every address a
/// beacon or ping of the session came from is a valid source for its data, so a path switch needs no new handshake.
/// One headset at a time: others get busy offers until the session ends (3 s without pings or data, or a bye).
/// </summary>
public sealed class BabbleLink
{
    private const string Proto = "bfr-link";
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);
    private static readonly long TimeoutMs = (long)Timeout.TotalMilliseconds;

    public delegate void OscPacketHandler(ReadOnlySpan<byte> packet);

    private readonly ILogger _logger;
    private readonly int _port;
    private readonly string _mid = Guid.NewGuid().ToString("N")[..16];
    private readonly Socket _socket;
    private readonly OscPacket _reader = new();
    private readonly Thread _thread;
    private volatile bool _running = true;

    private readonly object _lock = new();
    private string? _sid;               // the current session's headset, null while listening
    private string _headsetName = "";
    private readonly Dictionary<IPAddress, string> _peers = new();   // source address -> path kind
    private readonly HashSet<uint> _peerIpv4 = new();                // IPv4 keys mirroring _peers for zero-alloc data checks
    private string _activePath = "";
    private long _lastSeenTicks;
    private long _rx;                   // data datagrams received from linked headsets (only ever grows)
    private bool _dataSeen;             // in this session, for the log
    private volatile BabbleOsc? _oscTarget;

    /// <summary>Raised on the link thread when a session ends, so the headset's values can be reset.</summary>
    public event Action? SessionEnded;

    /// <summary>Raised on the link thread with the linked headset's eye and face tracking state, on every beacon and
    /// ping that carries it.</summary>
    public event Action<bool, bool>? FeaturesReceived;

    /// <summary>Gives what this module claims now, and whether a module reinitialization is underway to change that.</summary>
    public Func<(bool Eye, bool Face, bool Restart)>? Mode { get; set; }

    /// <summary>Optional direct OSC target applied once per packet/bundle via <see cref="BabbleOsc.ApplyPacket"/>.</summary>
    public BabbleOsc? OscTarget
    {
        get => _oscTarget;
        set => _oscTarget = value;
    }

    /// <summary>Raised on the link thread once per raw OSC data datagram from the linked headset.</summary>
    public event OscPacketHandler? PacketReceived;

    /// <summary>Raised on the link thread for each value the linked headset sends (OSC address, value).</summary>
    public event Action<string, float>? ValueReceived;

    public BabbleLink(ILogger logger, int port) : this(logger, port, null)
    {
    }

    public BabbleLink(ILogger logger, int port, BabbleOsc? osc)
    {
        _logger = logger;
        _port = port;
        _oscTarget = osc;
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _socket.EnableBroadcast = true;
        _socket.ReceiveTimeout = 250;
        try
        {
            _socket.Bind(new IPEndPoint(IPAddress.Any, port));
            IgnoreConnectionResets(_socket);
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
        _logger.LogInformation($"BFR Link listening on UDP {port} for Babble Frame headsets");
        _thread = new Thread(Loop) { IsBackground = true, Name = "BFR Link" };
        _thread.Start();
        SendQuery();
    }

    public void Teardown()
    {
        _running = false;
        lock (_lock)
        {
            foreach (var peer in _peers.Keys)
                Send(new IPEndPoint(peer, _port), Message("bye"));
        }
        _socket.Close();
        if (Thread.CurrentThread != _thread)
            _thread.Join();
    }

    private void Loop()
    {
        var buffer = new byte[2048];
        var remote = new SocketAddress(AddressFamily.InterNetwork);
        while (_running)
        {
            try
            {
                int length;
                try
                {
                    length = _socket.ReceiveFrom(buffer.AsSpan(), SocketFlags.None, remote);
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.TimedOut)
                {
                    CheckTimeout();
                    continue;
                }
                if (length > 0 && buffer[0] == (byte)'{')
                {
                    Handle(buffer.AsSpan(0, length), ToIPEndPoint(remote));
                    CheckTimeout();
                }
                else if (!HandleData(buffer.AsSpan(0, length), remote))
                {
                    CheckTimeout();
                }
            }
            catch (Exception e) when (_running)
            {
                _logger.LogDebug($"BFR Link: {e.Message}");
                Thread.Sleep(100);
            }
            catch
            {
                // Closing the socket at teardown.
            }
        }
    }

    private void Handle(ReadOnlySpan<byte> data, IPEndPoint from)
    {
        JsonObject? m;
        try
        {
            m = JsonNode.Parse(data) as JsonObject;
        }
        catch (JsonException)
        {
            return;
        }
        if (m == null || Str(m, "proto") != Proto || m["v"]?.GetValueKind() != JsonValueKind.Number ||
            (int)m["v"]! != 1)
            return;
        var type = Str(m, "type");
        var sid = Str(m, "sid");
        switch (type)
        {
            case "beacon" when sid.Length > 0:
                OnBeacon(sid, Str(m, "name"), Str(m, "version"), from);
                OnFeatures(sid, m);
                break;
            case "ping" when sid.Length > 0:
                OnPing(sid, Str(m, "path"), m["active"]?.GetValue<bool>() ?? false, m["seq"], from);
                OnFeatures(sid, m);
                break;
            case "bye" when sid.Length > 0:
                lock (_lock)
                {
                    if (sid == _sid)
                        EndSession("the headset closed the link");
                }
                break;
        }
    }

    /// <summary>OSC from the linked headset; anything else (another headset, a stray sender) is ignored.</summary>
    private bool HandleData(ReadOnlySpan<byte> data, SocketAddress remote)
    {
        if (remote.Size < 8)
            return false;
        var ipKey = ReadIpv4Key(remote);
        string name;
        lock (_lock)
        {
            if (_sid == null || !_peerIpv4.Contains(ipKey))
                return false;
            _lastSeenTicks = Environment.TickCount64;
            _rx++;
            name = _dataSeen ? "" : _headsetName;
            _dataSeen = true;
        }
        if (name.Length > 0)
            _logger.LogInformation($"BFR Link: receiving tracking data from \"{name}\" ({ToIPEndPoint(remote).Address})");
        var osc = _oscTarget;
        if (osc != null)
            osc.ApplyPacket(data, fromLink: true);
        var packetHandler = PacketReceived;
        if (packetHandler != null)
            packetHandler(data);
        var handler = ValueReceived;
        if (handler != null)
            _reader.ForEachFloat(data, handler);
        return true;
    }

    private void OnBeacon(string sid, string name, string version, IPEndPoint from)
    {
        bool busy;
        lock (_lock)
        {
            // A new session ID from an address of the current session: the headset restarted.
            if (_sid != null && sid != _sid && _peers.ContainsKey(from.Address))
                EndSession("the headset restarted");
            if (_sid == null)
            {
                _sid = sid;
                _headsetName = name;
                _peers.Clear();
                _peerIpv4.Clear();
                _activePath = "";
                _lastSeenTicks = Environment.TickCount64;
                _logger.LogInformation($"BFR Link: found headset \"{name}\" ({version}) at {from.Address}");
            }
            busy = sid != _sid;
            if (!busy)
            {
                _peers.TryAdd(from.Address, "");
                _peerIpv4.Add(ReadIpv4Key(from.Address));
                _lastSeenTicks = Environment.TickCount64;
            }
        }
        var offer = Message("offer");
        offer["name"] = Environment.MachineName;
        offer["busy"] = busy;
        AddMode(offer);
        Send(from, offer);
    }

    private void OnPing(string sid, string path, bool active, JsonNode? seq, IPEndPoint from)
    {
        long rx;
        lock (_lock)
        {
            if (sid != _sid)
                return;   // not our headset (or an old session): no pong, so it looks elsewhere
            _peers[from.Address] = path;
            _peerIpv4.Add(ReadIpv4Key(from.Address));
            _lastSeenTicks = Environment.TickCount64;
            if (active && path != _activePath)
            {
                _logger.LogInformation(_activePath.Length == 0
                    ? $"BFR Link: connected to \"{_headsetName}\" via {path} ({from.Address})"
                    : $"BFR Link: \"{_headsetName}\" switched to {path} ({from.Address})");
                _activePath = path;
            }
            rx = _rx;
        }
        var pong = Message("pong");
        pong["seq"] = seq?.DeepClone();
        pong["rx"] = rx;
        AddMode(pong);
        Send(from, pong);
    }

    /// <summary>Passes on the eye and face state of the current session's headset, when the message has both.</summary>
    private void OnFeatures(string sid, JsonObject m)
    {
        if (Flag(m, "eye") is not bool eye || Flag(m, "face") is not bool face)
            return;
        lock (_lock)
        {
            if (sid != _sid)
                return;
        }
        FeaturesReceived?.Invoke(eye, face);
    }

    private void AddMode(JsonObject message)
    {
        var mode = Mode;
        if (mode == null)
            return;
        var (eye, face, restart) = mode();
        message["eye"] = eye;
        message["face"] = face;
        message["restart"] = restart;
    }

    private void CheckTimeout()
    {
        lock (_lock)
        {
            if (_sid != null && Environment.TickCount64 - _lastSeenTicks > TimeoutMs)
                EndSession("the headset stopped answering");
        }
    }

    // Called with _lock held.
    private void EndSession(string why)
    {
        _logger.LogInformation($"BFR Link: disconnected from \"{_headsetName}\": {why}");
        _sid = null;
        _peers.Clear();
        _peerIpv4.Clear();
        _activePath = "";
        _dataSeen = false;
        try
        {
            SessionEnded?.Invoke();
        }
        catch (Exception e)
        {
            _logger.LogWarning($"BFR Link: resetting values failed: {e.Message}");
        }
        SendQuery();
    }

    /// <summary>Asks headsets on every network to beacon now, so a waiting headset connects at once.</summary>
    private void SendQuery()
    {
        var query = Message("query");
        var targets = new HashSet<IPAddress> { IPAddress.Broadcast };
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;
                    var ip = unicast.Address.GetAddressBytes();
                    var mask = unicast.IPv4Mask.GetAddressBytes();
                    var broadcast = new byte[4];
                    for (var i = 0; i < 4; i++)
                        broadcast[i] = (byte)(ip[i] | ~mask[i]);
                    targets.Add(new IPAddress(broadcast));
                }
            }
        }
        catch (Exception e)
        {
            _logger.LogDebug($"BFR Link: listing interfaces failed: {e.Message}");
        }
        foreach (var target in targets)
            Send(new IPEndPoint(target, _port), query);
    }

    private JsonObject Message(string type) => new()
    {
        ["proto"] = Proto,
        ["v"] = 1,
        ["type"] = type,
        ["mid"] = _mid,
    };

    private void Send(IPEndPoint to, JsonObject message)
    {
        try
        {
            _socket.SendTo(JsonSerializer.SerializeToUtf8Bytes(message), to);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // An unreachable network, or teardown: the heartbeat takes care of the rest.
        }
    }

    private static string Str(JsonObject m, string key) =>
        m[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static bool? Flag(JsonObject m, string key) =>
        m[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    private static IPEndPoint ToIPEndPoint(SocketAddress remote)
    {
        var span = remote.Buffer.Span;
        var port = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(2, 2));
        return new IPEndPoint(new IPAddress(span.Slice(4, 4)), port);
    }

    private static uint ReadIpv4Key(SocketAddress remote) =>
        BinaryPrimitives.ReadUInt32BigEndian(remote.Buffer.Span.Slice(4, 4));

    private static uint ReadIpv4Key(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        return address.TryWriteBytes(bytes, out var written) && written == 4
            ? BinaryPrimitives.ReadUInt32BigEndian(bytes)
            : 0;
    }

    /// <summary>
    /// On Windows, an ICMP "port unreachable" for an earlier send makes the next receive on a UDP socket throw
    /// (WSAECONNRESET). Turn that off, as the Baballonia app's OSC sender does.
    /// </summary>
    internal static void IgnoreConnectionResets(Socket socket)
    {
        if (!OperatingSystem.IsWindows())
            return;
        const int sioUdpConnReset = -1744830452;
        socket.IOControl(sioUdpConnReset, new byte[4], null);
    }
}
