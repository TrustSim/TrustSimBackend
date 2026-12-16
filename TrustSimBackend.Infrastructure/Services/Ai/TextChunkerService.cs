using System.Text.Json;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;

namespace TrustSimBackend.Infrastructure.Services.Ai;

public class TextChunkerService : ITextChunkerService
{
    public IReadOnlyList<TextChunkItem> ChunkText(string rawText, int chunkSize = 600, int overlapSize = 100, string? documentName = null)
    {
        var results = new List<TextChunkItem>();

        if (string.IsNullOrWhiteSpace(rawText))
        {
            return results;
        }

        var effectiveChunkSize = chunkSize > 0 ? chunkSize : 600;
        var effectiveOverlap = Math.Clamp(overlapSize, 0, Math.Max(0, effectiveChunkSize - 1));

        // Tách thành các đoạn văn (paragraphs)
        var paragraphs = rawText
            .Split(new[] { "\r\n\r\n", "\n\n", "\r\r" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();

        if (paragraphs.Count == 0)
        {
            paragraphs.Add(rawText.Trim());
        }

        var currentWords = new List<string>();
        int chunkIndex = 0;

        foreach (var paragraph in paragraphs)
        {
            var pWords = paragraph.Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            if (pWords.Length == 0)
            {
                continue;
            }

            if (currentWords.Count + pWords.Length > effectiveChunkSize && currentWords.Count > 0)
            {
                results.Add(BuildChunkItem(currentWords, chunkIndex++, documentName));
                currentWords = TakeOverlapWords(currentWords, effectiveOverlap);
            }

            // Nếu một đoạn đơn lẻ dài hơn chunkSize, cắt nhỏ thành từng cửa sổ <= effectiveChunkSize từ
            var offset = 0;
            while (offset < pWords.Length)
            {
                var available = effectiveChunkSize - currentWords.Count;
                if (available <= 0)
                {
                    results.Add(BuildChunkItem(currentWords, chunkIndex++, documentName));
                    currentWords = TakeOverlapWords(currentWords, effectiveOverlap);
                    available = effectiveChunkSize - currentWords.Count;
                }

                var take = Math.Min(available, pWords.Length - offset);
                for (int i = 0; i < take; i++)
                {
                    currentWords.Add(pWords[offset + i]);
                }
                offset += take;

                if (offset < pWords.Length)
                {
                    results.Add(BuildChunkItem(currentWords, chunkIndex++, documentName));
                    currentWords = TakeOverlapWords(currentWords, effectiveOverlap);
                }
            }
        }

        if (currentWords.Count > 0)
        {
            results.Add(BuildChunkItem(currentWords, chunkIndex, documentName));
        }

        return results;
    }

    private static List<string> TakeOverlapWords(List<string> words, int overlapSize)
    {
        var overlapCount = Math.Min(overlapSize, words.Count);
        return overlapCount > 0 ? words.Skip(words.Count - overlapCount).ToList() : new List<string>();
    }

    private static TextChunkItem BuildChunkItem(List<string> words, int chunkIndex, string? documentName)
    {
        var chunkContent = string.Join(" ", words);
        var tokenEstimate = (int)Math.Ceiling(words.Count * 1.3);

        var meta = new
        {
            documentName = documentName ?? "Document",
            chunkIndex,
            wordCount = words.Count,
            createdAt = DateTime.UtcNow
        };

        return new TextChunkItem
        {
            ChunkIndex = chunkIndex,
            Content = chunkContent,
            TokenCount = tokenEstimate,
            MetadataJson = JsonSerializer.Serialize(meta)
        };
    }
}
