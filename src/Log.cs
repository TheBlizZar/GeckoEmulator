using System.Text;

namespace GeckoEmulator;

public enum LogLevel { Trace = 0, Debug = 1, Info = 2, Warn = 3, Error = 4 }

public static class Log
{
    private static readonly object _lock = new();
    private static StreamWriter? _file;

    public static LogLevel Min { get; set; } = LogLevel.Info;

    public static void Init(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        _file = new StreamWriter(filePath, append: true) { AutoFlush = true };
    }

    public static void Trace(string scope, string msg) => Write(LogLevel.Trace, scope, msg);
    public static void Debug(string scope, string msg) => Write(LogLevel.Debug, scope, msg);
    public static void Info(string scope, string msg) => Write(LogLevel.Info, scope, msg);
    public static void Warn(string scope, string msg) => Write(LogLevel.Warn, scope, msg);
    public static void Error(string scope, string msg) => Write(LogLevel.Error, scope, msg);

    public static void Write(LogLevel level, string scope, string msg)
    {
        if (level < Min) return;

        var line = $"{DateTime.Now:HH:mm:ss.fff} {Tag(level)} [{scope}] {msg}";
        lock (_lock)
        {
            var prev = Console.ForegroundColor;
            Console.ForegroundColor = Color(level);
            Console.WriteLine(line);
            Console.ForegroundColor = prev;
            _file?.WriteLine(line);
        }
    }

    private static string Tag(LogLevel l) => l switch
    {
        LogLevel.Trace => "TRACE",
        LogLevel.Debug => "DEBUG",
        LogLevel.Info => "INFO ",
        LogLevel.Warn => "WARN ",
        _ => "ERROR",
    };

    private static ConsoleColor Color(LogLevel l) => l switch
    {
        LogLevel.Trace => ConsoleColor.DarkGray,
        LogLevel.Debug => ConsoleColor.Gray,
        LogLevel.Info => ConsoleColor.White,
        LogLevel.Warn => ConsoleColor.Yellow,
        _ => ConsoleColor.Red,
    };

    public static string FormatPacket(string direction, Protocol.Packet p)
    {
        var sb = new StringBuilder();
        sb.Append(direction).Append(' ')
          .Append(p.Type).Append('/').Append(p.Txn)
          .Append("  id=").Append(p.Id)
          .Append(" tt=0x").Append(p.TransmissionType.ToString("x8"));
        if (p.Data.Count > 0)
        {
            sb.Append(" {");
            var first = true;
            foreach (var kv in p.Data)
            {
                if (!first) sb.Append("; ");
                first = false;
                sb.Append(kv.Key).Append('=').Append(kv.Value);
            }
            sb.Append('}');
        }
        return sb.ToString();
    }
}
