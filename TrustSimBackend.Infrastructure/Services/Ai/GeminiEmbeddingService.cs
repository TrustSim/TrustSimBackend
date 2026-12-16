using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;

namespace TrustSimBackend.Infrastructure.Services.Ai;

/// <summary>
/// Dịch vụ kết nối Google Gemini Embedding API (text-embedding-004) để sinh vector nhúng cho RAG.
/// </summary>
public class GeminiEmbeddingService : IGeminiEmbeddingService
{
    private readonly HttpClient _httpClient;
    private readonly GeminiSettings _settings;
    private readonly ILogger<GeminiEmbeddingService> _logger;

    public GeminiEmbeddingService(
        HttpClient httpClient,
        IOptions<GeminiSettings> settings,
        ILogger<GeminiEmbeddingService> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<ReadOnlyMemory<float>?> GetEmbeddingAsync(string text, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var list = await GetEmbeddingsBatchAsync(new[] { text }, cancellationToken);
        return list.Count > 0 ? list[0] : null;
    }

    public async Task<IReadOnlyList<ReadOnlyMemory<float>>> GetEmbeddingsBatchAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken = default)
    {
        if (texts == null || texts.Count == 0)
        {
            return Array.Empty<ReadOnlyMemory<float>>();
        }

        if (string.IsNullOrWhiteSpace(_settings.ApiKey) || _settings.ApiKey.Length < 10)
        {
            _logger.LogWarning("Gemini API Key chưa được cấu hình. Sử dụng embedding giả lập cục bộ.");
            return GenerateDeterministicMockEmbeddings(texts);
        }

        try
        {
            return await RequestEmbeddingsFromApiAsync(texts, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Lỗi khi gọi Gemini Embedding API: {Message}", ex.Message);
            return GenerateDeterministicMockEmbeddings(texts);
        }
    }

    public async Task<IReadOnlyList<ReadOnlyMemory<float>>> GetEmbeddingsBatchStrictAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken = default)
    {
        if (texts == null || texts.Count == 0)
        {
            return Array.Empty<ReadOnlyMemory<float>>();
        }

        if (string.IsNullOrWhiteSpace(_settings.ApiKey) || _settings.ApiKey.Length < 10)
        {
            throw new InvalidOperationException("Gemini API Key chưa được cấu hình hợp lệ để sinh vector nhúng RAG.");
        }

        return await RequestEmbeddingsFromApiAsync(texts, cancellationToken);
    }

    private async Task<IReadOnlyList<ReadOnlyMemory<float>>> RequestEmbeddingsFromApiAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken)
    {
        const int maxRetries = 3;
        var targetDim = _settings.EmbeddingDimension > 0 ? _settings.EmbeddingDimension : 2048;
        var requestUrl = $"{_settings.BaseUrl.TrimEnd('/')}/embeddings";
        var requestPayload = new
        {
            model = string.IsNullOrWhiteSpace(_settings.EmbeddingModel) ? "gemini-embedding-001" : _settings.EmbeddingModel,
            input = texts.Count == 1 ? (object)texts[0] : texts,
            dimensions = targetDim
        };
        var payloadJson = JsonSerializer.Serialize(requestPayload);

        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, requestUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.ApiKey.Trim());
            request.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var responseJson = await response.Content.ReadAsStringAsync(cancellationToken);
                var result = JsonSerializer.Deserialize<GeminiEmbeddingApiResponse>(responseJson);

                if (result?.Data == null || result.Data.Count != texts.Count)
                {
                    throw new InvalidOperationException($"Gemini Embedding API trả về thiếu vector ({result?.Data?.Count ?? 0}/{texts.Count}).");
                }

                return result.Data.Select(d =>
                {
                    var raw = d.Embedding.ToArray();
                    if (raw.Length == targetDim)
                    {
                        return new ReadOnlyMemory<float>(raw);
                    }

                    var adjusted = new float[targetDim];
                    Array.Copy(raw, adjusted, Math.Min(raw.Length, targetDim));
                    double norm = Math.Sqrt(adjusted.Sum(v => v * v));
                    if (norm > 0)
                    {
                        for (int i = 0; i < targetDim; i++)
                        {
                            adjusted[i] = (float)(adjusted[i] / norm);
                        }
                    }
                    return new ReadOnlyMemory<float>(adjusted);
                }).ToList();
            }

            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            var isTransient = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;
            if (isTransient && attempt < maxRetries)
            {
                var delay = ResolveRetryDelay(response, errorBody, attempt);
                _logger.LogWarning(
                    "Gemini Embedding API bị giới hạn/tạm bận ({StatusCode}, lần thử {Attempt}/{Max}). Chờ {DelaySec:F1}s trước khi thử lại...",
                    response.StatusCode, attempt + 1, maxRetries, delay.TotalSeconds);
                await Task.Delay(delay, cancellationToken);
                continue;
            }

            _logger.LogWarning("Gemini Embedding API thất bại ({StatusCode}): {ErrorBody}", response.StatusCode, errorBody);
            throw new InvalidOperationException($"Gemini Embedding API trả về lỗi {(int)response.StatusCode} ({response.StatusCode}).");
        }

        throw new InvalidOperationException("Gemini Embedding API vượt quá số lần thử lại tối đa.");
    }

    private static TimeSpan ResolveRetryDelay(HttpResponseMessage response, string errorBody, int attempt)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return TimeSpan.FromSeconds(Math.Clamp(delta.TotalSeconds + 1, 2, 45));
        }

        var match = Regex.Match(errorBody ?? string.Empty, @"""retryDelay""\s*:\s*""(\d+(?:\.\d+)?)s""", RegexOptions.IgnoreCase);
        if (match.Success && double.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var parsedSec))
        {
            return TimeSpan.FromSeconds(Math.Clamp(parsedSec + 1.5, 2, 45));
        }

        var backoffSeconds = attempt switch
        {
            0 => 5,
            1 => 12,
            _ => 25
        };
        return TimeSpan.FromSeconds(backoffSeconds);
    }

    private IReadOnlyList<ReadOnlyMemory<float>> GenerateDeterministicMockEmbeddings(IReadOnlyList<string> texts)
    {
        var dim = _settings.EmbeddingDimension > 0 ? _settings.EmbeddingDimension : 2048;
        var results = new List<ReadOnlyMemory<float>>();

        foreach (var text in texts)
        {
            var vector = new float[dim];
            var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
            int seed = BitConverter.ToInt32(hashBytes, 0);
            var rnd = new Random(seed);

            for (int i = 0; i < dim; i++)
            {
                vector[i] = (float)(rnd.NextDouble() * 2 - 1);
            }

            // Normalize vector L2 norm
            double norm = Math.Sqrt(vector.Sum(v => v * v));
            if (norm > 0)
            {
                for (int i = 0; i < dim; i++)
                {
                    vector[i] = (float)(vector[i] / norm);
                }
            }

            results.Add(new ReadOnlyMemory<float>(vector));
        }

        return results;
    }

    private class GeminiEmbeddingApiResponse
    {
        [JsonPropertyName("data")]
        public List<GeminiEmbeddingDataItem> Data { get; set; } = new();
    }

    private class GeminiEmbeddingDataItem
    {
        [JsonPropertyName("embedding")]
        public List<float> Embedding { get; set; } = new();
    }
}
