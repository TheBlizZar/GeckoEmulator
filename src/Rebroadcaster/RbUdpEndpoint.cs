using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using GeckoEmulator.P2P;

namespace GeckoEmulator.Rebroadcaster;

public sealed class RbEndpointStats
{
    public long DatagramsIn { get; internal set; }
    public long DatagramsOut { get; internal set; }
    public long BytesIn { get; internal set; }
    public long BytesOut { get; internal set; }
    public long Unidentified { get; internal set; }
    public long Undecodable { get; internal set; }
    public long Bindings { get; internal set; }
    public long SendErrors { get; internal set; }

    public override string ToString() =>
        $"datagrammes in {DatagramsIn} ({BytesIn} o), out {DatagramsOut} ({BytesOut} o) ; non identifiés {Unidentified}, " +
        $"illisibles {Undecodable} ; liaisons {Bindings} ; erreurs d'envoi {SendErrors}";
}

public sealed class RbUdpEndpoint : IDisposable
{
    public const ulong AutoHostUidBase = 900_000_000;

    private static readonly long StartTicks = Stopwatch.GetTimestamp();

    private readonly object _sync = new();
    private readonly Socket _socket;
    private readonly Dictionary<long, RbGame> _games = new();
    private readonly Dictionary<IPEndPoint, RbPlayer> _bindings = new();
    private readonly List<IDisposable> _batches = new();
    private readonly HashSet<CommUdpSession> _batched = new();
    private List<Action>? _events;
    private int _depth;
    private Thread? _thread;
    private volatile bool _stop;
    private bool _disposed;
    private long _lastUnknownLogMs = long.MinValue / 2;

    public RbUdpEndpoint(IPEndPoint bindEndPoint, IPEndPoint? advertisedEndPoint = null, CommUdpOptions? transportOptions = null)
    {
        TransportOptions = transportOptions;

        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try { _socket.IOControl(unchecked((int)0x9800000C), new byte[4], null); } catch { }
        _socket.ReceiveBufferSize = 1 << 20;
        _socket.SendBufferSize = 1 << 20;
        _socket.Bind(bindEndPoint);
        LocalEndPoint = (IPEndPoint)_socket.LocalEndPoint!;

        var advertised = advertisedEndPoint ?? new IPEndPoint(
            bindEndPoint.Address.Equals(IPAddress.Any) ? IPAddress.Loopback : bindEndPoint.Address, 0);
        AdvertisedEndPoint = advertised.Port == 0 ? new IPEndPoint(advertised.Address, LocalEndPoint.Port) : advertised;
        RecordAddress = GmNetAddress.IpPair(AdvertisedEndPoint, AdvertisedEndPoint);
    }

    public IPEndPoint LocalEndPoint { get; }

    public IPEndPoint AdvertisedEndPoint { get; }

    public CommUdpOptions? TransportOptions { get; }

    public int TickIntervalMs { get; init; } = 10;

    public RbEndpointStats Stats { get; } = new();

    public static long NowMs => (long)Stopwatch.GetElapsedTime(StartTicks).TotalMilliseconds;

    internal object Sync => _sync;
    internal GmNetAddress RecordAddress { get; }

    internal long StepNowMs { get; private set; }

    public void Start()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_thread is not null) return;
            _thread = new Thread(NetworkLoop) { IsBackground = true, Name = $"RB UDP {LocalEndPoint.Port}" };
            _thread.Start();
        }
        Log.Info("rb", $"Rebroadcaster en écoute sur {LocalEndPoint}, annoncé en {AdvertisedEndPoint}");
    }

    public RbGame CreateGame(RbGameSettings settings)
    {
        RbGame? game = null;
        Run(now =>
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_games.TryGetValue(settings.Gid, out var old)) old.ShutdownCore(now);
            game = new RbGame(this, settings, now);
            _games[settings.Gid] = game;
            Log.Info("rb", $"Partie RB {settings.Gid} créée : \"{settings.Name}\", LID {settings.Lid}, {settings.MaxPlayers} places, " +
                           $"maillage {settings.MeshMode}, HUID {game.HostUid} (clientId 0x{game.HostClientId:x8})");
        });
        return game!;
    }

    public RbGame? FindGame(long gid)
    {
        lock (_sync) return _games.GetValueOrDefault(gid);
    }

    public IReadOnlyList<RbGame> GetGames()
    {
        lock (_sync) return _games.Values.ToList();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
        }
        Run(now =>
        {
            foreach (var game in _games.Values.ToList()) game.ShutdownCore(now);
            _disposed = true;
        });
        _stop = true;
        try { _socket.Close(); } catch { }
        if (_thread is not null && _thread != Thread.CurrentThread) _thread.Join(2000);
        Log.Info("rb", $"Rebroadcaster {LocalEndPoint} arrêté. {Stats}");
    }

    internal void Run(Action<long> work)
    {
        List<Action>? events = null;
        ExceptionDispatchInfo? error = null;
        lock (_sync)
        {
            if (_depth++ == 0) StepNowMs = NowMs;
            try
            {
                work(StepNowMs);
            }
            catch (Exception e)
            {
                error = ExceptionDispatchInfo.Capture(e);
            }
            finally
            {
                if (--_depth == 0)
                {
                    FlushBatches();
                    events = _events;
                    _events = null;
                }
            }
        }
        if (events is not null)
        {
            foreach (var e in events)
            {
                try { e(); }
                catch (Exception ex) { Log.Error("rb", $"Erreur d'un gestionnaire d'événement RB : {ex}"); }
            }
        }
        error?.Throw();
    }

    internal void Post(Action action) => (_events ??= new List<Action>()).Add(action);

    internal void EnsureBatch(CommUdpSession session)
    {
        if (_depth > 0 && _batched.Add(session)) _batches.Add(session.Batch());
    }

    private void FlushBatches()
    {
        if (_batches.Count == 0) return;
        foreach (var batch in _batches)
        {
            try { batch.Dispose(); }
            catch (Exception e) { Log.Error("rb", $"Envoi groupé : {e.Message}"); }
        }
        _batches.Clear();
        _batched.Clear();
    }

    internal void SendDatagram(IPEndPoint to, byte[] datagram)
    {
        try
        {
            _socket.SendTo(datagram, to);
            Stats.DatagramsOut++;
            Stats.BytesOut += datagram.Length;
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            Stats.SendErrors++;
            Log.Debug("rb", $"Envoi vers {to} : {e.Message}");
        }
    }

    internal void Bind(RbPlayer player, IPEndPoint endPoint)
    {
        _bindings[endPoint] = player;
        Stats.Bindings++;
    }

    internal void Unbind(RbPlayer player)
    {
        if (player.EndPoint is { } ep && _bindings.TryGetValue(ep, out var bound) && bound == player)
            _bindings.Remove(ep);
    }

    internal void ForgetGame(RbGame game)
    {
        if (_games.TryGetValue(game.Gid, out var current) && current == game) _games.Remove(game.Gid);
        foreach (var (ep, player) in _bindings.Where(b => b.Value.Game == game).ToList())
            _bindings.Remove(ep);
    }

    private void NetworkLoop()
    {
        var buffer = new byte[0x10000];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        var lastTick = NowMs;
        while (!_stop)
        {
            try
            {
                if (_socket.Poll(Math.Max(1000, TickIntervalMs * 500), SelectMode.SelectRead))
                {
                    for (var i = 0; i < 256; i++)
                    {
                        if (i > 0 && _socket.Available == 0) break;
                        var n = _socket.ReceiveFrom(buffer, ref any);
                        var source = (IPEndPoint)any;
                        var from = new IPEndPoint(source.Address, source.Port);
                        var data = buffer.AsSpan(0, n).ToArray();
                        Run(now => OnDatagram(from, data, now));
                    }
                }
            }
            catch (ObjectDisposedException) { break; }
            catch (SocketException e)
            {
                if (_stop) break;
                Log.Debug("rb", $"Réception : {e.SocketErrorCode} {e.Message}");
            }
            catch (Exception e)
            {
                Log.Error("rb", $"Fil réseau du RB : {e}");
            }

            var now = NowMs;
            if (now - lastTick >= TickIntervalMs)
            {
                lastTick = now;
                try { Run(Tick); }
                catch (Exception e) { Log.Error("rb", $"Minuteries du RB : {e}"); }
            }
        }
    }

    private void Tick(long now)
    {
        foreach (var game in _games.Values.ToList()) game.Tick(now);
    }

    private void OnDatagram(IPEndPoint from, byte[] data, long now)
    {
        Stats.DatagramsIn++;
        Stats.BytesIn += data.Length;
        if (data.Length < 4) return;

        if (_bindings.TryGetValue(from, out var bound))
        {
            if (bound.Game.HandleDatagram(bound, data, now)) return;
            if (TryIdentify(from, data, now)) return;
            Stats.Undecodable++;
            return;
        }

        if (TryIdentify(from, data, now)) return;
        Stats.Unidentified++;
        if (now - _lastUnknownLogMs > 5000)
        {
            _lastUnknownLogMs = now;
            Log.Debug("rb", $"Datagramme de {from} ({data.Length} o) : aucun joueur attendu ne correspond (clé + clientId)");
        }
    }

    private bool TryIdentify(IPEndPoint from, byte[] data, long now)
    {
        foreach (var game in _games.Values.ToList())
        {
            if (game.IsShutdownLocked) continue;
            if (!TunnelCipherState.TryDecodeFresh(data, game.Key, out var subpackets, out _, out _)) continue;
            foreach (var sub in subpackets)
            {
                if (!TunnelCodec.TryReadControl(sub, out var clientId, out _)) continue;
                var player = game.FindExpected(clientId);
                if (player is null)
                {
                    if (Log.Min <= LogLevel.Debug)
                        Log.Debug("rb", $"Partie {game.Gid} : tunnel de {from} avec clientId 0x{clientId:x8} : aucun joueur attendu");
                    continue;
                }

                if (_bindings.TryGetValue(from, out var previous) && previous != player)
                {
                    Log.Info("rb", $"Adresse {from} reprise par {player} (partie {game.Gid}) ; l'ancien lien ({previous}, partie {previous.Game.Gid}) est fermé sans envoi");
                    _bindings.Remove(from);
                    previous.Game.OnEndpointTaken(previous, now);
                }

                game.AttachTransport(player, from, now);
                game.HandleDatagram(player, data, now);
                return true;
            }
        }
        return false;
    }
}
