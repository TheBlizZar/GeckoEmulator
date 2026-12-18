using GeckoEmulator.Protocol;

namespace GeckoEmulator.Shared;

public sealed class PlasmaSession
{
    public string Lkey = "";
    public string Username = "";
    public ulong UserId;
    public int Pid;
    public string PartitionId = "";
    public string ClientString = "";

    public PacketStream? FeslConn;
    public PacketStream? TheaterConn;
    public string TheaterRemoteAddress = "";

    public long EgamTid;

    public long CreatorJoinGid;
}
