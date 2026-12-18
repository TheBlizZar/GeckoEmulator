using System.Net;
using System.Net.Sockets;
using GeckoEmulator;
using GeckoEmulator.Fesl;
using GeckoEmulator.Protocol;
using GeckoEmulator.Rebroadcaster;
using GeckoEmulator.Shared;
using GeckoEmulator.Theater;
using GeckoEmulator.Tls;
using Org.BouncyCastle.Tls;

var config = ServerConfig.Load("config.json");
Log.Init(config.LogFile);
Log.Min = config.ParsedLogLevel;

Log.Info("server", "=== GeckoEmulator ===");

var state = new ServerState();

var relay = new RelayService(config);
if (relay.Enabled)
    Log.Debug("server", $"Relais UDP : {relay.Address}, ports {config.RelayPortBase}-{config.RelayPortBase + config.RelayPortCount - 1}");

using var rebroadcaster = RebroadcasterService.Create(config, state);
if (rebroadcaster.Enabled)
    rebroadcaster.Start();
else
    Log.Info("server", "Rebroadcaster désactivé, le créateur de la partie l'héberge.");

var crypto = new Rc4TlsCrypto();
var (certKey, certificate) = FeslCertificate.Generate(crypto);
Log.Info("server", "Certificat fesl.ea.com généré.");

var handshakeLock = new SemaphoreSlim(1, 1);
var handshakeTimeout = TimeSpan.FromSeconds(15);

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

var listenIp = IPAddress.Parse(config.ListenAddress);
var tasks = new List<Task>();

foreach (var port in config.FeslPorts.Distinct())
{
    Log.Info("server", $"FESL (SSLv3) en écoute sur {config.ListenAddress}:{port}");
    tasks.Add(AcceptLoop(port, isTheater: false));
}

Log.Info("server", $"Theater (TCP) en écoute sur {config.ListenAddress}:{config.TheaterPort}");
tasks.Add(AcceptLoop(config.TheaterPort, isTheater: true));
tasks.Add(UdpEchoLoop(config.TheaterPort));

Log.Info("server", "Prêt. Lance NFS Shift et connecte-toi à EA Nation. (Ctrl+C pour arrêter)");
await Task.WhenAll(tasks);
return 0;

async Task AcceptLoop(int port, bool isTheater)
{
    var listener = new TcpListener(listenIp, port);
    listener.Start();
    try
    {
        while (!cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(cts.Token); }
            catch (OperationCanceledException) { break; }

            _ = Task.Run(() => HandleClient(client, port, isTheater));
        }
    }
    finally { listener.Stop(); }
}

async Task HandleClient(TcpClient client, int port, bool isTheater)
{
    var scope = client.Client.RemoteEndPoint?.ToString() ?? "?";
    var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "0.0.0.0";
    Log.Info("server", $"Connexion de {scope} sur le port {port} ({(isTheater ? "Theater" : "FESL")})");

    using (client)
    using (var connCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
    {
        var stream = client.GetStream();
        try
        {
            if (isTheater)
            {
                var theater = new TheaterHandler(new PacketStream(stream, $"THEA {scope}", remoteIp), state, relay, $"THEA {scope}", remoteIp, rebroadcaster);
                await theater.RunAsync(connCts.Token);
            }
            else
            {
                stream.ReadTimeout = (int)handshakeTimeout.TotalMilliseconds;

                TlsServerProtocol proto;
                await handshakeLock.WaitAsync(connCts.Token);
                try
                {
                    var tlsServer = new Ssl3TlsServer(crypto, certificate, certKey);
                    proto = new TlsServerProtocol(stream);
                    proto.Accept(tlsServer);
                    Log.Info("server", $"Handshake SSLv3 réussi avec {scope}");
                }
                finally { handshakeLock.Release(); }

                stream.ReadTimeout = Timeout.Infinite;

                var fesl = new FeslHandler(new PacketStream(proto.Stream, $"FESL {scope}", remoteIp), config, state, $"FESL {scope}", rebroadcaster);
                await fesl.RunAsync(connCts.Token);
            }
        }
        catch (Exception e)
        {
            Log.Warn("server", $"Connexion {scope} terminée : {e.Message}");
        }
    }
}

async Task UdpEchoLoop(int port)
{
    using var udp = new UdpClient(new IPEndPoint(listenIp, port));
    while (!cts.IsCancellationRequested)
    {
        try
        {
            var result = await udp.ReceiveAsync(cts.Token);
            Packet request;
            try { request = Packet.Parse(result.Buffer); }
            catch
            {
                Log.Warn("udp", $"<= {result.RemoteEndPoint} {result.Buffer.Length} octets non décodables : {Convert.ToHexString(result.Buffer.AsSpan(0, Math.Min(64, result.Buffer.Length)))}");
                continue;
            }
            Log.Trace("udp", Log.FormatPacket($"<= {result.RemoteEndPoint}", request));
            if (request.Type != "ECHO")
            {
                Log.Warn("udp", $"Datagramme UDP non géré : {request.Type} de {result.RemoteEndPoint}");
                continue;
            }

            if (ulong.TryParse(request["UID"], out var echoUid))
                relay.LearnEndpoint(echoUid, result.RemoteEndPoint);

            var data = new Dictionary<string, string>
            {
                ["TXN"] = "ECHO",
                ["IP"] = result.RemoteEndPoint.Address.ToString(),
                ["PORT"] = result.RemoteEndPoint.Port.ToString(),
                ["ERR"] = "0",
                ["TYPE"] = "1",
                ["TID"] = request["TID"],
            };
            var response = new Packet("ECHO", TheaterTransmissionType.OkResponse, 0, data).Serialize();
            await udp.SendAsync(response, result.RemoteEndPoint, cts.Token);
        }
        catch (OperationCanceledException) { break; }
        catch (Exception e) { Log.Debug("server", $"UDP ECHO : {e.Message}"); }
    }
}
