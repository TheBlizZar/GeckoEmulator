using System.Text.Json;

namespace GeckoEmulator;

public sealed class ServerConfig
{
    public string ListenAddress { get; set; } = "0.0.0.0";

    public int[] FeslPorts { get; set; } = [18201];

    public int TheaterPort { get; set; } = 18336;

    public string TheaterAddress { get; set; } = "127.0.0.1";

    public int MessengerPort { get; set; } = 0;

    public bool RelayEnabled { get; set; } = true;

    public string RelayAddress { get; set; } = "";

    public int RelayPortBase { get; set; } = 20000;
    public int RelayPortCount { get; set; } = 500;

    public string RelayCaptureFile { get; set; } = "";

    public bool RebroadcasterEnabled { get; set; } = true;

    public string RebroadcasterAddress { get; set; } = "";

    public int RebroadcasterPort { get; set; } = 21000;

    public int RebroadcasterPortCount { get; set; } = 1;

    public int RebroadcasterMeshMode { get; set; } = 0;

    public int RebroadcasterMaxPlayers { get; set; } = 12;

    public string RebroadcasterSearchFallback { get; set; } = "NoServer";

    public bool RebroadcasterSearchCreatesGame =>
        string.Equals(RebroadcasterSearchFallback, "Create", StringComparison.OrdinalIgnoreCase);

    public string RebroadcasterCreateMode { get; set; } = "Join";

    public bool RebroadcasterCreateJoinsWaitingGame =>
        !string.Equals(RebroadcasterCreateMode, "New", StringComparison.OrdinalIgnoreCase);

    public string LogFile { get; set; } = "server.log";

    public string LogLevel { get; set; } = "Info";

    public static ServerConfig Load(string path)
    {
        if (!File.Exists(path)) return new ServerConfig();
        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<ServerConfig>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new ServerConfig();
        }
        catch (Exception e)
        {
            Console.WriteLine($"config.json illisible ({e.Message}), valeurs par défaut utilisées.");
            return new ServerConfig();
        }
    }

    public string EffectiveRebroadcasterAddress =>
        string.IsNullOrWhiteSpace(RebroadcasterAddress) ? TheaterAddress : RebroadcasterAddress;

    public LogLevel ParsedLogLevel =>
        Enum.TryParse<LogLevel>(LogLevel, ignoreCase: true, out var lvl) ? lvl : GeckoEmulator.LogLevel.Info;
}
