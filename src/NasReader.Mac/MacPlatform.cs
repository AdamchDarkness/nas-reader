using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using Photino.NET;
using SkiaSharp;

namespace NasReader.Server;

public static class MacPlatform
{
    public static PhotinoWindow? Window;
}

/// <summary>
/// The macOS side of what differs from Windows (see Server/Platform.Windows.cs).
///
/// Books keep their Windows-style NAS paths (\\lord_of_adam\Share\dir\file.cbz) so that their ids,
/// computed from that path, are the same as on the PC and the phones, and sync keeps working.
/// macOS reaches the NAS through the shares mounted by the Finder (/Volumes/Share): <see cref="Local"/>
/// turns a NAS path into the mounted one.
/// </summary>
public static class Platform
{
    public static string OsName => $"macOS {Environment.OSVersion.Version} · {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}";

    public static string HeadScript => ";window.NAS_MAC=true";

    // ------------------------------------------------------------------ mounted shares

    record Mount(string Host, string Share, string Path);

    static List<Mount> _mounts = new();
    static long _mountsAt = -1;
    static readonly object Gate = new();
    static readonly Regex MountLine = new(@"^//(?:[^@/]*@)?(?<host>[^/]+)/(?<share>.+?) on (?<path>.+?) \((?:smbfs|afpfs|nfs)", RegexOptions.Compiled);

    /// <summary>The SMB shares mounted right now (from the "mount" command, read at most every 5 seconds).</summary>
    static List<Mount> Mounts()
    {
        lock (Gate)
        {
            if (_mountsAt >= 0 && Environment.TickCount64 - _mountsAt < 5000) return _mounts;
            var list = new List<Mount>();
            foreach (var line in Run("/sbin/mount", [], 5000).Split('\n'))
            {
                var m = MountLine.Match(line.Trim());
                if (m.Success)
                    list.Add(new Mount(m.Groups["host"].Value, Uri.UnescapeDataString(m.Groups["share"].Value).Normalize(), m.Groups["path"].Value));
            }
            _mountsAt = Environment.TickCount64;
            return _mounts = list;
        }
    }

    static string Bare(string host)
    {
        host = host.Trim().TrimEnd('.').ToLowerInvariant();
        foreach (var suffix in new[] { "._smb._tcp.local", ".local" })
            if (host.EndsWith(suffix)) host = host[..^suffix.Length];
        return host;
    }

    static readonly Dictionary<string, HashSet<string>> Addresses = new();

    static HashSet<string> AddressesOf(string host)
    {
        lock (Addresses)
            if (Addresses.TryGetValue(host, out var known)) return known;
        var set = new HashSet<string>();
        if (IPAddress.TryParse(host, out var ip)) set.Add(ip.ToString());
        else
            foreach (var h in new[] { host, Bare(host) + ".local" })
                try
                {
                    var t = Dns.GetHostAddressesAsync(h);
                    if (t.Wait(1500)) foreach (var a in t.Result) set.Add(a.ToString());
                }
                catch { }
        lock (Addresses) Addresses[host] = set;
        return set;
    }

    /// <summary>Is a share mounted from <paramref name="mounted"/> one of <paramref name="nas"/>'s (by name, or by address when mounted by IP)?</summary>
    static bool SameHost(string mounted, string nas)
    {
        if (Bare(mounted) == Bare(nas)) return true;
        var a = AddressesOf(mounted);
        return a.Count > 0 && a.Overlaps(AddressesOf(nas));
    }

    static Mount? Find(string host, string share) =>
        Mounts().FirstOrDefault(m => string.Equals(m.Share, share, StringComparison.OrdinalIgnoreCase) && SameHost(m.Host, host));

    /// <summary>"\\nas\Share\a\b" → ("nas", "Share", "a/b")</summary>
    static (string host, string share, string rest)? SplitNas(string path)
    {
        if (!path.StartsWith(@"\\")) return null;
        var parts = path[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        return (parts[0], parts[1], string.Join('/', parts.Skip(2)));
    }

    /// <summary>Where a path can be opened on this Mac, or null when its share is not mounted.</summary>
    public static string? TryLocal(string path)
    {
        var nas = SplitNas(path);
        if (nas == null) return path;
        var (host, share, rest) = nas.Value;
        var m = Find(host, share);
        return m == null ? null : rest.Length == 0 ? m.Path : System.IO.Path.Combine(m.Path, rest);
    }

    public static string Local(string path) => TryLocal(path) ?? throw new IOException(
        $"Le partage {SplitNas(path)?.share} de la NAS n'est pas connecté sur ce Mac. Ouvre-le dans le Finder (Aller → Se connecter au serveur → smb://{SplitNas(path)?.host}).");

    /// <summary>The NAS shares mounted on this Mac (macOS cannot list the others without asking for the password).</summary>
    public static List<string> DiscoverShares(string nas) =>
        Mounts().Where(m => SameHost(m.Host, nas))
            .Select(m => $@"\\{nas}\{m.Share}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>A share of the NAS is mounted: it is reachable even when its name does not resolve here.</summary>
    public static bool NasMounted(Settings s) => s.HasNas && DiscoverShares(s.Nas).Count > 0;

    static bool _askedMount;

    /// <summary>
    /// Before a scan: when the NAS shares are not mounted, asks the Finder to connect them once per session.
    /// macOS uses the password saved in the keychain, or asks for it and offers to save it.
    /// </summary>
    public static void EnsureNasMounted(Settings s)
    {
        if (_askedMount || !s.HasNas) return;
        List<string> wanted = s.Roots.Count > 0
            ? s.Roots.Select(SplitNas).Where(x => x != null && Find(x.Value.host, x.Value.share) == null).Select(x => $"{x!.Value.host}/{x.Value.share}").ToList()
            : DiscoverShares(s.Nas).Count == 0 ? [s.Nas] : [];
        if (wanted.Count == 0) return;
        _askedMount = true;
        foreach (var target in wanted)
        {
            // "smb://nas" alone shows the Finder's list of shares: pick them all.
            var host = target.Split('/')[0];
            var rest = target[host.Length..];
            foreach (var h in new[] { host, Bare(host) + ".local" }.Distinct())
            {
                var url = "smb://" + h + string.Join('/', rest.Split('/').Select(Uri.EscapeDataString));
                Log.Info($"Connexion de {url}");
                Run("/usr/bin/osascript", ["-e", $"mount volume \"{url}\""], 180_000);
                lock (Gate) _mountsAt = -1;
                if (Mounts().Any(m => SameHost(m.Host, host))) break;
            }
        }
    }

    // ------------------------------------------------------------------ Finder and windows

    /// <summary>The macOS folder picker. A folder on a mounted NAS share is given as its NAS path.</summary>
    public static string? PickFolder()
    {
        var picked = Run("/usr/bin/osascript",
            ["-e", "POSIX path of (choose folder with prompt \"Dossier de comics, mangas ou livres à ajouter\")"], 600_000).Trim();
        if (picked.Length == 0) return null;
        picked = picked.TrimEnd('/');
        foreach (var m in Mounts().OrderByDescending(m => m.Path.Length))
            if (picked == m.Path || picked.StartsWith(m.Path + "/"))
            {
                var settings = Settings.Current;
                var host = settings.HasNas && SameHost(m.Host, settings.Nas) ? settings.Nas : Bare(m.Host);
                return $@"\\{host}\{m.Share}" + picked[m.Path.Length..].Replace('/', '\\');
            }
        return picked;
    }

    public static void Reveal(string path) => Run("/usr/bin/open", ["-R", path], 10_000);

    public static void OpenFile(string path) => Run("/usr/bin/open", [path], 10_000);

    public static void Quit()
    {
        var w = MacPlatform.Window;
        w?.Invoke(() => w.Close());
    }

    static string Run(string exe, string[] args, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return ""; }
            return output.Result;
        }
        catch (Exception ex)
        {
            Log.Error($"{exe} {string.Join(' ', args)}", ex);
            return "";
        }
    }
}

public static class Imaging
{
    static readonly SKSamplingOptions Sampling = new(SKCubicResampler.Mitchell);

    public static async Task<byte[]> ResizeToJpegAsync(Stream input, uint width)
    {
        using var ms = new MemoryStream();
        await input.CopyToAsync(ms);
        return Resize(ms.ToArray(), width);
    }

    static byte[] Resize(byte[] data, uint width)
    {
        using var src = SKBitmap.Decode(data) ?? throw new InvalidDataException("Image illisible.");
        int w = (int)Math.Min(width, (uint)src.Width);
        int h = Math.Max(1, (int)((long)src.Height * w / Math.Max(1, src.Width)));
        return Jpeg(src, w, h);
    }

    /// <summary>Draws the image at the given size on white (no black behind transparent PNGs) and encodes it.</summary>
    public static byte[] Jpeg(SKBitmap src, int w, int h)
    {
        using var dst = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(dst))
        using (var image = SKImage.FromBitmap(src))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawImage(image, new SKRect(0, 0, w, h), Sampling);
        }
        using var img = SKImage.FromBitmap(dst);
        using var encoded = img.Encode(SKEncodedImageFormat.Jpeg, 82);
        return encoded.ToArray();
    }
}

/// <summary>A PDF open for rendering, with PDFium (it reads only the parts it needs).</summary>
public sealed class PdfDoc : IDisposable
{
    FileStream _stream = null!;
    readonly object _gate = new();
    public int PageCount { get; private set; }

    public static Task<PdfDoc> OpenAsync(string file) => Task.Run(() =>
    {
        var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, FileOptions.RandomAccess);
        try { return new PdfDoc { _stream = fs, PageCount = PDFtoImage.Conversion.GetPageCount(fs, leaveOpen: true) }; }
        catch { fs.Dispose(); throw; }
    });

    /// <summary>Renders a page as JPEG; <paramref name="width"/> picks the width from the page size (w, h).</summary>
    public Task<byte[]> RenderJpegAsync(int index, Func<double, double, uint> width) => Task.Run(() =>
    {
        lock (_gate)
        {
            var first = width(1, 1.414); // most pages are portrait
            var bmp = Render(index, first);
            var wanted = width(bmp.Width, bmp.Height);
            if (wanted != first) { bmp.Dispose(); bmp = Render(index, wanted); }
            using (bmp) return Imaging.Jpeg(bmp, bmp.Width, bmp.Height);
        }
    });

    SKBitmap Render(int index, uint width)
    {
        _stream.Position = 0;
        return PDFtoImage.Conversion.ToImage(_stream, page: index, leaveOpen: true,
            options: new PDFtoImage.RenderOptions { Width = (int)width, WithAspectRatio = true, WithAnnotations = true, BackgroundColor = SKColors.White });
    }

    public void Dispose()
    {
        lock (_gate) _stream.Dispose();
    }
}
