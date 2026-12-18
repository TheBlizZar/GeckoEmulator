using System.Collections.Concurrent;

namespace GeckoEmulator.Shared;

public sealed class ServerState
{
    private readonly ConcurrentDictionary<string, PlasmaSession> _byLkey = new();
    private readonly List<GameServer> _games = new();
    private readonly object _lock = new();

    private int _nextUserId = 1000;
    private int _nextPid = 1;
    private int _nextGid = 1;
    private int _nextTicket = 1_000_000;
    private int _nextPnowId = 1;

    public ulong NextUserId() => (ulong)Interlocked.Increment(ref _nextUserId);
    public int NextPid() => Interlocked.Increment(ref _nextPid);
    public long NextGid() => Interlocked.Increment(ref _nextGid);
    public long NextTicket() => Interlocked.Increment(ref _nextTicket);
    public long NextPnowId() => Interlocked.Increment(ref _nextPnowId);

    public void RegisterSession(PlasmaSession s)
    {
        if (!string.IsNullOrEmpty(s.Lkey)) _byLkey[s.Lkey] = s;
    }

    public void RemoveSession(PlasmaSession s)
    {
        if (!string.IsNullOrEmpty(s.Lkey)) _byLkey.TryRemove(s.Lkey, out _);
        var hosted = GetServerByHost(s.UserId);
        if (hosted is not null) RemoveGame(hosted);
    }

    public PlasmaSession? GetByLkey(string lkey) => _byLkey.GetValueOrDefault(lkey);

    public void AddGame(GameServer g) { lock (_lock) _games.Add(g); }
    public void RemoveGame(GameServer g) { lock (_lock) _games.Remove(g); }

    public GameServer[] GetGames()
    {
        lock (_lock) return _games.ToArray();
    }

    public GameServer[] GetPartitionGames(string partition)
    {
        lock (_lock) return _games.Where(x => x.PartitionId == partition).ToArray();
    }

    public GameServer? GetGameByGid(string partition, long gid)
    {
        lock (_lock) return _games.FirstOrDefault(x => x.PartitionId == partition && x.Gid == gid);
    }

    public GameServer? GetServerByHost(ulong uid)
    {
        lock (_lock) return _games.FirstOrDefault(x => x.Uid == uid);
    }

    public GameServer? FindGameWithPlayerByUid(string partition, ulong uid)
    {
        lock (_lock)
            return _games.FirstOrDefault(x => x.PartitionId == partition
                && (x.Uid == uid || x.ConnectedPlayers.ContainsKey(uid)));
    }

    public GameServer? FindGameWithPlayer(string partition, string name)
    {
        lock (_lock)
            return _games.FirstOrDefault(x => x.PartitionId == partition
                && (x.Name == name || x.ConnectedPlayers.Values.Any(p => p.Username == name)));
    }

    public int GetPartitionPlayerCount(string partition)
    {
        lock (_lock) return _games.Where(x => x.PartitionId == partition).Sum(x => x.ConnectedPlayers.Count);
    }
}
