using System;
using System.IO;
using System.Text.Json;
using PartScanner.Models;

namespace PartScanner.Services;

public sealed class AppSettings
{
    public string ExcelPath { get; set; } = @"G:\claude\excel scanner\Inventaris_onderdelen_v42.xlsx";
    public string DatasheetRoot { get; set; } = @"G:\claude\excel scanner\Datasheets";
    public EngineKind Engine { get; set; } = EngineKind.Ollama;
    public string OllamaUrl { get; set; } = "http://localhost:11434";
    public string OllamaModel { get; set; } = "qwen3-vl:8b-instruct";
    public string ClaudeModel { get; set; } = "claude-opus-5-5";
    /// <summary>Optional. Empty = use ANTHROPIC_API_KEY / `ant auth login` credentials.</summary>
    public string ApiKey { get; set; } = "";
    public string CameraName { get; set; } = "";
    /// <summary>Learned from the user's corrections: AI category -> category the user actually chose.</summary>
    public System.Collections.Generic.Dictionary<string, string> CategoryMap { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PartScanner", "settings.json");

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
                // the plain tag is a thinking model that loops on long prompts; move early installs to the instruct tag
                if (s.OllamaModel == "qwen3-vl:8b") s.OllamaModel = "qwen3-vl:8b-instruct";
                return s;
            }
        }
        catch { /* corrupt settings: fall back to defaults */ }
        return new();
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
    }
}
