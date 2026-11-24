using System.Threading;
using Microsoft.Win32;

namespace MeditechUpdater;

/// <summary>
/// A program on this PC the updater looks after. Each program's installer registers it under
/// HKCU\Software\Meditech\Apps\&lt;AppId&gt; (or HKLM for a per-machine install) with:
///   Version     "1.2.3"  (rewritten by each install, so it always says what's there)
///   InstallDir  where it's installed
///   Exe         its exe's file name (optional, for the log and the version page)
/// </summary>
sealed record App(string Id, string Version, string InstallDir, string? Exe, bool PerMachine)
{
    /// <summary>Programs registered on this PC. HKCU wins over HKLM for the same id.</summary>
    public static List<App> Installed()
    {
        var found = new Dictionary<string, App>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hive, perMachine) in new[] { (Registry.LocalMachine, true), (Registry.CurrentUser, false) })
        {
            try
            {
                using var root = hive.OpenSubKey(Paths.AppsKey);
                if (root == null) continue;
                foreach (var id in root.GetSubKeyNames())
                {
                    using var k = root.OpenSubKey(id);
                    if (k?.GetValue("Version") is not string v || !System.Version.TryParse(v, out _)) continue;
                    found[id] = new App(id, v, k.GetValue("InstallDir") as string ?? "", k.GetValue("Exe") as string, perMachine);
                }
            }
            catch (Exception ex) { Log.Error($"Reading {(perMachine ? "HKLM" : "HKCU")}\\{Paths.AppsKey}", ex); }
        }
        return found.Values.OrderBy(a => a.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string? VersionOf(string id) => Installed().FirstOrDefault(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase))?.Version;

    /// <summary>
    /// May this program be updated right now? A program can say it's busy (e.g. MeditechSync while it syncs,
    /// or while its window is open) with a manual-reset event named Local\Meditech.&lt;AppId&gt;.Idle that it keeps
    /// set while it's fine to close it. No event (not running, or doesn't use it): yes.
    /// </summary>
    public bool Idle
    {
        get
        {
            try
            {
                if (!EventWaitHandle.TryOpenExisting($@"Local\Meditech.{Id}.Idle", out var ev)) return true;
                using (ev) return ev.WaitOne(0);
            }
            catch { return true; }
        }
    }
}
