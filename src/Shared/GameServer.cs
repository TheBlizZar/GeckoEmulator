using System.Collections.Concurrent;
using GeckoEmulator.Protocol;
using GeckoEmulator.Rebroadcaster;

namespace GeckoEmulator.Shared;

public sealed class GameServer
{
    public long Gid;
    public int Lid = 257;
    public ulong Uid;
    public string Name = "";
    public string Platform = "pc";
    public string PartitionId = "";

    public PacketStream HostTheaterConn = null!;
    public string HostRemoteAddress = "";

    public string Ekey = RandomAlnum(22) + "%3d%3d";
    public string Ugid = Guid.NewGuid().ToString();
    public string Secret = RandomBase64(32);

    private static string RandomAlnum(int length)
    {
        const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        return string.Create(length, 0, (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = chars[System.Security.Cryptography.RandomNumberGenerator.GetInt32(chars.Length)];
        });
    }

    private static string RandomBase64(int bytes)
        => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(bytes)).Replace("=", "%3d");

    public bool CanJoin;

    public int PidCounter = 2;

    public int ElectionPid;

    public bool ElectionDone;

    public ConcurrentDictionary<string, string> Data = new();

    public ConcurrentDictionary<ulong, PlasmaSession> ConnectedPlayers = new();

    public ConcurrentDictionary<int, PlasmaSession> Queue = new();

    public RbGame? Rb;

    public bool IsRebroadcaster => Rb is not null;

    public ConcurrentDictionary<ulong, int> PlayerPids = new();

    public ulong ReservedForUid;
    public DateTime ReservedUntilUtc;

    public bool CreatedBySearch;

    public DateTime CreatedUtc = DateTime.UtcNow;

    public DateTime LastActivityUtc = DateTime.UtcNow;
}
