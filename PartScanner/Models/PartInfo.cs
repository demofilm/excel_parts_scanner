using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace PartScanner.Models;

/// <summary>What the recognizer read from the photo.</summary>
public sealed class PartInfo
{
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("manufacturer")] public string Manufacturer { get; set; } = "";
    [JsonPropertyName("category")] public string Category { get; set; } = "";
    [JsonPropertyName("package")] public string Package { get; set; } = "";
    [JsonPropertyName("pin_count")] public int? PinCount { get; set; }
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("marking_lines")] public List<string> MarkingLines { get; set; } = new();
    [JsonPropertyName("confidence")] public string Confidence { get; set; } = "";
    /// <summary>False for things without a manufacturer part number (tube socket, transformer, knob…): no datasheet search.</summary>
    [JsonPropertyName("has_part_number")] public bool HasPartNumber { get; set; } = true;
}

public sealed record DatasheetCandidate(string Title, string Url, string Source)
{
    public override string ToString() => $"{Title}  —  {Url}";
}

public enum EngineKind { Ollama, ClaudeCode, ClaudeApi }
