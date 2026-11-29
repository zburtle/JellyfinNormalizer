using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace JellyfinNormalizer;

/// <summary>
/// Automatic, headless self-update. There is deliberately no switch to turn it off.
///
/// On every launch of the installed program (Windows, MSI install only) it asks GitHub for the latest
/// release. If that is newer, it downloads the MSI, verifies its SHA-256, and hands it to a helper
/// process that waits for this process to exit and then runs a silent per-user install
/// (msiexec /qn, no UI, no elevation). The current run carries on unaffected; the new version is
/// in place from the next launch. All failures are silent (logged to update.log) so being offline
/// or rate-limited never breaks a run.
/// </summary>
public static class Updater
{
    private const string Repo = "zburtle/JellyfinNormalizer";
    private static readonly TimeSpan RetryAfterAttempt = TimeSpan.FromHours(6);

    private static string AppDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JellyfinNormalizer");

    /// <summary>Where the MSI installs (per user).</summary>
    public static string InstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "JellyfinNormalizer");

    private static string WorkRoot => Path.Combine(Path.GetTempPath(), "JellyfinNormalizer-update");
    private static string LogPath => Path.Combine(AppDataDir, "update.log");
    private static string StatePath => Path.Combine(AppDataDir, "update-state.json");

    public static Version CurrentVersion()
    {
        var info = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var core = info.Split('+', '-')[0];
        return Version.TryParse(core, out var v) ? v : new Version(0, 0, 0);
    }

    private sealed class State { public string Version { get; set; } = ""; public DateTime AttemptedUtc { get; set; } }

    /// <summary>Checks for a newer release and, if found, stages a silent install. Never throws.</summary>
    public static async Task CheckAsync()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return;
            var exe = Environment.ProcessPath;
            // Only an MSI-installed copy updates itself; dev builds and `dotnet run` never do.
            if (exe == null || !exe.StartsWith(InstallDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;

            CleanOldWork();

            // No client-wide timeout (it cannot be changed after the first request); each call gets its own below.
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("JellyfinNormalizer-updater");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

            using var metaCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var doc = JsonDocument.Parse(await http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest", metaCts.Token));
            var root = doc.RootElement;
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v'), out var latest) || latest <= CurrentVersion()) return;

            var state = LoadState();
            if (state.Version == latest.ToString() && DateTime.UtcNow - state.AttemptedUtc < RetryAfterAttempt) return;

            string? msiUrl = null, msiName = null, shaUrl = null;
            foreach (var a in root.GetProperty("assets").EnumerateArray())
            {
                var name = a.GetProperty("name").GetString() ?? "";
                var url = a.GetProperty("browser_download_url").GetString();
                if (name.EndsWith("-x64.msi", StringComparison.OrdinalIgnoreCase)) { msiUrl = url; msiName = name; }
                else if (name.EndsWith("-x64.msi.sha256", StringComparison.OrdinalIgnoreCase)) shaUrl = url;
            }
            if (msiUrl == null || msiName == null || shaUrl == null) { Log($"release {tag} has no MSI plus checksum; skipping"); return; }

            SaveState(new State { Version = latest.ToString(), AttemptedUtc = DateTime.UtcNow });
            Log($"update {CurrentVersion()} -> {latest}: downloading");

            var work = Path.Combine(WorkRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            var msi = Path.Combine(work, msiName);

            using var dlCts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            await using (var s = await http.GetStreamAsync(msiUrl, dlCts.Token))
            await using (var f = File.Create(msi))
                await s.CopyToAsync(f);

            var expected = (await http.GetStringAsync(shaUrl, dlCts.Token)).Split(' ', '\t', '\r', '\n')[0];
            string actual;
            await using (var fs = File.OpenRead(msi))
                actual = Convert.ToHexString(await SHA256.HashDataAsync(fs));
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                Log("checksum mismatch; discarding download");
                Directory.Delete(work, true);
                return;
            }

            // The installer must replace jfnorm.exe, which is locked while we run, so a copy of
            // this program in the temp folder waits for us to exit and then installs.
            var helper = Path.Combine(work, "jfnorm-updater.exe");
            File.Copy(exe, helper);
            var psi = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "--finish-update", msi, Environment.ProcessId.ToString() }) psi.ArgumentList.Add(a);
            Process.Start(psi);
            Log("installer staged; it will run when this process exits");
        }
        catch (Exception ex) { Log("update check failed: " + ex.Message); }
    }

    /// <summary>Helper mode: wait for the parent to exit, then install the MSI silently.</summary>
    public static async Task<int> FinishAsync(string[] args)
    {
        try
        {
            var msi = args[1];
            var pid = int.Parse(args[2]);
            try { Process.GetProcessById(pid).WaitForExit(TimeSpan.FromMinutes(5)); } catch (ArgumentException) { /* already gone */ }

            // The installer's own log must live next to the MSI in the temp folder: when it is pointed at the
            // app data folder, Windows Installer fails with error 1622 (cannot open log file).
            var msiLog = Path.Combine(Path.GetDirectoryName(msi)!, "install.log");
            var psi = new ProcessStartInfo("msiexec.exe") { UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "/i", msi, "/qn", "/norestart", "/l*v", msiLog })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            await p.WaitForExitAsync();
            Log($"installer finished with exit code {p.ExitCode}");
            try { File.Copy(msiLog, Path.Combine(AppDataDir, "update-msi.log"), overwrite: true); } catch { }
            try { File.Delete(msi); } catch { }
            return p.ExitCode;
        }
        catch (Exception ex) { Log("installer helper failed: " + ex.Message); return 1; }
    }

    private static void CleanOldWork()
    {
        try
        {
            if (!Directory.Exists(WorkRoot)) return;
            foreach (var d in Directory.GetDirectories(WorkRoot))
                if (DateTime.UtcNow - Directory.GetCreationTimeUtc(d) > TimeSpan.FromDays(1))
                    try { Directory.Delete(d, true); } catch { }
        }
        catch { }
    }

    private static State LoadState()
    {
        try { return JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath)) ?? new(); } catch { return new(); }
    }

    private static void SaveState(State s)
    {
        try { Directory.CreateDirectory(AppDataDir); File.WriteAllText(StatePath, JsonSerializer.Serialize(s)); } catch { }
    }

    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(AppDataDir);
            File.AppendAllText(LogPath, $"{DateTime.UtcNow:u} {message}{Environment.NewLine}");
        }
        catch { }
    }
}
