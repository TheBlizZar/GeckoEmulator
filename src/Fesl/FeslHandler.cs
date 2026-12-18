using System.Globalization;
using GeckoEmulator.Protocol;
using GeckoEmulator.Rebroadcaster;
using GeckoEmulator.Shared;

namespace GeckoEmulator.Fesl;

public sealed class FeslHandler
{
    private readonly PacketStream _conn;
    private readonly ServerConfig _config;
    private readonly ServerState _state;
    private readonly RebroadcasterService? _rb;
    private readonly string _scope;
    private readonly Dictionary<string, Func<Packet, Task>> _handlers;

    private string _clientString = "";
    private string _subDomain = "";
    private string _partitionId = "";
    private PlasmaSession? _session;

    public FeslHandler(PacketStream conn, ServerConfig config, ServerState state, string scope, RebroadcasterService? rb = null)
    {
        _conn = conn;
        _config = config;
        _state = state;
        _rb = rb;
        _scope = scope;

        _handlers = new()
        {
            ["fsys/Hello"] = HandleHello,
            ["fsys/MemCheck"] = Ignore,
            ["fsys/Ping"] = Ignore,
            ["fsys/GetPingSites"] = HandleGetPingSites,
            ["fsys/Goodbye"] = HandleGoodbye,

            ["acct/NuLogin"] = HandleNuLogin,
            ["acct/Login"] = HandleLogin,
            ["acct/NuGetPersonas"] = HandleNuGetPersonas,
            ["acct/NuLoginPersona"] = HandleNuLoginPersona,
            ["acct/NuGetTos"] = HandleGetTos,
            ["acct/GetTos"] = HandleGetTos,
            ["acct/NuGetEntitlements"] = HandleGetEntitlementsEmpty,
            ["acct/NuGrantEntitlement"] = Acknowledge,
            ["acct/GetTelemetryToken"] = HandleGetTelemetryToken,
            ["acct/NuLookupUserInfo"] = HandleLookupUserInfo,
            ["acct/LookupUserInfo"] = HandleLookupUserInfo,
            ["acct/GetLockerURL"] = HandleGetLockerUrl,

            ["asso/GetAssociations"] = HandleGetAssociations,
            ["asso/AddAssociations"] = HandleAddAssociations,
            ["pres/PresenceSubscribe"] = Acknowledge,
            ["pres/SetPresenceStatus"] = Acknowledge,

            ["rank/GetStats"] = HandleGetStats,
            ["rank/GetStatsForOwners"] = Acknowledge,
            ["rank/GetRankedStatsForOwners"] = HandleGetRankedStatsForOwners,
            ["rank/GetTopN"] = HandleGetTopN,
            ["rank/UpdateStats"] = Acknowledge,

            ["xmsg/GetMessages"] = HandleGetMessages,
            ["xmsg/ModifySettings"] = Acknowledge,

            ["fltr/CheckProfanity"] = HandleCheckProfanity,

            ["pnow/Start"] = HandlePlayNow,
            ["pnow/Cancel"] = Acknowledge,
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
            Log.Error(_scope, $"Erreur FESL : {e.Message}");
        }
        finally
        {
            keepAliveCts.Cancel();
        }

        if (_session is not null) _state.RemoveSession(_session);
        Log.Info(_scope, $"Connexion FESL fermée ({(_session?.Username.Length > 0 ? _session.Username : "anonyme")}).");
    }

    private async Task Dispatch(Packet packet)
    {
        var key = $"{packet.Type}/{packet.Txn}";
        if (_handlers.TryGetValue(key, out var handler))
        {
            await handler(packet);
        }
        else
        {
            Log.Warn(_scope, $"Transaction inconnue : {key} -> {Log.FormatPacket("", packet)}");
            await Acknowledge(packet);
        }
    }

    private async Task HandleHello(Packet request)
    {
        _clientString = request["clientString"];
        _subDomain = _clientString.Split('-').FirstOrDefault()?.ToUpperInvariant() ?? "";
        _partitionId = $"/{request["sku"]}/{_subDomain}";

        var now = DateTime.UtcNow.ToString("MMM-dd-yyyy HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        var data = new Dictionary<string, string>
        {
            ["TXN"] = "Hello",
            ["domainPartition.domain"] = request["sku"],
            ["domainPartition.subDomain"] = _subDomain,
            ["activityTimeoutSecs"] = "0",
            ["curTime"] = now,
            ["theaterIp"] = _config.TheaterAddress,
            ["theaterPort"] = _config.TheaterPort.ToString(),
            ["messengerIp"] = _config.TheaterAddress,
            ["messengerPort"] = _config.MessengerPort.ToString(),
        };

        await _conn.SendAsync(new Packet("fsys", TransmissionType.SinglePacketResponse, request.Id, data));
        await SendMemCheck();
    }

    private async Task HandleGetPingSites(Packet request)
    {
        await Respond(request, new()
        {
            ["TXN"] = "GetPingSites",
            ["pingSite.[]"] = "0",
            ["minPingSitesToPing"] = "0",
        });
    }

    private async Task HandleGoodbye(Packet request)
    {
        await Respond(request, new() { ["TXN"] = request.Txn });
    }

    private async Task KeepAliveAsync(CancellationToken ct)
    {
        var tick = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(60), ct);
                tick++;
                var ping = new Packet("fsys", TransmissionType.SinglePacketRequest, 0, new() { ["TXN"] = "Ping" });
                if (!await _conn.SendAsync(ping)) break;
                if (tick % 2 == 0) await SendMemCheck();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Debug(_scope, $"Keepalive FESL arrêté : {e.Message}"); }
    }

    private async Task SendMemCheck()
    {
        await _conn.SendAsync(new Packet("fsys", TransmissionType.SinglePacketRequest, 0, new()
        {
            ["TXN"] = "MemCheck",
            ["memcheck.[]"] = "0",
            ["type"] = "0",
            ["salt"] = Random.Shared.Next(100000000, 999999999).ToString(),
        }));
    }

    private async Task HandleNuLogin(Packet request)
    {
        var nuid = request["nuid"];
        if (nuid.Contains('@')) nuid = nuid.Split('@')[0];
        if (string.IsNullOrWhiteSpace(nuid)) nuid = "Player";

        StartSession(nuid);

        await Respond(request, new()
        {
            ["TXN"] = request.Txn,
            ["nuid"] = request["nuid"],
            ["lkey"] = _session!.Lkey,
            ["profileId"] = _session.UserId.ToString(),
            ["userId"] = _session.UserId.ToString(),
        });
    }

    private async Task HandleLogin(Packet request)
    {
        var name = request["name"];
        if (string.IsNullOrWhiteSpace(name)) name = "Player";

        StartSession(name);

        await Respond(request, new()
        {
            ["TXN"] = request.Txn,
            ["name"] = _session!.Username,
            ["lkey"] = _session.Lkey,
            ["profileId"] = _session.UserId.ToString(),
            ["userId"] = _session.UserId.ToString(),
        });
    }

    private async Task HandleNuGetPersonas(Packet request)
    {
        await Respond(request, new()
        {
            ["TXN"] = request.Txn,
            ["personas.[]"] = "1",
            ["personas.0"] = _session?.Username ?? "Player",
        });
    }

    private async Task HandleNuLoginPersona(Packet request)
    {
        var name = request["name"];
        if (_session is not null && !string.IsNullOrWhiteSpace(name)) _session.Username = name;

        await Respond(request, new()
        {
            ["TXN"] = request.Txn,
            ["lkey"] = _session?.Lkey ?? "",
            ["profileId"] = _session?.UserId.ToString() ?? "0",
            ["userId"] = _session?.UserId.ToString() ?? "0",
        });
    }

    private async Task HandleGetTos(Packet request)
    {
        const string tos = "Serveur prive NFS Shift.";
        await Respond(request, new()
        {
            ["TXN"] = request.Txn,
            ["version"] = "1.0",
            ["tos"] = System.Net.WebUtility.UrlEncode(tos).Replace('+', ' '),
        });
    }

    private async Task HandleGetEntitlementsEmpty(Packet request)
    {
        await Respond(request, new() { ["TXN"] = request.Txn, ["entitlements.[]"] = "0" });
    }

    private async Task HandleGetTelemetryToken(Packet request)
    {
        await Respond(request, new()
        {
            ["TXN"] = request.Txn,
            ["telemetryToken"] = "",
            ["enabled"] = "",
            ["filters"] = "",
            ["disabled"] = "",
        });
    }

    private async Task HandleLookupUserInfo(Packet request)
    {
        var count = ParseInt(request["userInfo.[]"]);
        var data = new Dictionary<string, string> { ["TXN"] = request.Txn, ["userInfo.[]"] = count.ToString() };
        for (var i = 0; i < count; i++)
        {
            var name = request[$"userInfo.{i}.userName"];
            data[$"userInfo.{i}.userName"] = string.IsNullOrEmpty(name) ? (_session?.Username ?? "") : name;
            data[$"userInfo.{i}.userId"] = _session?.UserId.ToString() ?? "0";
            data[$"userInfo.{i}.namespace"] = "";
        }
        await Respond(request, data);
    }

    private async Task HandleGetLockerUrl(Packet request)
    {
        await Respond(request, new() { ["TXN"] = request.Txn, ["url"] = "http://127.0.0.1/locker.jsp" });
    }

    private async Task HandleGetAssociations(Packet request)
    {
        await Respond(request, new()
        {
            ["TXN"] = "GetAssociations",
            ["domainPartition.domain"] = request["domainPartition.domain"],
            ["domainPartition.subDomain"] = request["domainPartition.subDomain"],
            ["owner.id"] = _session?.UserId.ToString() ?? "0",
            ["owner.type"] = "1",
            ["owner.name"] = _session?.Username ?? "",
            ["type"] = request["type"],
            ["maxListSize"] = "100",
            ["members.[]"] = "0",
        });
    }

    private async Task HandleAddAssociations(Packet request)
    {
        var count = ParseInt(request["addRequests.[]"]);
        var data = new Dictionary<string, string>
        {
            ["TXN"] = request.Txn,
            ["domainPartition.domain"] = request["domainPartition.domain"],
            ["domainPartition.subDomain"] = request["domainPartition.subDomain"],
            ["type"] = request["type"],
            ["maxListSize"] = "100",
            ["result.[]"] = count.ToString(),
        };
        for (var i = 0; i < count; i++)
        {
            data[$"result.{i}.outcome"] = "0";
            data[$"result.{i}.owner.id"] = request[$"addRequests.{i}.owner.id"];
            data[$"result.{i}.owner.type"] = request[$"addRequests.{i}.owner.type"];
            data[$"result.{i}.member.id"] = request[$"addRequests.{i}.member.id"];
            data[$"result.{i}.member.type"] = request[$"addRequests.{i}.member.type"];
            data[$"result.{i}.mutual"] = request[$"addRequests.{i}.mutual"];
            data[$"result.{i}.listSize"] = "1";
        }
        await Respond(request, data);
    }

    private async Task HandleGetStats(Packet request)
    {
        var count = ParseInt(request["keys.[]"]);
        var data = new Dictionary<string, string> { ["TXN"] = "GetStats", ["stats.[]"] = count.ToString() };
        for (var i = 0; i < count; i++)
        {
            data[$"stats.{i}.key"] = request[$"keys.{i}"];
            data[$"stats.{i}.value"] = "0.0";
        }
        await _conn.SendAsync(new Packet("rank", TransmissionType.SinglePacketResponse, request.Id, data));
    }

    private async Task HandleGetRankedStatsForOwners(Packet request)
    {
        var keyCount = ParseInt(request["keys.[]"]);
        var ownerCount = ParseInt(request["owners.[]"]);
        var data = new Dictionary<string, string> { ["TXN"] = request.Txn, ["rankedStats.[]"] = ownerCount.ToString() };

        for (var i = 0; i < ownerCount; i++)
        {
            data[$"rankedStats.{i}.ownerId"] = request[$"owners.{i}.ownerId"];
            data[$"rankedStats.{i}.ownerType"] = "1";
            data[$"rankedStats.{i}.rankedStats.[]"] = keyCount.ToString();
            for (var j = 0; j < keyCount; j++)
            {
                data[$"rankedStats.{i}.rankedStats.{j}.key"] = request[$"keys.{j}"];
                data[$"rankedStats.{i}.rankedStats.{j}.value"] = "0.0";
                data[$"rankedStats.{i}.rankedStats.{j}.rank"] = "-1";
            }
        }
        await _conn.SendAsync(new Packet("rank", TransmissionType.SinglePacketResponse, request.Id, data));
    }

    private async Task HandleGetTopN(Packet request)
    {
        await _conn.SendAsync(new Packet("rank", TransmissionType.SinglePacketResponse, request.Id, new()
        {
            ["TXN"] = request.Txn,
            ["stats.[]"] = "0",
        }));
    }

    private async Task HandleGetMessages(Packet request)
    {
        await Respond(request, new() { ["TXN"] = request.Txn, ["messages.[]"] = "0" });
    }

    private async Task HandleCheckProfanity(Packet request)
    {
        var count = ParseInt(request["strings.[]"]);
        var data = new Dictionary<string, string> { ["TXN"] = request.Txn, ["strings.[]"] = count.ToString() };
        for (var i = 0; i < count; i++)
            data[$"strings.{i}"] = request[$"strings.{i}"];
        await Respond(request, data);
    }

    private async Task HandlePlayNow(Packet request)
    {
        if (_session is not null && _state.GetServerByHost(_session.UserId) is { } abandoned)
        {
            _state.RemoveGame(abandoned);
            Log.Info(_scope, $"Partie GID={abandoned.Gid} abandonnée par {_session.Username} (nouvelle recherche) : retirée.");
        }

        var pnowId = _state.NextPnowId();

        await _conn.SendAsync(new Packet("pnow", TransmissionType.SinglePacketResponse, request.Id, new()
        {
            ["TXN"] = "Start",
            ["id.id"] = pnowId.ToString(),
            ["id.partition"] = _partitionId,
        }));

        var status = new Dictionary<string, string>
        {
            ["TXN"] = "Status",
            ["id.id"] = pnowId.ToString(),
            ["id.partition"] = _partitionId,
            ["sessionState"] = "COMPLETE",
        };

        var sessionType = request["players.0.props.{sessionType}"];

        if (_rb is { Enabled: true } && _session is not null)
        {
            MatchRebroadcaster(request, status);
            Log.Info(_scope, $"PlayNow sessionType={sessionType} -> {status["props.{resultType}"]} " +
                             (status.TryGetValue("props.{games}.0.gid", out var rbGid)
                                 ? $"(RB, GID {rbGid})"
                                 : "(RB : aucune partie joignable, le jeu va enchaîner un resetServer)"));
            await _conn.SendAsync(new Packet("pnow", TransmissionType.SinglePacketResponse, request.Id, status));
            return;
        }

        var servers = _state.GetPartitionGames(_partitionId)
            .Where(x => x.CanJoin && x.Uid != (_session?.UserId ?? 0))
            .ToArray();

        var waiting = servers.FirstOrDefault(g => g.ElectionPid == 0);

        if (sessionType == "resetServer" && waiting is not null && _session is not null)
        {
            _session.CreatorJoinGid = waiting.Gid;
            status["props.{}"] = "3";
            status["props.{resultType}"] = "JOIN";
            status["props.{avgFit}"] = "1.0";
            status["props.{games}.[]"] = "1";
            status["props.{games}.0.gid"] = waiting.Gid.ToString();
            status["props.{games}.0.lid"] = waiting.Lid.ToString();
        }
        else if (sessionType == "resetServer")
        {
            status["props.{}"] = "1";
            status["props.{resultType}"] = "CREATE";
        }
        else if (servers.Length > 0)
        {
            status["props.{}"] = "3";
            status["props.{resultType}"] = sessionType == "listServers" ? "LIST" : "JOIN";
            status["props.{avgFit}"] = "1.0";
            status["props.{games}.[]"] = servers.Length.ToString();
            for (var i = 0; i < servers.Length; i++)
            {
                status[$"props.{{games}}.{i}.gid"] = servers[i].Gid.ToString();
                status[$"props.{{games}}.{i}.lid"] = servers[i].Lid.ToString();
            }
        }
        else
        {
            status["props.{}"] = "1";
            status["props.{resultType}"] = "NOMATCH";
        }

        Log.Info(_scope, $"PlayNow sessionType={sessionType} -> {status["props.{resultType}"]}");
        await _conn.SendAsync(new Packet("pnow", TransmissionType.SinglePacketResponse, request.Id, status));
    }

    private void MatchRebroadcaster(Packet request, Dictionary<string, string> status)
    {
        var pnow = PlayNowRequest.FromPacket(request);
        _rb!.LeaveOtherGames(_session!, "nouvelle recherche");

        var games = _rb.MatchPlayNow(_session!, _partitionId, "pc", pnow, out _);
        if (games.Count == 0)
        {
            status["props.{}"] = "1";
            status["props.{resultType}"] = "NOSERVER";
            return;
        }
        status["props.{}"] = "3";
        status["props.{resultType}"] = pnow.IsList ? "LIST" : "JOIN";
        status["props.{avgFit}"] = "1.0";
        status["props.{games}.[]"] = games.Count.ToString();
        for (var i = 0; i < games.Count; i++)
        {
            status[$"props.{{games}}.{i}.gid"] = games[i].Gid.ToString();
            status[$"props.{{games}}.{i}.lid"] = games[i].Lid.ToString();
        }
    }

    private void StartSession(string username)
    {
        _session = new PlasmaSession
        {
            Username = username,
            UserId = _state.NextUserId(),
            Pid = _state.NextPid(),
            Lkey = GenerateLkey(),
            PartitionId = _partitionId,
            ClientString = _clientString,
            FeslConn = _conn,
        };
        _state.RegisterSession(_session);
        Log.Info(_scope, $"Login : {_session.Username} (id={_session.UserId}, client={_clientString})");
    }

    private Task Ignore(Packet _) => Task.CompletedTask;

    private Task Acknowledge(Packet request)
        => Respond(request, new() { ["TXN"] = request.Txn });

    private Task Respond(Packet request, Dictionary<string, string> data)
        => _conn.SendAsync(new Packet(request.Type, TransmissionType.SinglePacketResponse, request.Id, data));

    private static int ParseInt(string s)
        => int.TryParse(s, out var v) && v >= 0 && v < 5000 ? v : 0;

    private static string GenerateLkey()
    {
        const string chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_";
        return string.Create(27, 0, (span, _) =>
        {
            for (var i = 0; i < span.Length; i++) span[i] = chars[Random.Shared.Next(chars.Length)];
        });
    }
}
