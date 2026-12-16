using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pgvector;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Infrastructure.Services.Ai;

public class RagRetrievalService : IRagRetrievalService
{
    private const double DuplicateJaccardThreshold = 0.80;
    private static readonly Regex PageMarkerPattern = new(@"---\s*\[Trang\s+\d+\]\s*---", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TokenSplitPattern = new(@"[\s\p{P}\p{S}]+", RegexOptions.Compiled);

    private readonly IGeminiEmbeddingService _embeddingService;
    private readonly IDocumentChunkRepository _chunkRepository;
    private readonly ILogger<RagRetrievalService> _logger;
    private readonly IAiCacheService? _aiCache;
    private readonly GeminiSettings _settings;

    public RagRetrievalService(
        IGeminiEmbeddingService embeddingService,
        IDocumentChunkRepository chunkRepository,
        ILogger<RagRetrievalService> logger,
        IAiCacheService? aiCache = null,
        IOptions<GeminiSettings>? settings = null)
    {
        _embeddingService = embeddingService;
        _chunkRepository = chunkRepository;
        _logger = logger;
        _aiCache = aiCache;
        _settings = settings?.Value ?? new GeminiSettings();
    }

    public async Task<IReadOnlyList<DocumentChunkSearchResult>> RetrieveRelevantChunksAsync(
        string query,
        int topK = 3,
        double minSimilarity = 0.3,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query) || topK <= 0)
        {
            return Array.Empty<DocumentChunkSearchResult>();
        }

        try
        {
            var queryEmbedding = await GetOrComputeEmbeddingAsync(query, cancellationToken);
            if (!queryEmbedding.HasValue)
            {
                return Array.Empty<DocumentChunkSearchResult>();
            }

            var pgVector = new Vector(queryEmbedding.Value.ToArray());
            var candidateLimit = Math.Max(topK * 3, 12);
            var matches = await _chunkRepository.SearchSimilarChunksAsync(pgVector, candidateLimit, minSimilarity, cancellationToken);

            var candidates = matches.Select(m => new DocumentChunkSearchResult
            {
                ChunkId = m.Chunk.Id,
                DocumentId = m.Chunk.DocumentId,
                DocumentName = m.Chunk.Document?.DocumentName ?? "Tài liệu hệ thống",
                Content = m.Chunk.Content,
                Similarity = m.Similarity,
                MetadataJson = m.Chunk.MetadataJson
            });

            var results = DeduplicateChunks(candidates, topK, out var suppressedCount);

            _logger.LogInformation(
                "RAG Semantic Search tìm thấy {Count} chunks tương đồng phù hợp (đã khử {Suppressed} chunks trùng lặp).",
                results.Count,
                suppressedCount);
            return results;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi trong quá trình RAG Semantic Search: {Message}", ex.Message);
            return Array.Empty<DocumentChunkSearchResult>();
        }
    }

    private static List<DocumentChunkSearchResult> DeduplicateChunks(
        IEnumerable<DocumentChunkSearchResult> candidates,
        int topK,
        out int suppressedCount)
    {
        var selected = new List<DocumentChunkSearchResult>(topK);
        var acceptedTokenSets = new List<(string Normalized, HashSet<string> Tokens)>(topK);
        suppressedCount = 0;

        foreach (var candidate in candidates)
        {
            var normalized = NormalizeForDeduplication(candidate.Content);
            var tokens = TokenizeForDeduplication(normalized);

            if (IsNearDuplicate(normalized, tokens, acceptedTokenSets))
            {
                suppressedCount++;
                continue;
            }

            selected.Add(candidate);
            acceptedTokenSets.Add((normalized, tokens));
            if (selected.Count >= topK)
            {
                break;
            }
        }

        return selected;
    }

    private static string NormalizeForDeduplication(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        var withoutMarkers = PageMarkerPattern.Replace(content, " ");
        return Regex.Replace(withoutMarkers, @"\s+", " ").Trim().ToLowerInvariant();
    }

    private static HashSet<string> TokenizeForDeduplication(string normalizedContent)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(normalizedContent))
        {
            return set;
        }

        foreach (var token in TokenSplitPattern.Split(normalizedContent))
        {
            if (token.Length > 0)
            {
                set.Add(token);
            }
        }

        return set;
    }

    private static bool IsNearDuplicate(
        string normalized,
        HashSet<string> tokens,
        List<(string Normalized, HashSet<string> Tokens)> accepted)
    {
        foreach (var item in accepted)
        {
            if (string.Equals(normalized, item.Normalized, StringComparison.Ordinal))
            {
                return true;
            }

            if (tokens.Count == 0 || item.Tokens.Count == 0)
            {
                continue;
            }

            int intersection = 0;
            var (smaller, larger) = tokens.Count <= item.Tokens.Count ? (tokens, item.Tokens) : (item.Tokens, tokens);
            foreach (var token in smaller)
            {
                if (larger.Contains(token))
                {
                    intersection++;
                }
            }

            int union = tokens.Count + item.Tokens.Count - intersection;
            if (union > 0 && (double)intersection / union >= DuplicateJaccardThreshold)
            {
                return true;
            }
        }

        return false;
    }

    private async Task<ReadOnlyMemory<float>?> GetOrComputeEmbeddingAsync(string query, CancellationToken cancellationToken)
    {
        var dim = _settings.EmbeddingDimension > 0 ? _settings.EmbeddingDimension : 2048;
        var model = string.IsNullOrWhiteSpace(_settings.EmbeddingModel) ? "gemini-embedding-001" : _settings.EmbeddingModel;

        if (_aiCache != null)
        {
            var cacheKey = _aiCache.BuildHashKey("emb", model, dim.ToString(), query);
            var (found, cachedVector, cacheLayer) = await _aiCache.GetAsync<float[]>(cacheKey, cancellationToken);
            if (found && cachedVector is { Length: > 0 })
            {
                _logger.LogDebug("[RAG Cache HIT - {Layer}] Tái sử dụng vector nhúng cho truy vấn '{Query}'", cacheLayer, query);
                return new ReadOnlyMemory<float>(cachedVector);
            }

            _logger.LogInformation("Sinh vector truy vấn cho RAG: '{Query}'", query);
            var computed = await _embeddingService.GetEmbeddingAsync(query, cancellationToken);
            if (computed.HasValue)
            {
                var ttlMinutes = _settings.EmbeddingCacheTtlMinutes > 0 ? _settings.EmbeddingCacheTtlMinutes : 120;
                await _aiCache.SetAsync(cacheKey, computed.Value.ToArray(), TimeSpan.FromMinutes(ttlMinutes), cancellationToken);
            }
            return computed;
        }

        _logger.LogInformation("Sinh vector truy vấn cho RAG: '{Query}'", query);
        return await _embeddingService.GetEmbeddingAsync(query, cancellationToken);
    }
}
