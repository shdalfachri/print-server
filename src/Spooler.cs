using System.Printing;

namespace PrintServer;

/// <summary>
/// Akses langsung ke antrean cetak Windows (spooler) di laptop server: daftar job dari semua sumber
/// (PrintServer maupun aplikasi lain) dan aksi batal/jeda/lanjut/ulang per job atau per printer.
/// Semua method wajib dipanggil di thread STA (pakai Sta.Run).
/// </summary>
public static class Spooler
{
    /// <summary>Penanda di nama dokumen supaya job dari PrintServer bisa dikenali di antrean Windows.</summary>
    public const string Tag = "PrintServer #";

    public static string DocumentName(PrintJob job) => $"{Tag}{job.Id.ToString("N")[..6]}: {job.FileName}";

    public sealed record JobInfo(
        int Id, string Document, string Source, string SourceLabel, string? WebJobId,
        string Owner, string Status, string[] StatusFlags, bool Paused, bool Error,
        int Pages, int PagesPrinted, long SizeBytes, string Submitted, int Position);

    public sealed record QueueInfo(
        string Name, string? RouteOf, bool Paused, bool Online, string Status, List<JobInfo> Jobs, string? Error);

    /// <summary>Daftar antrean yang ditampilkan: printer yang terlihat di web + antrean tujuan PrinterRoutes.</summary>
    public static List<(string Name, string? RouteOf)> QueueNames(AppSettings cfg)
    {
        var list = Printers.List(cfg.HidePrinters).Select(p => (p.Name, (string?)null)).ToList();
        foreach (var r in cfg.PrinterRoutes)
            if (!list.Any(x => x.Name.Equals(r.Queue, StringComparison.OrdinalIgnoreCase))
                && Printers.List().Any(p => p.Name.Equals(r.Queue, StringComparison.OrdinalIgnoreCase)))
                list.Add((r.Queue, r.Printer));
        return list;
    }

    public static List<QueueInfo> Snapshot(AppSettings cfg)
    {
        var result = new List<QueueInfo>();
        using var server = new LocalPrintServer();
        foreach (var (name, routeOf) in QueueNames(cfg))
        {
            var pi = Printers.Get(name);
            try
            {
                using var q = server.GetPrintQueue(name);
                q.Refresh();
                var jobs = new List<JobInfo>();
                int pos = 0;
                foreach (var j in q.GetPrintJobInfoCollection().OrderBy(j => j.PositionInPrintQueue).ThenBy(j => j.TimeJobSubmitted))
                {
                    using (j)
                    {
                        var info = ToInfo(j, ++pos);
                        if (!pi.Online && info.Status == "Menunggu giliran")
                            info = info with { Status = "Tertahan (printer offline)", Error = true };
                        jobs.Add(info);
                    }
                }
                result.Add(new QueueInfo(name, routeOf, q.IsPaused, pi.Online, pi.Status, jobs, null));
            }
            catch (Exception ex)
            {
                result.Add(new QueueInfo(name, routeOf, false, pi.Online, pi.Status, new(), ex.Message));
            }
        }
        return result;
    }

    static JobInfo ToInfo(PrintSystemJobInfo j, int position)
    {
        var name = j.Name ?? "";
        string source, label, doc = name;
        string? webId = null;
        if (name.StartsWith(Tag))
        {
            source = "PrintServer";
            label = "PrintServer (web)";
            var colon = name.IndexOf(": ", StringComparison.Ordinal);
            webId = colon > Tag.Length ? name[Tag.Length..colon] : null;
            doc = colon > 0 ? name[(colon + 2)..] : name;
        }
        else
        {
            source = "Other";
            label = GuessApp(name) is { } app ? $"Aplikasi lain: {app}" : "Aplikasi lain";
        }

        var s = j.JobStatus;
        var flags = new List<string>();
        void F(PrintJobStatus f, string t) { if ((s & f) != 0) flags.Add(t); }
        F(PrintJobStatus.Paused, "Dijeda");
        F(PrintJobStatus.Error, "Error");
        F(PrintJobStatus.Deleting, "Sedang dihapus");
        F(PrintJobStatus.Spooling, "Spooling");
        F(PrintJobStatus.Printing, "Mencetak");
        F(PrintJobStatus.Offline, "Printer offline");
        F(PrintJobStatus.PaperOut, "Kertas habis");
        F(PrintJobStatus.Printed, "Selesai dicetak");
        F(PrintJobStatus.Deleted, "Dihapus");
        F(PrintJobStatus.Blocked, "Tertahan");
        F(PrintJobStatus.UserIntervention, "Perlu dicek di printer");
        F(PrintJobStatus.Restarted, "Diulang");
        F(PrintJobStatus.Completed, "Selesai");
        F(PrintJobStatus.Retained, "Disimpan");
        var status = flags.Count > 0 ? string.Join(", ", flags) : "Menunggu giliran";

        // TimeJobSubmitted dari spooler dalam UTC.
        var t = DateTime.SpecifyKind(j.TimeJobSubmitted, DateTimeKind.Utc).ToLocalTime();
        return new JobInfo(j.JobIdentifier, doc, source, label, webId, j.Submitter ?? "", status, flags.ToArray(),
            (s & PrintJobStatus.Paused) != 0, (s & (PrintJobStatus.Error | PrintJobStatus.UserIntervention | PrintJobStatus.PaperOut)) != 0,
            j.NumberOfPages, j.NumberOfPagesPrinted, j.JobSize, t.ToString("dd/MM HH:mm:ss"), position);
    }

    /// <summary>Tebak aplikasi asal dari nama dokumen (mis. "Microsoft Word - laporan.docx").</summary>
    static string? GuessApp(string name)
    {
        var dash = name.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0 && dash < 40 && name.StartsWith("Microsoft ", StringComparison.OrdinalIgnoreCase))
            return name[..dash];
        if (name.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || name.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return "Browser";
        return null;
    }

    public static readonly string[] JobActions = ["cancel", "pause", "resume", "restart"];
    public static readonly string[] QueueActions = ["pause", "resume", "purge"];

    public static void JobAction(AppSettings cfg, string queueName, int jobId, string action)
    {
        EnsureKnown(cfg, queueName);
        using var server = new LocalPrintServer();
        using var q = server.GetPrintQueue(queueName);
        using var j = q.GetJob(jobId);
        try
        {
            switch (action)
            {
                case "cancel": j.Cancel(); break;
                case "pause": j.Pause(); break;
                case "resume": j.Resume(); break;
                case "restart": j.Restart(); break;
                default: throw new ArgumentException("Aksi tidak dikenal: " + action);
            }
        }
        catch (PrintJobException ex) when (IsAccessDenied(ex))
        {
            throw new UnauthorizedAccessException(
                "Windows menolak akses ke job ini (biasanya job milik user Windows lain). Jalankan PrintServer sebagai Administrator, atau beri user ini hak 'Manage documents' di Printer properties > Security.", ex);
        }
    }

    public static void QueueAction(AppSettings cfg, string queueName, string action)
    {
        EnsureKnown(cfg, queueName);
        using var server = new LocalPrintServer();
        try
        {
            using var q = new PrintQueue(server, queueName, PrintSystemDesiredAccess.AdministratePrinter);
            switch (action)
            {
                case "pause": q.Pause(); break;
                case "resume": q.Resume(); break;
                case "purge": q.Purge(); break;
                default: throw new ArgumentException("Aksi tidak dikenal: " + action);
            }
        }
        catch (Exception ex) when (ex is PrintQueueException or PrintSystemException && IsAccessDenied(ex))
        {
            throw new UnauthorizedAccessException(
                "Windows menolak akses (perlu hak 'Manage this printer'). Jalankan PrintServer sebagai Administrator, atau beri user ini hak 'Manage this printer' di Printer properties > Security.", ex);
        }
    }

    static void EnsureKnown(AppSettings cfg, string queueName)
    {
        if (!QueueNames(cfg).Any(x => x.Name.Equals(queueName, StringComparison.OrdinalIgnoreCase)))
            throw new KeyNotFoundException($"Printer \"{queueName}\" tidak ada di daftar");
    }

    static bool IsAccessDenied(Exception ex)
    {
        for (var e = (Exception?)ex; e is not null; e = e.InnerException)
        {
            if (e.Message.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)
                || e.Message.Contains("Akses ditolak", StringComparison.OrdinalIgnoreCase)) return true;
            if (e is PrintSystemException pse && (pse.HResult & 0xFFFF) == 5) return true;
        }
        return false;
    }
}
