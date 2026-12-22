using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using PartScanner.Models;

namespace PartScanner.Services;

/// <summary>Claude Messages API (pay-per-use, separate from a claude.ai subscription).</summary>
public sealed class ClaudeApiRecognizer(AppSettings s, Func<IReadOnlyList<string>> cats, Func<IReadOnlyList<string>> packs) : IRecognizer
{
    public string Name => $"Claude API ({s.ClaudeModel})";

    AnthropicClient Client() => string.IsNullOrWhiteSpace(s.ApiKey) ? new AnthropicClient() : new AnthropicClient { ApiKey = s.ApiKey.Trim() };

    public async Task<PartInfo> RecognizeAsync(byte[] jpeg, string extraText, CancellationToken ct) =>
        Prompts.ParsePart(await AskImageAsync(jpeg, Prompts.Recognize(cats(), packs(), extraText), ct));

    public Task<string> AskImageAsync(byte[] jpeg, string prompt, CancellationToken ct) =>
        SendAsync(new List<BetaContentBlockParam>
        {
            new BetaImageBlockParam { Source = new BetaBase64ImageSource { Data = Convert.ToBase64String(jpeg), MediaType = MediaType.ImageJpeg } },
            new BetaTextBlockParam { Text = prompt },
        }, ct);

    public Task<string> CompleteTextAsync(string prompt, CancellationToken ct) =>
        SendAsync(new List<BetaContentBlockParam> { new BetaTextBlockParam { Text = prompt } }, ct);

    async Task<string> SendAsync(List<BetaContentBlockParam> content, CancellationToken ct)
    {
        var resp = await Client().Beta.Messages.Create(new MessageCreateParams
        {
            Model = s.ClaudeModel,
            MaxTokens = 16000,
            OutputConfig = new BetaOutputConfig { Effort = Effort.Low },
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            Messages = [new BetaUserMessageParam { Content = content }],
        }, cancellationToken: ct);

        if (resp.StopReason == "refusal")
            throw new InvalidOperationException("Claude weigerde deze aanvraag.");
        return string.Concat(resp.Content.Select(b => b.Value).OfType<BetaTextBlock>().Select(t => t.Text));
    }
}
