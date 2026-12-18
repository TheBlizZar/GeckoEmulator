using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace GeckoEmulator.Shared;

public sealed class RelayService
{
    private readonly ServerConfig _cfg;
    private readonly ConcurrentDictionary<ulong, IPEndPoint> _realByUid = new();
    private readonly ConcurrentDictionary<string, ulong> _uidByEndpoint = new();
    private readonly ConcurrentDictionary<ulong, string> _ipByUid = new();
    private readonly ConcurrentDictionary<ulong, long> _gidByUid = new();
    private readonly ConcurrentDictionary<ulong, RelayPort> _ports = new();
    private readonly object _portLock = new();
    private readonly object _captureLock = new();
    private readonly StreamWriter? _capture;
    private readonly CancellationTokenSource _cts = new();
    private int _nextPortOffset;
    private long _forwarded, _dropped, _bytes;

    private sealed record RelayPort(ulong Uid, int Port, UdpClient Socket);

    public RelayService(ServerConfig cfg)
    {
        _cfg = cfg;
        if (!cfg.RelayEnabled) return;

        if (!string.IsNullOrWhiteSpace(cfg.RelayCaptureFile))
            _capture = new StreamWriter(cfg.RelayCaptureFile, append: true) { AutoFlush = true };

        _ = Task.Run(StatsLoop);
    }

    public bool Enabled => _cfg.RelayEnabled;

    public string Address => string.IsNullOrWhiteSpace(_cfg.RelayAddress) ? _cfg.TheaterAddress : _cfg.RelayAddress;

    public int PortFor(ulong uid) => GetOrCreate(uid).Port;

    public void LearnEndpoint(ulong uid, IPEndPoint ep)
    {
        if (!Enabled || uid == 0) return;
        if (_realByUid.TryGetValue(uid, out var old))
        {
            if (old.Equals(ep)) return;
            _uidByEndpoint.TryRemove(Key(old), out _);
        }
        _realByUid[uid] = ep;
        _uidByEndpoint[Key(ep)] = uid;
        _ipByUid[uid] = ep.Address.ToString();
        Log.Info("relay", $"Adresse de jeu du joueur {uid} : {ep}");
    }

    public void RegisterPlayer(ulong uid, string ip, long gid)
    {
        if (!Enabled || uid == 0) return;
        if (!string.IsNullOrEmpty(ip)) _ipByUid.TryAdd(uid, ip);
        _gidByUid[uid] = gid;
    }

    public void CaptureGame(GameServer game)
    {
        if (_capture is null) return;
        WriteCapture($"{{\"type\":\"game\",\"t\":{Now()},\"gid\":{game.Gid},\"hostUid\":{game.Uid}," +
                     $"\"ekey\":\"{game.Ekey}\",\"ugid\":\"{game.Ugid}\",\"secret\":\"{game.Secret}\"}}");
    }

    private RelayPort GetOrCreate(ulong uid)
    {
        if (_ports.TryGetValue(uid, out var existing)) return existing;
        lock (_portLock)
        {
            if (_ports.TryGetValue(uid, out existing)) return existing;
            var bindIp = IPAddress.Parse(_cfg.ListenAddress);
            for (var attempt = 0; attempt < _cfg.RelayPortCount; attempt++)
            {
                var port = _cfg.RelayPortBase + (_nextPortOffset++ % _cfg.RelayPortCount);
                UdpClient socket;
                try { socket = new UdpClient(new IPEndPoint(bindIp, port)); }
                catch (SocketException) { continue; }

                try { socket.Client.IOControl(unchecked((int)0x9800000C), [0], null); } catch { }

                var relayPort = new RelayPort(uid, port, socket);
                _ports[uid] = relayPort;
                _ = Task.Run(() => ReceiveLoop(relayPort));
                Log.Info("relay", $"Port relais {port} attribué au joueur {uid}");
                return relayPort;
            }
            throw new InvalidOperationException("Plus aucun port relais libre.");
        }
    }

    private async Task ReceiveLoop(RelayPort target)
    {
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try { received = await target.Socket.ReceiveAsync(_cts.Token); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException e)
            {
                Log.Debug("relay", $"Réception sur {target.Port} : {e.Message}");
                continue;
            }

            var sender = Identify(received.RemoteEndPoint);
            if (sender == 0)
            {
                Interlocked.Increment(ref _dropped);
                Log.Debug("relay", $"Paquet de {received.RemoteEndPoint} sur le port {target.Port} : expéditeur inconnu, ignoré.");
                continue;
            }
            if (!_realByUid.TryGetValue(target.Uid, out var destination))
            {
                Interlocked.Increment(ref _dropped);
                Log.Debug("relay", $"Paquet pour le joueur {target.Uid} : adresse de jeu encore inconnue, ignoré.");
                continue;
            }

            var from = GetOrCreate(sender);
            try
            {
                await from.Socket.SendAsync(received.Buffer, destination, _cts.Token);
                Interlocked.Increment(ref _forwarded);
                Interlocked.Add(ref _bytes, received.Buffer.Length);
                Capture(sender, target.Uid, received.Buffer);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                Interlocked.Increment(ref _dropped);
                Log.Debug("relay", $"Envoi vers {destination} : {e.Message}");
            }
        }
    }

    private ulong Identify(IPEndPoint source)
    {
        if (_uidByEndpoint.TryGetValue(Key(source), out var uid)) return uid;

        var ip = source.Address.ToString();
        var candidates = _ipByUid
            .Where(kv => kv.Value == ip && !_realByUid.ContainsKey(kv.Key))
            .Select(kv => kv.Key)
            .ToList();
        if (candidates.Count != 1) return 0;

        LearnEndpoint(candidates[0], source);
        return candidates[0];
    }

    private void Capture(ulong from, ulong to, byte[] data)
    {
        if (_capture is null) return;
        var gid = _gidByUid.GetValueOrDefault(to, _gidByUid.GetValueOrDefault(from));
        WriteCapture($"{{\"type\":\"pkt\",\"t\":{Now()},\"gid\":{gid},\"from\":{from},\"to\":{to}," +
                     $"\"len\":{data.Length},\"hex\":\"{Convert.ToHexString(data)}\"}}");
    }

    private void WriteCapture(string line)
    {
        lock (_captureLock) _capture!.WriteLine(line);
    }

    private async Task StatsLoop()
    {
        long lastForwarded = 0, lastDropped = 0;
        while (!_cts.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(10), _cts.Token); }
            catch (OperationCanceledException) { break; }

            var forwarded = Interlocked.Read(ref _forwarded);
            var dropped = Interlocked.Read(ref _dropped);
            if (forwarded == lastForwarded && dropped == lastDropped) continue;
            Log.Info("relay", $"{forwarded - lastForwarded} paquets relayés, {dropped - lastDropped} ignorés " +
                              $"(10 s) — total {forwarded} paquets / {Interlocked.Read(ref _bytes) / 1024} Ko");
            lastForwarded = forwarded;
            lastDropped = dropped;
        }
    }

    private static string Key(IPEndPoint ep) => $"{ep.Address}:{ep.Port}";
    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
