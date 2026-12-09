using System.Text.RegularExpressions;

namespace RadioPit.Core;

/// <summary>Tiny file logger. Anything that looks like a UUID key is redacted (docs ch. 1: never log the key).</summary>
public static partial class Log
{
    static readonly object Gate = new();
    static string? _path;
    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")] private static partial Regex Uuid();

    public static void Init(string path) { _path = path; System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!); Rotate(); }

    public static string Redact(string s) => Uuid().Replace(s, "<redacted>");

    public static void Info(string msg) => Write("INF", msg);
    public static void Warn(string msg) => Write("WRN", msg);
    public static void Error(string msg, Exception? ex = null) => Write("ERR", ex is null ? msg : $"{msg}: {ex.GetType().Name}: {ex.Message}");

    static void Write(string level, string msg)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {Redact(msg)}";
        System.Diagnostics.Debug.WriteLine(line);
        if (_path is null) return;
        lock (Gate) { try { File.AppendAllText(_path, line + Environment.NewLine); } catch { } }
    }

    static void Rotate()
    {
        try { if (_path is not null && File.Exists(_path) && new FileInfo(_path).Length > 2_000_000) File.Move(_path, _path + ".old", true); } catch { }
    }
}
