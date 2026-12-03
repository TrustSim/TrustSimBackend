using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;

namespace TrustSimBackend.Infrastructure.Services.Ai;

/// <summary>
/// Dịch vụ tham khảo mặt bằng giá giao dịch/niêm yết SIM thực tế bên ngoài Internet (Tầng 3B).
/// Ưu tiên sử dụng Google Search Grounding của Gemini API, tích hợp L1/L2 Cache và RSS Fallback an toàn.
/// </summary>
public class GeminiExternalSimMarketSearchService : IExternalSimMarketSearchService
{
    private readonly HttpClient _httpClient;
    private readonly GeminiSettings _geminiSettings;
    private readonly SimValuationOptions _valuationOptions;
    private readonly IAiCacheService? _cacheService;
    private readonly ILogger<GeminiExternalSimMarketSearchService> _logger;

    public GeminiExternalSimMarketSearchService(
        HttpClient httpClient,
        IOptions<GeminiSettings> geminiSettings,
        IOptions<SimValuationOptions> valuationOptions,
        ILogger<GeminiExternalSimMarketSearchService> logger,
        IAiCacheService? cacheService = null)
    {
        _httpClient = httpClient;
        _geminiSettings = geminiSettings.Value;
        _valuationOptions = valuationOptions.Value;
        _logger = logger;
        _cacheService = cacheService;
    }

    private static DateTimeOffset _geminiGroundingCooldownUntil = DateTimeOffset.MinValue;

    public async Task<ExternalMarketReferenceResult> SearchMarketPricesAsync(
        SimExtractedFeatures features,
        SimMathValuationResult mathResult,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();

        if (!_valuationOptions.EnableInternetMarketSearch)
        {
            _logger.LogInformation("[SIM-VALUATION][3B/5 WEB-MARKET] Internet market search đang tắt trong cấu hình SimValuation.");
            return ExternalMarketReferenceResult.Empty;
        }

        string searchQuery = BuildMarketSearchQuery(features);
        string cacheKey = BuildCacheKey(features);

        if (_cacheService != null)
        {
            var cached = await _cacheService.GetAsync<ExternalMarketReferenceResult>(cacheKey, cancellationToken);
            if (cached.Found && cached.Value != null)
            {
                sw.Stop();
                cached.Value.CacheHit = true;
                cached.Value.ExecutionTimeMs = sw.ElapsedMilliseconds;
                _logger.LogInformation(
                    "[SIM-VALUATION][3B/5 WEB-MARKET] CACHE_HIT ({Layer}, {Elapsed}ms) | Query='{Query}' | Range={Min:N0}-{Max:N0} VNĐ | Sources={Count}",
                    cached.CacheLayer, sw.ElapsedMilliseconds, searchQuery,
                    cached.Value.ReferenceMinPrice ?? 0m, cached.Value.ReferenceMaxPrice ?? 0m, cached.Value.Sources.Count);
                return cached.Value;
            }
        }

        int timeoutSec = _valuationOptions.InternetSearchTimeoutSeconds > 0 ? _valuationOptions.InternetSearchTimeoutSeconds : 12;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

        try
        {
            if (_valuationOptions.EnableGeminiSearchGrounding &&
                DateTimeOffset.UtcNow >= _geminiGroundingCooldownUntil &&
                !string.IsNullOrWhiteSpace(_geminiSettings.ApiKey) &&
                _geminiSettings.ApiKey.Trim().Length >= 10)
            {
                var groundedResult = await TryGeminiGoogleSearchGroundingAsync(features, searchQuery, cts.Token);
                if (groundedResult != null && groundedResult.Found)
                {
                    sw.Stop();
                    groundedResult.ExecutionTimeMs = sw.ElapsedMilliseconds;
                    await SaveToCacheAsync(cacheKey, groundedResult, cancellationToken);

                    _logger.LogInformation(
                        "[SIM-VALUATION][3B/5 WEB-MARKET] LIVE_GOOGLE_SEARCH THÀNH CÔNG ({Engine}, {Elapsed}ms) | Query='{Query}' | Range={Min:N0}-{Max:N0} VNĐ (Median={Med:N0}) | Sources={Count} [{Urls}]",
                        groundedResult.SourceEngine, sw.ElapsedMilliseconds, searchQuery,
                        groundedResult.ReferenceMinPrice ?? 0m, groundedResult.ReferenceMaxPrice ?? 0m, groundedResult.ReferenceMedianPrice ?? 0m,
                        groundedResult.Sources.Count,
                        string.Join(", ", groundedResult.Sources.Take(3).Select(s => s.Url)));

                    return groundedResult;
                }
            }

            // Chạy song song: (1) Tra cứu trực tiếp kho SIM niêm yết (SimThangLong) + (2) Tìm kiếm web qua SearXNG nội bộ (0 quota)
            var catalogTask = TrySimMarketplaceLookupAsync(features, searchQuery, cts.Token);
            var searxngTask = _valuationOptions.EnableSearXngSearch
                ? TrySearXngMarketSearchAsync(features, searchQuery, cts.Token)
                : Task.FromResult<ExternalMarketReferenceResult?>(null);

            await Task.WhenAll(catalogTask, searxngTask);
            var simMarketResult = await catalogTask;
            var searxngResult = await searxngTask;

            if (simMarketResult != null && simMarketResult.Found)
            {
                if (searxngResult != null && searxngResult.Sources.Count > 0)
                {
                    foreach (var extra in searxngResult.Sources)
                    {
                        if (simMarketResult.Sources.Count >= 6) break;
                        if (simMarketResult.Sources.All(s => s.Url != extra.Url))
                        {
                            simMarketResult.Sources.Add(extra);
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(searxngResult.MarketSummary))
                    {
                        simMarketResult.MarketSummary = $"{simMarketResult.MarketSummary} | Tham chiếu web (SearXNG): {Truncate(searxngResult.MarketSummary, 350)}";
                    }
                    simMarketResult.SourceEngine = "SIMTHANGLONG_AND_SEARXNG";
                }

                sw.Stop();
                simMarketResult.ExecutionTimeMs = sw.ElapsedMilliseconds;
                await SaveToCacheAsync(cacheKey, simMarketResult, cancellationToken);

                _logger.LogInformation(
                    "[SIM-VALUATION][3B/5 WEB-MARKET] {Engine} THÀNH CÔNG ({Elapsed}ms) | Pattern='{Query}' | Range={Min:N0}-{Max:N0} VNĐ (Median={Med:N0}) | Sources={Count}",
                    simMarketResult.SourceEngine, sw.ElapsedMilliseconds, simMarketResult.SearchQuery,
                    simMarketResult.ReferenceMinPrice ?? 0m, simMarketResult.ReferenceMaxPrice ?? 0m,
                    simMarketResult.ReferenceMedianPrice ?? 0m, simMarketResult.Sources.Count);

                return simMarketResult;
            }

            if (searxngResult != null && searxngResult.Found)
            {
                sw.Stop();
                searxngResult.ExecutionTimeMs = sw.ElapsedMilliseconds;
                await SaveToCacheAsync(cacheKey, searxngResult, cancellationToken);

                _logger.LogInformation(
                    "[SIM-VALUATION][3B/5 WEB-MARKET] SEARXNG_WEB_SEARCH THÀNH CÔNG ({Elapsed}ms) | Query='{Query}' | Range={Min:N0}-{Max:N0} VNĐ | Sources={Count}",
                    sw.ElapsedMilliseconds, searchQuery,
                    searxngResult.ReferenceMinPrice ?? 0m, searxngResult.ReferenceMaxPrice ?? 0m, searxngResult.Sources.Count);

                return searxngResult;
            }

            // Dự phòng cuối: RSS công khai đã lọc nhiễu (khi SearXNG chưa bật hoặc không kết nối được)
            var rssResult = await TryPublicSearchRssFallbackAsync(searchQuery, features, cts.Token);
            if (rssResult != null && rssResult.Found)
            {
                sw.Stop();
                rssResult.ExecutionTimeMs = sw.ElapsedMilliseconds;
                await SaveToCacheAsync(cacheKey, rssResult, cancellationToken);

                _logger.LogInformation(
                    "[SIM-VALUATION][3B/5 WEB-MARKET] PUBLIC_WEB_RSS THÀNH CÔNG ({Elapsed}ms) | Query='{Query}' | Range={Min:N0}-{Max:N0} VNĐ | Sources={Count}",
                    sw.ElapsedMilliseconds, searchQuery,
                    rssResult.ReferenceMinPrice ?? 0m, rssResult.ReferenceMaxPrice ?? 0m, rssResult.Sources.Count);

                return rssResult;
            }

            sw.Stop();
            _logger.LogWarning(
                "[SIM-VALUATION][3B/5 WEB-MARKET] Không trích xuất được khoảng giá thị trường từ Internet sau {Elapsed}ms cho Query='{Query}'. Sẽ định giá dựa trên BaselinePrice + RAG DB.",
                sw.ElapsedMilliseconds, searchQuery);
            return ExternalMarketReferenceResult.Empty;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            _logger.LogWarning(
                "[SIM-VALUATION][3B/5 WEB-MARKET][TIMEOUT] Quá thời gian chờ {Timeout}s ({Elapsed}ms) khi tra cứu giá Internet cho '{Phone}'. Tiếp tục với BaselinePrice + RAG DB.",
                timeoutSec, sw.ElapsedMilliseconds, features.CleanPhoneNumber);
            return ExternalMarketReferenceResult.Empty;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogError(
                ex,
                "[SIM-VALUATION][3B/5 WEB-MARKET][ERROR] Lỗi khi tra cứu giá thị trường Internet ({Elapsed}ms): {Message}",
                sw.ElapsedMilliseconds, ex.Message);
            return ExternalMarketReferenceResult.Empty;
        }
    }

    private async Task<ExternalMarketReferenceResult?> TryGeminiGoogleSearchGroundingAsync(
        SimExtractedFeatures features,
        string searchQuery,
        CancellationToken cancellationToken)
    {
        var candidateModels = BuildSearchCandidateModels();
        string baseRoot = ResolveNativeGeminiBaseRoot(_geminiSettings.BaseUrl);
        string apiKey = _geminiSettings.ApiKey.Trim();

        string prompt = $@"Hãy tra cứu trên Internet mặt bằng giá bán thực tế hiện nay tại thị trường SIM số đẹp Việt Nam (tham khảo các sàn lớn như simthanglong.vn, chosim24h.com, sim.vn, muabansim.vn...) cho dòng SIM có đặc điểm tương đương:
- Truy vấn thị trường: {searchQuery}
- Số cần đối chiếu: {features.FormattedNumber} ({features.CarrierName}, đầu số {features.Prefix}, nhịp {features.SelectedRhythmValue}, các tổ hợp: {string.Join(", ", features.DetectedCategories.Select(c => c.CategoryName))})

Trả về kết quả thuần JSON (không markdown) theo đúng cấu trúc:
{{
  ""minPrice"": 0,
  ""maxPrice"": 0,
  ""medianPrice"": 0,
  ""summary"": ""Tóm tắt ngắn gọn 2-3 câu về mặt bằng giá rao bán thực tế ngoài thị trường và độ thanh khoản""
}}";

        var payload = new
        {
            contents = new[]
            {
                new
                {
                    role = "user",
                    parts = new[] { new { text = prompt } }
                }
            },
            tools = new object[]
            {
                new { google_search = new { } }
            },
            generationConfig = new
            {
                temperature = 0.1
            }
        };

        string requestJson = JsonSerializer.Serialize(payload);

        foreach (var model in candidateModels.Take(2))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string url = $"{baseRoot}/models/{model}:generateContent";

            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            if (apiKey.StartsWith("ya29.", StringComparison.Ordinal))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }
            else
            {
                req.Headers.Add("x-goog-api-key", apiKey);
            }
            req.Content = new StringContent(requestJson, Encoding.UTF8, "application/json");

            try
            {
                using var resp = await _httpClient.SendAsync(req, cancellationToken);
                var body = await resp.Content.ReadAsStringAsync(cancellationToken);

                if (!resp.IsSuccessStatusCode)
                {
                    if ((int)resp.StatusCode == 429 || (int)resp.StatusCode == 401)
                    {
                        _geminiGroundingCooldownUntil = DateTimeOffset.UtcNow.AddMinutes(30);
                    }

                    _logger.LogWarning(
                        "[SIM-VALUATION][3B/5 WEB-MARKET][GEMINI-GROUNDING-FAIL] Model={Model} trả mã HTTP {Status}: {BodyPreview}",
                        model, (int)resp.StatusCode, Truncate(body, 280));
                    continue;
                }

                return ParseGeminiGroundedResponse(body, searchQuery, $"GEMINI_GOOGLE_SEARCH:{model}");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "[SIM-VALUATION][3B/5 WEB-MARKET][GEMINI-GROUNDING-EX] Model={Model} gặp lỗi: {Msg}",
                    model, ex.Message);
            }
        }

        return null;
    }

    private static ExternalMarketReferenceResult? ParseGeminiGroundedResponse(
        string responseBody,
        string searchQuery,
        string engineName)
    {
        using var doc = JsonDocument.Parse(responseBody);
        var root = doc.RootElement;
        if (!root.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
        {
            return null;
        }

        var first = candidates[0];
        var sbText = new StringBuilder();
        if (first.TryGetProperty("content", out var content) &&
            content.TryGetProperty("parts", out var parts))
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var t))
                {
                    sbText.AppendLine(t.GetString());
                }
            }
        }

        var sources = new List<ExternalMarketSourceDto>();
        if (first.TryGetProperty("groundingMetadata", out var gm) &&
            gm.TryGetProperty("groundingChunks", out var chunks))
        {
            foreach (var ch in chunks.EnumerateArray())
            {
                if (ch.TryGetProperty("web", out var web))
                {
                    string uri = web.TryGetProperty("uri", out var u) ? u.GetString() ?? string.Empty : string.Empty;
                    string title = web.TryGetProperty("title", out var ti) ? ti.GetString() ?? uri : uri;
                    if (!string.IsNullOrWhiteSpace(uri) && sources.All(s => s.Url != uri))
                    {
                        sources.Add(new ExternalMarketSourceDto { Title = title, Url = uri });
                    }
                }
            }
        }

        string rawText = sbText.ToString().Trim();
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return null;
        }

        decimal? minP = null;
        decimal? maxP = null;
        decimal? medP = null;
        string summary = rawText;

        var jsonSlice = ExtractFirstJsonObject(rawText);
        if (!string.IsNullOrEmpty(jsonSlice))
        {
            try
            {
                using var parsedDoc = JsonDocument.Parse(jsonSlice);
                var pRoot = parsedDoc.RootElement;
                minP = ReadOptionalDecimal(pRoot, "minPrice");
                maxP = ReadOptionalDecimal(pRoot, "maxPrice");
                medP = ReadOptionalDecimal(pRoot, "medianPrice");
                if (pRoot.TryGetProperty("summary", out var sumProp) && sumProp.ValueKind == JsonValueKind.String)
                {
                    summary = sumProp.GetString() ?? summary;
                }
            }
            catch
            {
                // Giữ rawText làm summary nếu phản hồi grounded không bọc thuần JSON
            }
        }

        return new ExternalMarketReferenceResult
        {
            Found = !string.IsNullOrWhiteSpace(summary) || minP > 0 || maxP > 0 || sources.Count > 0,
            SearchQuery = searchQuery,
            ReferenceMinPrice = minP > 0 ? minP : null,
            ReferenceMaxPrice = maxP > 0 ? maxP : null,
            ReferenceMedianPrice = medP > 0 ? medP : null,
            MarketSummary = summary,
            SourceEngine = engineName,
            Sources = sources.Take(5).ToList()
        };
    }

    private async Task<ExternalMarketReferenceResult?> TrySimMarketplaceLookupAsync(
        SimExtractedFeatures features,
        string searchQuery,
        CancellationToken cancellationToken)
    {
        var patterns = BuildSimMarketplaceSearchPatterns(features);
        foreach (var pattern in patterns)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string url = $"https://simthanglong.vn/tim-sim/{pattern}.html";
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
                req.Headers.AcceptLanguage.ParseAdd("vi-VN,vi;q=0.9");

                using var resp = await _httpClient.SendAsync(req, cancellationToken);
                if (!resp.IsSuccessStatusCode)
                {
                    continue;
                }

                var html = await resp.Content.ReadAsStringAsync(cancellationToken);
                var listings = ParseSimThangLongListings(html);
                if (listings.Count == 0)
                {
                    continue;
                }

                var sortedPrices = listings.Select(x => x.Price).OrderBy(p => p).ToList();
                decimal minP = sortedPrices.First();
                decimal maxP = sortedPrices.Last();
                decimal medP = sortedPrices[sortedPrices.Count / 2];

                var topListings = listings.Take(5).ToList();
                var sources = topListings
                    .Select(l => new ExternalMarketSourceDto
                    {
                        Title = $"SIM {l.Phone} - {l.Price:N0}đ (SimThangLong)",
                        Url = $"https://simthanglong.vn/{l.Phone}"
                    })
                    .ToList();

                var sampleText = string.Join("; ", topListings.Select(l => $"{l.Phone}: {l.Price:N0} VNĐ"));
                string summary = $"Khảo sát trực tiếp {listings.Count} SIM cùng cấu trúc '{pattern}' trên SimThangLong: dao động {minP:N0} - {maxP:N0} VNĐ (trung vị {medP:N0} VNĐ). Mẫu tiêu biểu: {sampleText}.";

                return new ExternalMarketReferenceResult
                {
                    Found = true,
                    SearchQuery = $"{searchQuery} [pattern:{pattern}]",
                    ReferenceMinPrice = minP,
                    ReferenceMaxPrice = maxP,
                    ReferenceMedianPrice = medP,
                    MarketSummary = summary,
                    SourceEngine = "SIMTHANGLONG_CATALOG",
                    Sources = sources
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug("[SIM-VALUATION][3B/5 WEB-MARKET] Bỏ qua pattern '{Pattern}' trên SimThangLong: {Msg}", pattern, ex.Message);
            }
        }

        return null;
    }

    internal static IReadOnlyList<string> BuildSimMarketplaceSearchPatterns(SimExtractedFeatures features)
    {
        var patterns = new List<string>();
        string clean = features.CleanPhoneNumber;
        string prefix = !string.IsNullOrWhiteSpace(features.Prefix)
            ? features.Prefix
            : (clean.Length >= 3 ? clean.Substring(0, 3) : string.Empty);

        if (string.IsNullOrWhiteSpace(prefix) || clean.Length != 10)
        {
            return patterns;
        }

        void AddPattern(string p)
        {
            if (!string.IsNullOrWhiteSpace(p) && !patterns.Contains(p, StringComparer.OrdinalIgnoreCase))
            {
                patterns.Add(p);
            }
        }

        var catCodes = features.DetectedCategories.Select(c => c.CategoryCode).ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (catCodes.Contains("BAT_QUY"))
        {
            // Không hạ cấp Bát quý xuống Lục/Ngũ quý để tránh kéo tụt giá tham chiếu
            AddPattern($"{prefix}*{clean.Substring(2)}");
        }
        else if (catCodes.Contains("LUC_QUY"))
        {
            AddPattern($"{prefix}*{clean.Substring(clean.Length - 6)}");
        }
        else if (catCodes.Contains("NGU_QUY"))
        {
            AddPattern($"{prefix}*{clean.Substring(clean.Length - 5)}");
        }
        else if (catCodes.Contains("DAI_TAXI_86") || catCodes.Contains("DAI_TAXI_68"))
        {
            AddPattern($"{prefix}*{clean.Substring(2)}");
            AddPattern($"{prefix}*{clean.Substring(clean.Length - 6)}");
        }
        else if (catCodes.Contains("SANH_TIEN") || catCodes.Contains("SANH_LUI"))
        {
            // Giữ đúng độ dài chuỗi sảnh (tối thiểu 6 số nếu là sảnh 6-8 số) để không so nhầm với sảnh 4 số
            if (features.SelectedRhythmValue == "2.8" || features.SelectedRhythmValue == "4.6")
            {
                AddPattern($"{prefix}*{clean.Substring(clean.Length - 7)}");
                AddPattern($"{prefix}*{clean.Substring(clean.Length - 6)}");
            }
            else if (features.SelectedRhythmValue is "5.5" or "3.2.5")
            {
                AddPattern($"{prefix}*{clean.Substring(clean.Length - 5)}");
            }
            else
            {
                AddPattern($"{prefix}*{clean.Substring(clean.Length - 4)}");
            }
        }
        else if (catCodes.Contains("TU_QUY"))
        {
            AddPattern($"{prefix}*{clean.Substring(clean.Length - 4)}");
        }
        else
        {
            AddPattern($"{prefix}*{clean.Substring(clean.Length - 6)}");
            AddPattern($"{prefix}*{clean.Substring(clean.Length - 4)}");
        }

        return patterns.Take(3).ToList();
    }

    public static List<(string Phone, decimal Price)> ParseSimThangLongListings(string html)
    {
        var results = new List<(string Phone, decimal Price)>();
        if (string.IsNullOrWhiteSpace(html))
        {
            return results;
        }

        var rowRegex = new Regex(
            @"<tr[^>]*>[\s\S]*?href=""/(0\d{9})""[\s\S]*?<span[^>]*class=""text-price""[^>]*>([\d.,]+)\s*(?:₫|đ|VNĐ)?</span>[\s\S]*?</tr>",
            RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(200));

        var seenPhones = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in rowRegex.Matches(html))
        {
            string phone = m.Groups[1].Value.Trim();
            string rawPrice = m.Groups[2].Value.Replace(".", string.Empty).Replace(",", string.Empty).Trim();
            if (decimal.TryParse(rawPrice, NumberStyles.Integer, CultureInfo.InvariantCulture, out decimal price) &&
                price >= 100_000m &&
                price <= 60_000_000_000m &&
                seenPhones.Add(phone))
            {
                results.Add((phone, price));
            }
        }

        return results;
    }

    private async Task<ExternalMarketReferenceResult?> TryPublicSearchRssFallbackAsync(
        string searchQuery,
        SimExtractedFeatures features,
        CancellationToken cancellationToken)
    {
        var rssUrls = new[]
        {
            $"https://www.bing.com/search?format=rss&mkt=vi-VN&setlang=vi&q={Uri.EscapeDataString(searchQuery)}",
            $"https://news.google.com/rss/search?q={Uri.EscapeDataString($"sim số đẹp {features.CarrierName} {features.Prefix}")}&hl=vi&gl=VN&ceid=VN:vi"
        };

        foreach (var rssUrl in rssUrls)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, rssUrl);
                req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");

                using var resp = await _httpClient.SendAsync(req, cancellationToken);
                if (!resp.IsSuccessStatusCode)
                {
                    continue;
                }

                var mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
                var xmlText = await resp.Content.ReadAsStringAsync(cancellationToken);
                if (!xmlText.TrimStart().StartsWith("<", StringComparison.Ordinal) ||
                    (!mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase) && !xmlText.Contains("<rss", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var xdoc = XDocument.Parse(xmlText);
                var items = xdoc.Descendants("item").Take(10).ToList();
                if (items.Count == 0)
                {
                    continue;
                }

                var sources = new List<ExternalMarketSourceDto>();
                var snippets = new List<string>();
                var detectedPrices = new List<decimal>();

                foreach (var item in items)
                {
                    string title = item.Element("title")?.Value?.Trim() ?? string.Empty;
                    string link = item.Element("link")?.Value?.Trim() ?? string.Empty;
                    string desc = item.Element("description")?.Value?.Trim() ?? string.Empty;

                    if (!IsRelevantSimMarketSnippet(title, desc, link))
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(link) && sources.All(s => s.Url != link))
                    {
                        sources.Add(new ExternalMarketSourceDto { Title = title, Url = link });
                    }

                    string combined = $"{title} - {desc}";
                    snippets.Add(combined);
                    detectedPrices.AddRange(ExtractVietnamesePrices(combined));
                }

                if (sources.Count == 0 && snippets.Count == 0)
                {
                    continue;
                }

                decimal? minP = null;
                decimal? maxP = null;
                decimal? medP = null;
                if (detectedPrices.Count > 0)
                {
                    detectedPrices.Sort();
                    minP = detectedPrices.First();
                    maxP = detectedPrices.Last();
                    medP = detectedPrices[detectedPrices.Count / 2];
                }

                return new ExternalMarketReferenceResult
                {
                    Found = true,
                    SearchQuery = searchQuery,
                    ReferenceMinPrice = minP,
                    ReferenceMaxPrice = maxP,
                    ReferenceMedianPrice = medP,
                    MarketSummary = string.Join(" | ", snippets.Take(3)),
                    SourceEngine = "PUBLIC_SEARCH_RSS",
                    Sources = sources.Take(5).ToList()
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Thử nguồn RSS tiếp theo
            }
        }

        return null;
    }

    public static bool IsRelevantSimMarketSnippet(string title, string description, string url)
    {
        string combined = $"{title} {description} {url}".ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(combined))
        {
            return false;
        }

        string[] noiseSignals =
        {
            "giá vàng", "gia-vang", "vàng miếng", "vàng nhẫn", "sjc", "pnj", "btmc",
            "tỷ giá", "ty-gia", "vietcombank", "chứng khoán", "vn-index", "xổ số", "bất động sản",
            "facebook.com", "shopee.vn", "tiktok.com", "youtube.com", "lazada.vn", "tiki.vn",
            "muabannhadat", "nhà đất", "cho thuê"
        };
        if (noiseSignals.Any(n => combined.Contains(n, StringComparison.Ordinal)))
        {
            return false;
        }

        string[] simSignals =
        {
            "sim ", "sim.", "sim-", "simthanglong", "khosim", "chosim", "sim24h", "sim.vn",
            "số đẹp", "so-dep", "bát quý", "lục quý", "ngũ quý", "tứ quý", "tam hoa",
            "lộc phát", "thần tài", "sim phong thủy", "đầu số", "viettel", "mobifone", "vinaphone"
        };
        return simSignals.Any(s => combined.Contains(s, StringComparison.Ordinal));
    }

    public async Task<WebSearchResponseDto> SearchWebAsync(
        string query,
        int maxResults = 5,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(query))
        {
            return new WebSearchResponseDto { Query = query ?? string.Empty };
        }

        int capped = Math.Clamp(maxResults, 1, 10);
        int timeoutSec = _valuationOptions.InternetSearchTimeoutSeconds > 0 ? _valuationOptions.InternetSearchTimeoutSeconds : 12;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

        if (_valuationOptions.EnableSearXngSearch && !string.IsNullOrWhiteSpace(_valuationOptions.SearXngBaseUrl))
        {
            var searxItems = await QuerySearXngRawAsync(_valuationOptions.SearXngBaseUrl, query, capped, cts.Token);
            if (searxItems.Count > 0)
            {
                sw.Stop();
                _logger.LogInformation(
                    "[SEARXNG][WEB-SEARCH] Tìm thấy {Count} kết quả ({Elapsed}ms) cho Query='{Query}'",
                    searxItems.Count, sw.ElapsedMilliseconds, query);

                return new WebSearchResponseDto
                {
                    Found = true,
                    Query = query,
                    SourceEngine = "SEARXNG_WEB_SEARCH",
                    ExecutionTimeMs = sw.ElapsedMilliseconds,
                    Items = searxItems
                };
            }
        }

        // Dự phòng Bing RSS nếu SearXNG chưa chạy
        var rssItems = await QueryBingRssRawAsync(query, capped, cts.Token);
        sw.Stop();
        return new WebSearchResponseDto
        {
            Found = rssItems.Count > 0,
            Query = query,
            SourceEngine = rssItems.Count > 0 ? "BING_RSS_FALLBACK" : "NONE",
            ExecutionTimeMs = sw.ElapsedMilliseconds,
            Items = rssItems
        };
    }

    private async Task<ExternalMarketReferenceResult?> TrySearXngMarketSearchAsync(
        SimExtractedFeatures features,
        string searchQuery,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_valuationOptions.SearXngBaseUrl))
        {
            return null;
        }

        var items = await QuerySearXngRawAsync(_valuationOptions.SearXngBaseUrl, searchQuery, maxResults: 10, cancellationToken);
        if (items.Count == 0)
        {
            return null;
        }

        var sources = new List<ExternalMarketSourceDto>();
        var snippets = new List<string>();
        var detectedPrices = new List<decimal>();
        bool isUltraVip = features.DetectedCategories.Any(c => c.CategoryCode is "BAT_QUY" or "LUC_QUY" or "DAI_TAXI_86" or "DAI_TAXI_68");

        foreach (var item in items)
        {
            if (!IsRelevantSimMarketSnippet(item.Title, item.Content, item.Url))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(item.Url) && sources.All(s => s.Url != item.Url))
            {
                sources.Add(new ExternalMarketSourceDto { Title = item.Title, Url = item.Url });
            }

            string combined = string.IsNullOrWhiteSpace(item.Content) ? item.Title : $"{item.Title} - {item.Content}";
            snippets.Add(combined);

            // Đối với siêu VIP (Bát quý / Lục quý / Đại Taxi), chỉ trích xuất giá khi đoạn trích thực sự nói đúng phân khúc đó
            if (!isUltraVip || MatchesUltraVipSegment(combined, features))
            {
                detectedPrices.AddRange(ExtractVietnamesePrices(combined));
            }
        }

        if (sources.Count == 0 && snippets.Count == 0)
        {
            return null;
        }

        decimal? minP = null;
        decimal? maxP = null;
        decimal? medP = null;
        if (detectedPrices.Count > 0)
        {
            detectedPrices.Sort();
            minP = detectedPrices.First();
            maxP = detectedPrices.Last();
            medP = detectedPrices[detectedPrices.Count / 2];
        }

        return new ExternalMarketReferenceResult
        {
            Found = true,
            SearchQuery = searchQuery,
            ReferenceMinPrice = minP,
            ReferenceMaxPrice = maxP,
            ReferenceMedianPrice = medP,
            MarketSummary = string.Join(" | ", snippets.Take(3)),
            SourceEngine = "SEARXNG_WEB_SEARCH",
            Sources = sources.Take(5).ToList()
        };
    }

    private static bool MatchesUltraVipSegment(string text, SimExtractedFeatures features)
    {
        var lower = text.ToLowerInvariant();
        if (features.DetectedCategories.Any(c => c.CategoryCode == "BAT_QUY"))
            return lower.Contains("bát quý") || lower.Contains("bat quy");
        if (features.DetectedCategories.Any(c => c.CategoryCode == "LUC_QUY"))
            return lower.Contains("lục quý") || lower.Contains("luc quy");
        if (features.DetectedCategories.Any(c => c.CategoryCode is "DAI_TAXI_86" or "DAI_TAXI_68"))
            return lower.Contains("đại taxi") || lower.Contains("taxi");
        return true;
    }

    private async Task<List<WebSearchItemDto>> QuerySearXngRawAsync(
        string baseUrl,
        string query,
        int maxResults,
        CancellationToken cancellationToken)
    {
        try
        {
            string root = baseUrl.TrimEnd('/');
            string url = $"{root}/search?q={Uri.EscapeDataString(query)}&format=json&language=vi-VN";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var resp = await _httpClient.SendAsync(req, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("[SEARXNG] Endpoint {Url} trả về HTTP {Status}", url, (int)resp.StatusCode);
                return new List<WebSearchItemDto>();
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken);
            return ParseSearXngJsonResponse(json, maxResults);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("[SEARXNG] Không thể truy vấn {BaseUrl}: {Msg}", baseUrl, ex.Message);
            return new List<WebSearchItemDto>();
        }
    }

    public static List<WebSearchItemDto> ParseSearXngJsonResponse(string json, int maxResults = 10)
    {
        var list = new List<WebSearchItemDto>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return list;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in results.EnumerateArray())
            {
                string title = item.TryGetProperty("title", out var t) ? t.GetString()?.Trim() ?? string.Empty : string.Empty;
                string url = item.TryGetProperty("url", out var u) ? u.GetString()?.Trim() ?? string.Empty : string.Empty;
                string content = item.TryGetProperty("content", out var c) ? c.GetString()?.Trim() ?? string.Empty : string.Empty;
                string engine = item.TryGetProperty("engine", out var e) ? e.GetString()?.Trim() ?? string.Empty : string.Empty;

                if (string.IsNullOrWhiteSpace(url) || !seenUrls.Add(url))
                {
                    continue;
                }

                list.Add(new WebSearchItemDto
                {
                    Title = title,
                    Url = url,
                    Content = content,
                    Engine = engine
                });

                if (list.Count >= maxResults)
                {
                    break;
                }
            }
        }
        catch
        {
            // Bỏ qua JSON không hợp lệ
        }

        return list;
    }

    private async Task<List<WebSearchItemDto>> QueryBingRssRawAsync(
        string query,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var list = new List<WebSearchItemDto>();
        try
        {
            string rssUrl = $"https://www.bing.com/search?format=rss&mkt=vi-VN&setlang=vi&q={Uri.EscapeDataString(query)}";
            using var req = new HttpRequestMessage(HttpMethod.Get, rssUrl);
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");

            using var resp = await _httpClient.SendAsync(req, cancellationToken);
            if (!resp.IsSuccessStatusCode) return list;

            var xmlText = await resp.Content.ReadAsStringAsync(cancellationToken);
            if (!xmlText.TrimStart().StartsWith("<", StringComparison.Ordinal)) return list;

            var xdoc = XDocument.Parse(xmlText);
            foreach (var item in xdoc.Descendants("item").Take(maxResults))
            {
                string title = item.Element("title")?.Value?.Trim() ?? string.Empty;
                string link = item.Element("link")?.Value?.Trim() ?? string.Empty;
                string desc = item.Element("description")?.Value?.Trim() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(link))
                {
                    list.Add(new WebSearchItemDto { Title = title, Url = link, Content = desc, Engine = "bing_rss" });
                }
            }
        }
        catch
        {
            // Bỏ qua nếu RSS lỗi
        }

        return list;
    }

    public static List<decimal> ExtractVietnamesePrices(string text)
    {
        var prices = new List<decimal>();
        if (string.IsNullOrWhiteSpace(text)) return prices;

        foreach (Match m in Regex.Matches(text, @"(\d+(?:[.,]\d+)?)\s*(tỷ|ty|triệu|trieu|tr)\b", RegexOptions.IgnoreCase))
        {
            string rawNum = m.Groups[1].Value.Replace(',', '.');
            if (decimal.TryParse(rawNum, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal val) && val > 0)
            {
                string unit = m.Groups[2].Value.ToLowerInvariant();
                decimal mult = unit.StartsWith("t", StringComparison.Ordinal) && !unit.StartsWith("tr", StringComparison.Ordinal)
                    ? 1_000_000_000m
                    : 1_000_000m;
                decimal price = val * mult;
                if (price >= 150_000m && price <= 60_000_000_000m)
                {
                    prices.Add(price);
                }
            }
        }

        foreach (Match m in Regex.Matches(text, @"(\d{1,3}(?:[.,]\d{3}){1,3})\s*(?:vnđ|vnd|đ|₫)", RegexOptions.IgnoreCase))
        {
            string digits = m.Groups[1].Value.Replace(".", string.Empty).Replace(",", string.Empty);
            if (decimal.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out decimal price) &&
                price >= 150_000m && price <= 60_000_000_000m)
            {
                prices.Add(price);
            }
        }

        return prices;
    }

    private static string BuildMarketSearchQuery(SimExtractedFeatures features)
    {
        var nonDefault = features.DetectedCategories
            .Where(c => !string.Equals(c.CategoryCode, "SIM_THUONG", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(c.CategoryCode, "KHONG_THAT_BAT", StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .Select(c => c.CategoryName)
            .ToList();

        string tail = features.CleanPhoneNumber.Length >= 4
            ? features.CleanPhoneNumber.Substring(features.CleanPhoneNumber.Length - 4)
            : features.TailGroup;

        if (nonDefault.Count > 0)
        {
            return $"giá bán {string.Join(" ", nonDefault)} {features.CarrierName} đầu {features.Prefix} đuôi {tail} thị trường Việt Nam";
        }

        string tail2 = features.CleanPhoneNumber.Length >= 2
            ? features.CleanPhoneNumber.Substring(features.CleanPhoneNumber.Length - 2)
            : tail;
        return $"giá sim số phổ thông dễ nhớ {features.CarrierName} đầu {features.Prefix} đuôi {tail2} Việt Nam";
    }

    private static string BuildCacheKey(SimExtractedFeatures features)
    {
        var catCodes = string.Join("-", features.DetectedCategories.Select(c => c.CategoryCode).OrderBy(x => x, StringComparer.Ordinal));
        string tailSig = BuildStructuralTailSignature(features.TailGroup);
        return $"trustsim:ai:ext_mkt:v5:{features.Prefix}:{features.SelectedRhythmValue}:{catCodes}:{tailSig}";
    }

    private static string BuildStructuralTailSignature(string tail)
    {
        if (string.IsNullOrEmpty(tail)) return "NONE";
        if (tail.All(c => c == tail[0])) return $"SAME_{tail[0]}_{tail.Length}";
        return tail;
    }

    private async Task SaveToCacheAsync(string cacheKey, ExternalMarketReferenceResult result, CancellationToken ct)
    {
        if (_cacheService == null) return;
        int ttlMin = _valuationOptions.InternetMarketCacheTtlMinutes > 0 ? _valuationOptions.InternetMarketCacheTtlMinutes : 360;
        await _cacheService.SetAsync(cacheKey, result, TimeSpan.FromMinutes(ttlMin), ct);
    }

    private IReadOnlyList<string> BuildSearchCandidateModels()
    {
        var list = new List<string>();
        if (_geminiSettings.ValuationModels is { Count: > 0 })
        {
            list.AddRange(_geminiSettings.ValuationModels.Where(m => !string.IsNullOrWhiteSpace(m)));
        }
        if (!string.IsNullOrWhiteSpace(_geminiSettings.ValuationModel) && !list.Contains(_geminiSettings.ValuationModel))
        {
            list.Insert(0, _geminiSettings.ValuationModel);
        }
        if (list.Count == 0)
        {
            list.Add("gemini-3-flash-preview");
        }
        return list;
    }

    private static string ResolveNativeGeminiBaseRoot(string? configuredBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(configuredBaseUrl))
        {
            return "https://generativelanguage.googleapis.com/v1beta";
        }

        string trimmed = configuredBaseUrl.TrimEnd('/');
        if (trimmed.EndsWith("/openai", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed.Substring(0, trimmed.Length - "/openai".Length);
        }

        return trimmed;
    }

    private static string? ExtractFirstJsonObject(string text)
    {
        int start = text.IndexOf('{');
        int end = text.LastIndexOf('}');
        return (start >= 0 && end > start) ? text.Substring(start, end - start + 1) : null;
    }

    private static decimal? ReadOptionalDecimal(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out decimal d)) return d;
        if (el.ValueKind == JsonValueKind.String)
        {
            var digits = Regex.Replace(el.GetString() ?? string.Empty, @"[^\d.]", "");
            if (decimal.TryParse(digits, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal ds)) return ds;
        }
        return null;
    }

    private static string Truncate(string s, int maxLen) =>
        string.IsNullOrEmpty(s) || s.Length <= maxLen ? s : s.Substring(0, maxLen) + "...";
}
