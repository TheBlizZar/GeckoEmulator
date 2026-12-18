using System.Net;
using GeckoEmulator.P2P;

namespace GeckoEmulator.Rebroadcaster;

public sealed record RbGameSettings
{
    public required long Gid { get; init; }
    public long Lid { get; init; } = 257;

    public ulong HostUid { get; init; }

    public required string Ekey { get; init; }

    public string Name { get; init; } = "";

    public int MaxPlayers { get; init; } = 8;

    public sbyte MeshMode { get; init; } = 0;

    public bool StrictTicket { get; init; } = true;

    public int PlayerTimeoutMs { get; init; } = 30_000;

    public int JoinTimeoutMs { get; init; } = 30_000;

    public int ExpectedTimeoutMs { get; init; } = 60_000;

    public int LingerMs { get; init; } = 2_000;

    public int SyncIntervalMs { get; init; } = 250;

    public int IdleSyncMs { get; init; } = 500;
}

public sealed class RbGameStats
{
    public long SystemIn { get; internal set; }
    public long SystemOut { get; internal set; }
    public long MwlIn { get; internal set; }
    public long MwlForwarded { get; internal set; }
    public long MwlDroppedNoTarget { get; internal set; }
    public long MwlDroppedNotActive { get; internal set; }
    public long TimeRequests { get; internal set; }
    public long TimeResponses { get; internal set; }
    public long SyncOnlySent { get; internal set; }
    public long SendFailed { get; internal set; }
    public long Malformed { get; internal set; }

    public override string ToString() =>
        $"système in {SystemIn}/out {SystemOut} ; MWL in {MwlIn}, relayés {MwlForwarded}, sans destinataire {MwlDroppedNoTarget}, " +
        $"émetteur pas actif {MwlDroppedNotActive} ; horloge {TimeRequests} demandes / {TimeResponses} réponses ; " +
        $"synchro seule {SyncOnlySent} ; échecs d'envoi {SendFailed} ; mal formés {Malformed}";
}

public sealed class RbGame
{
    private const sbyte WireReasonNormal = 0;
    private const sbyte WireReasonDropped = 1;

    private readonly Dictionary<ulong, RbPlayer> _players = new();
    private readonly List<RbPlayer> _lingering = new();
    private readonly Dictionary<string, string> _attributes = new(StringComparer.Ordinal);
    private readonly long _createdMs;
    private long _joinCounter;
    private bool _hadActive;
    private bool _shutdown;

    internal RbGame(RbUdpEndpoint endpoint, RbGameSettings settings, long nowMs)
    {
        if (settings.MaxPlayers is < 1 or > 0xFFFF) throw new ArgumentOutOfRangeException(nameof(settings), "MaxPlayers hors limites.");
        if (string.IsNullOrEmpty(settings.Ekey)) throw new ArgumentException("EKEY vide.", nameof(settings));
        Endpoint = endpoint;
        Settings = settings;
        Key = TunnelCodec.KeyFromEkey(settings.Ekey);
        HostUid = settings.HostUid != 0 ? settings.HostUid : RbUdpEndpoint.AutoHostUidBase + (ulong)settings.Gid;
        HostClientId = TunnelCodec.ClientId(HostUid);
        _createdMs = nowMs;
    }

    internal RbUdpEndpoint Endpoint { get; }
    internal byte[] Key { get; }

    public RbGameSettings Settings { get; }
    public long Gid => Settings.Gid;

    public ulong HostUid { get; }

    public uint HostClientId { get; }

    public IPEndPoint EndPoint => Endpoint.AdvertisedEndPoint;
    public long Lid => Settings.Lid;
    public RbGameStats Stats { get; } = new();

    public event Action<RbGame, RbPlayerInfo>? OnPlayerConnected;

    public event Action<RbGame, RbPlayerInfo, RbLeaveReason>? OnPlayerLeft;

    public event Action<RbGame, int, bool>? OnJoinModeChanged;

    public event Action<RbGame, int, IReadOnlyList<KeyValuePair<string, string>>>? OnAttributesChanged;

    public event Action<RbGame>? OnGameEmpty;

    public void AddExpectedPlayer(ulong uid, int pid, string ticket, string? name = null)
    {
        if (uid == 0) throw new ArgumentOutOfRangeException(nameof(uid));
        if (pid < 0) throw new ArgumentOutOfRangeException(nameof(pid));
        Endpoint.Run(now =>
        {
            if (_shutdown) throw new InvalidOperationException($"Partie RB {Gid} arrêtée.");
            if (uid == HostUid) throw new ArgumentException($"UID {uid} = HUID du RB pour cette partie.", nameof(uid));
            foreach (var old in _players.Values.Where(p => p.Uid == uid || p.Pid == pid).ToList())
            {
                if (old.State == RbPlayerState.Expected)
                {
                    _players.Remove(old.Uid);
                    old.State = RbPlayerState.Gone;
                    Log.Debug("rb", $"Partie {Gid} : entrée attendue {old} remplacée");
                }
                else
                {
                    LeaveGame(old, RbLeaveReason.Replaced, now, linger: false);
                }
            }

            var player = new RbPlayer(this, uid, pid, ticket ?? "", string.IsNullOrEmpty(name) ? $"PID{pid}" : name, now);
            _players[uid] = player;
            Log.Info("rb", $"Partie {Gid} : joueur attendu {player}, ticket {player.Ticket}, clientId 0x{player.ClientId:x8}, ident 0x{player.ExpectedIdent:x8}");
        });
    }

    public bool RemovePlayer(ulong uid)
    {
        var removed = false;
        Endpoint.Run(now =>
        {
            if (!_players.TryGetValue(uid, out var player)) return;
            LeaveGame(player, RbLeaveReason.Kicked, now, linger: false);
            removed = true;
        });
        return removed;
    }

    public void Shutdown() => Endpoint.Run(ShutdownCore);

    public bool IsShutdown { get { lock (Endpoint.Sync) return _shutdown; } }

    public bool JoinOpen { get; private set; } = true;

    public uint ClockMs => ClockAt(RbUdpEndpoint.NowMs);

    public int? LobbyHostPid
    {
        get
        {
            lock (Endpoint.Sync)
            {
                var active = _players.Values.Where(p => p.State == RbPlayerState.Active).ToList();
                return active.Count == 0 ? null : active.Min(p => p.Pid);
            }
        }
    }

    public IReadOnlyList<RbPlayerInfo> GetPlayers()
    {
        lock (Endpoint.Sync)
            return _players.Values.OrderBy(p => p.State == RbPlayerState.Active ? p.JoinOrder : long.MaxValue)
                .ThenBy(p => p.Pid).Select(p => p.Snapshot()).ToList();
    }

    public RbPlayerInfo? GetPlayer(ulong uid)
    {
        lock (Endpoint.Sync) return _players.TryGetValue(uid, out var p) ? p.Snapshot() : null;
    }

    public IReadOnlyDictionary<string, string> GetAttributes()
    {
        lock (Endpoint.Sync) return new Dictionary<string, string>(_attributes, StringComparer.Ordinal);
    }

    public void BroadcastHostProperties(bool inProgress, bool ranked = false) => Endpoint.Run(now =>
        BroadcastSystem(new GmHostPropertyUpdate(ranked, inProgress, false, 0, 1, 0,
            new GmSlotCapacity(Capacity, true), new GmSlotCapacity(0, false), WireText(Settings.Name)), now));

    public void BroadcastStart() => Endpoint.Run(now => BroadcastSystem(new GmStart(), now));

    public void BroadcastEnd() => Endpoint.Run(now => BroadcastSystem(new GmEnd(), now));

    public override string ToString() => $"partie RB {Gid} \"{Settings.Name}\"";

    private ushort Capacity => (ushort)Settings.MaxPlayers;

    internal uint ClockAt(long nowMs) => unchecked((uint)(nowMs - _createdMs));

    private static uint NglClock(long nowMs) => unchecked((uint)nowMs);

    internal bool IsShutdownLocked => _shutdown;

    internal RbPlayer? FindExpected(uint clientId)
    {
        foreach (var p in _players.Values)
            if (p.State == RbPlayerState.Expected && p.ClientId == clientId) return p;
        return null;
    }

    internal void AttachTransport(RbPlayer player, IPEndPoint endPoint, long now)
    {
        var session = new CommUdpSession(Settings.Ekey, HostClientId, player.ClientId,
            datagram =>
            {
                if (!player.TransportMuted) Endpoint.SendDatagram(endPoint, datagram);
            },
            Endpoint.TransportOptions, $"rb {Gid} PID {player.Pid}");
        session.Tunnel.AllowResync = false;
        session.PayloadReceived = (payload, reliable) => OnPayload(player, payload, Endpoint.StepNowMs);
        session.Listen(now);
        player.Session = session;
        player.EndPoint = endPoint;
        player.BoundMs = now;
        player.LastReceiveMs = now;
        SetState(player, RbPlayerState.Connecting, now);
        Endpoint.Bind(player, endPoint);
        Log.Info("rb", $"Partie {Gid} : {player} se connecte depuis {endPoint}");
    }

    internal bool HandleDatagram(RbPlayer player, byte[] data, long now)
    {
        var session = player.Session;
        if (session is null) return false;
        var ok = session.HandleDatagram(data, now);
        if (ok)
        {
            player.LastReceiveMs = now;
            if (!player.IdentChecked && session.Connection.ConnIdent is uint ident)
            {
                player.IdentChecked = true;
                if (ident != player.ExpectedIdent)
                    Log.Warn("rb", $"Partie {Gid} : {player} utilise l'ident CommUDP 0x{ident:x8}, attendu 0x{player.ExpectedIdent:x8} " +
                                   $"(LID {Lid}, GID {Gid}, PID {player.Pid}) : PID ou GID différents côté jeu ?");
            }
        }
        AfterTransport(player, now);
        return ok;
    }

    private void AfterTransport(RbPlayer player, long now)
    {
        if (player.Session?.State != CommUdpState.Closed) return;
        if (player.State == RbPlayerState.Leaving)
        {
            CloseTransport(player, now);
            _lingering.Remove(player);
        }
        else if (player.State is RbPlayerState.Connecting or RbPlayerState.Approved or RbPlayerState.Active)
        {
            LeaveGame(player, RbLeaveReason.Disconnected, now, linger: false);
        }
    }

    internal void OnEndpointTaken(RbPlayer player, long now)
    {
        player.TransportMuted = true;
        if (player.State == RbPlayerState.Leaving)
        {
            CloseTransport(player, now);
            _lingering.Remove(player);
            return;
        }
        if (_players.TryGetValue(player.Uid, out var p) && p == player)
            LeaveGame(player, RbLeaveReason.Replaced, now, linger: false);
    }

    internal void Tick(long now)
    {
        if (_shutdown) return;
        foreach (var p in _players.Values.ToList())
        {
            if (p.State == RbPlayerState.Expected)
            {
                if (now - p.CreatedMs > Settings.ExpectedTimeoutMs)
                {
                    Log.Info("rb", $"Partie {Gid} : {p} ne s'est jamais connecté en UDP ({Settings.ExpectedTimeoutMs} ms)");
                    LeaveGame(p, RbLeaveReason.NeverConnected, now, linger: false);
                }
                continue;
            }

            p.Session?.Tick(now);
            AfterTransport(p, now);
            if (p.State is RbPlayerState.Gone or RbPlayerState.Leaving) continue;

            if (p.State is RbPlayerState.Connecting or RbPlayerState.Approved && now - p.BoundMs > Settings.JoinTimeoutMs)
            {
                Log.Info("rb", $"Partie {Gid} : {p} n'a pas fini d'entrer en {Settings.JoinTimeoutMs} ms (état {p.State})");
                LeaveGame(p, RbLeaveReason.Timeout, now, linger: false);
                continue;
            }
            if (p.State == RbPlayerState.Active && now - p.LastReceiveMs > Settings.PlayerTimeoutMs)
            {
                Log.Info("rb", $"Partie {Gid} : {p} muet depuis {now - p.LastReceiveMs} ms");
                LeaveGame(p, RbLeaveReason.Timeout, now, linger: false);
                continue;
            }

            if (p.State is RbPlayerState.Approved or RbPlayerState.Active &&
                p.Session?.State == CommUdpState.Open && now - p.LastNglSentMs > Settings.IdleSyncMs)
            {
                if (SendNgl(p, NetGameLinkFrame.KindSyncOnly, [], reliable: true, now, forceSync: true))
                    Stats.SyncOnlySent++;
            }
        }

        foreach (var p in _lingering.ToList())
        {
            p.Session?.Tick(now);
            if (p.Session is null || p.Session.State == CommUdpState.Closed || now >= p.LingerUntilMs)
            {
                CloseTransport(p, now);
                _lingering.Remove(p);
            }
        }
    }

    internal void ShutdownCore(long now)
    {
        if (_shutdown) return;
        _shutdown = true;
        foreach (var p in _players.Values.Concat(_lingering).ToList())
            CloseTransport(p, now);
        _players.Clear();
        _lingering.Clear();
        Endpoint.ForgetGame(this);
        Log.Info("rb", $"Partie {Gid} arrêtée. {Stats}");
    }

    private void OnPayload(RbPlayer player, byte[] payload, long now)
    {
        if (!NetGameLinkFrame.TryParse(payload, out var frame))
        {
            Stats.Malformed++;
            return;
        }
        if (frame.Sync is { } sync) player.OnPeerSync(sync, now, NglClock(now));
        if (frame.Body.Length == 0) return;
        if (player.State is RbPlayerState.Leaving or RbPlayerState.Gone) return;

        if (frame.Kind is not (NetGameLinkFrame.KindReliable or NetGameLinkFrame.KindUnreliable or NetGameLinkFrame.KindUnreliableFlag3))
        {
            Log.Debug("rb", $"Partie {Gid} : {player} paquet NetGameLink kind {frame.Kind} ignoré ({frame.Body.Length} o)");
            return;
        }

        var body = frame.Body;
        if (GmSystemMessage.IsSystem(body))
        {
            Stats.SystemIn++;
            OnSystem(player, GmSystemMessage.Parse(body), now);
        }
        else if (MwlMessage.TryParse(body, out var mwl))
        {
            Stats.MwlIn++;
            player.MwlReceived++;
            OnMwl(player, frame, mwl, now);
        }
        else
        {
            Stats.Malformed++;
            Log.Debug("rb", $"Partie {Gid} : {player} corps GM inconnu {GmSystemMessage.Hex(body)}");
        }
    }

    private void OnSystem(RbPlayer player, GmSystemMessage message, long now)
    {
        if (Log.Min <= LogLevel.Debug) Log.Debug("rb", $"Partie {Gid} : {player} => {message}");
        switch (message)
        {
            case GmHello hello:
                OnHello(player, hello, now);
                break;
            case GmRosterAck:
                OnRosterAck(player, now);
                break;
            case GmGoodbye:
                Log.Info("rb", $"Partie {Gid} : goodbye de {player}");
                LeaveGame(player, RbLeaveReason.Goodbye, now, linger: true);
                break;
            case GmPlayerAttributeRequest request when player.State == RbPlayerState.Active:
                if (request.PlayerId != player.Pid)
                    Log.Warn("rb", $"Partie {Gid} : demande d'attribut de {player} visant le PID {request.PlayerId} (type 14 envoyé avec le PID de l'expéditeur)");
                BroadcastSystem(new GmPlayerAttributeUpdate(player.Pid, request.Data), now);
                break;
            case GmVoipChange voip when player.State == RbPlayerState.Active:
                BroadcastSystem(voip, now);
                break;
            case GmPlaygroupChange playgroup when player.State == RbPlayerState.Active:
                BroadcastSystem(playgroup, now);
                break;
            case GmConnectionEstablished or GmConnectionLost or GmJoinQueryResult or GmStartRequest:
                Log.Debug("rb", $"Partie {Gid} : {player} {message} (sans effet pour un RB)");
                break;
            default:
                Log.Debug("rb", $"Partie {Gid} : {player} message système ignoré : {message}");
                break;
        }
    }

    private void OnHello(RbPlayer player, GmHello hello, long now)
    {
        if (player.State != RbPlayerState.Connecting)
        {
            Log.Debug("rb", $"Partie {Gid} : hello en double de {player} (état {player.State}) ignoré");
            return;
        }
        if (hello.Version != GmSystemMessage.ProtocolVersion)
        {
            Reject(player, $"version GM {hello.Version} ≠ {GmSystemMessage.ProtocolVersion}", now);
            return;
        }
        if (!string.Equals(hello.Ticket, player.Ticket, StringComparison.Ordinal))
        {
            if (Settings.StrictTicket)
            {
                Reject(player, $"ticket \"{hello.Ticket}\" ≠ \"{player.Ticket}\"", now);
                return;
            }
            Log.Warn("rb", $"Partie {Gid} : {player} ticket \"{hello.Ticket}\" ≠ \"{player.Ticket}\" (accepté, StrictTicket = false)");
        }
        var slot = AllocateSlot();
        if (slot < 0)
        {
            Reject(player, $"plus de place ({Capacity})", now);
            return;
        }

        player.Slot = slot;
        SetState(player, RbPlayerState.Approved, now);

        var roster = _players.Values.Where(p => p.State == RbPlayerState.Active).OrderBy(p => p.JoinOrder)
            .Select(p => Record(p, GmPlayerState.Active)).ToList();
        roster.Add(Record(player, GmPlayerState.Approved));
        var hostHello = GmHostHello.ForRebroadcaster(WireText(Settings.Name), Capacity, (ushort)roster.Count, Settings.MeshMode);

        SendSystem(player, hostHello, now);
        foreach (var record in roster)
            SendSystem(player, new GmRosterElement(record), now);
        Log.Info("rb", $"Partie {Gid} : hello de {player} accepté (place {slot}) ; host-hello + {roster.Count} fiche(s) envoyés");
    }

    private void OnRosterAck(RbPlayer player, long now)
    {
        if (player.State != RbPlayerState.Approved)
        {
            Log.Debug("rb", $"Partie {Gid} : roster-ack inattendu de {player} (état {player.State})");
            return;
        }

        player.JoinOrder = ++_joinCounter;
        SetState(player, RbPlayerState.Active, now);
        _hadActive = true;

        var mesh = Settings.MeshMode != 0;
        var join = new GmJoin(player.Pid, Record(player, mesh ? GmPlayerState.Joined : GmPlayerState.Active));
        var audience = _players.Values.Where(p => p.State is RbPlayerState.Approved or RbPlayerState.Active).ToList();
        foreach (var p in audience) SendSystem(p, join, now);
        if (mesh)
            foreach (var p in audience) SendSystem(p, new GmFullMesh(player.Pid), now);
        SendSystem(player, new GmJoinComplete(player.Pid), now);

        Log.Info("rb", $"Partie {Gid} : {player} est entré (place {player.Slot}) ; {audience.Count(p => p.State == RbPlayerState.Active)} joueur(s) actif(s)");
        var info = player.Snapshot();
        Endpoint.Post(() => OnPlayerConnected?.Invoke(this, info));
    }

    private void OnMwl(RbPlayer player, NetGameLinkFrame frame, MwlMessage mwl, long now)
    {
        if (mwl.FromPid != player.Pid && mwl.ToPid != MwlMessage.Rebroadcaster && !player.FromPidWarned)
        {
            player.FromPidWarned = true;
            Log.Warn("rb", $"Partie {Gid} : {player} envoie avec FromPid {mwl.FromPid} (relayé tel quel)");
        }

        if (mwl.ToPid == MwlMessage.Rebroadcaster)
        {
            OnRbMessage(player, mwl, now);
            return;
        }
        if (player.State != RbPlayerState.Active)
        {
            Stats.MwlDroppedNotActive++;
            return;
        }

        var reliable = !frame.IsUnreliable;
        if (mwl.ToPid == MwlMessage.AllPlayers)
        {
            foreach (var target in _players.Values)
            {
                if (target == player || target.Pid == mwl.FromPid || target.State != RbPlayerState.Active) continue;
                Forward(target, frame, reliable, now);
            }
        }
        else if (mwl.ToPid >= 0)
        {
            var target = _players.Values.FirstOrDefault(p => p.Pid == mwl.ToPid && p.State == RbPlayerState.Active);
            if (target is null)
            {
                Stats.MwlDroppedNoTarget++;
                if (Log.Min <= LogLevel.Debug) Log.Debug("rb", $"Partie {Gid} : {mwl} sans destinataire actif");
                return;
            }
            Forward(target, frame, reliable, now);
        }
        else
        {
            Stats.MwlDroppedNoTarget++;
        }
    }

    private void Forward(RbPlayer target, NetGameLinkFrame frame, bool reliable, long now)
    {
        if (SendNgl(target, frame.Kind, frame.Body, reliable, now))
        {
            Stats.MwlForwarded++;
            target.MwlForwardedIn++;
        }
    }

    private void OnRbMessage(RbPlayer player, MwlMessage mwl, long now)
    {
        var message = RbMessage.Parse(mwl.Payload);
        switch (message)
        {
            case RbTimeRequest request:
                Stats.TimeRequests++;
                player.TimeRequests++;
                var response = MwlMessage.FromRb(mwl.FromPid, request.Answer(ClockAt(now)));
                if (SendNgl(player, NetGameLinkFrame.KindUnreliable, response.Encode(), reliable: false, now))
                    Stats.TimeResponses++;
                break;

            case RbSetJoinMode joinMode:
                JoinOpen = joinMode.Open;
                Log.Info("rb", $"Partie {Gid} : {player} SetJoinMode {(joinMode.Open ? "ouvert" : "fermé")}");
                var fromPid = mwl.FromPid;
                var open = joinMode.Open;
                Endpoint.Post(() => OnJoinModeChanged?.Invoke(this, fromPid, open));
                break;

            case RbSetAttributes attributes:
                foreach (var (key, value) in attributes.Attributes) _attributes[key] = value;
                Log.Info("rb", $"Partie {Gid} : {player} {attributes}");
                var list = attributes.Attributes.ToList();
                var from = mwl.FromPid;
                Endpoint.Post(() => OnAttributesChanged?.Invoke(this, from, list));
                break;

            default:
                Log.Debug("rb", $"Partie {Gid} : {player} message RB ignoré : {message}");
                break;
        }
    }

    private void Reject(RbPlayer player, string why, long now)
    {
        Log.Warn("rb", $"Partie {Gid} : {player} refusé : {why}");
        LeaveGame(player, RbLeaveReason.Rejected, now, linger: false);
    }

    private void LeaveGame(RbPlayer player, RbLeaveReason reason, long now, bool linger)
    {
        if (player.State is RbPlayerState.Leaving or RbPlayerState.Gone) return;
        if (!_players.TryGetValue(player.Uid, out var registered) || registered != player) return;

        var info = player.Snapshot();
        var wasActive = player.State == RbPlayerState.Active;
        _players.Remove(player.Uid);
        player.Slot = -1;

        if (wasActive)
        {
            var wire = reason is RbLeaveReason.Goodbye or RbLeaveReason.Kicked or RbLeaveReason.Replaced ? WireReasonNormal : WireReasonDropped;
            var leave = new GmLeave(player.Pid, wire);
            foreach (var p in _players.Values.Where(p => p.State is RbPlayerState.Approved or RbPlayerState.Active))
                SendSystem(p, leave, now);
        }

        if (linger && player.Session is { State: CommUdpState.Open })
        {
            SetState(player, RbPlayerState.Leaving, now);
            player.LingerUntilMs = now + Settings.LingerMs;
            _lingering.Add(player);
        }
        else
        {
            CloseTransport(player, now);
        }

        Log.Info("rb", $"Partie {Gid} : {info.Name} (uid {info.Uid}, PID {info.Pid}) retiré : {reason}" +
                       (wasActive ? " (leave annoncé)" : "") + $" ; {_players.Count} joueur(s) restant(s)");
        Endpoint.Post(() => OnPlayerLeft?.Invoke(this, info, reason));

        if (_hadActive && _players.Count == 0)
        {
            _hadActive = false;
            Endpoint.Post(() => OnGameEmpty?.Invoke(this));
        }
    }

    private void CloseTransport(RbPlayer player, long now)
    {
        var session = player.Session;
        if (session is not null)
        {
            Endpoint.EnsureBatch(session);
            session.Disconnect(now);
            player.Session = null;
        }
        Endpoint.Unbind(player);
        SetState(player, RbPlayerState.Gone, now);
    }

    private void BroadcastSystem(GmSystemMessage message, long now)
    {
        foreach (var p in _players.Values.Where(p => p.State == RbPlayerState.Active))
            SendSystem(p, message, now);
    }

    private void SendSystem(RbPlayer player, GmSystemMessage message, long now)
    {
        if (SendNgl(player, NetGameLinkFrame.KindReliable, message.Encode(), reliable: true, now))
        {
            Stats.SystemOut++;
            if (Log.Min <= LogLevel.Trace) Log.Trace("rb", $"Partie {Gid} : {player} <= {message}");
        }
    }

    private bool SendNgl(RbPlayer player, byte kind, byte[] body, bool reliable, long now, bool forceSync = false)
    {
        var session = player.Session;
        if (session is null)
        {
            Stats.SendFailed++;
            return false;
        }

        NglSync? sync = null;
        if (forceSync || now - player.LastSyncSentMs >= Settings.SyncIntervalMs)
            sync = player.MakeSync(now, NglClock(now));
        var bytes = new NetGameLinkFrame(kind, body, sync).Encode();

        Endpoint.EnsureBatch(session);
        var ok = reliable ? session.SendReliable(bytes, now) : session.SendUnreliable(bytes, now);
        if (!ok)
        {
            Stats.SendFailed++;
            if (reliable && !player.SendWarned)
            {
                player.SendWarned = true;
                Log.Warn("rb", $"Partie {Gid} : envoi fiable refusé vers {player} ({bytes.Length} o, état {session.State}, file {session.Connection.QueuedReliable})");
            }
            return false;
        }
        player.SendWarned = false;
        player.LastNglSentMs = now;
        if (sync is not null) player.LastSyncSentMs = now;
        return true;
    }

    private void SetState(RbPlayer player, RbPlayerState state, long now)
    {
        if (player.State == state) return;
        player.State = state;
        player.StateSinceMs = now;
    }

    private int AllocateSlot()
    {
        var used = new HashSet<int>(_players.Values.Where(p => p.Slot >= 0).Select(p => p.Slot));
        for (var slot = 0; slot < Capacity; slot++)
            if (!used.Contains(slot)) return slot;
        return -1;
    }

    private GmPlayerRecord Record(RbPlayer player, sbyte state)
        => GmPlayerRecord.Create(player.Pid, player.Slot, WireText(player.Name), unchecked((long)player.Uid), state, Endpoint.RecordAddress);

    private static string WireText(string text) => text.Length <= 0x7F ? text : text[..0x7F];
}
