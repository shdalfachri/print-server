using System.Collections.Concurrent;
using System.Printing;

namespace PrintServer;

/// <summary>
/// Antrian cetak berurutan, diproses satu per satu di thread STA (wajib untuk WPF printing).
/// Tiap printer hanya punya 1 tray, jadi kalau job berikutnya butuh kertas lain (A4 plain vs 4x6 glossy)
/// job untuk printer tsb ditahan sampai user konfirmasi "kertas sudah diganti" lewat web.
/// Job untuk printer lain tetap jalan.
/// </summary>
public sealed class PrintQueueService : IDisposable
{
    readonly AppSettings _cfg;
    readonly ILogger<PrintQueueService> _log;
    readonly List<PrintJob> _jobs = new();
    readonly object _lock = new();
    readonly AutoResetEvent _signal = new(false);
    readonly Thread _worker;
    volatile bool _stopping;

    readonly Dictionary<string, string> _paper = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Kertas yang (dianggap) sedang terpasang di printer tsb.</summary>
    public string PaperOf(string printer)
    {
        lock (_lock) return _paper.TryGetValue(printer, out var p) ? p : _cfg.InitialPaper;
    }

    public PrintQueueService(AppSettings cfg, ILogger<PrintQueueService> log)
    {
        _cfg = cfg;
        _log = log;
        _worker = new Thread(Run) { IsBackground = true, Name = "PrintWorker" };
        _worker.SetApartmentState(ApartmentState.STA);
        _worker.Start();
    }

    public PrintJob Enqueue(PrintJob job)
    {
        lock (_lock) _jobs.Add(job);
        _log.LogInformation("Job masuk: {File} profil={Profile} copy={Copies}", job.FileName, job.Profile, job.Copies);
        _signal.Set();
        return job;
    }

    public IReadOnlyList<PrintJob> Snapshot()
    {
        lock (_lock) return _jobs.OrderByDescending(j => j.CreatedAt).Take(50).ToList();
    }

    public bool Cancel(Guid id)
    {
        lock (_lock)
        {
            var j = _jobs.FirstOrDefault(x => x.Id == id);
            if (j is null || j.State is not (JobState.Queued or JobState.WaitingPaper)) return false;
            j.CancelRequested = true;
            j.State = JobState.Canceled;
            j.Message = "Dibatalkan";
            TryDelete(j.StoredPath);
        }
        _signal.Set();
        return true;
    }

    /// <summary>User sudah memasang kertas untuk profil tsb.</summary>
    public void ConfirmPaper(string printer, string profile)
    {
        lock (_lock) _paper[printer] = profile;
        _log.LogInformation("Kertas dikonfirmasi: {Printer} -> {Profile}", printer, profile);
        _signal.Set();
    }

    public void ClearFinished()
    {
        lock (_lock) _jobs.RemoveAll(j => j.State is JobState.Sent or JobState.Failed or JobState.Canceled);
    }

    void Run()
    {
        while (!_stopping)
        {
            PrintJob? runnable = null;
            lock (_lock)
            {
                // Per printer, hanya job paling awal yang boleh jalan (urutan tetap terjaga).
                foreach (var g in _jobs.Where(j => j.State is JobState.Queued or JobState.WaitingPaper)
                                       .OrderBy(j => j.CreatedAt)
                                       .GroupBy(j => j.Printer, StringComparer.OrdinalIgnoreCase))
                {
                    var head = g.First();
                    var paper = _paper.TryGetValue(head.Printer, out var p) ? p : _cfg.InitialPaper;
                    if (_cfg.ConfirmPaperChange && head.Profile != paper)
                    {
                        if (head.State != JobState.WaitingPaper)
                        {
                            head.State = JobState.WaitingPaper;
                            head.Message = $"Ganti kertas di {head.Printer} ke: {_cfg.Profiles[head.Profile].Label}";
                            _log.LogInformation("Menunggu ganti kertas untuk {File} di {Printer}", head.FileName, head.Printer);
                        }
                        continue;
                    }
                    runnable ??= head;
                }
            }

            if (runnable is null) { _signal.WaitOne(); continue; }
            Process(runnable);
        }
    }

    void Process(PrintJob job)
    {
        lock (_lock)
        {
            if (job.CancelRequested) return;
            job.State = JobState.Printing;
            job.Message = "Mengirim ke printer...";
        }
        try
        {
            var notes = new List<string>();
            PrintEngine.Print(_cfg, job, m =>
            {
                notes.Add(m);
                _log.LogInformation("[{File}] {Msg}", job.FileName, m);
            }, (n, total) => job.Message = $"Mengirim ke printer... halaman {n} dari {total}");
            lock (_lock) _paper[job.Printer] = job.Profile;
            job.State = JobState.Sent;
            var warn = notes.Where(n => n.StartsWith("PERINGATAN")).ToList();
            job.Message = $"Terkirim ke printer ({job.Pages}{(job.TotalPages is { } t && t != job.Pages ? $" dari {t}" : "")} hal x {job.Copies})" + (warn.Count > 0 ? " | " + string.Join(" | ", warn) : "");
        }
        catch (Exception ex)
        {
            job.State = JobState.Failed;
            job.Message = ex is PrintQueueException pqe ? $"Printer error: {pqe.Message}" : ex.Message;
            _log.LogError(ex, "Gagal print {File}", job.FileName);
        }
        finally
        {
            TryDelete(job.StoredPath);
        }
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        _stopping = true;
        _signal.Set();
    }
}
