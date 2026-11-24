using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MeditechUpdater;

/// <summary>A new version the server offered, downloaded and checked.</summary>
sealed record Ready(string AppId, string Version, string File, string Sha256, string Args);

/// <summary>
/// One round: tell the server what's installed (that's also this PC's check-in for the version page), get
/// back what's newer for this PC, check each offer's signature, download and check it, then run each
/// installer silently once its program is idle. The updater's own update goes last, because its installer
/// closes the updater.
/// </summary>
sealed class Updater
{
    const string DefaultArgs = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART";
    static readonly TimeSpan RetryFailedAfter = TimeSpan.FromHours(6);
    static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(20);
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    static readonly HttpClient Download = new() { Timeout = TimeSpan.FromMinutes(60) };

    readonly Dictionary<string, Ready> _ready = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, DateTime> _failedUtc = new(StringComparer.OrdinalIgnoreCase); // "app|version"
    readonly HashSet<string> _toldBusy = new(StringComparer.OrdinalIgnoreCase);

    public bool HasPending => _ready.Count > 0;
    /// <summary>Something was installed since the last check: check in again soon so the version page is right.</summary>
    public bool InstalledSinceCheck { get; private set; }

    /// <summary>Throws on network trouble (the caller tries again sooner).</summary>
    public void Check()
    {
        InstalledSinceCheck = false;
        var apps = App.Installed();
        var list = string.Join(";", apps.Select(a => $"{a.Id}:{a.Version}"));
        var api = Paths.ApiUrl;
        var url = $"{api}?action=check&machine={Uri.EscapeDataString(Environment.MachineName)}" +
                  $"&user={Uri.EscapeDataString(Environment.UserName)}&apps={Uri.EscapeDataString(list)}";
        var doc = JsonNode.Parse(Http.GetStringAsync(url).GetAwaiter().GetResult());
        if (doc?["ok"]?.GetValue<bool>() != true) { Log.Warn("Server said no: " + doc?["error"]); return; }

        var offers = doc["updates"] as JsonArray ?? new JsonArray();
        Log.Info($"Checked {api}: {apps.Count} program(s) here [{list}], {offers.Count} update(s) offered");
        foreach (var o in offers)
        {
            if (o == null) continue;
            try { Take(o, apps, api); }
            catch (Exception ex) { Log.Error($"Update {o["app"]} {o["version"]}", ex); }
        }

        // Downloads nobody needs any more (installed, or replaced by a newer offer).
        try
        {
            if (Directory.Exists(Paths.Downloads))
                foreach (var f in Directory.EnumerateFiles(Paths.Downloads))
                    if (!_ready.Values.Any(r => r.File.Equals(f, StringComparison.OrdinalIgnoreCase))) File.Delete(f);
        }
        catch { }
    }

    void Take(JsonNode o, List<App> apps, string api)
    {
        var id = o["app"]!.GetValue<string>();
        var version = Version.Parse(o["version"]!.GetValue<string>()).ToString(3);
        var sha = o["sha256"]!.GetValue<string>().ToLowerInvariant();
        var size = o["size"]!.GetValue<long>();
        var sig = o["signature"]!.GetValue<string>();
        var args = o["args"]?.GetValue<string>() is { Length: > 0 } a ? a : DefaultArgs;
        var file = new Uri(new Uri(api), o["url"]!.GetValue<string>());

        var here = apps.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (here == null || Version.Parse(version) <= Version.Parse(here.Version)) return; // not ours to install, or not newer
        if (_failedUtc.TryGetValue($"{id}|{version}", out var failed) && DateTime.UtcNow - failed < RetryFailedAfter) return;
        if (_ready.TryGetValue(id, out var r) && r.Version == version) return;

        if (!Signing.Verify(id, version, sha, sig)) { Log.Warn($"{id} {version}: BAD SIGNATURE, ignored"); return; }
        if (file.Scheme != Uri.UriSchemeHttp && file.Scheme != Uri.UriSchemeHttps) throw new InvalidDataException("bad URL " + file);

        Directory.CreateDirectory(Paths.Downloads);
        var dest = Path.Combine(Paths.Downloads, $"{id}-{version}-Setup.exe");
        if (!(File.Exists(dest) && new FileInfo(dest).Length == size && Signing.Sha256(dest) == sha))
        {
            Log.Info($"{id} {here.Version} -> {version}: downloading {file}");
            var part = dest + ".part";
            try
            {
                using (var resp = Download.GetAsync(file, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
                {
                    resp.EnsureSuccessStatusCode();
                    using var src = resp.Content.ReadAsStream();
                    using var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None);
                    var buf = new byte[1 << 20];
                    long total = 0;
                    int n;
                    while ((n = src.Read(buf, 0, buf.Length)) > 0)
                    {
                        if ((total += n) > size) throw new InvalidDataException("download is bigger than announced");
                        dst.Write(buf, 0, n);
                    }
                }
                if (new FileInfo(part).Length != size || Signing.Sha256(part) != sha) throw new InvalidDataException("download doesn't match its signature");
                File.Move(part, dest, true);
            }
            finally { try { File.Delete(part); } catch { } }
        }
        _ready[id] = new Ready(id, version, dest, sha, args);
        Log.Info($"{id} {version}: downloaded and verified");
    }

    /// <summary>Installs what's ready and allowed now. True when the updater's own installer was started:
    /// the caller exits straight away (the installer closes it and starts the new one).</summary>
    /// <param name="waitForIdle">False: install even if the program says it's busy (only "--check-now --force").</param>
    public bool InstallReady(bool waitForIdle = true)
    {
        foreach (var r in _ready.Values.Where(r => !r.AppId.Equals(Paths.SelfId, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            var app = App.Installed().FirstOrDefault(a => a.Id.Equals(r.AppId, StringComparison.OrdinalIgnoreCase));
            if (app == null || Version.Parse(app.Version) >= Version.Parse(r.Version)) { _ready.Remove(r.AppId); continue; } // uninstalled, or updated some other way
            if (waitForIdle && !app.Idle)
            {
                if (_toldBusy.Add(r.AppId + r.Version)) Log.Info($"{r.AppId} {r.Version}: waiting until it isn't busy");
                continue;
            }
            Install(r, app);
        }

        // Its own update doesn't wait for busy programs: the new copy finds their updates again when it starts.
        if (_ready.TryGetValue(Paths.SelfId, out var self))
        {
            if (!StillGood(self)) return false;
            Log.Info($"{Paths.SelfId} {self.Version}: starting its installer and closing");
            Start(self, wait: false);
            return true;
        }
        return false;
    }

    void Install(Ready r, App app)
    {
        if (!StillGood(r)) return;
        Log.Info($"{r.AppId} {app.Version} -> {r.Version}: installing ({r.Args})");
        int code;
        try { code = Start(r, wait: true); }
        catch (Exception ex) { code = -1; Log.Error($"{r.AppId} {r.Version}: couldn't run the installer", ex); }

        var now = App.VersionOf(r.AppId);
        if (code == 0 && now != null && Version.Parse(now) >= Version.Parse(r.Version))
        {
            Log.Info($"{r.AppId}: now {now}");
            InstalledSinceCheck = true;
            _ready.Remove(r.AppId);
            try { File.Delete(r.File); } catch { }
        }
        else
        {
            Log.Warn($"{r.AppId} {r.Version}: install failed (exit {code}, registered version {now ?? "none"}); trying again in {RetryFailedAfter.TotalHours:0} h");
            _failedUtc[$"{r.AppId}|{r.Version}"] = DateTime.UtcNow;
            _ready.Remove(r.AppId);
        }
    }

    /// <summary>Checked again just before running: the file could have changed since it was downloaded.</summary>
    bool StillGood(Ready r)
    {
        if (File.Exists(r.File) && Signing.Sha256(r.File) == r.Sha256) return true;
        Log.Warn($"{r.AppId} {r.Version}: downloaded installer changed or vanished, discarded");
        _ready.Remove(r.AppId);
        try { File.Delete(r.File); } catch { }
        return false;
    }

    static int Start(Ready r, bool wait)
    {
        var psi = new ProcessStartInfo(r.File, r.Args) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(r.File)! };
        // Lets a program's installer know the updater is running it (BundleUpdater.iss: don't reinstall the
        // updater from inside a program's update, which would close the updater mid-way).
        psi.Environment["MEDITECHUPDATER_RUNNING"] = "1";
        using var p = Process.Start(psi)!;
        if (!wait) return 0;
        if (!p.WaitForExit(InstallTimeout)) { Log.Warn($"{r.AppId}: installer still running after {InstallTimeout.TotalMinutes:0} min"); return -2; }
        return p.ExitCode;
    }
}
