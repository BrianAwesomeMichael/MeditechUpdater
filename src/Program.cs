using System.Threading;

namespace MeditechUpdater;

/// <summary>
///   MeditechUpdater.exe                  Runs in the background (started at login): checks the 201 server
///                                        a minute after starting, then every 6 hours.
///   MeditechUpdater.exe --check-now      Check straight away: tells the running copy to, or does one
///                                        round itself if none is running. Add --force to install even
///                                        into a program that says it's busy.
///   MeditechUpdater.exe --keygen &lt;dir&gt;   Makes the signing key pair (once, on the build PC).
///   MeditechUpdater.exe --sign &lt;app&gt; &lt;installer&gt; &lt;version&gt; &lt;key.pem&gt; &lt;out.json&gt;   (publish.ps1)
/// </summary>
static class Program
{
    const string InstanceName = @"Local\MeditechUpdater";
    const string CheckNowName = @"Local\MeditechUpdater.CheckNow";
    static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(1);
    static readonly TimeSpan Every = TimeSpan.FromHours(6);
    static readonly TimeSpan RetryOffline = TimeSpan.FromMinutes(30);
    static readonly TimeSpan PendingPoll = TimeSpan.FromMinutes(1);

    public static string Version => typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0";

    static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--keygen") return Signing.KeyGen(args[1]);
        if (args.Length >= 6 && args[0] == "--sign") return Signing.Sign(args[1], args[2], args[3], args[4], args[5]);

        var checkNow = args.Contains("--check-now");
        using var instance = new Mutex(true, InstanceName, out var first);
        if (!first)
        {
            // Already running: poke it (a second plain start, e.g. from the Start menu, does the same).
            try { using var ev = EventWaitHandle.OpenExisting(CheckNowName); ev.Set(); } catch { }
            return 0;
        }

        var u = new Updater();
        if (checkNow) return Once(u, force: args.Contains("--force"));
        return Background(u);
    }

    /// <summary>--check-now with no copy running: one round, then exit.</summary>
    static int Once(Updater u, bool force)
    {
        Log.Info($"MeditechUpdater {Version}: one check (--check-now{(force ? " --force" : "")})");
        try { u.Check(); }
        catch (Exception ex) { Log.Error("Check failed", ex); return 1; }
        u.InstallReady(waitForIdle: !force);
        return 0;
    }

    static int Background(Updater u)
    {
        using var poke = new EventWaitHandle(false, EventResetMode.AutoReset, CheckNowName);
        Log.Info($"MeditechUpdater {Version} started on {Environment.MachineName} as {Environment.UserName} ({Paths.ApiUrl})");
        var next = DateTime.UtcNow + FirstCheck;
        while (true)
        {
            var wait = next - DateTime.UtcNow;
            if (u.HasPending && wait > PendingPoll) wait = PendingPoll;
            var poked = poke.WaitOne(wait < TimeSpan.Zero ? TimeSpan.Zero : wait);
            if (poked || DateTime.UtcNow >= next)
            {
                try { u.Check(); next = DateTime.UtcNow + Every; }
                catch (Exception ex)
                {
                    // Out of the office / off VPN, or the server is down: try again sooner.
                    Log.Info($"Can't reach the update server ({ex.GetType().Name}: {ex.Message}); trying again in {RetryOffline.TotalMinutes:0} min");
                    next = DateTime.UtcNow + RetryOffline;
                }
            }
            try { if (u.InstallReady()) return 0; }
            catch (Exception ex) { Log.Error("Installing", ex); }
            // Report the new versions straight away (the check is also the check-in for the version page).
            if (u.InstalledSinceCheck) next = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        }
    }
}
