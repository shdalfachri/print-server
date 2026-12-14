namespace PrintServer;

public sealed class AppSettings
{
    /// <summary>Printer default (terpilih otomatis di web). Kosong = default Windows.</summary>
    public string Printer { get; set; } = "";
    /// <summary>Printer yang tidak ditampilkan di daftar (cocok sebagian nama).</summary>
    public string[] HidePrinters { get; set; } = [];

    public string ResolveDefaultPrinter()
    {
        var list = Printers.List(HidePrinters);
        return list.FirstOrDefault(p => p.Name.Equals(Printer, StringComparison.OrdinalIgnoreCase))?.Name
            ?? list.FirstOrDefault(p => p.IsDefault)?.Name
            ?? list.FirstOrDefault(p => p.Online)?.Name
            ?? Printer;
    }
    public string Pin { get; set; } = "";
    /// <summary>PIN admin untuk mengatur antrean Windows (batal/jeda/lanjut/ulang/kosongkan). Kosong = fitur atur dimatikan.</summary>
    public string AdminPin { get; set; } = "";
    /// <summary>
    /// Resolusi render profil Dokumen. 200 dpi cukup tajam untuk A4 plain/standard dan spool ~4x lebih kecil
    /// dari 300 dpi di driver lama (V3) yang membongkar gambar jadi data mentah. Bisa ditimpa per route (PrinterRoute.Dpi).
    /// </summary>
    public int DocumentDpi { get; set; } = 200;
    public int MaxUploadMB { get; set; } = 100;
    public bool ConfirmPaperChange { get; set; } = true;
    public string InitialPaper { get; set; } = "Document";
    public Dictionary<string, ProfileSettings> Profiles { get; set; } = new();

    /// <summary>
    /// Arahkan profil tertentu di printer tertentu ke antrean Windows lain (mis. Epson Kartu -> antrean
    /// "EPSON L3250 Kartu" yang borderless-nya dicentang di Printing Preferences).
    /// </summary>
    public List<PrinterRoute> PrinterRoutes { get; set; } = new();

    public PrinterRoute? FindRoute(string printer, string profile) =>
        PrinterRoutes.FirstOrDefault(r =>
            r.Printer.Equals(printer, StringComparison.OrdinalIgnoreCase)
            && r.Profile.Equals(profile, StringComparison.OrdinalIgnoreCase));
}

public sealed class PrinterRoute
{
    /// <summary>Printer yang dipilih user di web.</summary>
    public string Printer { get; set; } = "";
    /// <summary>Profil yang dialihkan (mis. "Card").</summary>
    public string Profile { get; set; } = "";
    /// <summary>Antrean Windows tujuan (printer fisik sama, setting beda).</summary>
    public string Queue { get; set; } = "";
    /// <summary>
    /// true = pakai setting dari Printing Preferences antrean itu apa adanya (aplikasi tidak menimpa
    /// ukuran/jenis kertas/kualitas/borderless). Perlu untuk driver yang menyimpan borderless di data
    /// privatnya (Epson), karena PrintTicket standar tidak bisa menyalakannya.
    /// </summary>
    public bool UseQueueSettings { get; set; } = true;
    /// <summary>true = render sampai tepi kertas (area cetak = seluruh kertas).</summary>
    public bool Borderless { get; set; }
    /// <summary>
    /// true = kalau antrean tujuan belum dibuat di laptop ini, cetak lewat printer aslinya saja (bukan error).
    /// Dipakai untuk antrean Dokumen driver V4 yang sifatnya optimasi, bukan wajib.
    /// </summary>
    public bool Optional { get; set; }
    /// <summary>Resolusi render khusus antrean ini (kosong = default profil: Kartu 600, Dokumen DocumentDpi).</summary>
    public int? Dpi { get; set; }
}

public sealed class ProfileSettings
{
    public string Label { get; set; } = "";
    public Dictionary<string, string[]> Features { get; set; } = new();
}

public enum FileKind { Pdf, Image }

public enum FitMode
{
    /// <summary>Penuhi area kertas, sisa gambar di-crop.</summary>
    Fill,
    /// <summary>Gambar utuh, mungkin ada pinggir putih.</summary>
    Fit,
    /// <summary>Ukuran asli; hanya diperkecil kalau tidak muat (default PDF).</summary>
    ShrinkOnly,
}

public enum JobState { Queued, WaitingPaper, Printing, Sent, Failed, Canceled }

public sealed class PrintJob
{
    public Guid Id { get; } = Guid.NewGuid();
    public required string FileName { get; init; }
    public required string Printer { get; init; }
    public required string StoredPath { get; init; }
    public required FileKind Kind { get; init; }
    public required string Profile { get; init; }
    public required int Copies { get; init; }
    public required FitMode Fit { get; init; }
    public DateTime CreatedAt { get; } = DateTime.Now;
    public volatile JobState State = JobState.Queued;
    public string? Message { get; set; }
    /// <summary>Jumlah halaman yang dicetak (setelah pilihan halaman, sebelum dikali copy).</summary>
    public int? Pages { get; set; }
    /// <summary>Jumlah halaman dokumen asli.</summary>
    public int? TotalPages { get; set; }
    /// <summary>Pilihan halaman, mis. "1-3, 5". Null/kosong = semua halaman. Hanya untuk PDF.</summary>
    public string? PageRange { get; init; }
    public volatile bool CancelRequested;
}
