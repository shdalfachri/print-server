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
    public static PageGeometry From(PrintQueue queue, PrintTicket ticket)
    {
        double w = ticket.PageMediaSize?.Width ?? 793.7, h = ticket.PageMediaSize?.Height ?? 1122.5; // default A4
        if (w > h) (w, h) = (h, w);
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

    public SourcePaginator(IPageSource src, PageGeometry geo, FitMode fit, int copies, double dpi)
    {
        _src = src; _geo = geo; _fit = fit; _copies = Math.Max(1, copies); _dpi = dpi;
        PageSize = geo.Page;
    }

    public override bool IsPageCountValid => true;
    public override int PageCount => _src.PageCount * _copies;
    public override WpfSize PageSize { get; set; }
    public override IDocumentPaginatorSource? Source => null;

    public override DocumentPage GetPage(int pageNumber)
    {
        var idx = pageNumber % _src.PageCount;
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
    public static IPageSource Open(string path, FileKind kind) =>
        kind == FileKind.Pdf ? new PdfSource(path) : new ImageSource(path);

    /// <summary>Kirim job ke printer. Wajib dipanggil di thread STA.</summary>
    public static void Print(string printerName, ProfileSettings profile, PrintJob job, double docDpi, Action<string> log)
    {
        using var server = new LocalPrintServer();
        using var queue = server.GetPrintQueue(printerName);
        var tb = TicketBuilder.Build(queue, profile);
        foreach (var w in tb.Warnings) log("PERINGATAN: " + w);
        log("Setting: " + string.Join(", ", tb.Selected.Select(kv => $"{kv.Key}={kv.Value}")));

        var ticket = tb.Ticket;
        ticket.CopyCount = 1; // copy dibuat oleh paginator supaya pasti ter-collate
        var geo = PageGeometry.From(queue, ticket);

        using var src = Open(job.StoredPath, job.Kind);
        job.Pages = src.PageCount;
        // Kartu (4x6 high quality) dirender 600 dpi, dokumen pakai DocumentDpi.
        double dpi = job.Profile == "Card" ? 600 : docDpi;
        var paginator = new SourcePaginator(src, geo, job.Fit, job.Copies, dpi);

        queue.CurrentJobSettings.Description = job.FileName;
        var writer = PrintQueue.CreateXpsDocumentWriter(queue);
        writer.Write(paginator, ticket);
    }

    /// <summary>Render preview halaman ke PNG (untuk tes tanpa mencetak).</summary>
    public static List<string> Preview(string printerName, ProfileSettings profile, string file, FileKind kind, FitMode fit, string outDir)
    {
        using var server = new LocalPrintServer();
        using var queue = server.GetPrintQueue(printerName);
        var tb = TicketBuilder.Build(queue, profile);
        var geo = PageGeometry.From(queue, tb.Ticket);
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
