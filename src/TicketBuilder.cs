using System.Printing;
using System.Xml.Linq;

namespace PrintServer;

/// <summary>
/// Membuat PrintTicket dari profil (A4 plain standard / 4x6 glossy high) berdasarkan
/// capability driver printer yang sebenarnya, termasuk opsi khusus vendor (Canon/Epson).
/// </summary>
public static class TicketBuilder
{
    static readonly XNamespace Psf = "http://schemas.microsoft.com/windows/2003/08/printing/printschemaframework";

    public sealed record Result(PrintTicket Ticket, Dictionary<string, string> Selected, List<string> Warnings);

    public static Result Build(PrintQueue queue, ProfileSettings profile)
    {
        var baseTicket = queue.UserPrintTicket ?? queue.DefaultPrintTicket;
        XDocument caps;
        using (var ms = queue.GetPrintCapabilitiesAsXml(baseTicket))
            caps = XDocument.Load(ms);
        var root = caps.Root!;

        var warnings = new List<string>();
        var delta = new XElement(Psf + "PrintTicket", new XAttribute("version", "1"));
        foreach (var a in root.Attributes().Where(a => a.IsNamespaceDeclaration))
            delta.Add(new XAttribute(a));

        foreach (var (featureName, candidates) in profile.Features)
        {
            if (candidates is null || candidates.Length == 0) continue;
            var feature = root.Elements(Psf + "Feature")
                .FirstOrDefault(f => Local((string?)f.Attribute("name")) == featureName);
            if (feature is null)
            {
                warnings.Add($"Driver tidak punya fitur {featureName}");
                continue;
            }

            XElement? chosen = null;
            foreach (var c in candidates)
            {
                chosen = feature.Elements(Psf + "Option").FirstOrDefault(o => Local((string?)o.Attribute("name")) == c);
                if (chosen is not null) break;
            }
            // Pakai opsi cadangan untuk fitur yang hanya punya alternatif "matikan" (mis. borderless tidak didukung).
            if (chosen is not null && Local((string?)chosen.Attribute("name")) == "None" && candidates[0] != "None")
                warnings.Add($"{featureName}: {candidates[0]} tidak didukung printer ini, dipakai None");
            if (chosen is null)
            {
                var avail = string.Join(", ", feature.Elements(Psf + "Option").Select(o => Local((string?)o.Attribute("name"))));
                warnings.Add($"{featureName}: tidak ada opsi [{string.Join(", ", candidates)}]. Tersedia: {avail}");
                continue;
            }

            var opt = new XElement(chosen);
            opt.Attribute("constrained")?.Remove();
            opt.Elements(Psf + "Property").Where(p => Local((string?)p.Attribute("name")) == "DisplayName").Remove();
            delta.Add(new XElement(Psf + "Feature", new XAttribute("name", (string)feature.Attribute("name")!), opt));
        }

        var deltaMs = new MemoryStream();
        new XDocument(delta).Save(deltaMs);
        deltaMs.Position = 0;
        var deltaTicket = new PrintTicket(deltaMs);

        var merged = queue.MergeAndValidatePrintTicket(baseTicket, deltaTicket).ValidatedPrintTicket;
        merged.PageOrientation = PageOrientation.Portrait;

        // Laporan opsi yang benar-benar terpakai setelah divalidasi driver.
        var selected = new Dictionary<string, string>();
        XDocument mergedXml;
        using (var ms = merged.GetXmlStream())
            mergedXml = XDocument.Load(ms);
        foreach (var featureName in profile.Features.Keys)
        {
            var f = mergedXml.Root!.Elements(Psf + "Feature").FirstOrDefault(x => Local((string?)x.Attribute("name")) == featureName);
            var optName = Local((string?)f?.Element(Psf + "Option")?.Attribute("name"));
            var display = root.Elements(Psf + "Feature")
                .FirstOrDefault(x => Local((string?)x.Attribute("name")) == featureName)?
                .Elements(Psf + "Option").FirstOrDefault(o => Local((string?)o.Attribute("name")) == optName)?
                .Elements(Psf + "Property").FirstOrDefault(p => Local((string?)p.Attribute("name")) == "DisplayName")?
                .Element(Psf + "Value")?.Value;
            selected[featureName] = optName == "" ? "(default)" : display is null ? optName : $"{optName} ({display})";

            var wanted = profile.Features[featureName];
            if (optName != "" && wanted.Length > 0 && !wanted.Contains(optName))
                warnings.Add($"{featureName}: driver mengganti ke {optName}");
        }

        return new Result(merged, selected, warnings);
    }

    static string Local(string? qname) =>
        qname is null ? "" : qname.Contains(':') ? qname[(qname.IndexOf(':') + 1)..] : qname;
}
