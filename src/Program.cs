using System.Printing;
using Microsoft.AspNetCore.Http.Features;
using PrintServer;

// ---- Mode CLI untuk tes tanpa web ----
//   PrintServer --printers                         : daftar printer di laptop
//   PrintServer --selftest ["Nama Printer"]        : cek PrintTicket kedua profil
//   PrintServer --preview <file> [outDir] [Card|Document] ["Nama Printer"] : render preview PNG (tidak mencetak)
if (args.Length > 0 && args[0] is "--selftest" or "--preview" or "--printers" or "--spool")
    return RunCli(args);

var builder = WebApplication.CreateBuilder(args);
var cfg = builder.Configuration.GetSection("PrintServer").Get<AppSettings>() ?? new AppSettings();
builder.Services.AddSingleton(cfg);
builder.Services.AddSingleton<PrintQueueService>();
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = cfg.MaxUploadMB * 1024L * 1024L);
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = cfg.MaxUploadMB * 1024L * 1024L);

var app = builder.Build();
var uploadDir = Path.Combine(AppContext.BaseDirectory, "uploads");
Directory.CreateDirectory(uploadDir);
foreach (var f in Directory.GetFiles(uploadDir)) { try { File.Delete(f); } catch { } }

// PIN sederhana via header X-Pin (atau query ?pin=).
app.Use(async (ctx, next) =>
{
    if (!string.IsNullOrEmpty(cfg.Pin) && ctx.Request.Path.StartsWithSegments("/api")
        && !ctx.Request.Path.StartsWithSegments("/api/info"))
    {
        var pin = ctx.Request.Headers["X-Pin"].FirstOrDefault() ?? ctx.Request.Query["pin"].FirstOrDefault();
        if (pin != cfg.Pin)
        {
            ctx.Response.StatusCode = 401;
            await ctx.Response.WriteAsJsonAsync(new { error = "PIN salah" });
            return;
        }
    }
    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();

var imageExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".heic", ".heif", ".webp" };

app.MapGet("/api/info", () => new
{
    defaultPrinter = cfg.ResolveDefaultPrinter(),
    pinRequired = !string.IsNullOrEmpty(cfg.Pin),
    confirmPaperChange = cfg.ConfirmPaperChange,
    adminEnabled = !string.IsNullOrEmpty(cfg.AdminPin),
    profiles = cfg.Profiles.ToDictionary(p => p.Key, p => p.Value.Label),
});

// Daftar printer yang terpasang di laptop (diambil langsung dari Windows).
app.MapGet("/api/printers", () => Printers.List(cfg.HidePrinters));

// Cek setting apa yang benar-benar dipakai driver printer tsb untuk tiap profil (di-cache per printer).
var capCache = new System.Collections.Concurrent.ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);
app.MapGet("/api/printers/check", (string name) =>
{
    if (!Printers.List(cfg.HidePrinters).Any(p => p.Name == name)) return Results.NotFound(new { error = "Printer tidak ditemukan" });
    try
    {
        return Results.Ok(capCache.GetOrAdd(name, n => Sta.Run(() =>
        {
            using var server = new LocalPrintServer();
            return (object)cfg.Profiles.ToDictionary(kv => kv.Key, kv =>
            {
                try
                {
                    var (queue, r, _, route) = PrintEngine.Resolve(server, cfg, n, kv.Key);
                    using (queue)
                        return new { queue = route is null ? null : queue.Name, selected = r.Selected, warnings = r.Warnings };
                }
                catch (Exception ex)
                {
                    return new { queue = (string?)null, selected = new Dictionary<string, string>(), warnings = new List<string> { ex.Message } };
                }
            });
        })));
    }
    catch (Exception ex) { return Results.BadRequest(new { error = "Gagal membaca driver: " + ex.Message }); }
});

app.MapGet("/api/status", (string? printer, PrintQueueService q) =>
{
    printer = string.IsNullOrWhiteSpace(printer) ? cfg.ResolveDefaultPrinter() : printer;
    var paper = q.PaperOf(printer);
    return new
    {
    printer = Printers.Get(printer),
    currentPaper = paper,
    currentPaperLabel = cfg.Profiles.TryGetValue(paper, out var p) ? p.Label : paper,
    jobs = q.Snapshot().Select(j => new
    {
        id = j.Id,
        shortId = j.Id.ToString("N")[..6],
        printer = j.Printer,
        fileName = j.FileName,
        profile = j.Profile,
        profileLabel = cfg.Profiles[j.Profile].Label,
        copies = j.Copies,
        state = j.State.ToString(),
        message = j.Message,
        pages = j.Pages,
        totalPages = j.TotalPages,
        pageRange = j.PageRange,
        createdAt = j.CreatedAt.ToString("HH:mm:ss"),
    }),
    };
});

app.MapPost("/api/print", async (HttpRequest req, PrintQueueService q) =>
{
    if (!req.HasFormContentType) return Results.BadRequest(new { error = "Harus multipart/form-data" });
    var form = await req.ReadFormAsync();
    if (form.Files.Count == 0) return Results.BadRequest(new { error = "Tidak ada file" });

    int copies = int.TryParse(form["copies"], out var c) ? Math.Clamp(c, 1, 50) : 1;
    var pageRange = form["pages"].ToString().Trim();
    if (PageRange.IsAll(pageRange)) pageRange = "";
    try { PageRange.Validate(pageRange); }
    catch (FormatException ex) { return Results.BadRequest(new { error = "Pilihan halaman: " + ex.Message }); }
    var fitCard = Enum.TryParse<FitMode>(form["fit"], true, out var fm) ? fm : FitMode.Fill;

    // Mode dipilih user: "Card" (4x6 glossy high) atau "Document" (A4 plain standard), apa pun format filenya.
    var mode = cfg.Profiles.Keys.FirstOrDefault(k => k.Equals(form["mode"].ToString(), StringComparison.OrdinalIgnoreCase));
    if (mode is null) return Results.BadRequest(new { error = "Pilih jenis cetak: Kartu atau Dokumen" });

    var printerName = form["printer"].ToString();
    if (string.IsNullOrWhiteSpace(printerName)) printerName = cfg.ResolveDefaultPrinter();
    var printerInfo = Printers.List(cfg.HidePrinters).FirstOrDefault(p => p.Name.Equals(printerName, StringComparison.OrdinalIgnoreCase));
    if (printerInfo is null) return Results.BadRequest(new { error = $"Printer \"{printerName}\" tidak ditemukan di laptop" });

    var created = new List<object>();
    var errors = new List<string>();
    foreach (var file in form.Files)
    {
        var ext = Path.GetExtension(file.FileName);
        FileKind kind;
        if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) kind = FileKind.Pdf;
        else if (imageExt.Contains(ext)) kind = FileKind.Image;
        else { errors.Add($"{file.FileName}: hanya PDF atau gambar"); continue; }

        var stored = Path.Combine(uploadDir, $"{Guid.NewGuid():N}{ext.ToLowerInvariant()}");
        await using (var fs = File.Create(stored)) await file.CopyToAsync(fs);

        // Cek pilihan halaman terhadap jumlah halaman PDF sekarang juga, supaya error langsung terlihat saat upload.
        if (kind == FileKind.Pdf && pageRange != "")
        {
            try
            {
                var total = Sta.Run(() => PrintEngine.CountPages(stored, kind));
                PageRange.Parse(pageRange, total);
            }
            catch (Exception ex)
            {
                errors.Add($"{file.FileName}: {(ex is FormatException ? "pilihan halaman " : "")}{ex.Message}");
                try { File.Delete(stored); } catch { }
                continue;
            }
        }

        var job = q.Enqueue(new PrintJob
        {
            FileName = Path.GetFileName(file.FileName),
            Printer = printerInfo.Name,
            StoredPath = stored,
            Kind = kind,
            Profile = mode,
            Copies = copies,
            PageRange = kind == FileKind.Pdf && pageRange != "" ? pageRange : null,
            Fit = mode == "Card" ? fitCard : FitMode.ShrinkOnly,
        });
        created.Add(new { id = job.Id, job.FileName, job.Profile });
    }
    return Results.Ok(new { jobs = created, errors, printer = printerInfo.Name, printerOnline = printerInfo.Online });
}).DisableAntiforgery();

app.MapPost("/api/jobs/{id:guid}/cancel", (Guid id, PrintQueueService q) =>
    q.Cancel(id) ? Results.Ok() : Results.BadRequest(new { error = "Job tidak bisa dibatalkan" }));

app.MapPost("/api/paper/{profile}", (string profile, string printer, PrintQueueService q) =>
{
    if (!cfg.Profiles.ContainsKey(profile)) return Results.BadRequest(new { error = "Profil tidak dikenal" });
    q.ConfirmPaper(printer, profile);
    return Results.Ok();
});

// ---- Antrean Windows (spooler) di laptop server ----
// Lihat: semua pengguna web (pakai PIN biasa kalau di-set). Atur: wajib PIN admin (header X-Admin-Pin).
app.MapGet("/api/spool", () =>
{
    try { return Results.Ok(new { adminEnabled = !string.IsNullOrEmpty(cfg.AdminPin), queues = Sta.Run(() => Spooler.Snapshot(cfg)) }); }
    catch (Exception ex) { return Results.BadRequest(new { error = "Gagal membaca antrean Windows: " + ex.Message }); }
});

IResult? CheckAdmin(HttpRequest req)
{
    if (string.IsNullOrEmpty(cfg.AdminPin))
        return Results.Json(new { error = "Fitur atur antrean dimatikan. Isi AdminPin di appsettings.json lalu restart server." }, statusCode: 403);
    var pin = req.Headers["X-Admin-Pin"].FirstOrDefault();
    if (pin != cfg.AdminPin)
    {
        Thread.Sleep(500); // perlambat tebak-tebakan PIN
        return Results.Json(new { error = "PIN admin salah" }, statusCode: 401);
    }
    return null;
}

IResult RunSpool(Action a, string okMsg)
{
    try { Sta.Run(() => { a(); return 0; }); return Results.Ok(new { message = okMsg }); }
    catch (UnauthorizedAccessException ex) { return Results.Json(new { error = ex.Message }, statusCode: 403); }
    catch (KeyNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
    catch (Exception ex) { return Results.BadRequest(new { error = "Gagal: " + ex.Message }); }
}

app.MapPost("/api/admin/check", (HttpRequest req) => CheckAdmin(req) ?? Results.Ok(new { ok = true }));

app.MapPost("/api/spool/job", (HttpRequest req, string printer, int id, string action) =>
{
    if (CheckAdmin(req) is { } deny) return deny;
    if (!Spooler.JobActions.Contains(action)) return Results.BadRequest(new { error = "Aksi tidak dikenal" });
    app.Logger.LogInformation("ADMIN {Ip}: job {Id} di {Printer} -> {Action}", req.HttpContext.Connection.RemoteIpAddress, id, printer, action);
    return RunSpool(() => Spooler.JobAction(cfg, printer, id, action), "OK");
});

app.MapPost("/api/spool/queue", (HttpRequest req, string printer, string action) =>
{
    if (CheckAdmin(req) is { } deny) return deny;
    if (!Spooler.QueueActions.Contains(action)) return Results.BadRequest(new { error = "Aksi tidak dikenal" });
    app.Logger.LogInformation("ADMIN {Ip}: printer {Printer} -> {Action}", req.HttpContext.Connection.RemoteIpAddress, printer, action);
    return RunSpool(() => Spooler.QueueAction(cfg, printer, action), "OK");
});

app.MapPost("/api/jobs/clear", (PrintQueueService q) => { q.ClearFinished(); return Results.Ok(); });

foreach (var pr in Printers.List(cfg.HidePrinters))
    app.Logger.LogInformation("Printer: {Name} -> {Status}{Def}", pr.Name, pr.Status, pr.Name == cfg.ResolveDefaultPrinter() ? " (default web)" : "");
foreach (var ip in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
             .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
             .SelectMany(n => n.GetIPProperties().UnicastAddresses)
             .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a.Address)))
    app.Logger.LogInformation("Buka dari HP/PC lain: http://{Ip}:{Port}", ip.Address, new Uri(app.Configuration["Urls"]!.Split(';')[0].Replace("0.0.0.0", "localhost")).Port);

app.Run();
return 0;

static int RunCli(string[] args)
{
    var config = new ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json")
        .Build();
    var cfg = config.GetSection("PrintServer").Get<AppSettings>()!;
    int rc = 0;
    var t = new Thread(() =>
    {
        try
        {
            if (args[0] == "--printers")
            {
                Console.WriteLine($"Default web: {cfg.ResolveDefaultPrinter()}");
                foreach (var p in Printers.List())
                    Console.WriteLine($"  {(cfg.HidePrinters.Any(h => p.Name.Contains(h, StringComparison.OrdinalIgnoreCase)) ? "[hidden] " : "")}{p.Name} | port={p.Port} | online={p.Online} | {p.Status}{(p.IsDefault ? " | default Windows" : "")}");
            }
            else if (args[0] == "--spool")
            {
                foreach (var q in Spooler.Snapshot(cfg))
                {
                    Console.WriteLine($"{q.Name}{(q.RouteOf is null ? "" : $" (antrean {q.RouteOf})")} | paused={q.Paused} | {q.Status} | {q.Jobs.Count} job{(q.Error is null ? "" : " | ERROR " + q.Error)}");
                    foreach (var j in q.Jobs)
                        Console.WriteLine($"  #{j.Id} [{j.SourceLabel}{(j.WebJobId is null ? "" : " " + j.WebJobId)}] {j.Document} | {j.Owner} | {j.Status} | {j.PagesPrinted}/{j.Pages} hal | {j.SizeBytes / 1024} KB | {j.Submitted}");
                }
            }
            else if (args[0] == "--selftest")
            {
                var printer = args.Length > 1 ? args[1] : cfg.ResolveDefaultPrinter();
                var st = Printers.Get(printer);
                Console.WriteLine($"Printer: {st.Name} | online={st.Online} | {st.Status}");
                using var server = new LocalPrintServer();
                foreach (var (name, prof) in cfg.Profiles)
                {
                    var (queue, r, borderless, route) = PrintEngine.Resolve(server, cfg, printer, name);
                    using var _q = queue;
                    var geo = PageGeometry.From(queue, r.Ticket, borderless);
                    Console.WriteLine($"\n[{name}] {prof.Label}" + (route is null ? "" : $"  -> antrean \"{queue.Name}\"{(route.UseQueueSettings ? " (setting Printing Preferences)" : "")}"));
                    foreach (var kv in r.Selected) Console.WriteLine($"  {kv.Key,-20} = {kv.Value}");
                    Console.WriteLine($"  Kertas {geo.Page.Width / 96 * 25.4:F1} x {geo.Page.Height / 96 * 25.4:F1} mm, area cetak {geo.Imageable.Width / 96 * 25.4:F1} x {geo.Imageable.Height / 96 * 25.4:F1} mm @({geo.Imageable.X / 96 * 25.4:F1},{geo.Imageable.Y / 96 * 25.4:F1})");
                    foreach (var w in r.Warnings) Console.WriteLine("  PERINGATAN: " + w);
                }
            }
            else
            {
                var file = args[1];
                var outDir = args.Length > 2 ? args[2] : Path.Combine(Path.GetTempPath(), "printserver-preview");
                // --preview <file> [outDir] [Card|Document]
                var isPdf = file.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
                var mode = args.Length > 3 ? args[3] : (isPdf ? "Document" : "Card");
                var printer = args.Length > 4 ? args[4] : cfg.ResolveDefaultPrinter();
                foreach (var p in PrintEngine.Preview(cfg, printer, mode, file, isPdf ? FileKind.Pdf : FileKind.Image, mode == "Card" ? FitMode.Fill : FitMode.ShrinkOnly, outDir))
                    Console.WriteLine(p);
            }
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); rc = 1; }
    });
    t.SetApartmentState(ApartmentState.STA);
    t.Start();
    t.Join();
    return rc;
}
