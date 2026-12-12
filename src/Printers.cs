using System.Runtime.InteropServices;
using System.Text;

namespace PrintServer;

/// <summary>Daftar printer yang terpasang di Windows (winspool EnumPrinters), plus status online/offline.</summary>
public static class Printers
{
    public sealed record Info(string Name, string Port, string Driver, bool IsDefault, bool Online, string Status, int Jobs);

    public static string? WindowsDefault()
    {
        int size = 0;
        GetDefaultPrinter(null, ref size);
        if (size == 0) return null;
        var sb = new StringBuilder(size);
        return GetDefaultPrinter(sb, ref size) ? sb.ToString() : null;
    }

    public static List<Info> List(IEnumerable<string>? hide = null)
    {
        var hideList = (hide ?? []).Where(h => !string.IsNullOrWhiteSpace(h)).ToList();
        var def = WindowsDefault();
        var result = new List<Info>();
        const int flags = 0x2 /*LOCAL*/ | 0x4 /*CONNECTIONS*/;
        EnumPrinters(flags, null, 2, IntPtr.Zero, 0, out var needed, out _);
        if (needed <= 0) return result;
        var buf = Marshal.AllocHGlobal(needed);
        try
        {
            if (!EnumPrinters(flags, null, 2, buf, needed, out _, out var count)) return result;
            var sz = Marshal.SizeOf<PRINTER_INFO_2>();
            for (int i = 0; i < count; i++)
            {
                var pi = Marshal.PtrToStructure<PRINTER_INFO_2>(buf + i * sz);
                var name = pi.pPrinterName ?? "";
                if (hideList.Any(h => name.Contains(h, StringComparison.OrdinalIgnoreCase))) continue;
                result.Add(ToInfo(pi, def));
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return result.OrderByDescending(p => p.Online).ThenBy(p => p.Name).ToList();
    }

    public static Info Get(string name) =>
        List().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? new Info(name, "", "", false, false, "Printer tidak ditemukan", 0);

    static Info ToInfo(PRINTER_INFO_2 pi, string? def)
    {
        uint s = pi.Status;
        bool workOffline = (pi.Attributes & 0x400) != 0;
        var p = new List<string>();
        if (workOffline || (s & 0x80) != 0) p.Add("offline / tidak tersambung");
        if ((s & 0x1000) != 0) p.Add("tidak tersedia");
        if ((s & 0x10) != 0) p.Add("kertas habis");
        if ((s & 0x8) != 0) p.Add("kertas macet");
        if ((s & 0x400000) != 0) p.Add("tutup terbuka");
        if ((s & 0x40000) != 0) p.Add("tinta habis");
        else if ((s & 0x20000) != 0) p.Add("tinta rendah");
        if ((s & 0x2) != 0) p.Add("error");
        if ((s & 0x100000) != 0) p.Add("perlu dicek");
        if ((s & 0x1) != 0) p.Add("di-pause");
        if ((s & 0x400) != 0) p.Add("sedang mencetak");
        bool online = !workOffline && (s & (0x80 | 0x1000)) == 0;
        return new Info(pi.pPrinterName ?? "", pi.pPortName ?? "", pi.pDriverName ?? "",
            string.Equals(pi.pPrinterName, def, StringComparison.OrdinalIgnoreCase),
            online, p.Count == 0 ? "Siap" : string.Join(", ", p), (int)pi.cJobs);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PRINTER_INFO_2
    {
        public string? pServerName, pPrinterName, pShareName, pPortName, pDriverName, pComment, pLocation;
        public IntPtr pDevMode;
        public string? pSepFile, pPrintProcessor, pDatatype, pParameters;
        public IntPtr pSecurityDescriptor;
        public uint Attributes, Priority, DefaultPriority, StartTime, UntilTime, Status, cJobs, AveragePPM;
    }

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool EnumPrinters(int flags, string? name, int level, IntPtr pPrinterEnum, int cbBuf, out int pcbNeeded, out int pcReturned);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool GetDefaultPrinter(StringBuilder? pszBuffer, ref int size);
}

/// <summary>Jalankan kode System.Printing di thread STA terpisah (aman dipanggil dari request web).</summary>
public static class Sta
{
    public static T Run<T>(Func<T> f)
    {
        T result = default!;
        Exception? err = null;
        var t = new Thread(() => { try { result = f(); } catch (Exception ex) { err = ex; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (err is not null) throw err;
        return result;
    }
}
