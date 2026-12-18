namespace GeckoEmulator.P2P;

public sealed class CommUdpSession
{
    private readonly object _sync = new();
    private int _depth;

    public CommUdpSession(string ekey, uint localClientId, uint? remoteClientId, Action<byte[]> sendDatagram,
        CommUdpOptions? options = null, string? name = null)
    {
        Name = name ?? (remoteClientId is uint id ? $"pair 0x{id:x8}" : "pair");
        Tunnel = new CommUdpTunnel(ekey, localClientId, sendDatagram, remoteClientId);
        Connection = new CommUdpConnection(frame => Tunnel.EnqueueFrame(frame), options) { Name = Name };
    }

    public static CommUdpSession ForPlayer(string ekey, ulong hostUid, ulong playerUid, Action<byte[]> sendDatagram,
        CommUdpOptions? options = null) =>
        new(ekey, TunnelCodec.ClientId(hostUid), TunnelCodec.ClientId(playerUid), sendDatagram, options, $"uid {playerUid}");

    public string Name { get; }
    public CommUdpTunnel Tunnel { get; }
    public CommUdpConnection Connection { get; }

    public CommUdpState State
    {
        get { lock (_sync) return Connection.State; }
    }

    public Action<byte[], bool>? PayloadReceived
    {
        get => Connection.PayloadReceived;
        set => Connection.PayloadReceived = value;
    }

    public Action<CommUdpState, CommUdpState>? StateChanged
    {
        get => Connection.StateChanged;
        set => Connection.StateChanged = value;
    }

    public Action<int, byte[]>? OtherPortReceived { get; set; }

    public void Listen(long nowMs, uint? connIdent = null)
    {
        lock (_sync)
        {
            Enter();
            try { Connection.Listen(nowMs, connIdent); }
            finally { Leave(); }
        }
    }

    public void Connect(uint connIdent, long nowMs)
    {
        lock (_sync)
        {
            Enter();
            try { Connection.Connect(connIdent, nowMs); }
            finally { Leave(); }
        }
    }

    public bool HandleDatagram(ReadOnlySpan<byte> datagram, long nowMs)
    {
        lock (_sync)
        {
            Enter();
            try
            {
                if (!Tunnel.TryReceive(datagram, out var subpackets)) return false;
                foreach (var sub in subpackets)
                {
                    if (sub.PortIndex == TunnelCodec.ControlPortIndex) continue;
                    if (sub.PortIndex == TunnelCodec.GamePortIndex) Connection.HandleFrame(sub.Payload, nowMs);
                    else OtherPortReceived?.Invoke(sub.PortIndex, sub.Payload);
                }
                Connection.Tick(nowMs);
                return true;
            }
            finally { Leave(); }
        }
    }

    public bool SendReliable(ReadOnlySpan<byte> payload, long nowMs)
    {
        lock (_sync)
        {
            Enter();
            try { return Connection.SendReliable(payload, nowMs); }
            finally { Leave(); }
        }
    }

    public bool SendUnreliable(ReadOnlySpan<byte> payload, long nowMs)
    {
        lock (_sync)
        {
            Enter();
            try { return Connection.SendUnreliable(payload, nowMs); }
            finally { Leave(); }
        }
    }

    public void Tick(long nowMs)
    {
        lock (_sync)
        {
            Enter();
            try { Connection.Tick(nowMs); }
            finally { Leave(); }
        }
    }

    public void Disconnect(long nowMs)
    {
        lock (_sync)
        {
            Enter();
            try { Connection.Disconnect(nowMs); }
            finally { Leave(); }
        }
    }

    public IDisposable Batch()
    {
        Monitor.Enter(_sync);
        Enter();
        return new BatchScope(this);
    }

    private sealed class BatchScope(CommUdpSession owner) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            try { owner.Leave(); }
            finally { Monitor.Exit(owner._sync); }
        }
    }

    private void Enter() => _depth++;

    private void Leave()
    {
        if (--_depth == 0) Tunnel.Flush();
    }
}
