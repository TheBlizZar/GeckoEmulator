using System.Collections.Concurrent;
using GeckoEmulator.Protocol;
using GeckoEmulator.Rebroadcaster;
using GeckoEmulator.Shared;

namespace GeckoEmulator.Theater;

public sealed class TheaterHandler
{
    private const int LobbyId = 257;

    private readonly PacketStream _conn;
    private readonly ServerState _state;
    private readonly RelayService _relay;
    private readonly RebroadcasterService? _rb;
    private readonly string _scope;
    private readonly string _remoteAddress;
    private readonly Dictionary<string, Func<Packet, Task>> _handlers;

    private PlasmaSession? _session;
    private string _platform = "pc";
    private long? _ubraTid;

    public TheaterHandler(PacketStream conn, ServerState state, RelayService relay, string scope, string remoteAddress,
        RebroadcasterService? rb = null)
    {
        _conn = conn;
        _state = state;
        _relay = relay;
        _rb = rb;
        _scope = scope;
        _remoteAddress = remoteAddress;

        _handlers = new()
        {
            ["CONN"] = HandleConn,
            ["USER"] = HandleUser,
            ["CGAM"] = HandleCgam,
            ["GDAT"] = HandleGdat,
            ["GLST"] = HandleGlst,
            ["LLST"] = HandleLlst,
            ["EGAM"] = HandleEgam,
            ["EGRS"] = HandleEgrs,
            ["ECNL"] = HandleEcnl,
            ["RGAM"] = HandleRgam,
            ["UGAM"] = HandleUgam,
            ["UGDE"] = HandleUgde,
            ["PENT"] = HandlePent,
            ["PLVT"] = HandlePlvt,
            ["PCNT"] = HandlePcnt,
            ["UPLA"] = HandleUpla,
            ["UBRA"] = HandleUbra,
            ["PING"] = HandlePing,
        };
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var keepAliveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = KeepAliveAsync(keepAliveCts.Token);
        try
        {
            await foreach (var packet in _conn.ReceiveAsync(ct))
                await Dispatch(packet);
        }
        catch (Exception e)
        {
            Log.Error(_scope, $"Erreur Theater : {e.Message}");
        }
        finally
        {
            keepAliveCts.Cancel();
        }

        if (_session is not null)
        {
            var hosted = _state.GetServerByHost(_session.UserId);
            if (hosted is not null) _state.RemoveGame(hosted);
        }
        Log.Info(_scope, "Connexion Theater fermée.");
    }

    private async Task Dispatch(Packet packet)
    {
        if (_handlers.TryGetValue(packet.Type, out var handler))
        {
            await handler(packet);
        }
        else
        {
            Log.Warn(_scope, $"Theater inconnu : {packet.Type} -> {Log.FormatPacket("", packet)}");
            await EchoTid(packet);
        }
    }

    private async Task HandleConn(Packet request)
    {
        _platform = request["PLAT"].ToLowerInvariant();
        if (string.IsNullOrEmpty(_platform)) _platform = "pc";

        await _conn.SendAsync(new Packet("CONN", TheaterTransmissionType.OkResponse, 0, new()
        {
            ["TIME"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(),
            ["TID"] = request["TID"],
            ["activityTimeoutSecs"] = "0",
            ["PROT"] = request["PROT"],
        }));
    }

    private async Task HandleUser(Packet request)
    {
        var lkey = request["LKEY"];
        _session = _state.GetByLkey(lkey);

        if (_session is null)
        {
            Log.Warn(_scope, $"USER avec LKEY inconnue ({lkey}) — session Theater isolée.");
            _session = new PlasmaSession
            {
                Lkey = lkey,
                Username = request["NAME"],
                UserId = _state.NextUserId(),
                Pid = _state.NextPid(),
            };
        }

        _session.TheaterConn = _conn;
        _session.TheaterRemoteAddress = _remoteAddress;

        await _conn.SendAsync(new Packet("USER", TheaterTransmissionType.OkResponse, 0, new()
        {
            ["NAME"] = _session.Username,
            ["TID"] = request["TID"],
        }));
    }

    private async Task HandleCgam(Packet request)
    {
        if (_session is null) { await Error(request, "bpar"); return; }

        var name = request["NAME"];
        if (string.IsNullOrWhiteSpace(name)) name = _session.Username;
        if (string.IsNullOrWhiteSpace(name)) { await Error(request, "bpar"); return; }

        if (_state.GetServerByHost(_session.UserId) is { } existing)
            _state.RemoveGame(existing);

        var data = new Dictionary<string, string>(request.Data)
        {
            ["HXFR"] = "0",
            ["TICKET"] = _state.NextTicket().ToString(),
        };
        data["NAME"] = name;
        if (!data.ContainsKey("MAX-PLAYERS")) data["MAX-PLAYERS"] = "8";

        var game = new GameServer
        {
            Gid = _state.NextGid(),
            Lid = LobbyId,
            Uid = _session.UserId,
            Name = name,
            Platform = _platform,
            PartitionId = _session.PartitionId,
            HostTheaterConn = _conn,
            HostRemoteAddress = _remoteAddress,
            CanJoin = true,
            Data = new ConcurrentDictionary<string, string>(data),
        };
        _state.AddGame(game);
        Log.Info(_scope, $"Partie créée : '{name}' GID={game.Gid} par {_session.Username}");
        _relay.RegisterPlayer(_session.UserId, _remoteAddress, game.Gid);
        _relay.CaptureGame(game);

        await _conn.SendAsync(new Packet("CGAM", TheaterTransmissionType.OkResponse, 0, new()
        {
            ["TID"] = request["TID"],
            ["MAX-PLAYERS"] = game.Data["MAX-PLAYERS"],
            ["EKEY"] = game.Ekey,
            ["UGID"] = game.Ugid,
            ["JOIN"] = D(game, "JOIN", "O"),
            ["LID"] = game.Lid.ToString(),
            ["SECRET"] = game.Secret,
            ["J"] = D(game, "JOIN", "O"),
            ["GID"] = game.Gid.ToString(),
            ["HXFR"] = "0",
        }));
    }

    private async Task HandleGlst(Packet request)
    {
        if (_session is null) { await Error(request, "ngam"); return; }

        var games = _state.GetPartitionGames(_session.PartitionId)
            .Where(x => x.CanJoin)
            .OrderByDescending(x => x.ConnectedPlayers.Count)
            .ToList();

        await _conn.SendAsync(new Packet("GLST", TheaterTransmissionType.OkResponse, 0, new()
        {
            ["TID"] = request["TID"],
            ["LID"] = request["LID"],
            ["LOBBY-NUM-GAMES"] = games.Count.ToString(),
            ["LOBBY-MAX-GAMES"] = "100",
            ["FAVORITE-GAMES"] = "0",
            ["FAVORITE-PLAYERS"] = "0",
            ["NUM-GAMES"] = games.Count.ToString(),
        }));

        foreach (var game in games)
            await SendGameData(request, game);
    }

    private async Task HandleLlst(Packet request)
    {
        if (_session is null) { await Error(request, "ngam"); return; }

        await _conn.SendAsync(new Packet("LLST", TheaterTransmissionType.OkResponse, 0, new()
        {
            ["TID"] = request["TID"],
            ["NUM-LOBBIES"] = "1",
        }));

        await _conn.SendAsync(new Packet("LDAT", TheaterTransmissionType.OkResponse, 0, new()
        {
            ["TID"] = request["TID"],
            ["LID"] = LobbyId.ToString(),
            ["PASSING"] = "1",
            ["NAME"] = _session.PartitionId.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.ToLower() ?? "nfsps2",
            ["LOCALE"] = "en_US",
            ["MAX-GAMES"] = "1000",
            ["FAVORITE-GAMES"] = "0",
            ["FAVORITE-PLAYERS"] = "0",
            ["NUM-GAMES"] = _state.GetPartitionGames(_session.PartitionId).Length.ToString(),
        }));
    }

    private async Task HandleGdat(Packet request)
    {
        if (_session is null) { await Error(request, "ngam"); return; }

        if (!long.TryParse(request["GID"], out var gid))
        {
            if (request["TYPE"] == "G") { await HandleGlst(request); return; }
            await Error(request, "ngam");
            return;
        }

        var game = _state.GetGameByGid(_session.PartitionId, gid);
        if (game is null) { await Error(request, "ngam"); return; }

        await SendGameData(request, game);
        await SendGdet(request, game);
        await SendPdats(request, game);
    }

    private async Task SendPdats(Packet request, GameServer game)
    {
        foreach (var player in game.ConnectedPlayers.Values)
        {
            await _conn.SendAsync(new Packet("PDAT", TheaterTransmissionType.OkResponse, 0, new()
            {
                ["TID"] = request["TID"],
                ["LID"] = game.Lid.ToString(),
                ["GID"] = game.Gid.ToString(),
                ["PID"] = (game.IsRebroadcaster ? RebroadcasterService.PidIn(game, player.UserId) : player.Pid).ToString(),
                ["NAME"] = player.Username,
                ["UID"] = player.UserId.ToString(),
            }));
        }
    }

    private async Task SendGameData(Packet request, GameServer game)
    {
        var rbEndPoint = game.Rb?.EndPoint;
        var response = new Dictionary<string, string>
        {
            ["TID"] = request["TID"],
            ["LID"] = string.IsNullOrEmpty(request["LID"]) ? game.Lid.ToString() : request["LID"],
            ["GID"] = game.Gid.ToString(),
            ["HU"] = (game.Rb?.HostUid ?? game.Uid).ToString(),
            ["HN"] = game.IsRebroadcaster ? RebroadcasterService.HostName(game) : game.Name,
            ["I"] = rbEndPoint?.Address.ToString() ?? game.HostRemoteAddress,
            ["P"] = rbEndPoint?.Port.ToString() ?? D(game, "PORT", "0"),
            ["N"] = game.Name.Replace("\"", ""),
            ["AP"] = game.ConnectedPlayers.Count.ToString(),
            ["MP"] = D(game, "MAX-PLAYERS", "8"),
            ["JP"] = "0",
            ["PL"] = game.Platform,
            ["PW"] = "0",
            ["QP"] = "0",
            ["TYPE"] = D(game, "TYPE", "G"),
            ["J"] = D(game, "JOIN", "O"),
            ["B-version"] = D(game, "B-version", "1"),
            ["B-numObservers"] = D(game, "B-numObservers", "0"),
            ["B-maxObservers"] = D(game, "B-maxObservers", "0"),
            ["F"] = "0",
            ["NF"] = "0",
        };

        foreach (var (key, value) in game.Data)
            if (key.StartsWith("B-U-") && value is not null) response[key] = value;

        await _conn.SendAsync(new Packet("GDAT", TheaterTransmissionType.OkResponse, 0, response));
    }

    private async Task SendGdet(Packet request, GameServer game)
    {
        var response = new Dictionary<string, string>
        {
            ["LID"] = game.Lid.ToString(),
            ["GID"] = game.Gid.ToString(),
            ["TID"] = request["TID"],
            ["UGID"] = game.Ugid,
        };

        var maxPlayers = int.TryParse(D(game, "MAX-PLAYERS", "8"), out var mp) ? mp : 8;
        for (var i = 0; i < maxPlayers; i++)
        {
            var key = $"D-pdat{i:D2}";
            if (!game.Data.TryGetValue(key, out var pdat) || string.IsNullOrEmpty(pdat)) break;
            response[key] = pdat;
        }

        await _conn.SendAsync(new Packet("GDET", TheaterTransmissionType.OkResponse, 0, response));
    }

    private async Task HandleEgam(Packet request)
    {
        if (_session is null) { await Error(request, "ngam"); return; }

        GameServer? game = null;
        if (long.TryParse(request["GID"], out var gid) && gid > 0)
            game = _state.GetGameByGid(_session.PartitionId, gid);
        else if (ulong.TryParse(request["UID"], out var hostUid) && hostUid > 0)
            game = _state.FindGameWithPlayerByUid(_session.PartitionId, hostUid);
        else if (!string.IsNullOrEmpty(request["USER"]))
            game = _state.FindGameWithPlayer(_session.PartitionId, request["USER"]);

        if (game is null) { await Error(request, "ngam"); return; }
        if (game.IsRebroadcaster) { await HandleEgamRebroadcaster(request, game); return; }
        if (game.HostTheaterConn is null) { await Error(request, "ngam"); return; }

        _session.EgamTid = long.TryParse(request["TID"], out var tid) ? tid : 0;

        if (game.Uid == _session.UserId)
            _session.Pid = 2;
        else if (_session.CreatorJoinGid == game.Gid && game.ElectionPid == 0)
            _session.Pid = game.ElectionPid = 1;
        else
            _session.Pid = Interlocked.Increment(ref game.PidCounter);
        game.Queue[_session.Pid] = _session;

        var joinerIp = PreferLan(_session.TheaterRemoteAddress, request["R-INT-IP"]);
        string joinerExtIp = joinerIp, joinerExtPort = request["PORT"];
        string joinerIntIp = request["R-INT-IP"], joinerIntPort = request["R-INT-PORT"];

        var isHostSelf = game.Uid == _session.UserId;
        _relay.RegisterPlayer(_session.UserId, joinerIp, game.Gid);
        if (_relay.Enabled && !isHostSelf)
        {
            var relayPort = _relay.PortFor(_session.UserId).ToString();
            joinerExtIp = joinerIntIp = _relay.Address;
            joinerExtPort = joinerIntPort = relayPort;
            Log.Info(_scope, $"Relais : {_session.Username} (PID {_session.Pid}) annoncé à l'hôte en {_relay.Address}:{relayPort}");
        }

        await game.HostTheaterConn.SendAsync(new Packet("EGRQ", TheaterTransmissionType.OkResponse, 0, new()
        {
            ["R-INT-PORT"] = joinerIntPort,
            ["R-INT-IP"] = joinerIntIp,
            ["PORT"] = joinerExtPort,
            ["NAME"] = _session.Username,
            ["PTYPE"] = request["PTYPE"],
            ["TICKET"] = D(game, "TICKET", "0"),
            ["PID"] = _session.Pid.ToString(),
            ["UID"] = _session.UserId.ToString(),
            ["LID"] = game.Lid.ToString(),
            ["GID"] = game.Gid.ToString(),
            ["IP"] = joinerExtIp,
        }));
    }

    private async Task HandleEgamRebroadcaster(Packet request, GameServer game)
    {
        var session = _session!;
        var admission = _rb is { Enabled: true }
            ? _rb.Admit(game, session)
            : RbAdmission.Refused("rebroadcaster désactivé");
        if (!admission.Allowed)
        {
            Log.Info(_scope, $"EGAM de {session.Username} sur la partie RB GID={game.Gid} refusé : {admission.Reason}");
            await _conn.SendAsync(new Packet("EGAM", TheaterTransmissionType.OkResponse, 0, new()
            {
                ["TID"] = request["TID"],
                ["LID"] = game.Lid.ToString(),
                ["GID"] = game.Gid.ToString(),
                ["ALLOWED"] = "0",
            }));
            return;
        }

        var rb = game.Rb!;
        var ip = rb.EndPoint.Address.ToString();
        var port = rb.EndPoint.Port.ToString();
        await _conn.SendAsync(new Packet("EGAM", TheaterTransmissionType.OkResponse, 0, new()
        {
            ["TID"] = request["TID"],
            ["LID"] = game.Lid.ToString(),
            ["GID"] = game.Gid.ToString(),
            ["ALLOWED"] = "1",
        }));
        await _conn.SendAsync(new Packet("EGEG", TheaterTransmissionType.OkResponse, 0, new()
        {
            ["PL"] = game.Platform,
            ["TICKET"] = D(game, "TICKET", "0"),
            ["PID"] = admission.Pid.ToString(),
            ["P"] = port,
            ["HUID"] = rb.HostUid.ToString(),
            ["INT-PORT"] = port,
            ["EKEY"] = game.Ekey,
            ["INT-IP"] = ip,
            ["UGID"] = game.Ugid,
            ["I"] = ip,
            ["LID"] = game.Lid.ToString(),
            ["GID"] = game.Gid.ToString(),
        }));
        Log.Info(_scope, $"{session.Username} entre dans la partie RB GID={game.Gid} : PID {admission.Pid}, RB {ip}:{port}, HUID {rb.HostUid}");
    }

    private async Task HandleEgrs(Packet request)
    {
        await _conn.SendAsync(new Packet("EGRS", TheaterTransmissionType.OkResponse, 0, new()
        {
            ["TID"] = request["TID"],
        }));

        if (_session is null || !long.TryParse(request["GID"], out var gid)) return;
        var game = _state.GetGameByGid(_session.PartitionId, gid);
        if (game is null) return;

        if (!int.TryParse(request["PID"], out var pid)) return;
        if (!game.Queue.TryRemove(pid, out var player) || player.TheaterConn is null) return;

        var allowed = request["ALLOWED"];
        var egamResp = new Dictionary<string, string>
        {
            ["TID"] = player.EgamTid.ToString(),
            ["LID"] = game.Lid.ToString(),
            ["GID"] = game.Gid.ToString(),
            ["ALLOWED"] = allowed,
        };
        if (allowed != "1") egamResp["REASON"] = request["REASON"];
        await player.TheaterConn.SendAsync(new Packet("EGAM", TheaterTransmissionType.OkResponse, 0, egamResp));

        if (allowed != "1") return;

        game.ConnectedPlayers[player.UserId] = player;

        var hostIp = PreferLan(game.HostRemoteAddress, D(game, "INT-IP", ""));
        string hostExtIp = hostIp, hostExtPort = D(game, "PORT", "0");
        string hostIntIp = D(game, "INT-IP", hostIp), hostIntPort = D(game, "INT-PORT", D(game, "PORT", "0"));

        if (_relay.Enabled && player.UserId != game.Uid)
        {
            var relayPort = _relay.PortFor(game.Uid).ToString();
            hostExtIp = hostIntIp = _relay.Address;
            hostExtPort = hostIntPort = relayPort;
            Log.Info(_scope, $"Relais : hôte de GID={game.Gid} annoncé à {player.Username} en {_relay.Address}:{relayPort}");
        }

        await player.TheaterConn.SendAsync(new Packet("EGEG", TheaterTransmissionType.OkResponse, 0, new()
        {
            ["PL"] = game.Platform,
            ["TICKET"] = D(game, "TICKET", "0"),
            ["PID"] = pid.ToString(),
            ["P"] = hostExtPort,
            ["HUID"] = game.Uid.ToString(),
            ["INT-PORT"] = hostIntPort,
            ["EKEY"] = game.Ekey,
            ["INT-IP"] = hostIntIp,
            ["UGID"] = game.Ugid,
            ["I"] = hostExtIp,
            ["LID"] = game.Lid.ToString(),
            ["GID"] = game.Gid.ToString(),
        }));
    }

    private async Task HandleEcnl(Packet request)
    {
        if (_session is not null && _state.GetServerByHost(_session.UserId) is { } hosted
            && (!long.TryParse(request["GID"], out var reqGid) || reqGid != hosted.Gid))
        {
            _state.RemoveGame(hosted);
            Log.Info(_scope, $"Partie GID={hosted.Gid} quittée par son hôte (ECNL GID={request["GID"]}) : retirée.");
        }

        if (_session is not null && long.TryParse(request["GID"], out var gid))
        {
            var game = _state.GetGameByGid(_session.PartitionId, gid);
            if (game is { IsRebroadcaster: true })
            {
                _rb?.RemovePlayer(game, _session.UserId, "ECNL");
            }
            else if (game is not null)
            {
                if (game.Uid == _session.UserId) _state.RemoveGame(game);
                else
                {
                    game.ConnectedPlayers.TryRemove(_session.UserId, out _);
                    game.Queue.TryRemove(_session.Pid, out _);
                    ReleaseElectionPid(game, _session.Pid);
                }
            }
        }

        await _conn.SendAsync(new Packet("ECNL", TheaterTransmissionType.OkResponse, 0, new()
        {
            ["TID"] = request["TID"],
            ["LID"] = request["LID"],
            ["GID"] = request["GID"],
        }));
    }

    private async Task HandleRgam(Packet request)
    {
        await _conn.SendAsync(new Packet("RGAM", TheaterTransmissionType.OkResponse, 0, new()
        {
            ["TID"] = request["TID"],
        }));

        if (_session is not null && long.TryParse(request["GID"], out var gid))
        {
            var game = _state.GetGameByGid(_session.PartitionId, gid);
            if (game is { IsRebroadcaster: true })
                Log.Info(_scope, $"RGAM de {_session.Username} sur la partie RB GID={gid} ignoré");
            else if (game is not null) _state.RemoveGame(game);
        }
    }

    private Task HandleUgam(Packet request)
    {
        if (_session is null || !long.TryParse(request["GID"], out var gid)) return Task.CompletedTask;
        var game = _state.GetGameByGid(_session.PartitionId, gid);
        if (game is null || game.Uid != _session.UserId) return Task.CompletedTask;

        foreach (var (k, v) in request.Data) game.Data[k] = v;
        if (!string.IsNullOrWhiteSpace(request["JOIN"])) game.CanJoin = true;
        return Task.CompletedTask;
    }

    private Task HandleUgde(Packet request)
    {
        if (_session is null || !long.TryParse(request["GID"], out var gid)) return Task.CompletedTask;
        var game = _state.GetGameByGid(_session.PartitionId, gid);
        if (game is null) return Task.CompletedTask;

        foreach (var (k, v) in request.Data) game.Data[k] = v;
        if (!string.IsNullOrWhiteSpace(request["B-U-level"])) game.CanJoin = true;
        return Task.CompletedTask;
    }

    private async Task HandlePent(Packet request)
    {
        await _conn.SendAsync(new Packet("PENT", TheaterTransmissionType.OkResponse, 0, new()
        {
            ["TID"] = request["TID"],
            ["PID"] = request["PID"],
        }));
    }

    private static void ReleaseElectionPid(GameServer game, int pid)
    {
        if (game.ElectionPid != 0 && pid == game.ElectionPid)
            game.ElectionPid = 0;
    }

    private async Task HandlePlvt(Packet request)
    {
        if (_session is not null && long.TryParse(request["GID"], out var gid)
            && int.TryParse(request["PID"], out var pid))
        {
            var game = _state.GetGameByGid(_session.PartitionId, gid);
            if (game is { IsRebroadcaster: true })
            {
                if (RebroadcasterService.PidIn(game, _session.UserId) == pid)
                    _rb?.RemovePlayerByPid(game, pid, $"PLVT de {_session.Username}");
                else
                    Log.Warn(_scope, $"PLVT de {_session.Username} pour le PID {pid} de la partie RB GID={gid} ignoré (pas le sien)");
            }
            else
            {
                var player = game?.ConnectedPlayers.Values.FirstOrDefault(x => x.Pid == pid);
                if (game is not null && player is not null)
                    game.ConnectedPlayers.TryRemove(player.UserId, out _);
                if (game is not null) ReleaseElectionPid(game, pid);
            }
        }

        await _conn.SendAsync(new Packet("PLVT", TheaterTransmissionType.OkResponse, 0, new()
        {
            ["TID"] = request["TID"],
        }));
    }

    private async Task HandlePcnt(Packet request)
    {
        await _conn.SendAsync(new Packet("PCNT", TheaterTransmissionType.OkResponse, 0, new()
        {
            ["TID"] = request["TID"],
            ["LID"] = request["LID"],
            ["COUNT"] = (_session is null ? 0 : _state.GetPartitionPlayerCount(_session.PartitionId)).ToString(),
        }));
    }

    private async Task HandleUpla(Packet request)
    {
        await _conn.SendAsync(new Packet("UPLA", TheaterTransmissionType.OkResponse, 0, new()
        {
            ["TID"] = request["TID"],
        }));
    }

    private async Task HandleUbra(Packet request)
    {
        if (!long.TryParse(request["TID"], out var tid)) return;

        if (request["START"] == "1")
        {
            _ubraTid = tid;
            return;
        }

        if (_ubraTid is null) return;
        for (var i = _ubraTid.Value; i <= tid; i++)
            await _conn.SendAsync(new Packet(request.Type, TheaterTransmissionType.OkResponse, 0, new() { ["TID"] = i.ToString() }));
        _ubraTid = null;
    }

    private Task HandlePing(Packet _) => Task.CompletedTask;

    private async Task KeepAliveAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(60), ct);
                var ping = new Packet("PING", TheaterTransmissionType.Request, 0, new());
                if (!await _conn.SendAsync(ping)) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Debug(_scope, $"Keepalive Theater arrêté : {e.Message}"); }
    }

    private async Task EchoTid(Packet request)
    {
        var data = new Dictionary<string, string>();
        if (request.Data.TryGetValue("TID", out var tid)) data["TID"] = tid;
        await _conn.SendAsync(new Packet(request.Type, TheaterTransmissionType.OkResponse, 0, data));
    }

    private static string D(GameServer game, string key, string fallback)
    {
        var v = game.Data.GetValueOrDefault(key);
        return string.IsNullOrEmpty(v) ? fallback : v;
    }

    private static string PreferLan(string remoteAddress, string internalIp)
    {
        var isLoopback = string.IsNullOrEmpty(remoteAddress)
            || remoteAddress == "::1"
            || remoteAddress.StartsWith("127.");
        return isLoopback && !string.IsNullOrEmpty(internalIp) ? internalIp : remoteAddress;
    }

    private Task Error(Packet request, string code)
    {
        var id = ((uint)code[1] << 16) | ((uint)code[2] << 8) | code[3];
        var packet = new Packet(request.Type, (uint)code[0] << 24, id, new() { ["TID"] = request["TID"] });
        return _conn.SendAsync(packet);
    }
}
