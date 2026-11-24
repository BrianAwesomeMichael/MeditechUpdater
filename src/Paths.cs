using System.Text.Json.Nodes;

namespace MeditechUpdater;

static class Paths
{
    public const string SelfId = "MeditechUpdater";
    const string DefaultApi = "http://192.168.1.201/Meditech/updates/api.php";

    /// <summary>%LOCALAPPDATA%\MeditechUpdater (logs, downloads, optional settings.json).
    /// MEDITECHUPDATER_DATA points a test copy somewhere else.</summary>
    public static string DataDir =>
        Env("MEDITECHUPDATER_DATA") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MeditechUpdater");

    /// <summary>Where installed programs register themselves (HKCU, and HKLM for per-machine installs).
    /// MEDITECHUPDATER_REGKEY lets a test use its own key.</summary>
    public static string AppsKey => Env("MEDITECHUPDATER_REGKEY") ?? @"Software\Meditech\Apps";

    /// <summary>The 201 server's updates/api.php. settings.json {"ApiUrl": "..."} or MEDITECHUPDATER_API overrides it.</summary>
    public static string ApiUrl
    {
        get
        {
            if (Env("MEDITECHUPDATER_API") is { } env) return env;
            try
            {
                var f = Path.Combine(DataDir, "settings.json");
                if (File.Exists(f) && JsonNode.Parse(File.ReadAllText(f))?["ApiUrl"]?.GetValue<string>() is { Length: > 0 } url) return url;
            }
            catch (Exception ex) { Log.Error("settings.json unreadable", ex); }
            return DefaultApi;
        }
    }

    public static string Downloads => Path.Combine(DataDir, "downloads");

    static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
}
