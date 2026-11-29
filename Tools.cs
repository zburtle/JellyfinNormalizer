using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace JellyfinNormalizer;

public sealed record WhisperTool(string Exe, string Model);

/// <summary>Finds external tools, downloading them on first use when missing.</summary>
public static class Tools
{
    // whisper.cpp release and model are pinned to exact files with known SHA-256, never "latest".
    private const string WhisperRelease = "https://github.com/ggml-org/whisper.cpp/releases/download/b5907/";
    private const string ModelUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.bin";
    private const string ModelSha256 = "60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe";

    private static (string Asset, string Sha256)? WhisperAsset()
    {
        var arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        if (OperatingSystem.IsWindows())
            return arm ? ("whisper-bin-win-cpu-arm64.zip", "4e522946827dcbc517d3cd7ee8d6cfe760e8143076924ac8513622694aa3ccfd")
                       : ("whisper-bin-x64.zip", "ecca07b277d943e9b9f4712856a144b857271a6b333104e511e1988e80db582b");
        if (OperatingSystem.IsLinux())
            return arm ? ("whisper-bin-ubuntu-arm64.tar.gz", "da2e86ac058e1db0281167355428665b82c0d92e4506d186a3894bec55ceefef")
                       : ("whisper-bin-ubuntu-x64.tar.gz", "a6199027fe5b4239c84171d2bca4c0ff44ec86a515494d5a39b237b212d429bd");
        return null;
    }

    /// <summary>
    /// whisper.cpp plus the "base" model for local speech language identification, downloaded once
    /// (about 10 MB + 148 MB) into the tools folder and checksum-verified. Null if unavailable.
    /// </summary>
    public static async Task<WhisperTool?> EnsureWhisperAsync()
    {
        var spec = WhisperAsset();
        if (spec == null)
        {
            Console.Error.WriteLine("No automatic whisper.cpp download exists for this platform; speech detection is unavailable.");
            return null;
        }
        var (asset, assetSha) = spec.Value;
        var exeName = OperatingSystem.IsWindows() ? "whisper-cli.exe" : "whisper-cli";
        var dir = Path.Combine(ToolsDir, "whisper-b5907");
        var model = Path.Combine(dir, "ggml-base.bin");

        string? FindExe() => Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, exeName, SearchOption.AllDirectories).FirstOrDefault() : null;

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("JellyfinNormalizer");
            Directory.CreateDirectory(dir);

            var exe = FindExe();
            if (exe == null)
            {
                Console.WriteLine($"Downloading whisper.cpp ({asset}, about 10 MB) for speech detection (one time)...");
                var archive = Path.Combine(dir, asset);
                await DownloadVerifiedAsync(http, WhisperRelease + asset, archive, assetSha);
                if (asset.EndsWith(".zip")) ZipFile.ExtractToDirectory(archive, dir, overwriteFiles: true);
                else
                {
                    var psi = new ProcessStartInfo("tar") { UseShellExecute = false };
                    foreach (var a in new[] { "-xzf", archive, "-C", dir }) psi.ArgumentList.Add(a);
                    using var tar = Process.Start(psi)!;
                    await tar.WaitForExitAsync();
                    if (tar.ExitCode != 0) throw new InvalidOperationException("tar failed to extract whisper.cpp");
                }
                File.Delete(archive);
                exe = FindExe() ?? throw new InvalidOperationException($"{exeName} not found in the archive");
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            if (!File.Exists(model))
            {
                Console.WriteLine("Downloading the whisper 'base' model (about 148 MB, one time)...");
                var part = model + ".part";
                await DownloadVerifiedAsync(http, ModelUrl, part, ModelSha256);
                File.Move(part, model, overwrite: true);
            }

            if (!await RunsAsync(exe, "--help")) throw new InvalidOperationException("whisper-cli does not run on this machine");
            return new WhisperTool(exe, model);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Could not set up whisper.cpp: {ex.Message}. Speech detection is unavailable.");
            return null;
        }
    }

    private static async Task DownloadVerifiedAsync(HttpClient http, string url, string dest, string sha256)
    {
        await using (var s = await http.GetStreamAsync(url))
        await using (var f = File.Create(dest))
            await s.CopyToAsync(f);
        string actual;
        await using (var fs = File.OpenRead(dest))
            actual = Convert.ToHexString(await SHA256.HashDataAsync(fs));
        if (!actual.Equals(sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(dest);
            throw new InvalidOperationException($"checksum mismatch for {Path.GetFileName(dest)}, refusing to use it");
        }
    }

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
