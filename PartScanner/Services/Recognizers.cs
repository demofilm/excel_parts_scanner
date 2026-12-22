using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PartScanner.Models;
using SkiaSharp;

namespace PartScanner.Services;

public interface IRecognizer
{
    string Name { get; }
    /// <summary>Reads the chip marking on a photo. jpeg = image bytes.</summary>
    Task<PartInfo> RecognizeAsync(byte[] jpeg, string extraText, CancellationToken ct);
    /// <summary>Plain text completion (used to turn a datasheet page into a pin list).</summary>
    Task<string> CompleteTextAsync(string prompt, CancellationToken ct);
    /// <summary>Free-form question about an image (used for scanned datasheets).</summary>
    Task<string> AskImageAsync(byte[] jpeg, string prompt, CancellationToken ct);
}

public static class Prompts
{
    /// <summary>Examples from the user's own inventory ("type -> category, package") so the model follows the existing filing.</summary>
    public static Func<IReadOnlyList<string>> Examples { get; set; } = () => [];

    public static string Recognize(IEnumerable<string> categories, IEnumerable<string> packages, string extraText)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are looking at a photo of a part from a fruit-machine / arcade repair shop. Usually an electronic component (often vintage: EPROMs, CPUs, RAM, 74-series logic, PALs), " +
                      "but it can also be a bigger item without a part number: tube socket, transformer, relay, lamp holder, coil, knob, bracket, cable.");
        sb.AppendLine("Read the printed or laser-etched marking or type plate on the part and identify it.");
        sb.AppendLine("Reply with ONLY one JSON object, no prose, with these keys:");
        sb.AppendLine("  \"type\": if there is a manufacturer part number: the generic part number to file it under, without date codes, lot codes or speed suffixes that do not change the function (e.g. \"MC6809P\" -> \"MC6809\", \"SN74LS245N\" -> \"74LS245\", \"M27C512-10F1\" -> \"27C512\"). " +
                      "If there is no part number: a short Dutch descriptive name with the key specs you can read or see, e.g. \"buisvoet noval 9-pins\", \"trafo 230V/2x12V 50VA\", \"relais 12V 2-polig\".");
        sb.AppendLine("  \"has_part_number\": true if \"type\" is a real manufacturer part number that a datasheet can be found for, false if it is a descriptive name.");
        sb.AppendLine("  \"manufacturer\": maker name if recognisable from logo or prefix, else \"\".");
        sb.AppendLine("  \"category\": pick from this list: " + string.Join(", ", categories) + ". " +
                      "The user's own filing (examples at the end) takes priority over the textbook meaning: if a similar part in the examples uses a category, use that same category. " +
                      "Only if nothing in the list fits, give a new short Dutch category name (e.g. \"Buisvoet\", \"Trafo\").");
        sb.AppendLine("  \"package\": pick from this list if it fits, else give the package name: " + string.Join(", ", packages) + ". Use what you know about the part (e.g. a 6809 or Z80 is DIP-40, a 27C512 is DIP-28) rather than counting pins on the photo; pins are often cut off or hidden.");
        sb.AppendLine("  \"pin_count\": number of pins, or null if unknown.");
        sb.AppendLine("  \"description\": a short Dutch description of the function, max 8 words (e.g. \"8-bit microprocessor\", \"64Kbit UV-EPROM\").");
        sb.AppendLine("  \"marking_lines\": array with each line of text exactly as printed.");
        sb.AppendLine("  \"confidence\": \"high\", \"medium\" or \"low\".");
        sb.AppendLine("If a part number is unreadable, describe the part instead (has_part_number false) and set confidence \"low\". Never invent a part number you cannot see.");
        var ex = Examples();
        if (ex.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Examples of how the user already files parts (type -> category, package). Similar parts (same family, e.g. other 68xx/65xx/80xx CPUs and their peripheral chips) MUST get the same category:");
            foreach (var e in ex) sb.AppendLine("  " + e);
        }
        if (!string.IsNullOrWhiteSpace(extraText))
        {
            sb.AppendLine();
            sb.AppendLine("Extra text the user copied from Google Lens or typed (may contain OCR errors, use it as a hint):");
            sb.AppendLine(extraText.Trim());
        }
        return sb.ToString();
    }

    public static string Pinout(string part, string pageText) =>
        $"Below is text extracted from a page of the datasheet of {part}. Produce the pin list as plain text lines in the form " +
        "\"<pin number>  <pin name>  <short function>\", one pin per line, in pin-number order, for the DIP package if several packages are listed. " +
        "Use only what is in the text; if the text does not contain a pin assignment, reply exactly NO_PINOUT.\n\n---\n" + pageText;

    /// <summary>Pulls the first {...} object out of a model reply and parses it.</summary>
    public static PartInfo ParsePart(string reply)
    {
        int s = reply.IndexOf('{'), e = reply.LastIndexOf('}');
        if (s < 0 || e <= s) throw new InvalidDataException("Geen JSON in het antwoord: " + Trim(reply));
        var json = reply[s..(e + 1)];
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString };
        try { return JsonSerializer.Deserialize<PartInfo>(json, opts) ?? new PartInfo(); }
        catch (JsonException)
        {
            // pin_count sometimes comes back as "40 pins" – parse loosely.
            var node = JsonNode.Parse(json)!.AsObject();
            node.Remove("pin_count");
            return JsonSerializer.Deserialize<PartInfo>(node.ToJsonString(), opts) ?? new PartInfo();
        }
    }

    static string Trim(string s) => s.Length > 300 ? s[..300] + "…" : s;
}

public static class ImagePrep
{
    /// <summary>Decodes any image, downsizes so the long side is at most maxSide, re-encodes as JPEG.</summary>
    public static byte[] ToJpeg(byte[] image, int maxSide = 1600, int quality = 90)
    {
        using var bmp = SKBitmap.Decode(image) ?? throw new InvalidDataException("Afbeelding kan niet gelezen worden.");
        SKBitmap src = bmp;
        SKBitmap? resized = null;
        int longSide = Math.Max(bmp.Width, bmp.Height);
        if (longSide > maxSide)
        {
            float f = maxSide / (float)longSide;
            resized = bmp.Resize(new SKImageInfo((int)(bmp.Width * f), (int)(bmp.Height * f)), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            src = resized;
        }
        using var img = SKImage.FromBitmap(src);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, quality);
        resized?.Dispose();
        return data.ToArray();
    }
}

/// <summary>Local vision model through Ollama (runs on the PC's GPU, free, offline).</summary>
public sealed class OllamaRecognizer(AppSettings s, Func<IReadOnlyList<string>> cats, Func<IReadOnlyList<string>> packs) : IRecognizer
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
    public string Name => $"Lokaal ({s.OllamaModel})";

    public async Task<PartInfo> RecognizeAsync(byte[] jpeg, string extraText, CancellationToken ct)
    {
        var reply = await ChatAsync(Prompts.Recognize(cats(), packs(), extraText), Convert.ToBase64String(jpeg), json: true, ct);
        return Prompts.ParsePart(reply);
    }

    public Task<string> CompleteTextAsync(string prompt, CancellationToken ct) => ChatAsync(prompt, null, json: false, ct);

    public Task<string> AskImageAsync(byte[] jpeg, string prompt, CancellationToken ct) =>
        ChatAsync(prompt, Convert.ToBase64String(jpeg), json: false, ct);

    async Task<string> ChatAsync(string prompt, string? imageB64, bool json, CancellationToken ct)
    {
        var msg = new JsonObject { ["role"] = "user", ["content"] = prompt };
        if (imageB64 != null) msg["images"] = new JsonArray(imageB64);
        var body = new JsonObject
        {
            ["model"] = s.OllamaModel,
            ["messages"] = new JsonArray(msg),
            ["stream"] = false,
            ["think"] = false,
            // num_predict caps runaway generation: a looping model otherwise fills its whole context and blocks Ollama for minutes.
            ["options"] = new JsonObject { ["temperature"] = 0, ["num_predict"] = json ? 800 : 2500 },
        };
        // Note: no "format":"json" — with think=false qwen3-vl then returns an empty reply. ParsePart extracts the JSON instead.
        // Use an *instruct* model tag (e.g. qwen3-vl:8b-instruct): the plain tag is a thinking model that ignores think=false.
        HttpResponseMessage resp;
        try { resp = await Http.PostAsJsonAsync(s.OllamaUrl.TrimEnd('/') + "/api/chat", body, ct); }
        catch (HttpRequestException ex) { throw new InvalidOperationException("Ollama is niet bereikbaar op " + s.OllamaUrl + ". Draait Ollama? (" + ex.Message + ")"); }
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            if (text.Contains("not found", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Model '{s.OllamaModel}' is niet geïnstalleerd. Voer uit: ollama pull {s.OllamaModel}");
            throw new InvalidOperationException("Ollama fout: " + text);
        }
        var node = JsonNode.Parse(text);
        var content = node?["message"]?["content"]?.GetValue<string>() ?? "";
        if (content.Length == 0 && node?["done_reason"]?.GetValue<string>() == "length")
            throw new InvalidOperationException($"Model '{s.OllamaModel}' gaf geen antwoord binnen de limiet. Gebruik een instruct-model (bv. qwen3-vl:8b-instruct) in Instellingen.");
        return content;
    }
}

/// <summary>Uses the locally installed Claude Code CLI (`claude -p`), so it runs on the user's Claude subscription.</summary>
public sealed class ClaudeCodeRecognizer(Func<IReadOnlyList<string>> cats, Func<IReadOnlyList<string>> packs) : IRecognizer
{
    public string Name => "Claude (via Claude Code / abonnement)";

    public async Task<PartInfo> RecognizeAsync(byte[] jpeg, string extraText, CancellationToken ct) =>
        Prompts.ParsePart(await AskImageAsync(jpeg, Prompts.Recognize(cats(), packs(), extraText), ct));

    public async Task<string> AskImageAsync(byte[] jpeg, string prompt, CancellationToken ct)
    {
        var dir = Path.Combine(Path.GetTempPath(), "PartScanner", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(dir, "foto.jpg"), jpeg, ct);
            return await RunAsync("Read the image file foto.jpg in the current directory with the Read tool, then answer.\n\n" + prompt, dir, "Read", ct);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    public Task<string> CompleteTextAsync(string prompt, CancellationToken ct) =>
        RunAsync(prompt, Path.GetTempPath(), "", ct);

    static string FindClaude()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            foreach (var name in new[] { "claude.exe", "claude.cmd" })
            {
                var p = Path.Combine(dir.Trim(), name);
                if (File.Exists(p)) return p;
            }
        }
        throw new InvalidOperationException("Claude Code (claude) is niet gevonden in PATH.");
    }

    static async Task<string> RunAsync(string prompt, string workDir, string allowedTools, CancellationToken ct)
    {
        var exe = FindClaude();
        var psi = new ProcessStartInfo
        {
            FileName = exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ? "cmd.exe" : exe,
            WorkingDirectory = workDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        if (psi.FileName == "cmd.exe") { psi.ArgumentList.Add("/c"); psi.ArgumentList.Add(exe); }
        foreach (var a in new[] { "-p", "--output-format", "json", "--max-turns", "4" }) psi.ArgumentList.Add(a);
        if (allowedTools.Length > 0) { psi.ArgumentList.Add("--allowedTools"); psi.ArgumentList.Add(allowedTools); }

        using var p = Process.Start(psi)!;
        await p.StandardInput.WriteAsync(prompt);
        p.StandardInput.Close();
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = p.StandardError.ReadToEndAsync(ct);
        using (ct.Register(() => { try { p.Kill(true); } catch { } }))
            await p.WaitForExitAsync(ct);
        var stdout = await outTask; var stderr = await errTask;

        int s = stdout.IndexOf('{');
        if (s < 0) throw new InvalidOperationException("Claude Code gaf geen antwoord. " + stderr.Trim());
        var node = JsonNode.Parse(stdout[s..]);
        if (node?["is_error"]?.GetValue<bool>() == true)
            throw new InvalidOperationException("Claude Code: " + (node["result"]?.ToString() ?? stderr));
        return node?["result"]?.GetValue<string>() ?? "";
    }
}
