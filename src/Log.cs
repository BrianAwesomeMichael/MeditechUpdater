namespace MeditechUpdater;

/// <summary>%LOCALAPPDATA%\MeditechUpdater\logs\updater-YYYY-MM-DD.log, kept 30 days.</summary>
static class Log
{
    static readonly object Gate = new();
    static string Dir => Path.Combine(Paths.DataDir, "logs");
    static bool _pruned;

    public static void Info(string msg) => Write("INFO ", msg);
    public static void Warn(string msg) => Write("WARN ", msg);
    public static void Error(string msg, Exception ex) => Write("ERROR", $"{msg}: {ex.GetType().Name}: {ex.Message}");

    static void Write(string level, string msg)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Dir);
                File.AppendAllText(Path.Combine(Dir, $"updater-{DateTime.Now:yyyy-MM-dd}.log"),
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {level} {msg}{Environment.NewLine}");
                if (!_pruned)
                {
                    _pruned = true;
                    foreach (var f in Directory.EnumerateFiles(Dir, "updater-*.log"))
                        if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-30)) File.Delete(f);
                }
            }
        }
        catch { /* logging must never break updating */ }
    }
}
