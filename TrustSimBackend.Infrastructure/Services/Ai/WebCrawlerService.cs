using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using HtmlAgilityPack;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Helpers;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace TrustSimBackend.Infrastructure.Services.Ai;

public class WebCrawlerService : IWebCrawlerService
{
    private const long MaxDownloadedBytes = 50L * 1024 * 1024;
    private readonly HttpClient _httpClient;
    private readonly ILogger<WebCrawlerService> _logger;
    private readonly IHostEnvironment? _hostEnvironment;

    public WebCrawlerService(
        HttpClient httpClient,
        IOptions<GeminiSettings> geminiOptions,
        ILogger<WebCrawlerService> logger,
        IHostEnvironment? hostEnvironment = null)
    {
        _httpClient = httpClient;
        _logger = logger;
        _hostEnvironment = hostEnvironment;
        var timeoutSeconds = geminiOptions.Value.WebCrawlerTimeoutSeconds > 0
            ? geminiOptions.Value.WebCrawlerTimeoutSeconds
            : 45;

        _httpClient.DefaultRequestHeaders.UserAgent.Clear();
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
        _httpClient.DefaultRequestHeaders.Accept.Clear();
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/pdf"));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/plain"));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        _httpClient.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
    }

    public async Task<string> FetchAndExtractCleanTextAsync(string url, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!IsIsolatedApiTestStorageUrl(url))
            {
                await SafeUrlValidator.EnsureSafeExternalUrlAsync(url, cancellationToken);
            }

            var effectiveUrl = TransformUrlIfNeeded(url);
            if (!string.Equals(effectiveUrl, url, StringComparison.Ordinal) && !IsIsolatedApiTestStorageUrl(effectiveUrl))
            {
                await SafeUrlValidator.EnsureSafeExternalUrlAsync(effectiveUrl, cancellationToken);
            }

            _logger.LogInformation("Đang tải dữ liệu tài liệu từ URL: {Url} (Effective URL: {EffectiveUrl})", url, effectiveUrl);

            using var response = await _httpClient.GetAsync(effectiveUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            var finalHost = response.RequestMessage?.RequestUri?.Host;
            if (!string.IsNullOrWhiteSpace(finalHost) &&
                finalHost.Contains("accounts.google.com", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Tài liệu Google Docs/Drive chưa được bật quyền chia sẻ công khai (Ai có liên kết đều có thể xem).");
            }

            var contentLength = response.Content.Headers.ContentLength;
            if (contentLength.HasValue && contentLength.Value > MaxDownloadedBytes)
            {
                throw new InvalidOperationException($"Kích thước tài liệu từ URL vượt quá giới hạn cho phép ({MaxDownloadedBytes / (1024 * 1024)} MB).");
            }

            var contentType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? string.Empty;
            var encoding = ResolveEncoding(response.Content.Headers.ContentType?.CharSet);

            await using var networkStream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var ms = new MemoryStream();
            await CopyWithLimitAsync(networkStream, ms, MaxDownloadedBytes, cancellationToken);
            ms.Position = 0;

            var isPdf = contentType.Contains("pdf", StringComparison.Ordinal) ||
                        effectiveUrl.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ||
                        IsPdfStream(ms);
            ms.Position = 0;

            if (isPdf)
            {
                _logger.LogInformation("Phát hiện tài liệu định dạng PDF từ URL {Url}. Bắt đầu trích xuất bằng Native PDF Engine.", url);
                return ExtractTextFromPdfStream(ms);
            }

            var isDocx = contentType.Contains("wordprocessingml.document", StringComparison.Ordinal) ||
                         effectiveUrl.EndsWith(".docx", StringComparison.OrdinalIgnoreCase) ||
                         IsZipDocxStream(ms);
            ms.Position = 0;

            if (isDocx)
            {
                return ExtractTextFromDocxStream(ms, url);
            }

            if (contentType.Contains("text/html", StringComparison.Ordinal))
            {
                var rawHtml = await ReadStreamAsStringAsync(ms, encoding, cancellationToken);
                EnsureNotGoogleLoginPage(rawHtml);
                return ExtractTextFromHtml(rawHtml, url);
            }

            if (contentType.Contains("text/plain", StringComparison.Ordinal) ||
                effectiveUrl.Contains("format=txt", StringComparison.OrdinalIgnoreCase) ||
                effectiveUrl.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ||
                effectiveUrl.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
                effectiveUrl.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            {
                var rawTxt = await ReadStreamAsStringAsync(ms, encoding, cancellationToken);
                if (LooksLikeHtmlDocument(rawTxt))
                {
                    EnsureNotGoogleLoginPage(rawTxt);
                    return ExtractTextFromHtml(rawTxt, url);
                }

                return CleanExtractedText(rawTxt);
            }

            var fallbackHtml = await ReadStreamAsStringAsync(ms, encoding, cancellationToken);
            EnsureNotGoogleLoginPage(fallbackHtml);
            return ExtractTextFromHtml(fallbackHtml, url);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi cào nội dung từ URL {Url}: {Message}", url, ex.Message);
            throw new InvalidOperationException($"Không thể tải nội dung từ URL '{url}': {ex.Message}", ex);
        }
    }

    public async Task<string> ExtractTextFromStreamAsync(Stream stream, string fileNameOrContentType, CancellationToken cancellationToken = default)
    {
        MemoryStream? buffered = null;
        try
        {
            Stream workingStream = stream;
            if (!stream.CanSeek)
            {
                buffered = new MemoryStream();
                await stream.CopyToAsync(buffered, cancellationToken);
                workingStream = buffered;
            }

            workingStream.Position = 0;
            var isPdf = fileNameOrContentType.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ||
                        fileNameOrContentType.Contains("pdf", StringComparison.OrdinalIgnoreCase) ||
                        IsPdfStream(workingStream);
            workingStream.Position = 0;

            if (isPdf)
            {
                return ExtractTextFromPdfStream(workingStream);
            }

            var isDocx = fileNameOrContentType.EndsWith(".docx", StringComparison.OrdinalIgnoreCase) ||
                         fileNameOrContentType.Contains("wordprocessingml.document", StringComparison.OrdinalIgnoreCase);
            workingStream.Position = 0;

            if (isDocx)
            {
                return ExtractTextFromDocxStream(workingStream, fileNameOrContentType);
            }

            if (fileNameOrContentType.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                fileNameOrContentType.EndsWith(".htm", StringComparison.OrdinalIgnoreCase) ||
                fileNameOrContentType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
            {
                var html = await ReadStreamAsStringAsync(workingStream, Encoding.UTF8, cancellationToken);
                return ExtractTextFromHtml(html, "UploadedFile");
            }

            // Plain text / Markdown / CSV
            var rawText = await ReadStreamAsStringAsync(workingStream, Encoding.UTF8, cancellationToken);
            return CleanExtractedText(rawText);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi trích xuất text từ tệp '{FileName}': {Message}", fileNameOrContentType, ex.Message);
            throw new InvalidOperationException($"Không thể trích xuất văn bản từ tệp '{fileNameOrContentType}': {ex.Message}", ex);
        }
        finally
        {
            if (buffered != null)
            {
                await buffered.DisposeAsync();
            }
        }
    }

    private bool IsIsolatedApiTestStorageUrl(string url)
    {
        return _hostEnvironment?.IsEnvironment("ApiTesting") == true
            && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Host.EndsWith(".apitests.invalid", StringComparison.OrdinalIgnoreCase);
    }

    private static string TransformUrlIfNeeded(string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return rawUrl;
        var trimmed = rawUrl.Trim();

        // 1. Google Docs URL
        var docsMatch = Regex.Match(trimmed, @"docs\.google\.com/document/d/([a-zA-Z0-9_-]+)");
        if (docsMatch.Success)
        {
            var docId = docsMatch.Groups[1].Value;
            return $"https://docs.google.com/document/d/{docId}/export?format=txt";
        }

        // 2. Google Drive File URL
        var driveFileMatch = Regex.Match(trimmed, @"drive\.google\.com/file/d/([a-zA-Z0-9_-]+)");
        if (driveFileMatch.Success)
        {
            var fileId = driveFileMatch.Groups[1].Value;
            return $"https://drive.google.com/uc?export=download&id={fileId}";
        }

        // 3. Google Drive Open/UC URL
        var driveOpenMatch = Regex.Match(trimmed, @"drive\.google\.com/open\?id=([a-zA-Z0-9_-]+)");
        if (driveOpenMatch.Success)
        {
            var fileId = driveOpenMatch.Groups[1].Value;
            return $"https://drive.google.com/uc?export=download&id={fileId}";
        }

        return trimmed;
    }

    private static async Task CopyWithLimitAsync(Stream source, Stream destination, long maxBytes, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long totalRead = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            totalRead += read;
            if (totalRead > maxBytes)
            {
                throw new InvalidOperationException($"Kích thước tài liệu vượt quá giới hạn cho phép ({maxBytes / (1024 * 1024)} MB).");
            }
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private static Encoding ResolveEncoding(string? charSet)
    {
        if (string.IsNullOrWhiteSpace(charSet))
        {
            return Encoding.UTF8;
        }

        try
        {
            return Encoding.GetEncoding(charSet.Trim().Trim('"'));
        }
        catch
        {
            return Encoding.UTF8;
        }
    }

    private static async Task<string> ReadStreamAsStringAsync(Stream stream, Encoding fallbackEncoding, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, fallbackEncoding, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    private static bool IsPdfStream(Stream stream)
    {
        if (stream.Length < 4) return false;
        var buffer = new byte[4];
        var read = stream.Read(buffer, 0, 4);
        stream.Position = 0;
        return read == 4 && buffer[0] == 0x25 && buffer[1] == 0x50 && buffer[2] == 0x44 && buffer[3] == 0x46; // %PDF
    }

    private static bool IsZipDocxStream(Stream stream)
    {
        if (stream.Length < 4) return false;
        var buffer = new byte[4];
        var read = stream.Read(buffer, 0, 4);
        stream.Position = 0;
        return read == 4 && buffer[0] == 0x50 && buffer[1] == 0x4B && buffer[2] == 0x03 && buffer[3] == 0x04; // PK\x03\x04
    }

    private static bool LooksLikeHtmlDocument(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return false;
        var trimmed = content.TrimStart();
        return trimmed.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsureNotGoogleLoginPage(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return;

        var isGoogleAuth = (html.Contains("accounts.google.com", StringComparison.OrdinalIgnoreCase) &&
                            (html.Contains("ServiceLogin", StringComparison.OrdinalIgnoreCase) ||
                             html.Contains("Sign in", StringComparison.OrdinalIgnoreCase) ||
                             html.Contains("Đăng nhập", StringComparison.OrdinalIgnoreCase)))
                           || html.Contains("You need access", StringComparison.OrdinalIgnoreCase);

        if (isGoogleAuth)
        {
            throw new InvalidOperationException("Tài liệu Google Docs/Drive đang ở chế độ riêng tư hoặc yêu cầu đăng nhập. Vui lòng bật 'Bất kỳ ai có đường liên kết đều có thể xem'.");
        }
    }

    private string ExtractTextFromDocxStream(Stream stream, string sourceName)
    {
        try
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            var docEntry = archive.GetEntry("word/document.xml");
            if (docEntry == null)
            {
                throw new InvalidOperationException("Tệp .docx không hợp lệ (không tìm thấy word/document.xml).");
            }

            using var entryStream = docEntry.Open();
            var xDoc = XDocument.Load(entryStream);
            XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

            var sb = new StringBuilder();
            foreach (var paragraph in xDoc.Descendants(w + "p"))
            {
                var lineBuilder = new StringBuilder();
                foreach (var node in paragraph.Descendants())
                {
                    if (node.Name == w + "t" || node.Name == w + "delText")
                    {
                        lineBuilder.Append(node.Value);
                    }
                    else if (node.Name == w + "tab")
                    {
                        lineBuilder.Append(' ');
                    }
                    else if (node.Name == w + "br" || node.Name == w + "cr")
                    {
                        lineBuilder.AppendLine();
                    }
                }

                var paragraphText = lineBuilder.ToString().Trim();
                if (!string.IsNullOrWhiteSpace(paragraphText))
                {
                    sb.AppendLine(paragraphText);
                    sb.AppendLine();
                }
            }

            var clean = CleanExtractedText(sb.ToString());
            if (string.IsNullOrWhiteSpace(clean))
            {
                throw new InvalidOperationException("Không trích xuất được nội dung văn bản nào từ tệp .docx.");
            }

            _logger.LogInformation("Trích xuất thành công tệp DOCX '{Source}', tổng cộng {Length} ký tự.", sourceName, clean.Length);
            return clean;
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            _logger.LogError(ex, "Lỗi khi giải mã tệp DOCX '{Source}': {Message}", sourceName, ex.Message);
            throw new InvalidOperationException($"Lỗi giải mã tệp DOCX '{sourceName}': {ex.Message}", ex);
        }
    }

    private string ExtractTextFromPdfStream(Stream stream)
    {
        try
        {
            using var pdf = PdfDocument.Open(stream);
            var sb = new StringBuilder();

            int pageNumber = 1;
            foreach (var page in pdf.GetPages())
            {
                var pageText = ContentOrderTextExtractor.GetText(page);
                if (string.IsNullOrWhiteSpace(pageText))
                {
                    pageText = page.Text;
                }

                if (!string.IsNullOrWhiteSpace(pageText))
                {
                    sb.AppendLine($"--- [Trang {pageNumber}] ---");
                    sb.AppendLine(pageText.Trim());
                    sb.AppendLine();
                }
                pageNumber++;
            }

            var clean = CleanExtractedText(sb.ToString());
            _logger.LogInformation("Trích xuất thành công {Pages} trang PDF, tổng cộng {Length} ký tự.", pdf.NumberOfPages, clean.Length);
            return clean;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi giải mã PDF bằng PdfPig: {Message}", ex.Message);
            throw new InvalidOperationException($"Lỗi giải mã tài liệu PDF: {ex.Message}", ex);
        }
    }

    private string ExtractTextFromHtml(string rawHtml, string url)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(rawHtml);

        // Loại bỏ các node không chứa nội dung chính
        var nodesToRemove = doc.DocumentNode.SelectNodes("//script|//style|//nav|//header|//footer|//aside|//form|//noscript|//svg|//iframe|//head");
        if (nodesToRemove != null)
        {
            foreach (var node in nodesToRemove)
            {
                node.Remove();
            }
        }

        // Ưu tiên trích xuất từ thẻ article hoặc main nếu có
        var mainContentNode = doc.DocumentNode.SelectSingleNode("//article")
                            ?? doc.DocumentNode.SelectSingleNode("//main")
                            ?? doc.DocumentNode.SelectSingleNode("//div[contains(@class, 'content') or contains(@class, 'post') or contains(@class, 'article') or contains(@id, 'content')]")
                            ?? doc.DocumentNode.SelectSingleNode("//body")
                            ?? doc.DocumentNode;

        var sb = new StringBuilder();
        ExtractTextRecursive(mainContentNode, sb);

        var cleanText = CleanExtractedText(sb.ToString());
        _logger.LogInformation("Tải và bóc tách thành công {Length} ký tự HTML từ URL {Url}", cleanText.Length, url);
        return cleanText;
    }

    private static string CleanExtractedText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var clean = text.Replace("\0", string.Empty, StringComparison.Ordinal);
        var extracted = Regex.Replace(clean, @"[ \t]+", " ");
        extracted = Regex.Replace(extracted, @"(\r?\n\s*){3,}", "\n\n");
        return extracted.Trim();
    }

    private static void ExtractTextRecursive(HtmlNode node, StringBuilder sb)
    {
        if (node.NodeType == HtmlNodeType.Text)
        {
            var text = HtmlEntity.DeEntitize(node.InnerText).Trim();
            if (!string.IsNullOrEmpty(text))
            {
                sb.Append(text).Append(' ');
            }
            return;
        }

        var isBlock = node.Name is "p" or "div" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "li" or "tr" or "br" or "blockquote";

        if (isBlock && sb.Length > 0 && !sb.ToString().EndsWith('\n'))
        {
            sb.AppendLine();
        }

        foreach (var child in node.ChildNodes)
        {
            ExtractTextRecursive(child, sb);
        }

        if (isBlock && sb.Length > 0 && !sb.ToString().EndsWith('\n'))
        {
            sb.AppendLine();
        }
    }
}
