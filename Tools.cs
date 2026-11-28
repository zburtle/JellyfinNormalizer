using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace JellyfinNormalizer;

/// <summary>Finds external tools, downloading them on first use when missing.</summary>
public static class Tools
{
    private const string BtbnBase = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/";

    public static string ToolsDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JellyfinNormalizer", "tools");

    /// <summary>
    /// Returns a runnable ffmpeg path: the user's --ffmpeg value, ffmpeg on PATH, a previously
    /// downloaded copy, or a fresh download (checksum-verified). Null if none could be obtained.
    /// </summary>
    public static async Task<string?> EnsureFFmpegAsync(string? configured)
    {
        if (!string.IsNullOrEmpty(configured) && configured != "ffmpeg") return configured;
        if (await RunsAsync("ffmpeg")) return "ffmpeg";

        var exeName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var local = Path.Combine(ToolsDir, exeName);
        if (File.Exists(local) && await RunsAsync(local)) return local;

        string? asset = null;
        if (OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.X64) asset = "ffmpeg-master-latest-win64-gpl.zip";
        else if (OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == Architecture.X64) asset = "ffmpeg-master-latest-linux64-gpl.tar.xz";
        else if (OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == Architecture.Arm64) asset = "ffmpeg-master-latest-linuxarm64-gpl.tar.xz";
        if (asset == null)
        {
            Console.Error.WriteLine("ffmpeg not found and no automatic download exists for this platform. Install it (e.g. brew install ffmpeg) or pass --ffmpeg PATH.");
            return null;
        }

        try
        {
            Console.WriteLine($"ffmpeg not found. Downloading {asset} from BtbN/FFmpeg-Builds (one time, about 100-200 MB)...");
            Directory.CreateDirectory(ToolsDir);
            var work = Path.Combine(ToolsDir, "download-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("JellyfinNormalizer");
                var archive = Path.Combine(work, asset);
                await using (var resp = await http.GetStreamAsync(BtbnBase + asset))
                await using (var file = File.Create(archive))
                    await resp.CopyToAsync(file);

                // Verify against the checksum list published with the release.
                var sums = await http.GetStringAsync(BtbnBase + "checksums.sha256");
                var line = sums.Split('\n').FirstOrDefault(l => l.TrimEnd().EndsWith(asset));
                if (line == null) throw new InvalidOperationException("no checksum published for " + asset);
                var expected = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
                string actual;
                await using (var fs = File.OpenRead(archive))
                    actual = Convert.ToHexString(await SHA256.HashDataAsync(fs));
                if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("checksum mismatch, refusing to use the download");

                var extracted = Path.Combine(work, "x");
                if (asset.EndsWith(".zip"))
                {
                    ZipFile.ExtractToDirectory(archive, extracted);
                }
                else
                {
                    Directory.CreateDirectory(extracted);
                    var psi = new ProcessStartInfo("tar") { UseShellExecute = false };
                    foreach (var a in new[] { "-xf", archive, "-C", extracted }) psi.ArgumentList.Add(a);
                    using var tar = Process.Start(psi)!;
                    await tar.WaitForExitAsync();
                    if (tar.ExitCode != 0) throw new InvalidOperationException("tar failed to extract the archive");
                }

                var found = Directory.EnumerateFiles(extracted, exeName, SearchOption.AllDirectories)
                    .FirstOrDefault(p => Path.GetFileName(Path.GetDirectoryName(p)) == "bin");
                if (found == null) throw new InvalidOperationException("ffmpeg not found inside the archive");
                File.Move(found, local, overwrite: true);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(local, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                                                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            finally
            {
                try { Directory.Delete(work, true); } catch { }
            }

            if (!await RunsAsync(local)) throw new InvalidOperationException("downloaded ffmpeg does not run");
            Console.WriteLine($"Installed ffmpeg to {local}");
            return local;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Could not download ffmpeg: {ex.Message}. Install it manually or pass --ffmpeg PATH.");
            return null;
        }
    }

    public static async Task<bool> RunsAsync(string exe, string versionArg = "-version")
    {
        try
        {
            var psi = new ProcessStartInfo(exe, versionArg)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var p = Process.Start(psi)!;
            _ = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            return p.ExitCode is 0 or 1; // mkvpropedit returns 1 for warnings
        }
        catch { return false; }
    }
}
