using System.Printing;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Xps;
using Windows.Data.Pdf;
using Windows.Storage.Streams;
using WpfSize = System.Windows.Size;

namespace PrintServer;

/// <summary>Geometri halaman (satuan 1/96 inci) hasil dari PrintTicket + capability driver.</summary>
public sealed record PageGeometry(WpfSize Page, Rect Imageable)
{
    /// <param name="forceFullPage">true = borderless: area cetak = seluruh kertas. Driver Epson tidak melaporkan
    /// area borderless lewat PrintCapabilities, jadi dipaksa dari config (PrinterRoute.Borderless).</param>
    public static PageGeometry From(PrintQueue queue, PrintTicket ticket, bool forceFullPage = false)
    {
        double w = ticket.PageMediaSize?.Width ?? 793.7, h = ticket.PageMediaSize?.Height ?? 1122.5; // default A4
        if (w > h) (w, h) = (h, w);
        if (forceFullPage) return new PageGeometry(new WpfSize(w, h), new Rect(0, 0, w, h));
        var area = queue.GetPrintCapabilities(ticket).PageImageableArea;
        var rect = area is null || area.ExtentWidth <= 0
            ? new Rect(0, 0, w, h)
            : new Rect(area.OriginWidth, area.OriginHeight, area.ExtentWidth, area.ExtentHeight);
        return new PageGeometry(new WpfSize(w, h), rect);
    }
}

/// <summary>Sumber halaman: PDF (dirender per halaman, lazy) atau satu gambar.</summary>
public interface IPageSource : IDisposable
{
    int PageCount { get; }
    /// <summary>Ukuran asli halaman dalam 1/96 inci (untuk gambar: ukuran pixel).</summary>
    WpfSize GetNaturalSize(int index);
    /// <summary>Render halaman ke bitmap dengan target pixel tertentu (sudah benar orientasi EXIF).</summary>
    BitmapSource Render(int index, int pixelWidth, int pixelHeight);
}

public sealed class PdfSource : IPageSource
{
    readonly PdfDocument _doc;
    readonly IRandomAccessStream _stream;

    public PdfSource(string path)
    {
        var bytes = File.ReadAllBytes(path);
        _stream = new InMemoryRandomAccessStream();
        using (var w = new DataWriter(_stream.GetOutputStreamAt(0)))
        {
            w.WriteBytes(bytes);
            w.StoreAsync().AsTask().GetAwaiter().GetResult();
            w.FlushAsync().AsTask().GetAwaiter().GetResult();
            w.DetachStream();
        }
        try
        {
            _doc = PdfDocument.LoadFromStreamAsync(_stream).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("PDF tidak bisa dibuka (rusak atau terkunci password): " + ex.Message, ex);
        }
        if (_doc.IsPasswordProtected)
            throw new InvalidOperationException("PDF terkunci password.");
    }

    public int PageCount => (int)_doc.PageCount;

    public WpfSize GetNaturalSize(int index)
    {
        using var page = _doc.GetPage((uint)index);
        var s = page.Size; // DIP (1/96 inci), sudah memperhitungkan rotasi halaman
        return new WpfSize(s.Width, s.Height);
    }

    public BitmapSource Render(int index, int pixelWidth, int pixelHeight)
    {
        using var page = _doc.GetPage((uint)index);
        using var outStream = new InMemoryRandomAccessStream();
        var opts = new PdfPageRenderOptions
        {
            DestinationWidth = (uint)Math.Max(1, pixelWidth),
            DestinationHeight = (uint)Math.Max(1, pixelHeight),
            BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255),
            BitmapEncoderId = Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,
        };
        page.RenderToStreamAsync(outStream, opts).AsTask().GetAwaiter().GetResult();

        var ms = new MemoryStream();
        using (var s = outStream.AsStreamForRead()) s.CopyTo(ms);
        ms.Position = 0;
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    public void Dispose() => _stream.Dispose();
}

public sealed class ImageSource : IPageSource
{
    readonly BitmapSource _image;

    public ImageSource(string path)
    {
        BitmapFrame frame;
        try
        {
            using var fs = File.OpenRead(path);
            var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            frame = dec.Frames[0];
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Format gambar tidak didukung / file rusak: " + ex.Message, ex);
        }

        BitmapSource img = frame;
        // Batasi resolusi agar spool tidak raksasa: 4x6 @ 600dpi = 3600 px sisi panjang.
        const int maxLong = 4800;
        var longSide = Math.Max(img.PixelWidth, img.PixelHeight);
        if (longSide > maxLong)
        {
            var scale = (double)maxLong / longSide;
            img = new TransformedBitmap(img, new ScaleTransform(scale, scale));
        }

        img = ApplyExifOrientation(img, ReadOrientation(frame));
        if (img.Format != PixelFormats.Bgr32 && img.Format != PixelFormats.Pbgra32)
            img = new FormatConvertedBitmap(img, PixelFormats.Pbgra32, null, 0);
        _image = new WriteableBitmap(img); // materialize sekali
        _image.Freeze();
    }

    static int ReadOrientation(BitmapFrame frame)
    {
        try
        {
            if (frame.Metadata is BitmapMetadata md && md.ContainsQuery("System.Photo.Orientation"))
                return Convert.ToInt32(md.GetQuery("System.Photo.Orientation"));
        }
        catch { }
        return 1;
    }

    static BitmapSource ApplyExifOrientation(BitmapSource img, int o)
    {
        Transform? t = o switch
        {
            2 => new ScaleTransform(-1, 1),
            3 => new RotateTransform(180),
            4 => new ScaleTransform(1, -1),
            5 => new TransformGroup { Children = { new ScaleTransform(-1, 1), new RotateTransform(270) } },
            6 => new RotateTransform(90),
            7 => new TransformGroup { Children = { new ScaleTransform(-1, 1), new RotateTransform(90) } },
            8 => new RotateTransform(270),
            _ => null,
        };
        return t is null ? img : new TransformedBitmap(img, t);
    }

    public int PageCount => 1;
    public WpfSize GetNaturalSize(int index) => new(_image.PixelWidth, _image.PixelHeight);
    public BitmapSource Render(int index, int pixelWidth, int pixelHeight) => _image;
    public void Dispose() { }
}

/// <summary>Paginator lazy: tiap halaman dirender saat diminta oleh XpsDocumentWriter.</summary>
public sealed class SourcePaginator : DocumentPaginator
{
    readonly IPageSource _src;
    readonly PageGeometry _geo;
    readonly FitMode _fit;
    readonly int _copies;
    readonly double _dpi;
    readonly IReadOnlyList<int> _pages; // index halaman sumber yang dicetak (0-based, urut)

    public SourcePaginator(IPageSource src, PageGeometry geo, FitMode fit, int copies, double dpi, IReadOnlyList<int>? pages = null)
    {
        _src = src; _geo = geo; _fit = fit; _copies = Math.Max(1, copies); _dpi = dpi;
        _pages = pages is { Count: > 0 } ? pages : Enumerable.Range(0, src.PageCount).ToList();
        PageSize = geo.Page;
    }

    public override bool IsPageCountValid => true;
    public override int PageCount => _pages.Count * _copies;
    public override WpfSize PageSize { get; set; }
    public override IDocumentPaginatorSource? Source => null;

    /// <summary>Dipanggil saat halaman ke-(n+1) dari PageCount mulai dirender untuk dikirim ke printer.</summary>
    public Action<int, int>? OnPage { get; init; }

    public override DocumentPage GetPage(int pageNumber)
    {
        OnPage?.Invoke(pageNumber + 1, PageCount);
        var idx = _pages[pageNumber % _pages.Count];
        var visual = BuildVisual(idx);
        var full = new Rect(_geo.Page);
        return new DocumentPage(visual, _geo.Page, full, full);
    }

    public DrawingVisual BuildVisual(int idx)
    {
        var area = _geo.Imageable;
        var natural = _src.GetNaturalSize(idx);

        // Putar 90° kalau orientasi konten beda dengan orientasi kertas.
        bool rotate = (natural.Width > natural.Height) != (area.Width > area.Height)
                      && Math.Abs(natural.Width - natural.Height) > 1;
        double cw = rotate ? natural.Height : natural.Width;   // ukuran konten setelah diputar
        double ch = rotate ? natural.Width : natural.Height;

        double scale;
        bool isImage = _src is ImageSource;
        double sFit = Math.Min(area.Width / cw, area.Height / ch);
        double sFill = Math.Max(area.Width / cw, area.Height / ch);
        scale = _fit switch
        {
            FitMode.Fill => sFill,
            FitMode.Fit => sFit,
            _ => isImage ? sFit : Math.Min(1.0, sFit), // ShrinkOnly
        };

        double dw = cw * scale, dh = ch * scale;
        var dest = new Rect(area.X + (area.Width - dw) / 2, area.Y + (area.Height - dh) / 2, dw, dh);

        // Ukuran pixel render (sebelum rotasi), sesuai DPI target.
        int pxW = (int)Math.Round((rotate ? dh : dw) / 96.0 * _dpi);
        int pxH = (int)Math.Round((rotate ? dw : dh) / 96.0 * _dpi);
        BitmapSource bmp = _src.Render(idx, pxW, pxH);
        if (rotate)
        {
            bmp = new TransformedBitmap(bmp, new RotateTransform(90));
            bmp.Freeze();
        }

        var dv = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.HighQuality);
        using (var dc = dv.RenderOpen())
        {
            dc.PushClip(new RectangleGeometry(area));
            dc.DrawImage(bmp, dest);
            dc.Pop();
        }
        return dv;
    }
}

public static class PrintEngine
{
    /// <summary>Jumlah halaman file (PDF dibuka sebentar; gambar = 1).</summary>
    public static int CountPages(string path, FileKind kind)
    {
        if (kind == FileKind.Image) return 1;
        using var src = new PdfSource(path);
        return src.PageCount;
    }

    public static IPageSource Open(string path, FileKind kind) =>
        kind == FileKind.Pdf ? new PdfSource(path) : new ImageSource(path);

    /// <summary>
    /// Tentukan antrean Windows + PrintTicket untuk (printer, profil). Kalau ada PrinterRoute, job dikirim ke
    /// antrean tujuan dan (bila UseQueueSettings) memakai setting Printing Preferences antrean itu apa adanya.
    /// Wajib dipanggil di thread STA. Caller harus Dispose queue.
    /// </summary>
    public static (PrintQueue Queue, TicketBuilder.Result Tb, bool Borderless, PrinterRoute? Route) Resolve(
        LocalPrintServer server, AppSettings cfg, string printerName, string profileName)
    {
        var profile = cfg.Profiles[profileName];
        var route = cfg.FindRoute(printerName, profileName);
        if (route is null)
        {
            var q = server.GetPrintQueue(printerName);
            var r = TicketBuilder.Build(q, profile);
            bool bl = r.Selected.TryGetValue("PageBorderless", out var b) && b.StartsWith("Borderless");
            return (q, r, bl, null);
        }

        PrintQueue queue;
        try { queue = server.GetPrintQueue(route.Queue); }
        catch (Exception) when (route.Optional)
        {
            // Antrean opsional belum dibuat (mis. laptop lain belum jalankan setup-epson-dokumen.bat): pakai printer asli.
            var q = server.GetPrintQueue(printerName);
            var r = TicketBuilder.Build(q, profile);
            bool bl = r.Selected.TryGetValue("PageBorderless", out var b) && b.StartsWith("Borderless");
            return (q, r, bl, null);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Antrean \"{route.Queue}\" (untuk {profileName} di {printerName}) tidak ditemukan di Windows. " +
                "Buat dulu dengan setup-epson-kartu.bat (Run as administrator). Detail: " + ex.Message, ex);
        }
        var tb = route.UseQueueSettings ? TicketBuilder.FromQueue(queue, profile) : TicketBuilder.Build(queue, profile);
        return (queue, tb, route.Borderless, route);
    }

    /// <summary>Kirim job ke printer. Wajib dipanggil di thread STA.</summary>
    /// <param name="progress">Dipanggil tiap halaman mulai dikirim (halaman ke-n, total), supaya status web tidak terlihat macet.</param>
    public static void Print(AppSettings cfg, PrintJob job, Action<string> log, Action<int, int>? progress = null)
    {
        using var server = new LocalPrintServer();
        var (queue, tb, borderless, route) = Resolve(server, cfg, job.Printer, job.Profile);
        using var _q = queue;
        if (route is not null) log($"Dialihkan ke antrean \"{queue.Name}\"" + (route.UseQueueSettings ? " (pakai setting Printing Preferences antrean)" : ""));
        foreach (var w in tb.Warnings) log("PERINGATAN: " + w);
        log("Setting: " + string.Join(", ", tb.Selected.Select(kv => $"{kv.Key}={kv.Value}")));

        var ticket = tb.Ticket;
        ticket.CopyCount = 1; // copy dibuat oleh paginator supaya pasti ter-collate
        var geo = PageGeometry.From(queue, ticket, borderless);

        using var src = Open(job.StoredPath, job.Kind);
        // Pilihan halaman hanya berlaku untuk PDF; gambar selalu 1 halaman.
        var pages = job.Kind == FileKind.Pdf ? PageRange.Parse(job.PageRange, src.PageCount) : [0];
        job.Pages = pages.Count;
        job.TotalPages = src.PageCount;
        if (pages.Count != src.PageCount) log($"Halaman: {PageRange.Describe(pages)} dari {src.PageCount}");
        // Kartu (4x6 high quality) dirender 600 dpi, dokumen pakai DocumentDpi; route boleh menimpa (mis. antrean V4).
        double dpi = route?.Dpi ?? (job.Profile == "Card" ? 600 : cfg.DocumentDpi);
        log($"Render {dpi} dpi");
        var paginator = new SourcePaginator(src, geo, job.Fit, job.Copies, dpi, pages) { OnPage = progress };

        queue.CurrentJobSettings.Description = Spooler.DocumentName(job); // dikenali di panel Antrean Windows
        var writer = PrintQueue.CreateXpsDocumentWriter(queue);
        writer.Write(paginator, ticket);
    }

    /// <summary>Render preview halaman ke PNG (untuk tes tanpa mencetak).</summary>
    public static List<string> Preview(AppSettings cfg, string printerName, string profileName, string file, FileKind kind, FitMode fit, string outDir)
    {
        using var server = new LocalPrintServer();
        var (queue, tb, borderless, _) = Resolve(server, cfg, printerName, profileName);
        using var _q = queue;
        var geo = PageGeometry.From(queue, tb.Ticket, borderless);
        using var src = Open(file, kind);
        var pag = new SourcePaginator(src, geo, fit, 1, 100);
        Directory.CreateDirectory(outDir);
        var outs = new List<string>();
        for (int i = 0; i < Math.Min(src.PageCount, 3); i++)
        {
            var v = pag.BuildVisual(i);
            const double pdpi = 72;
            int w = (int)(geo.Page.Width / 96 * pdpi), h = (int)(geo.Page.Height / 96 * pdpi);
            var host = new DrawingVisual();
            using (var dc = host.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, new Pen(Brushes.Gray, 1), new Rect(geo.Page));
                dc.DrawRectangle(null, new Pen(Brushes.Red, 1) { DashStyle = DashStyles.Dash }, geo.Imageable);
            }
            var rtb = new RenderTargetBitmap(w, h, pdpi, pdpi, PixelFormats.Pbgra32);
            rtb.Render(host);
            rtb.Render(v);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            var p = Path.Combine(outDir, $"{Path.GetFileNameWithoutExtension(file)}_p{i + 1}.png");
            using var fs = File.Create(p);
            enc.Save(fs);
            outs.Add(p);
        }
        return outs;
    }
}
