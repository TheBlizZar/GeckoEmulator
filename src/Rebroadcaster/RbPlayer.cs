using System.Net;
using GeckoEmulator.P2P;

namespace GeckoEmulator.Rebroadcaster;

public enum RbPlayerState
{
    Expected,
    Connecting,
    Approved,
    Active,
    Leaving,
    Gone,
}

public enum RbLeaveReason
{
    Goodbye,
    Disconnected,
    Timeout,
    NeverConnected,
    Kicked,
    Rejected,
    Replaced,
}

public sealed record RbPlayerInfo(
    ulong Uid,
    int Pid,
    string Name,
    RbPlayerState State,
    int Slot,
    IPEndPoint? EndPoint,
    int LatencyMs);

internal sealed class RbPlayer
{
    public RbPlayer(RbGame game, ulong uid, int pid, string ticket, string name, long nowMs)
    {
        Game = game;
        Uid = uid;
        Pid = pid;
        Ticket = ticket;
        Name = name;
        ClientId = TunnelCodec.ClientId(uid);
        ExpectedIdent = CommUdpFrame.ComputeIdent(game.Lid, game.Gid, pid);
        CreatedMs = nowMs;
        StateSinceMs = nowMs;
    }

    public RbGame Game { get; }
    public ulong Uid { get; }
    public int Pid { get; }
    public string Ticket { get; }
    public string Name { get; }

    public uint ClientId { get; }

    public uint ExpectedIdent { get; }

    public RbPlayerState State { get; set; } = RbPlayerState.Expected;
    public long StateSinceMs { get; set; }
    public long CreatedMs { get; }

    public int Slot { get; set; } = -1;

    public long JoinOrder { get; set; }

    public IPEndPoint? EndPoint { get; set; }
    public CommUdpSession? Session { get; set; }

    public bool TransportMuted { get; set; }
    public long BoundMs { get; set; }
    public long LastReceiveMs { get; set; }
    public bool IdentChecked { get; set; }
    public bool FromPidWarned { get; set; }
    public bool SendWarned { get; set; }

    public long LingerUntilMs { get; set; }

    private bool _hasPeerNow;
    private uint _peerNow;
    private long _peerNowAtMs;
    private double _rttMs = -1;

    public long LastSyncSentMs { get; set; } = long.MinValue / 2;

    public long LastNglSentMs { get; set; } = long.MinValue / 2;

    public int LatencyMs => _rttMs < 0 ? 0 : (int)Math.Round(_rttMs);

    public void OnPeerSync(NglSync sync, long nowMs, uint myClock)
    {
        _hasPeerNow = true;
        _peerNow = sync.Now;
        _peerNowAtMs = nowMs;
        var rtt = unchecked(myClock - sync.Echo);
        if (rtt <= 2500)
            _rttMs = _rttMs < 0 ? rtt : 0.875 * _rttMs + 0.125 * rtt;
    }

    public NglSync MakeSync(long nowMs, uint myClock)
    {
        var echo = _hasPeerNow ? unchecked(_peerNow + (uint)Math.Max(0, nowMs - _peerNowAtMs)) : myClock;
        return new NglSync(echo, myClock, (ushort)Math.Clamp(LatencyMs, 0, ushort.MaxValue));
    }

    public long MwlReceived { get; set; }
    public long MwlForwardedIn { get; set; }
    public long TimeRequests { get; set; }

    public RbPlayerInfo Snapshot() => new(Uid, Pid, Name, State, Slot, EndPoint, LatencyMs);

    public override string ToString() => $"{Name} (uid {Uid}, PID {Pid})";
}
