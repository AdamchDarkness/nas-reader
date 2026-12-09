#if !MACOS
using System.Diagnostics;
using System.Text;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace NasReader.Server;

/// <summary>
/// What differs between Windows and macOS. The Mac version of this class lives in
/// src/NasReader.Mac/MacPlatform.cs and is compiled instead of this one (MACOS constant).
/// </summary>
public static class Platform
{
    public static string OsName => $"Windows {Environment.OSVersion.Version}";

    /// <summary>Extra script put in the page head.</summary>
    public static string HeadScript => "";

    /// <summary>Where a book's path can be opened. On Windows, \\nas\share paths are read directly.</summary>
    public static string Local(string path) => path;
    public static string? TryLocal(string path) => path;

    /// <summary>Nothing to do on Windows: \\nas paths are opened with the saved credentials.</summary>
    public static void EnsureNasMounted(Settings s) { }
    public static bool NasMounted(Settings s) => false;

    public static List<string> DiscoverShares(string nas)
    {
        var shares = new List<string>();
        try
        {
            var psi = new ProcessStartInfo("net", $"view \\\\{nas}")
            {
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage),
            };
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(15000);
            foreach (var line in output.Split('\n'))
            {
                // "Comics Mangas Livre  Disk           Comics,Mangas,Livre"
                var idx = line.IndexOf("  Disk", StringComparison.Ordinal);
                if (idx > 0) shares.Add(line[..idx].Trim());
            }
        }
        catch { }
        return shares.Select(s => $@"\\{nas}\{s}").ToList();
    }

    static System.Windows.Forms.Form? MainForm =>
        System.Windows.Forms.Application.OpenForms.Cast<System.Windows.Forms.Form>().FirstOrDefault();

    /// <summary>The Windows folder picker, shown over the app window.</summary>
    public static string? PickFolder()
    {
        var form = MainForm;
        if (form == null) return null;
        string? picked = null;
        form.Invoke(() =>
        {
            using var dlg = new System.Windows.Forms.FolderBrowserDialog { Description = "Dossier de comics, mangas ou livres à ajouter", UseDescriptionForTitle = true, ShowNewFolderButton = false };
            if (dlg.ShowDialog(form) == System.Windows.Forms.DialogResult.OK) picked = dlg.SelectedPath;
        });
        return picked;
    }

    public static void Reveal(string path) => Process.Start("explorer.exe", $"/select,\"{path}\"");

    public static void OpenFile(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    public static void Quit()
    {
        var form = MainForm;
        form?.BeginInvoke(() => System.Windows.Forms.Application.Exit());
    }
}

public static class Imaging
{
    public static async Task<byte[]> ResizeToJpegAsync(Stream input, uint width)
    {
        using var ras = new InMemoryRandomAccessStream();
        // Not disposed on purpose: disposing the wrapper would close the WinRT stream.
        var w = ras.AsStreamForWrite();
        await input.CopyToAsync(w);
        await w.FlushAsync();
        ras.Seek(0);
        var dec = await BitmapDecoder.CreateAsync(ras);
        uint targetW = Math.Min(width, dec.PixelWidth);
        uint targetH = Math.Max(1, (uint)((ulong)dec.PixelHeight * targetW / Math.Max(1u, dec.PixelWidth)));
        using var bmp = await dec.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            new BitmapTransform { ScaledWidth = targetW, ScaledHeight = targetH, InterpolationMode = BitmapInterpolationMode.Fant },
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        using var output = new InMemoryRandomAccessStream();
        var props = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(0.82, Windows.Foundation.PropertyType.Single) };
        var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, props);
        enc.SetSoftwareBitmap(bmp);
        await enc.FlushAsync();
        output.Seek(0);
        using var ms = new MemoryStream();
        await output.AsStreamForRead().CopyToAsync(ms);
        return ms.ToArray();
    }
}

/// <summary>A PDF open for rendering. Windows' PDF engine reads only the parts it needs, straight from the NAS.</summary>
public sealed class PdfDoc : IDisposable
{
    PdfDocument _doc = null!;
    FileStream _stream = null!;
    public int PageCount => (int)_doc.PageCount;

    public static async Task<PdfDoc> OpenAsync(string file)
    {
        var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, FileOptions.RandomAccess);
        try { return new PdfDoc { _doc = await PdfDocument.LoadFromStreamAsync(fs.AsRandomAccessStream()), _stream = fs }; }
        catch { fs.Dispose(); throw; }
    }

    /// <summary>Renders a page as JPEG; <paramref name="width"/> picks the width from the page size (w, h).</summary>
    public async Task<byte[]> RenderJpegAsync(int index, Func<double, double, uint> width)
    {
        using var page = _doc.GetPage((uint)index);
        var size = page.Size;
        var w = width(size.Width, size.Height);
        using var stream = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(stream, new PdfPageRenderOptions
        {
            DestinationWidth = w,
            DestinationHeight = (uint)(w * size.Height / Math.Max(1, size.Width)),
            BitmapEncoderId = BitmapEncoder.JpegEncoderId,
        });
        stream.Seek(0);
        using var ms = new MemoryStream();
        await stream.AsStreamForRead().CopyToAsync(ms);
        return ms.ToArray();
    }

    public void Dispose() => _stream.Dispose();
}
#endif
