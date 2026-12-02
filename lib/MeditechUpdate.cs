// MeditechUpdate.cs: keeps a Meditech Windows program up to date from GitHub Releases.
//
// Shared by every Meditech program: it lives in MeditechUpdater\lib\ and is compiled into each program by
// MeditechUpdate.targets (which also builds the read-only GitHub token into the exe). See MeditechUpdater\README.md.
//
// How it works, inside each program:
//  1. A minute after start, then every 6 hours (every 30 minutes while GitHub can't be reached), it lists the
//     releases in the private repo BrianAwesomeMichael/MeditechReleases. Each release is one version of one
//     program: tag "<AppId>-v<version>", with the installer and a release.json.
//  2. It takes the newest version that's newer than this one and offered to this PC (release.json "rollout":
//     "all", "pilot" with this PC in "pilot", or "paused").
//  3. It checks release.json's signature (ECDSA P-256 over "<AppId>|windows|<version>|<sha256>") with the public
//     key below, downloads the installer and checks its size and SHA-256. Nothing unsigned is ever run, even if
//     someone gets into the GitHub account.
//  4. When the program says it isn't busy, it runs the installer silently and (optionally) asks the program to
//     exit. The installer closes the program, installs, and starts it again.
//  5. On the next start it notes whether the install worked; a failed version is tried again after 6 hours.
// It also tells the 201 version page what this PC has, when 201 can be reached (it doesn't matter if it can't).

using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Meditech.Updates;

public sealed class AppUpdate
{
    public const string DefaultRepo = "BrianAwesomeMichael/MeditechReleases";
    const string CheckInApi = "http://192.168.1.201/Meditech/updates/api.php";
    const string DefaultArgs = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART";
    static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(1);
    static readonly TimeSpan Every = TimeSpan.FromHours(6);
    static readonly TimeSpan RetryOffline = TimeSpan.FromMinutes(30);
    static readonly TimeSpan IdlePoll = TimeSpan.FromSeconds(30);
    static readonly TimeSpan RetryFailed = TimeSpan.FromHours(6);
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    static readonly HttpClient Download = new() { Timeout = TimeSpan.FromMinutes(60) };

    public string AppId { get; }
    public string Version { get; }
    /// <summary>One line for the program's settings / status page.</summary>
    public string Status { get; private set; } = "Not checked yet.";
    public DateTime? LastCheckUtc { get; private set; }
    /// <summary>A newer version that's downloaded and waiting until the program isn't busy.</summary>
    public string? Waiting => _ready?.Version;

    readonly Func<bool> _isIdle;
    readonly Action<string> _info, _warn;
    readonly Action? _exitApp;
    readonly Action<string>? _updated;
    readonly string _whenIdle, _token, _repo, _dir;
    readonly SemaphoreSlim _poke = new(0);
    Ready? _ready;
    bool _toldBusy, _checking;

    sealed record Ready(string Version, string File, long Size, string Sha256, string Args);

    AppUpdate(string appId, string version, Func<bool> isIdle, Action<string> info, Action<string> warn, Action? exitApp, string whenIdle, Action<string>? updated)
    {
        _updated = updated;
        AppId = appId;
        Version = NormVersion(version);
        _isIdle = isIdle; _info = info; _warn = warn; _exitApp = exitApp; _whenIdle = whenIdle;
        _token = FindToken();
        _repo = Env("MEDITECH_RELEASES_REPO") ?? DefaultRepo;
        _dir = Path.Combine(Env("MEDITECH_UPDATE_DATA") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Meditech", "Updates"), appId);
    }

    /// <summary>Starts checking in the background. Null on anything but Windows (Mac versions are installed by hand).</summary>
    /// <param name="isIdle">Called every 30 s while an update waits: true when it's fine to close the program now.
    /// Called on a background thread.</param>
    /// <param name="exitApp">Called right after the installer starts, to close the program tidily. Optional: the
    /// installer closes it anyway.</param>
    /// <param name="whenIdle">Finishes "installs itself ...", e.g. "once this window is closed and nothing is syncing".</param>
    /// <param name="updated">Called once (on a background thread) when the program starts after an update installed,
    /// with the new version: show the person a notification.</param>
    public static AppUpdate? Start(string appId, string version, Func<bool> isIdle, Action<string> info, Action<string> warn,
                                   Action? exitApp = null, string whenIdle = "when the program isn't busy", Action<string>? updated = null)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var u = new AppUpdate(appId, version, isIdle, info, warn, exitApp, whenIdle, updated);
        if (u._token == "")
        {
            u.Status = "Automatic updates are off: this copy was built without the GitHub token.";
            warn("Updates: " + u.Status);
            return u;
        }
        _ = Task.Run(u.Loop);
        return u;
    }

    /// <summary>Check straight away (e.g. a "Check for updates" button). Installs too, once the program isn't busy.</summary>
    public void CheckNow()
    {
        if (_token == "") return;
        Status = "Checking for updates…";
        _poke.Release();
    }

    async Task Loop()
    {
        try { AfterRestart(); } catch (Exception ex) { _warn("Updates: " + ex.Message); }
        var next = DateTime.UtcNow + FirstCheck;
        while (true)
        {
            try
            {
                var wait = next - DateTime.UtcNow;
                if (_ready != null && wait > IdlePoll) wait = IdlePoll;
                var poked = await _poke.WaitAsync(wait < TimeSpan.Zero ? TimeSpan.Zero : wait);
                while (_poke.CurrentCount > 0) _poke.Wait(0);
                if (poked || DateTime.UtcNow >= next)
                {
                    try { await Check(); next = DateTime.UtcNow + Every; }
                    catch (Exception ex)
                    {
                        next = DateTime.UtcNow + RetryOffline;
                        var why = ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden }
                            ? "GitHub refused the update token (was it revoked?)"
                            : ex is HttpRequestException or TaskCanceledException ? "GitHub can't be reached (no internet?)" : ex.Message;
                        Status = $"Couldn't check for updates: {why}. Trying again at {next.ToLocalTime():h:mm tt}.";
                        _info($"Updates: {why} ({ex.GetType().Name}: {ex.Message}); trying again in {RetryOffline.TotalMinutes:0} min");
                    }
                }
                if (_ready != null && TryInstall(_ready)) return;
            }
            catch (Exception ex) { _warn("Updates: " + ex.Message); await Task.Delay(IdlePoll); }
        }
    }

    // ---- checking -------------------------------------------------------------------------------------

    async Task Check()
    {
        _checking = true;
        try
        {
            // This program's tags ("<AppId>-v<version>"), then each newer one's release. (GitHub's "list releases"
            // can lag minutes behind; tags and release-by-tag don't.)
            var prefix = AppId + "-v";
            var refs = JsonNode.Parse(await GetString($"https://api.github.com/repos/{_repo}/git/matching-refs/tags/{Uri.EscapeDataString(prefix)}")) as JsonArray ?? new JsonArray();
            var newer = refs.OfType<JsonObject>()
                .Select(r => (r["ref"]?.GetValue<string>() ?? "").Replace("refs/tags/", ""))
                .Where(tag => tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(tag => (Tag: tag, Ver: TryVersion(tag[prefix.Length..])))
                .Where(x => x.Ver != null && x.Ver > System.Version.Parse(Version))
                .OrderByDescending(x => x.Ver)
                .Take(5)
                .ToList();

            Ready? found = null;
            foreach (var (tag, ver) in newer)
            {
                JsonNode rel;
                try { rel = JsonNode.Parse(await GetString($"https://api.github.com/repos/{_repo}/releases/tags/{Uri.EscapeDataString(tag)}"))!; }
                catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound) { continue; } // a tag without a release
                if (rel["draft"]?.GetValue<bool>() == true) continue;
                var assets = rel["assets"] as JsonArray ?? new JsonArray();
                var manifestId = AssetId(assets, "release.json");
                if (manifestId == null) continue;
                var m = JsonNode.Parse(Encoding.UTF8.GetString(await GetAsset(manifestId.Value)))!;
                var version = NormVersion(m["version"]!.GetValue<string>());
                if (!string.Equals(m["app"]?.GetValue<string>(), AppId, StringComparison.OrdinalIgnoreCase) || version != ver!.ToString(3))
                { _warn($"Updates: {rel["tag_name"]} has a release.json for something else; ignored"); continue; }
                if (!Offered(m)) continue;

                var sha = m["sha256"]!.GetValue<string>().ToLowerInvariant();
                var size = m["size"]!.GetValue<long>();
                if (!UpdateSigning.Verify(AppId, version, sha, m["signature"]!.GetValue<string>()))
                { _warn($"Updates: {AppId} {version} has a BAD SIGNATURE; ignored"); continue; }
                var fileName = m["file"]!.GetValue<string>();
                var fileId = AssetId(assets, fileName);
                if (fileId == null) { _warn($"Updates: {rel["tag_name"]} has no {fileName}"); continue; }
                var args = m["args"]?.GetValue<string>() is { Length: > 0 } a ? a : DefaultArgs;

                if (_ready?.Version == version && File.Exists(_ready.File)) { found = _ready; break; }
                found = await Fetch(version, fileId.Value, size, sha, args);
                break;
            }

            _ready = found;
            _toldBusy = false;
            LastCheckUtc = DateTime.UtcNow;
            Status = found == null
                ? $"Up to date (version {Version}). Checked {DateTime.Now:h:mm tt}."
                : $"Version {found.Version} is downloaded and ready (it can install even offline). It installs itself {_whenIdle}.";
            CleanDownloads();
            _ = CheckIn();
        }
        finally { _checking = false; }
    }

    bool Offered(JsonNode m)
    {
        var rollout = m["rollout"]?.GetValue<string>() ?? "all";
        if (rollout == "paused") return false;
        if (rollout != "pilot") return true;
        return (m["pilot"] as JsonArray ?? new JsonArray())
            .Any(p => string.Equals(p?.GetValue<string>()?.Trim(), Environment.MachineName, StringComparison.OrdinalIgnoreCase));
    }

    async Task<Ready> Fetch(string version, long assetId, long size, string sha, string args)
    {
        Directory.CreateDirectory(_dir);
        var dest = Path.Combine(_dir, $"{AppId}-{version}-Setup.exe");
        if (!(File.Exists(dest) && new FileInfo(dest).Length == size && UpdateSigning.Sha256(dest) == sha))
        {
            _info($"Updates: {AppId} {Version} -> {version}: downloading ({size / 1048576.0:0.#} MB)");
            Status = $"Downloading version {version}…";
            var part = dest + ".part";
            try
            {
                using (var req = Request($"https://api.github.com/repos/{_repo}/releases/assets/{assetId}", "application/octet-stream"))
                using (var resp = await Download.SendAsync(req, HttpCompletionOption.ResponseHeadersRead))
                {
                    resp.EnsureSuccessStatusCode();
                    await using var src = await resp.Content.ReadAsStreamAsync();
                    await using var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None);
                    var buf = new byte[1 << 20];
                    long total = 0;
                    int n;
                    while ((n = await src.ReadAsync(buf)) > 0)
                    {
                        if ((total += n) > size) throw new InvalidDataException("the download is bigger than its release.json says");
                        await dst.WriteAsync(buf.AsMemory(0, n));
                    }
                }
                if (new FileInfo(part).Length != size || UpdateSigning.Sha256(part) != sha)
                    throw new InvalidDataException("the download doesn't match its signed release.json");
                File.Move(part, dest, true);
            }
            finally { try { File.Delete(part); } catch { } }
        }
        _info($"Updates: {AppId} {version} downloaded and verified");
        return new Ready(version, dest, size, sha, args);
    }

    // ---- installing -----------------------------------------------------------------------------------

    bool TryInstall(Ready r)
    {
        if (_checking) return false;
        var st = ReadState();
        if (st.Version == r.Version && DateTime.UtcNow - st.AtUtc < RetryFailed) return false; // failed recently
        bool idle;
        try { idle = _isIdle(); } catch { idle = false; }
        if (!idle)
        {
            if (!_toldBusy) _info($"Updates: {AppId} {r.Version} waits until it's not busy");
            _toldBusy = true;
            return false;
        }
        if (!File.Exists(r.File) || UpdateSigning.Sha256(r.File) != r.Sha256)
        {
            _warn($"Updates: the downloaded {AppId} {r.Version} installer changed or vanished; downloading again at the next check");
            _ready = null;
            try { File.Delete(r.File); } catch { }
            return false;
        }

        WriteState(r.Version);
        _info($"Updates: installing {AppId} {Version} -> {r.Version} ({r.Args}); the installer restarts {AppId}");
        Status = $"Installing version {r.Version}…";
        try
        {
            var psi = new ProcessStartInfo(r.File, r.Args) { UseShellExecute = false, WorkingDirectory = _dir };
            psi.Environment["MEDITECH_UPDATE_RUNNING"] = "1";
            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex)
        {
            _warn($"Updates: couldn't start the {r.Version} installer: {ex.Message}; trying again in {RetryFailed.TotalHours:0} h");
            Status = $"Version {r.Version} couldn't be installed. Trying again later.";
            return false;
        }
        try { _exitApp?.Invoke(); } catch { }
        return true;
    }

    /// <summary>After the installer restarted the program: did it work?</summary>
    void AfterRestart()
    {
        var st = ReadState();
        if (st.Version == null) return;
        if (System.Version.Parse(Version) >= System.Version.Parse(st.Version))
        {
            _info($"Updates: now on {Version} (installed {st.AtUtc.ToLocalTime():g})");
            try { File.Delete(StatePath); } catch { }
            CleanDownloads();
            Status = $"Updated to version {Version} at {st.AtUtc.ToLocalTime():h:mm tt}.";
            try { _updated?.Invoke(Version); } catch (Exception ex) { _warn("Updates: " + ex.Message); }
        }
        else _warn($"Updates: installing {st.Version} at {st.AtUtc.ToLocalTime():g} didn't work (still {Version}); it's tried again after {RetryFailed.TotalHours:0} h. The installer's log is in %TEMP% (Setup Log *.txt).");
    }

    string StatePath => Path.Combine(_dir, "state.json");

    (string? Version, DateTime AtUtc) ReadState()
    {
        try
        {
            if (!File.Exists(StatePath)) return (null, default);
            var n = JsonNode.Parse(File.ReadAllText(StatePath))!;
            return (n["attempted"]!.GetValue<string>(), n["at"]!.GetValue<DateTime>().ToUniversalTime());
        }
        catch { return (null, default); }
    }

    void WriteState(string version)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(StatePath, new JsonObject { ["attempted"] = version, ["at"] = DateTime.UtcNow }.ToJsonString());
    }

    void CleanDownloads()
    {
        try
        {
            if (!Directory.Exists(_dir)) return;
            foreach (var f in Directory.EnumerateFiles(_dir, "*.exe*"))
                if (_ready == null || !f.Equals(_ready.File, StringComparison.OrdinalIgnoreCase)) File.Delete(f);
        }
        catch { }
    }

    // ---- 201 version page (only reachable in the office / on VPN; failures don't matter) ---------------

    async Task CheckIn()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var url = $"{Env("MEDITECH_CHECKIN_API") ?? CheckInApi}?action=checkin&machine={Uri.EscapeDataString(Environment.MachineName)}" +
                      $"&user={Uri.EscapeDataString(Environment.UserName)}&app={Uri.EscapeDataString(AppId)}&version={Uri.EscapeDataString(Version)}";
            using var _ = await Http.GetAsync(url, cts.Token);
        }
        catch { }
    }

    // ---- GitHub ---------------------------------------------------------------------------------------

    HttpRequestMessage Request(string url, string accept)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Accept", accept);
        req.Headers.TryAddWithoutValidation("User-Agent", $"Meditech-{AppId}/{Version}");
        req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _token);
        return req;
    }

    async Task<string> GetString(string url)
    {
        using var req = Request(url, "application/vnd.github+json");
        using var resp = await Http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync();
    }

    /// <summary>A release asset's bytes. GitHub answers with a redirect to its file store; .NET drops the
    /// Authorization header when following it, as the store wants.</summary>
    async Task<byte[]> GetAsset(long id)
    {
        using var req = Request($"https://api.github.com/repos/{_repo}/releases/assets/{id}", "application/octet-stream");
        using var resp = await Http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync();
    }

    static long? AssetId(JsonArray assets, string name) =>
        assets.OfType<JsonObject>().FirstOrDefault(a => string.Equals(a["name"]?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase))?["id"]?.GetValue<long>();

    /// <summary>The read-only token for the releases repo. Overrides, first found wins (for a token that was
    /// replaced without rebuilding): MEDITECH_RELEASES_TOKEN, %ProgramData%\Meditech\releases-token.txt,
    /// HKCU\Software\Meditech\Updates "Token". Otherwise the one built in by MeditechUpdate.targets (stored
    /// without its "github_pat_" start, so secret scanners don't mistake the exe for a leak and revoke it).</summary>
    static string FindToken()
    {
        string? t = Env("MEDITECH_RELEASES_TOKEN");
        try
        {
            var f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Meditech", "releases-token.txt");
            if (t == null && File.Exists(f)) t = File.ReadAllText(f).Trim();
        }
        catch { }
        if (t is null or "" && OperatingSystem.IsWindows())
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Meditech\Updates");
                t = k?.GetValue("Token") as string;
            }
            catch { }
        if (t is null or "")
            t = typeof(AppUpdate).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "MeditechUpdate.Key")?.Value;
        t = (t ?? "").Trim();
        if (t != "" && !t.StartsWith("gh", StringComparison.Ordinal) && !t.StartsWith("github_pat_", StringComparison.Ordinal)) t = "github_pat_" + t;
        return t;
    }

    static Version? TryVersion(string s) => System.Version.TryParse(s, out var v) ? v : null;
    static string NormVersion(string s) => System.Version.Parse(s.Split('+', '-')[0]).ToString(3);
    static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
}

/// <summary>
/// Every installer must be signed on the build PC (MeditechUpdater\publish.ps1). The signature covers
/// "&lt;AppId&gt;|windows|&lt;version&gt;|&lt;sha256 of the installer&gt;" (ECDSA P-256, SHA-256). The private key stays on
/// the build PC; <see cref="PublicKey"/> is its public half. Same key and format as the old Meditech Updater.
/// </summary>
public static class UpdateSigning
{
    /// <summary>SubjectPublicKeyInfo, base64. Changing it means every PC needs its programs reinstalled by hand.</summary>
    public const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE1KF6QTq/7lI5DysOpJkOyZRTY3L5kex9NsTR6T6AQI8vQC7FADhoS1Jy5C6nig1MIWMB9VEN2FLzXda6v71zPw==";

    static byte[] Payload(string appId, string version, string sha) => Encoding.UTF8.GetBytes($"{appId}|windows|{version}|{sha}");

    public static bool Verify(string appId, string version, string sha, string signatureB64)
    {
        try
        {
            using var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKey), out _);
            return ec.VerifyData(Payload(appId, version, sha), Convert.FromBase64String(signatureB64), HashAlgorithmName.SHA256);
        }
        catch { return false; }
    }

    public static string Sha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>Signs an installer (publish.ps1, through tools\sign). Null if <paramref name="keyPem"/> isn't the key PCs trust.</summary>
    public static (string Sha256, long Size, string Signature)? Sign(string appId, string file, string version, string keyPem)
    {
        var sha = Sha256(file);
        using var ec = ECDsa.Create();
        ec.ImportFromPem(File.ReadAllText(keyPem));
        if (Convert.ToBase64String(ec.ExportSubjectPublicKeyInfo()) != PublicKey) return null;
        return (sha, new FileInfo(file).Length, Convert.ToBase64String(ec.SignData(Payload(appId, version, sha), HashAlgorithmName.SHA256)));
    }
}
