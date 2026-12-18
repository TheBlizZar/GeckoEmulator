using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using GeckoEmulator.Protocol;
using GeckoEmulator.Shared;

namespace GeckoEmulator.Rebroadcaster;

public sealed record PlayNowRequest(
    string SessionType,
    string Name,
    int PoolMaxPlayers,
    IReadOnlyDictionary<string, string> GameFilters)
{
    private static readonly Regex FilterKey = new(@"^players\.0\.props\.\{filter-(?<n>.+)\}$", RegexOptions.CultureInvariant);

    public static PlayNowRequest FromPacket(Packet request)
    {
        var filters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in request.Data)
        {
            var m = FilterKey.Match(key);
            if (!m.Success || string.IsNullOrEmpty(value)) continue;
            var attribute = request[$"players.0.props.{{filterToGame-{m.Groups["n"].Value}}}"];
            if (!string.IsNullOrEmpty(attribute)) filters[attribute] = value;
        }
        return new PlayNowRequest(
            request["players.0.props.{sessionType}"],
            request["players.0.props.{name}"],
            int.TryParse(request["players.0.props.{poolMaxPlayers}"], out var pool) ? pool : 0,
            filters);
    }

    public bool IsCreate => SessionType is "resetServer" or "assignHost";

    public bool IsList => SessionType == "listServers";
}

public sealed record RbAdmission(bool Allowed, int Pid, string Reason)
{
    public static RbAdmission Refused(string reason) => new(false, 0, reason);
}

public sealed class RebroadcasterService : IDisposable
{
    public const string RbVersion = "RB5_V_0.1.1.0";

    private readonly ServerConfig _config;
    private readonly ServerState _state;
    private readonly object _matchLock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly RbUdpEndpoint[] _endpoints;
    private int _nextEndpoint;
    private bool _started;

    private RebroadcasterService(ServerConfig config, ServerState state, RbUdpEndpoint[] endpoints)
    {
        _config = config;
        _state = state;
        _endpoints = endpoints;
    }

    public static RebroadcasterService Create(ServerConfig config, ServerState state)
    {
        if (!config.RebroadcasterEnabled) return new RebroadcasterService(config, state, []);
        IPAddress bindIp, advertisedIp;
        try
        {
            bindIp = IPAddress.Parse(config.ListenAddress);
            advertisedIp = ResolveIPv4(config.EffectiveRebroadcasterAddress);
        }
        catch (Exception e) when (e is SocketException or FormatException or ArgumentException or InvalidOperationException)
        {
            Log.Error("rb", $"Rebroadcaster : adresse invalide (écoute {config.ListenAddress}, annoncée " +
                            $"{config.EffectiveRebroadcasterAddress}) : {e.Message}. Ancien mode (un joueur héberge).");
            return new RebroadcasterService(config, state, []);
        }

        var endpoints = new List<RbUdpEndpoint>();
        var count = Math.Clamp(config.RebroadcasterPortCount, 1, 64);
        for (var i = 0; i < count; i++)
        {
            var port = config.RebroadcasterPort == 0 ? 0 : config.RebroadcasterPort + i;
            try
            {
                endpoints.Add(new RbUdpEndpoint(new IPEndPoint(bindIp, port), new IPEndPoint(advertisedIp, port)));
            }
            catch (SocketException e)
            {
                Log.Error("rb", $"Rebroadcaster : port UDP {config.ListenAddress}:{port} indisponible : {e.Message}");
            }
        }
        if (endpoints.Count == 0)
            Log.Error("rb", "Rebroadcaster indisponible (aucun port UDP) : ancien mode (un joueur héberge).");
        return new RebroadcasterService(config, state, endpoints.ToArray());
    }

    public bool Enabled => _endpoints.Length > 0;

    public RbUdpEndpoint? Endpoint => _endpoints.Length > 0 ? _endpoints[0] : null;

    public IReadOnlyList<RbUdpEndpoint> Endpoints => _endpoints;

    public TimeSpan EmptyGameTimeout { get; set; } = TimeSpan.FromSeconds(90);

    public TimeSpan CreatorReservation { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan MaintenanceInterval { get; set; } = TimeSpan.FromSeconds(10);

    public void Start()
    {
        if (!Enabled || _started) return;
        _started = true;
        foreach (var endpoint in _endpoints) endpoint.Start();
        _ = Task.Run(MaintenanceLoop);
    }

    public void Dispose()
    {
        _cts.Cancel();
        foreach (var endpoint in _endpoints) endpoint.Dispose();
    }

    public IReadOnlyList<GameServer> MatchPlayNow(PlasmaSession session, string partition, string platform,
        PlayNowRequest request, out bool created)
    {
        if (!Enabled) throw new InvalidOperationException("Rebroadcaster désactivé.");
        lock (_matchLock)
        {
            created = false;
            if (request.IsCreate)
            {
                var waiting = FindWaitingGamesForCreate(partition, session.UserId, request);
                if (waiting.Count > 0 && _config.RebroadcasterCreateJoinsWaitingGame)
                {
                    var target = waiting[0];
                    Log.Info("rb", $"« Créer » de {session.Username} ({request.SessionType}) : la partie RB GID={target.Gid} " +
                                   $"\"{target.Name}\" attend des joueurs ({Describe(target)}) → JOIN ; il y prendra le PID " +
                                   "suivant, l'hôte du salon ne change pas (option RebroadcasterCreateMode=\"New\" pour une " +
                                   "partie neuve à chaque « Créer », comme EA)");
                    return [target];
                }
                if (waiting.Count > 0)
                    Log.Warn("rb", $"« Créer » de {session.Username} : partie NEUVE (RebroadcasterCreateMode=\"New\") alors que " +
                                   $"{string.Join(", ", waiting.Select(g => $"GID={g.Gid} \"{g.Name}\" ({Describe(g)})"))} attend des " +
                                   "joueurs : salons séparés. Pour jouer ensemble : « Créer » sur un PC, « Rechercher » sur les autres.");
                else
                    WarnIfOthersWaiting(partition, session, request);
                created = true;
                return [CreateGame(partition, platform, request, session, bySearch: false)];
            }

            var candidates = FindJoinableGames(partition, session.UserId, request, forList: request.IsList);
            if (candidates.Count > 0)
                return request.IsList ? candidates : [candidates[0]];
            if (!_config.RebroadcasterSearchCreatesGame)
                return [];

            created = true;
            return [CreateGame(partition, platform, request, session, bySearch: true)];
        }
    }

    public IReadOnlyList<GameServer> FindJoinableGames(string partition, ulong uid, PlayNowRequest request, bool forList)
    {
        var now = DateTime.UtcNow;
        return _state.GetPartitionGames(partition)
            .Where(g => g.Rb is { IsShutdown: false } && g.CanJoin)
            .Where(g => Get(g, "JOIN", "O") != "C")
            .Where(g => g.ConnectedPlayers.Count < MaxPlayers(g))
            .Where(g => g.ReservedForUid == 0 || g.ReservedForUid == uid || now >= g.ReservedUntilUtc)
            .Where(g => !g.ConnectedPlayers.ContainsKey(uid))
            .Where(g => forList || (!g.CreatedBySearch && g.ConnectedPlayers.Count > 0))
            .Where(g => MatchesFilters(g, request.GameFilters))
            .OrderByDescending(g => g.ConnectedPlayers.Count)
            .ThenBy(g => g.CreatedUtc)
            .ToList();
    }

    public static readonly IReadOnlySet<string> StrictFilterAttributes =
        new HashSet<string>(StringComparer.Ordinal) { "version", "U-Private", "U-Ranked", "U-TitleVersionFilter" };

    public IReadOnlyList<GameServer> FindWaitingGamesForCreate(string partition, ulong uid, PlayNowRequest request)
    {
        if (request.GameFilters.TryGetValue("U-Private", out var wantsPrivate) && wantsPrivate != "0") return [];
        var strict = request with { GameFilters = StrictFilters(request) };
        return FindJoinableGames(partition, uid, strict, forList: false)
            .Where(g => g.Rb!.LobbyHostPid is not null)
            .ToList();
    }

    private static Dictionary<string, string> StrictFilters(PlayNowRequest request) =>
        request.GameFilters.Where(f => StrictFilterAttributes.Contains(f.Key))
            .ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);

    private void WarnIfOthersWaiting(string partition, PlasmaSession session, PlayNowRequest request)
    {
        var wantsPrivate = request.GameFilters.TryGetValue("U-Private", out var p) && p != "0";
        var strict = StrictFilters(request);
        var reasons = new List<string>();
        foreach (var g in _state.GetPartitionGames(partition))
        {
            if (g.Rb is not { IsShutdown: false } rb || !g.CanJoin || g.CreatedBySearch || g.ConnectedPlayers.IsEmpty
                || g.ConnectedPlayers.ContainsKey(session.UserId)) continue;
            var mismatch = strict.FirstOrDefault(f => !MatchesFilters(g, new Dictionary<string, string> { [f.Key] = f.Value }));
            var why = wantsPrivate ? "« Créer » d'une partie privée"
                : rb.LobbyHostPid is null ? "son créateur n'a pas encore fini d'entrer côté RB (UDP)"
                : Get(g, "JOIN", "O") == "C" ? "course en cours (JOIN=C)"
                : g.ConnectedPlayers.Count >= MaxPlayers(g) ? "pleine"
                : mismatch.Key is not null ? $"{GameKey(mismatch.Key)} : partie {Get(g, GameKey(mismatch.Key), "?")}, demandé {mismatch.Value}"
                : null;
            if (why is not null) reasons.Add($"GID={g.Gid} \"{g.Name}\" ({why})");
        }
        if (reasons.Count > 0)
            Log.Warn("rb", $"« Créer » de {session.Username} : partie NEUVE, il n'entre dans aucune partie existante : " +
                           string.Join(", ", reasons));
    }

    private static string Describe(GameServer game) =>
        $"{game.ConnectedPlayers.Count}/{MaxPlayers(game)} joueur(s), hôte du salon PID {game.Rb?.LobbyHostPid?.ToString() ?? "?"}";

    public static bool MatchesFilters(GameServer game, IReadOnlyDictionary<string, string> filters)
    {
        foreach (var (attribute, wanted) in filters)
        {
            if (!game.Data.TryGetValue(GameKey(attribute), out var actual) || string.IsNullOrEmpty(actual)) continue;
            if (!wanted.Split('|').Contains(actual, StringComparer.Ordinal)) return false;
        }
        return true;
    }

    public GameServer CreateGame(string partition, string platform, PlayNowRequest request, PlasmaSession creator, bool bySearch)
    {
        if (!Enabled) throw new InvalidOperationException("Rebroadcaster désactivé.");
        var endpoint = _endpoints[(int)((uint)Interlocked.Increment(ref _nextEndpoint) % (uint)_endpoints.Length)];

        var name = string.IsNullOrWhiteSpace(request.Name) ? creator.Username : request.Name;
        if (string.IsNullOrWhiteSpace(name)) name = "NFS Shift";
        var maxPlayers = request.IsCreate && request.PoolMaxPlayers is >= 2 and <= 32
            ? request.PoolMaxPlayers
            : Math.Clamp(_config.RebroadcasterMaxPlayers, 2, 32);
        var rbPort = endpoint.AdvertisedEndPoint.Port.ToString();
        var rbIp = endpoint.AdvertisedEndPoint.Address.ToString();

        var game = new GameServer
        {
            Gid = _state.NextGid(),
            Lid = 257,
            Name = name,
            Platform = string.IsNullOrEmpty(platform) ? "pc" : platform,
            PartitionId = partition,
            CanJoin = true,
            PidCounter = 0,
            CreatedBySearch = bySearch,
            ReservedForUid = bySearch ? 0 : creator.UserId,
            ReservedUntilUtc = DateTime.UtcNow + CreatorReservation,
        };
        game.Uid = RbUdpEndpoint.AutoHostUidBase + (ulong)game.Gid;

        var data = game.Data;
        data["NAME"] = name;
        data["TYPE"] = "G";
        data["JOIN"] = "O";
        data["MAX-PLAYERS"] = maxPlayers.ToString();
        data["TICKET"] = _state.NextTicket().ToString();
        data["HXFR"] = "0";
        data["PORT"] = rbPort;
        data["INT-IP"] = rbIp;
        data["INT-PORT"] = rbPort;
        data["B-numObservers"] = "0";
        data["B-maxObservers"] = "0";
        data["B-version"] = RbVersion;
        foreach (var (attribute, value) in request.GameFilters)
            if (!value.Contains('|')) data[GameKey(attribute)] = value;

        game.Rb = endpoint.CreateGame(new RbGameSettings
        {
            Gid = game.Gid,
            Lid = game.Lid,
            HostUid = game.Uid,
            Ekey = game.Ekey,
            Name = name,
            MaxPlayers = maxPlayers,
            MeshMode = (sbyte)Math.Clamp(_config.RebroadcasterMeshMode, sbyte.MinValue, sbyte.MaxValue),
        });
        Wire(game);
        _state.AddGame(game);

        Log.Info("rb", $"Partie RB GID={game.Gid} \"{name}\" créée pour {creator.Username} " +
                       $"({(bySearch ? "recherche sans résultat" : request.SessionType)}), {maxPlayers} places, " +
                       $"HUID {game.Uid}, RB {endpoint.AdvertisedEndPoint}, TICKET {data["TICKET"]}" +
                       (request.GameFilters.Count > 0 ? $", filtres {string.Join(" ", request.GameFilters.Select(f => $"{f.Key}={f.Value}"))}" : ""));
        return game;
    }

    public RbAdmission Admit(GameServer game, PlasmaSession session)
    {
        var rb = game.Rb;
        if (rb is null || rb.IsShutdown) return RbAdmission.Refused("partie terminée");

        lock (game)
        {
            var rejoin = game.ConnectedPlayers.ContainsKey(session.UserId);
            if (!rejoin && game.ConnectedPlayers.Count >= MaxPlayers(game)) return RbAdmission.Refused("partie pleine");
            if (!rejoin && Get(game, "JOIN", "O") == "C" && game.ReservedForUid != session.UserId)
                return RbAdmission.Refused("partie fermée (JOIN=C)");

            var pid = Interlocked.Increment(ref game.PidCounter);
            try
            {
                rb.AddExpectedPlayer(session.UserId, pid, Get(game, "TICKET", "0"), session.Username);
            }
            catch (InvalidOperationException e)
            {
                return RbAdmission.Refused(e.Message);
            }

            game.PlayerPids[session.UserId] = pid;
            game.ConnectedPlayers[session.UserId] = session;
            session.Pid = pid;
            if (game.ReservedForUid == session.UserId) game.ReservedForUid = 0;
            game.LastActivityUtc = DateTime.UtcNow;
            Log.Info("rb", $"GID={game.Gid} : {session.Username} (uid {session.UserId}) admis, PID {pid}" +
                           $"{(rejoin ? " (nouvel EGAM)" : "")} ; {game.ConnectedPlayers.Count}/{MaxPlayers(game)} joueur(s)");
            return new RbAdmission(true, pid, "");
        }
    }

    public bool RemovePlayer(GameServer game, ulong uid, string why)
    {
        var rb = game.Rb;
        if (rb is null) return false;
        if (rb.RemovePlayer(uid))
        {
            Log.Info("rb", $"GID={game.Gid} : joueur {uid} retiré ({why})");
            return true;
        }

        lock (game)
        {
            var removed = game.PlayerPids.TryRemove(uid, out _) | game.ConnectedPlayers.TryRemove(uid, out _);
            if (removed)
            {
                game.LastActivityUtc = DateTime.UtcNow;
                Log.Info("rb", $"GID={game.Gid} : joueur {uid} retiré de Theater ({why})");
            }
            RemoveIfEmpty(game, "plus aucun joueur");
            return removed;
        }
    }

    public bool RemovePlayerByPid(GameServer game, int pid, string why)
    {
        var uid = game.PlayerPids.FirstOrDefault(kv => kv.Value == pid).Key;
        return uid != 0 && RemovePlayer(game, uid, why);
    }

    public void LeaveOtherGames(PlasmaSession session, string why)
    {
        foreach (var game in _state.GetGames().Where(g => g.IsRebroadcaster && g.PlayerPids.ContainsKey(session.UserId)))
            RemovePlayer(game, session.UserId, why);
    }

    public void RemoveGame(GameServer game, string why)
    {
        lock (game)
        {
            game.CanJoin = false;
            _state.RemoveGame(game);
        }
        var rb = game.Rb;
        if (rb is null || rb.IsShutdown) return;
        rb.Shutdown();
        Log.Info("rb", $"Partie RB GID={game.Gid} \"{game.Name}\" retirée : {why}");
    }

    public static int PidIn(GameServer game, ulong uid) => game.PlayerPids.GetValueOrDefault(uid);

    public static string HostName(GameServer game) => $"RB-{game.Gid}";

    private void Wire(GameServer game)
    {
        var rb = game.Rb!;
        rb.OnPlayerConnected += (_, p) =>
        {
            game.LastActivityUtc = DateTime.UtcNow;
            Log.Info("rb", $"GID={game.Gid} : {p.Name} (PID {p.Pid}) est entré dans la partie (join-complete), depuis {p.EndPoint}");
        };
        rb.OnPlayerLeft += (_, p, reason) => OnPlayerLeft(game, p, reason);
        rb.OnGameEmpty += _ =>
        {
            lock (game) RemoveIfEmpty(game, "le dernier joueur est parti");
        };
        rb.OnJoinModeChanged += (_, pid, open) =>
        {
            game.Data["JOIN"] = open ? "O" : "C";
            Log.Info("rb", $"GID={game.Gid} : JOIN={(open ? "O" : "C")} (SetJoinMode du PID {pid})");
        };
        rb.OnAttributesChanged += (_, pid, attributes) =>
        {
            foreach (var (key, value) in attributes) game.Data[GameKey(key)] = value;
            Log.Info("rb", $"GID={game.Gid} : attributs du PID {pid} : " +
                           string.Join(" ", attributes.Select(a => $"{GameKey(a.Key)}={a.Value}")));
        };
    }

    private void OnPlayerLeft(GameServer game, RbPlayerInfo player, RbLeaveReason reason)
    {
        lock (game)
        {
            if (game.PlayerPids.TryGetValue(player.Uid, out var pid) && pid == player.Pid)
            {
                game.PlayerPids.TryRemove(player.Uid, out _);
                game.ConnectedPlayers.TryRemove(player.Uid, out _);
            }
            game.LastActivityUtc = DateTime.UtcNow;
            Log.Info("rb", $"GID={game.Gid} : {player.Name} (PID {player.Pid}) a quitté la partie ({reason}) ; " +
                           $"{game.ConnectedPlayers.Count} joueur(s) restant(s)");
            RemoveIfEmpty(game, $"plus aucun joueur ({player.Name} : {reason})");
        }
    }

    private void RemoveIfEmpty(GameServer game, string why)
    {
        var rb = game.Rb;
        if (rb is null || rb.IsShutdown) return;
        if (!game.ConnectedPlayers.IsEmpty || rb.GetPlayers().Count > 0) return;
        if (game.ReservedForUid != 0 && DateTime.UtcNow < game.ReservedUntilUtc) return;
        RemoveGame(game, why);
    }

    private async Task MaintenanceLoop()
    {
        var lastIn = new long[_endpoints.Length];
        var lastOut = new long[_endpoints.Length];
        var lastStats = DateTime.UtcNow;
        while (!_cts.IsCancellationRequested)
        {
            try { await Task.Delay(MaintenanceInterval, _cts.Token); }
            catch (OperationCanceledException) { break; }
            try
            {
                Maintain();
                if (DateTime.UtcNow - lastStats >= TimeSpan.FromSeconds(30))
                {
                    lastStats = DateTime.UtcNow;
                    for (var i = 0; i < _endpoints.Length; i++)
                    {
                        var stats = _endpoints[i].Stats;
                        if (stats.DatagramsIn == lastIn[i] && stats.DatagramsOut == lastOut[i]) continue;
                        lastIn[i] = stats.DatagramsIn;
                        lastOut[i] = stats.DatagramsOut;
                        Log.Info("rb", $"RB {_endpoints[i].LocalEndPoint} : {stats} ; {_endpoints[i].GetGames().Count} partie(s) RB sur ce port");
                    }
                }
            }
            catch (Exception e)
            {
                Log.Error("rb", $"Ménage du RB : {e}");
            }
        }
    }

    public void Maintain()
    {
        var now = DateTime.UtcNow;
        foreach (var game in _state.GetGames().Where(g => g.IsRebroadcaster))
        {
            var rb = game.Rb!;
            if (rb.IsShutdown)
            {
                _state.RemoveGame(game);
                continue;
            }

            lock (game)
            {
                var rbUids = rb.GetPlayers().Select(p => p.Uid).ToHashSet();
                foreach (var uid in game.PlayerPids.Keys.Where(u => !rbUids.Contains(u)).ToList())
                {
                    game.PlayerPids.TryRemove(uid, out _);
                    game.ConnectedPlayers.TryRemove(uid, out _);
                    Log.Debug("rb", $"GID={game.Gid} : joueur {uid} absent du RB, retiré de Theater");
                }
                if (rbUids.Count == 0 && game.ConnectedPlayers.IsEmpty && now - game.LastActivityUtc >= EmptyGameTimeout
                    && (game.ReservedForUid == 0 || now >= game.ReservedUntilUtc))
                    RemoveGame(game, $"vide depuis {(int)(now - game.LastActivityUtc).TotalSeconds} s");
            }
        }
    }

    public static string GameKey(string attribute) => attribute.StartsWith("B-", StringComparison.Ordinal) ? attribute : "B-" + attribute;

    public static int MaxPlayers(GameServer game) =>
        int.TryParse(Get(game, "MAX-PLAYERS", ""), out var max) && max > 0 ? max : 8;

    private static string Get(GameServer game, string key, string fallback)
    {
        var v = game.Data.GetValueOrDefault(key);
        return string.IsNullOrEmpty(v) ? fallback : v;
    }

    private static IPAddress ResolveIPv4(string address)
    {
        if (IPAddress.TryParse(address, out var ip)) return ip;
        return Dns.GetHostAddresses(address).First(a => a.AddressFamily == AddressFamily.InterNetwork);
    }
}
