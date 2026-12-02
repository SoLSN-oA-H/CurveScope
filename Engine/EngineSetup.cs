using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using static CurveScope.L10n;

namespace CurveScope.Engine;

/// <summary>
/// Downloads the test programs from their official sites (they are not redistributed with CurveScope)
/// and checks each file against a pinned size and SHA-256 before extracting it.
/// </summary>
public static class EngineSetup
{
    public sealed record Package(string Name, string Url, long Size, string Sha256, string Folder, string Home);

    public static readonly Package Prime95 = new("Prime95 30.19 build 20",
        "https://www.mersenne.org/download/software/v30/30.19/p95v3019b20.win64.zip", 8805545,
        "d9475f2ff3f4a6a701abc49a86a66126cb48abd10bda6fa87039d98fa8756bca", "prime95", "https://www.mersenne.org/download/");

    public static readonly Package YCruncher = new("y-cruncher v0.8.7.9547b",
        "https://cdn.numberworld.org/y-cruncher-downloads/y-cruncher%20v0.8.7.9547b.zip", 47198240,
        "3be696c1cc44907f2ea73aac35de4a5d45048255308f34ed4410a743163a4f87", "ycruncher", "https://www.numberworld.org/y-cruncher/");

    public static IEnumerable<Package> Needed()
    {
        if (!ExternalEngines.HasPrime95) yield return Prime95;
        var missing = ExternalEngines.Missing();
        if (missing.Any(m => m.StartsWith("y-cruncher"))) yield return YCruncher;
    }

    /// <summary>Download, verify and extract. Throws with a readable message on any problem.</summary>
    public static async Task Install(Package p, IProgress<string> progress, CancellationToken ct)
    {
        string root = ExternalEngines.Root;
        Directory.CreateDirectory(root);
        string zip = Path.Combine(root, p.Folder + ".download");
        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) })
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd("CurveScope");
            using var resp = await http.GetAsync(p.Url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(zip);
            var buf = new byte[1 << 16];
            long got = 0; int n; var last = DateTime.MinValue;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                got += n;
                if ((DateTime.Now - last).TotalMilliseconds > 300) { last = DateTime.Now; progress?.Report(T("Downloading {0}… {1:0}%", p.Name, 100.0 * got / p.Size)); }
            }
        }
        progress?.Report(T("Checking {0}…", p.Name));
        var info = new FileInfo(zip);
        string hash;
        await using (var fs = File.OpenRead(zip)) hash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
        if (info.Length != p.Size || hash != p.Sha256)
        {
            try { File.Delete(zip); } catch { }
            throw new InvalidDataException(T("The downloaded file does not match the expected checksum. It was deleted and nothing was installed."));
        }
        progress?.Report(T("Extracting {0}…", p.Name));
        string target = Path.Combine(root, p.Folder);
        string temp = target + ".new";
        if (Directory.Exists(temp)) Directory.Delete(temp, true);
        ZipFile.ExtractToDirectory(zip, temp);
        if (Directory.Exists(target)) Directory.Delete(target, true);
        Directory.Move(temp, target);
        try { File.Delete(zip); } catch { }
        progress?.Report(T("{0} installed.", p.Name));
    }
}
