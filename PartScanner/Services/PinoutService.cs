using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PDFtoImage;
using SkiaSharp;

namespace PartScanner.Services;

public sealed record PinoutResult(int Page, string PinText, string Method);

/// <summary>Locates the pin-assignment page in a datasheet and turns it into a text pin list.</summary>
public static class PinoutService
{
    const int SheetPages = 8;

    public static async Task<PinoutResult?> FindAsync(byte[] pdf, string part, IRecognizer ai, IProgress<string> log, CancellationToken ct)
    {
        // 1) PDF with a text layer: keyword scoring, then structure the page text.
        var textHit = DatasheetService.FindPinoutPage(pdf);
        if (textHit is { } t)
        {
            log.Report($"Pinout-pagina gevonden op pagina {t.page + 1} (tekst). Pinlijst maken…");
            var pins = await ai.CompleteTextAsync(Prompts.Pinout(part, t.text), ct);
            if (!pins.Contains("NO_PINOUT")) return new PinoutResult(t.page, Clean(pins), "tekstlaag");
        }

        // 2) Scanned PDF: one contact sheet of the first pages, let the vision model point at the pinout.
        int pages = DatasheetService.PageCount(pdf);
        int n = Math.Min(SheetPages, pages);
        log.Report($"Datasheet is een scan; {n} pagina's bekijken voor het pindiagram…");
        var sheet = ContactSheet(pdf, n);
        var answer = await ai.AskImageAsync(sheet,
            $"This is a contact sheet of the first {n} pages of the datasheet of {part}; each page has a big red number in its top-left corner. " +
            "Which page shows the pin assignment (a chip outline drawing with numbered pins, or a pin table)? " +
            "Reply with only the page number, or 0 if none of them.", ct);
        var m = Regex.Match(answer, @"\d+");
        int pick = m.Success && int.TryParse(m.Value, out var v) && v >= 1 && v <= n ? v : 0;

        // Try the suggested page first, then the others in order; stop at the first page that yields a pin list.
        var order = Enumerable.Range(1, n).OrderBy(p => p == pick ? 0 : 1).ThenBy(p => p);
        foreach (var p in order)
        {
            ct.ThrowIfCancellationRequested();
            log.Report(p == pick ? $"Pindiagram vermoedelijk op pagina {p}. Pinnen aflezen…" : $"Pagina {p} van {n} proberen…");
            var pins = await ReadPinsFromPageAsync(pdf, p - 1, part, ai, ct);
            if (LooksLikePinList(pins)) return new PinoutResult(p - 1, pins, "beeld (scan)");
        }
        return null;
    }

    /// <summary>At least 4 lines that start with a pin number.</summary>
    static bool LooksLikePinList(string s) =>
        !s.Contains("NO_PINOUT") && s.Split('\n').Count(l => Regex.IsMatch(l.TrimStart(), @"^\d{1,3}\b")) >= 4;

    public static async Task<string> ReadPinsFromPageAsync(byte[] pdf, int page, string part, IRecognizer ai, CancellationToken ct)
    {
        var img = RenderJpeg(pdf, page, dpi: 200, maxSide: 2000);
        var reply = await ai.AskImageAsync(img,
            $"This is a page from the datasheet of {part}. If it shows the pin assignment, list every pin as plain text lines " +
            "\"<pin number>  <pin name>\", one per line, in pin-number order (DIP package if there are several). " +
            "Only read what is printed; do not guess pins you cannot read (write ? instead). If there is no pin assignment, reply exactly NO_PINOUT.", ct);
        return Clean(reply);
    }

    static string Clean(string s) => s.Replace("```text", "").Replace("```", "").Trim();

    public static byte[] RenderJpeg(byte[] pdf, int page, int dpi, int maxSide)
    {
        using var bmp = Conversion.ToImage(pdf, page: page, options: new RenderOptions(Dpi: dpi, WithAnnotations: true, BackgroundColor: SKColors.White));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, 90);
        return ImagePrep.ToJpeg(data.ToArray(), maxSide);
    }

    /// <summary>Grid of page thumbnails with large page numbers.</summary>
    static byte[] ContactSheet(byte[] pdf, int n)
    {
        const int cols = 4, tw = 520, th = 720;
        int rows = (n + cols - 1) / cols;
        using var sheet = new SKBitmap(cols * tw, rows * th);
        using var cv = new SKCanvas(sheet);
        cv.Clear(SKColors.Gray);
        using var red = new SKPaint { Color = SKColors.Red, IsAntialias = true };
        using var font = new SKFont(SKTypeface.FromFamilyName("Arial", SKFontStyle.Bold), 90);
        for (int i = 0; i < n; i++)
        {
            using var page = Conversion.ToImage(pdf, page: i, options: new RenderOptions(Dpi: 72, BackgroundColor: SKColors.White));
            float f = Math.Min((tw - 10f) / page.Width, (th - 10f) / page.Height);
            float x = (i % cols) * tw + 5, y = (i / cols) * th + 5;
            cv.DrawBitmap(page, new SKRect(x, y, x + page.Width * f, y + page.Height * f));
            cv.DrawText((i + 1).ToString(), x + 8, y + 85, font, red);
        }
        using var img = SKImage.FromBitmap(sheet);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, 85);
        return data.ToArray();
    }
}
