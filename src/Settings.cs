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
    public int DocumentDpi { get; set; } = 300;
    public int MaxUploadMB { get; set; } = 100;
    public bool ConfirmPaperChange { get; set; } = true;
    public string InitialPaper { get; set; } = "Document";
    public Dictionary<string, ProfileSettings> Profiles { get; set; } = new();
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
    public int? Pages { get; set; }
    public volatile bool CancelRequested;
}
