// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using Microsoft.ML.Tokenizers;

namespace CopilotProxy.Services;

/// <summary>
/// Token counter that uses tiktoken (cl100k_base / o200k_base) as a stand-in for the
/// model's real tokenizer. Anthropic does not ship a public .NET tokenizer, but its
/// BPE is close enough to OpenAI's that tiktoken is a much better estimate than char/4.
/// </summary>
public static class TokenCounter
{
    private static readonly Lazy<Tokenizer> O200kBase = new(() => TiktokenTokenizer.CreateForEncoding("o200k_base"));
    private static readonly Lazy<Tokenizer> Cl100kBase = new(() => TiktokenTokenizer.CreateForEncoding("cl100k_base"));

    public static Tokenizer ResolveFor(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return O200kBase.Value;
        }

        var lower = model.ToLowerInvariant();
        // GPT-4o, GPT-5 family, Anthropic Claude 3.5+ → o200k_base is the closest public BPE.
        if (lower.StartsWith("gpt-4o") || lower.StartsWith("gpt-5") || lower.StartsWith("o1") || lower.StartsWith("claude"))
        {
            return O200kBase.Value;
        }
        // Older GPT-4 / GPT-3.5 → cl100k_base.
        if (lower.StartsWith("gpt-4") || lower.StartsWith("gpt-3.5") || lower.StartsWith("text-embedding-"))
        {
            return Cl100kBase.Value;
        }
        return O200kBase.Value;
    }

    public static int Count(string? text, string? model = null)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        return ResolveFor(model).CountTokens(text);
    }

    public static int Count(IEnumerable<string> texts, string? model = null)
    {
        var tokenizer = ResolveFor(model);
        var n = 0;
        foreach (var t in texts)
        {
            if (!string.IsNullOrEmpty(t))
            {
                n += tokenizer.CountTokens(t);
            }
        }
        return n;
    }
}
