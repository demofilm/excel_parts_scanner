using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using PartScanner.Models;
using PDFtoImage;
using UglyToad.PdfPig;

namespace PartScanner.Services;

public static partial class DatasheetService
{
    static readonly HttpClient Http = CreateHttp();

    static HttpClient CreateHttp()
    {
        var h = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = true })
        { Timeout = TimeSpan.FromSeconds(60) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
        h.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/pdf,application/xhtml+xml,*/*;q=0.8");
        return h;
    }

    public static string SafeName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string(name.Trim().Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim('.', ' ');
        return s.Length == 0 ? "onbekend" : s;
    }

    public static string PartFolder(AppSettings s, string type) => Path.Combine(s.DatasheetRoot, SafeName(type));

    // ---------- search ----------

    /// <summary>Searches the web for datasheet PDFs. Tries several engines; returns whatever it finds.</summary>
    public static async Task<List<DatasheetCandidate>> SearchAsync(string part, CancellationToken ct)
    {
        var results = new List<DatasheetCandidate>();
        var query = $"{part} datasheet pdf";
        foreach (var engine in new Func<string, CancellationToken, Task<List<DatasheetCandidate>>>[] { SearchDuckDuckGo, SearchBingRss })
        {
            try { results.AddRange(await engine(query, ct)); }
            catch (Exception) when (!ct.IsCancellationRequested) { /* engine blocked or down: try the next */ }
        }
        // PDFs first, then pages from known datasheet sites; no duplicates.
        return results
            .GroupBy(r => r.Url.TrimEnd('/'), StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .OrderByDescending(r => LooksLikePdf(r.Url))
            .ThenByDescending(r => r.Title.Contains(part, StringComparison.OrdinalIgnoreCase) || r.Url.Contains(part, StringComparison.OrdinalIgnoreCase))
            .Take(15).ToList();
    }

    static bool LooksLikePdf(string url) => url.Contains(".pdf", StringComparison.OrdinalIgnoreCase);

    static async Task<List<DatasheetCandidate>> SearchDuckDuckGo(string query, CancellationToken ct)
    {
        var html = await Http.GetStringAsync("https://html.duckduckgo.com/html/?q=" + Uri.EscapeDataString(query), ct);
        var list = new List<DatasheetCandidate>();
        foreach (Match m in DdgResult().Matches(html))
        {
            var href = WebUtility.HtmlDecode(m.Groups["href"].Value);
            var q = Regex.Match(href, @"[?&]uddg=([^&]+)");
            if (q.Success) href = Uri.UnescapeDataString(q.Groups[1].Value);
            if (!href.StartsWith("http")) continue;
            var title = WebUtility.HtmlDecode(Regex.Replace(m.Groups["title"].Value, "<.*?>", "")).Trim();
            list.Add(new DatasheetCandidate(title, href, "DuckDuckGo"));
        }
        return list;
    }

    static async Task<List<DatasheetCandidate>> SearchBingRss(string query, CancellationToken ct)
    {
        var xml = await Http.GetStringAsync("https://www.bing.com/search?format=rss&q=" + Uri.EscapeDataString(query), ct);
        return XDocument.Parse(xml).Descendants("item")
            .Select(i => new DatasheetCandidate((string?)i.Element("title") ?? "", (string?)i.Element("link") ?? "", "Bing"))
            .Where(c => c.Url.StartsWith("http")).ToList();
    }

    [GeneratedRegex("<a[^>]+class=\"result__a\"[^>]+href=\"(?<href>[^\"]+)\"[^>]*>(?<title>.*?)</a>", RegexOptions.Singleline)]
    private static partial Regex DdgResult();

    // ---------- download ----------

    /// <summary>Downloads a PDF. If the URL is an HTML page, follows the first PDF link on it (one level).</summary>
    public static async Task<byte[]> DownloadPdfAsync(string url, CancellationToken ct)
    {
        var (bytes, finalUrl) = await GetAsync(url, ct);
        if (IsPdf(bytes)) return bytes;

        var html = System.Text.Encoding.UTF8.GetString(bytes);
        var baseUri = new Uri(finalUrl);
        var links = PdfLink().Matches(html).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value))
            .Select(h => Uri.TryCreate(baseUri, h, out var u) ? u.ToString() : null)
            .Where(u => u != null).Distinct().Take(5);
        foreach (var link in links)
        {
            try
            {
                var (b, _) = await GetAsync(link!, ct);
                if (IsPdf(b)) return b;
            }
            catch (HttpRequestException) { }
        }
        throw new InvalidDataException("Op deze link staat geen PDF die automatisch te downloaden is. Open hem in de browser en sleep de PDF in het programma.");
    }

    [GeneratedRegex("href=[\"']([^\"']+\\.pdf[^\"']*)[\"']", RegexOptions.IgnoreCase)]
    private static partial Regex PdfLink();

    static async Task<(byte[] bytes, string finalUrl)> GetAsync(string url, CancellationToken ct)
    {
        using var resp = await Http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadAsByteArrayAsync(ct), resp.RequestMessage?.RequestUri?.ToString() ?? url);
    }

    public static bool IsPdf(byte[] b) => b.Length > 4 && b[0] == '%' && b[1] == 'P' && b[2] == 'D' && b[3] == 'F';

    // ---------- pinout ----------

    static readonly string[] PinWords = ["pin configuration", "pin assignment", "pin connection", "pin description", "pinout", "pin-out", "connection diagram", "pin names", "terminal assignment", "pin arrangement"];

    /// <summary>Finds the page that most likely holds the pin diagram/table. Returns (0-based page, page text) or null.</summary>
    public static (int page, string text)? FindPinoutPage(byte[] pdf)
    {
        using var doc = PdfDocument.Open(pdf);
        (int page, string text, int score)? best = null;
        int idx = 0;
        foreach (var page in doc.GetPages())
        {
            if (idx >= 30) break; // pinouts are always near the front
            var text = page.Text;
            var lower = text.ToLowerInvariant();
            int score = PinWords.Sum(w => Regex.Matches(lower, Regex.Escape(w)).Count * 10);
            score += Regex.Matches(lower, @"\b(vcc|gnd|vss|vdd|a0|d0|oe|ce|we|cs)\b").Count;
            if (idx < 3) score += 3; // tie-break toward the front
            if (score > 0 && (best == null || score > best.Value.score)) best = (idx, text, score);
            idx++;
        }
        return best is { } b && b.score >= 10 ? (b.page, b.text) : null;
    }

    public static int PageCount(byte[] pdf) { using var doc = PdfDocument.Open(pdf); return doc.NumberOfPages; }

    public static void RenderPage(byte[] pdf, int page, string pngPath)
    {
        using var fs = File.Create(pngPath);
        Conversion.SavePng(fs, pdf, page: page, options: new RenderOptions(Dpi: 200, WithAnnotations: true));
    }

    public static string PageText(byte[] pdf, int page)
    {
        using var doc = PdfDocument.Open(pdf);
        return doc.GetPage(page + 1).Text;
    }

    // ---------- part folder ----------

    public static void WriteInfo(string folder, PartInfo info, string? sourceUrl)
    {
        var data = new { info.Type, info.Manufacturer, info.Category, info.Package, info.PinCount, info.Description, info.MarkingLines, Datasheet_bron = sourceUrl, Bijgewerkt = DateTime.Now };
        File.WriteAllText(Path.Combine(folder, "info.json"), JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
    }
}
