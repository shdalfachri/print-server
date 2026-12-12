namespace PrintServer;

/// <summary>
/// Pilihan halaman seperti di dialog print: "1-3, 5, 8-" (8- = sampai halaman terakhir).
/// Kosong / "semua" = semua halaman. Hasil: index 0-based, urut naik, tanpa duplikat.
/// </summary>
public static class PageRange
{
    /// <summary>Cek format saja (sebelum jumlah halaman diketahui). Melempar FormatException berisi pesan untuk user.</summary>
    public static void Validate(string? spec) => Parse(spec, int.MaxValue);

    public static bool IsAll(string? spec) =>
        string.IsNullOrWhiteSpace(spec) || spec.Trim().Equals("semua", StringComparison.OrdinalIgnoreCase)
        || spec.Trim().Equals("all", StringComparison.OrdinalIgnoreCase);

    /// <summary>Ubah teks pilihan halaman jadi daftar index 0-based untuk dokumen dengan <paramref name="pageCount"/> halaman.</summary>
    public static List<int> Parse(string? spec, int pageCount)
    {
        if (IsAll(spec)) return Enumerable.Range(0, pageCount == int.MaxValue ? 0 : pageCount).ToList();

        var set = new SortedSet<int>();
        foreach (var raw in spec!.Split([',', ';'], StringSplitOptions.TrimEntries))
        {
            if (raw.Length == 0) continue;
            var part = raw.Replace(" ", "").Replace('–', '-').Replace('—', '-');
            int from, to;
            var dash = part.IndexOf('-');
            if (dash < 0)
            {
                from = to = Num(part, raw);
            }
            else
            {
                var a = part[..dash];
                var b = part[(dash + 1)..];
                from = a.Length == 0 ? 1 : Num(a, raw);
                to = b.Length == 0 ? pageCount : Num(b, raw);
                if (pageCount != int.MaxValue && b.Length == 0 && from > pageCount)
                    throw new FormatException($"\"{raw}\": dokumen hanya {pageCount} halaman");
                if (from > to)
                    throw new FormatException($"\"{raw}\": awal lebih besar dari akhir");
            }
            if (pageCount != int.MaxValue && to > pageCount)
                throw new FormatException($"\"{raw}\": dokumen hanya {pageCount} halaman");
            if (pageCount == int.MaxValue) continue; // cek format saja
            for (int p = from; p <= to; p++) set.Add(p - 1);
        }
        if (pageCount != int.MaxValue && set.Count == 0)
            throw new FormatException("Tidak ada halaman yang dipilih");
        if (pageCount == int.MaxValue && !spec.Any(char.IsDigit))
            throw new FormatException("Tidak ada halaman yang dipilih");
        return set.ToList();
    }

    static int Num(string s, string raw)
    {
        if (!int.TryParse(s, out var n) || n < 1)
            throw new FormatException($"\"{raw}\" bukan nomor halaman yang valid (contoh: 1-3, 5, 8-)");
        return n;
    }

    /// <summary>Ringkas index 0-based jadi teks "1-3, 5" untuk ditampilkan.</summary>
    public static string Describe(IReadOnlyList<int> pages)
    {
        var parts = new List<string>();
        for (int i = 0; i < pages.Count; i++)
        {
            int start = pages[i];
            while (i + 1 < pages.Count && pages[i + 1] == pages[i] + 1) i++;
            parts.Add(start == pages[i] ? $"{start + 1}" : $"{start + 1}-{pages[i] + 1}");
        }
        return string.Join(", ", parts);
    }
}
