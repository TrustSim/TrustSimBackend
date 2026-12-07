using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using iText.Bouncycastle.Cert;
using iText.Bouncycastle.Crypto;
using iText.Bouncycastle.X509;
using iText.Commons.Bouncycastle.Cert;
using iText.IO.Image;
using iText.Kernel.Colors;
using iText.Kernel.Font;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Pdf.Canvas.Parser.Listener;
using iText.Kernel.Pdf.Extgstate;
using iText.Layout;
using iText.Layout.Element;
using iText.Layout.Properties;
using iText.Signatures;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Org.BouncyCastle.Pkcs;
using TrustSimBackend.Application.Common.Interfaces;
using LayoutCanvas = iText.Layout.Canvas;
using PdfRectangle = iText.Kernel.Geom.Rectangle;

namespace TrustSimBackend.Infrastructure.Services;

/// <summary>
/// Dịch vụ ký số PAdES niêm phong hợp đồng số sử dụng iText7, nạp chứng thư X.509
/// và tích hợp dấu thời gian RFC 3161 TSA (với cơ chế Circuit Breaker 3s & Fallback).
/// </summary>
public class PdfSigningService : IPdfSigningService
{
    private readonly ILogger<PdfSigningService> _logger;
    private readonly IConfiguration _configuration;

    public PdfSigningService(ILogger<PdfSigningService> logger, IConfiguration configuration)
    {
        _logger = logger;
        _configuration = configuration;
    }

    public async Task<PadesSignResult> SignPdfPadesAsync(
        byte[] sourcePdfBytes,
        string signatureReason,
        string signatureLocation,
        IReadOnlyList<SignatureStampBoxDto> stampBoxes,
        CancellationToken cancellationToken = default)
    {
        // 1. Lấy đường dẫn file chứng thư .pfx
        var rawPfxPath = _configuration["DigitalSignature:CertPath"] ?? "keys/trustsim_platform.pfx";
        var pfxPath = ResolveCertPath(rawPfxPath);
        var pfxPassword = _configuration["DigitalSignature:CertPassword"] ?? "TrustSim2026@Pass";

        // Tự động sinh chứng thư nếu chưa tồn tại (Hỗ trợ chạy ngay trong môi trường Dev/Test)
        EnsureCertificateExists(pfxPath, pfxPassword);

        // 2. Nạp chứng thư và Private Key qua BouncyCastle PKCS12 Store
        var pkcs12Store = new Pkcs12StoreBuilder().Build();
        await using (var certStream = File.OpenRead(pfxPath))
        {
            pkcs12Store.Load(certStream, pfxPassword.ToCharArray());
        }

        string alias = null!;
        foreach (string al in pkcs12Store.Aliases)
        {
            if (pkcs12Store.IsKeyEntry(al))
            {
                alias = al;
                break;
            }
        }

        var privateKey = pkcs12Store.GetKey(alias).Key;
        var certChain = pkcs12Store.GetCertificateChain(alias);
        var bcChain = new IX509Certificate[certChain.Length];
        for (int i = 0; i < certChain.Length; i++)
        {
            bcChain[i] = new X509CertificateBC(certChain[i].Certificate);
        }
        var ipk = new PrivateKeyBC(privateKey);

        // 3. Gọi dịch vụ Timestamp Authority (TSA) với Circuit Breaker 3 giây
        ITSAClient? tsaClient = null;
        var tsaUrl = _configuration["DigitalSignature:TsaUrl"] ?? "https://freetsa.org/tsr";
        string? usedTsaAuthority = null;
        DateTime? tsaTime = null;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            var pingUri = new Uri(tsaUrl);
            var response = await httpClient.GetAsync(pingUri.GetLeftPart(UriPartial.Authority), cts.Token);

            tsaClient = new TSAClientBouncyCastle(tsaUrl);
            usedTsaAuthority = pingUri.Host;
            tsaTime = DateTime.UtcNow;
            _logger.LogInformation("[PdfSigner] ✅ Kết nối máy chủ TSA '{Host}' thành công.", usedTsaAuthority);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[PdfSigner] ⚠️ Không thể kết nối máy chủ TSA ({Msg}). Fallback sang Local Server Time.", ex.Message);
            tsaClient = null;
            usedTsaAuthority = "LOCAL_SERVER_TIME_FALLBACK";
            tsaTime = DateTime.UtcNow;
        }

        // 4. Chèn chữ ký vẽ tay của Bên Bán & Bên Mua lên trang cuối (nếu có) trước khi niêm phong PAdES
        var pdfBytesToSign = StampHandwrittenSignatures(sourcePdfBytes, stampBoxes);

        // 5. Ký số PAdES Detached Signature (CADES) với cơ chế tự động Fallback nếu TSA lỗi
        IExternalSignature pks = new PrivateKeySignature(ipk, DigestAlgorithms.SHA256);
        byte[] signedBytes;

        try
        {
            using var readerStream = new MemoryStream(pdfBytesToSign);
            using var outputStream = new MemoryStream();
            var reader = new PdfReader(readerStream);
            var signer = new PdfSigner(reader, outputStream, new StampingProperties().UseAppendMode());

            signer.SetReason(signatureReason);
            signer.SetLocation(signatureLocation);

            signer.SignDetached(pks, bcChain, null, null, tsaClient, 0, PdfSigner.CryptoStandard.CADES);
            signedBytes = outputStream.ToArray();
        }
        catch (Exception ex) when (tsaClient != null)
        {
            _logger.LogWarning(ex, "[PdfSigner] ⚠️ Ký số PAdES kèm máy chủ TSA thất bại ({Msg}). Tự động fallback ký không TSA (Local Server Time).", ex.Message);
            tsaTime = DateTime.UtcNow;
            usedTsaAuthority = "LOCAL_SERVER_TIME_FALLBACK";

            using var readerStream = new MemoryStream(pdfBytesToSign);
            using var outputStream = new MemoryStream();
            var reader = new PdfReader(readerStream);
            var signer = new PdfSigner(reader, outputStream, new StampingProperties().UseAppendMode());

            signer.SetReason(signatureReason);
            signer.SetLocation(signatureLocation);

            signer.SignDetached(pks, bcChain, null, null, null, 0, PdfSigner.CryptoStandard.CADES);
            signedBytes = outputStream.ToArray();
        }

        var sha256Hex = Convert.ToHexString(SHA256.HashData(signedBytes)).ToLower();
        var certSerial = certChain[0].Certificate.SerialNumber.ToString(16);

        return new PadesSignResult(
            signedBytes,
            sha256Hex,
            certSerial,
            DateTime.UtcNow,
            tsaTime,
            usedTsaAuthority);
    }

    private byte[] StampHandwrittenSignatures(byte[] sourcePdfBytes, IReadOnlyList<SignatureStampBoxDto> stampBoxes)
    {
        if (stampBoxes == null || stampBoxes.Count == 0)
        {
            return sourcePdfBytes;
        }

        try
        {
            using var inputStream = new MemoryStream(sourcePdfBytes);
            using var outputStream = new MemoryStream();
            using var pdfDoc = new PdfDocument(new PdfReader(inputStream), new PdfWriter(outputStream));

            var partyVisualsAlreadyEmbedded = string.Equals(
                pdfDoc.GetDocumentInfo().GetMoreInfo("TrustSimVisualSignaturesEmbedded"),
                "true",
                StringComparison.OrdinalIgnoreCase);

            var lastPage = pdfDoc.GetLastPage();
            var pageSize = lastPage.GetPageSize();
            var canvas = new PdfCanvas(lastPage);
            var (regularFont, boldFont, _) = PdfFontHelper.ResolveVietnameseFonts();

            // Định vị chính xác vị trí ô chữ ký dựa theo toàn bộ tiêu đề cột dưới cùng trên trang cuối (tránh nhầm Phần I ở đầu trang)
            var sellerAnchor = FindBottomMostTextRect(lastPage, @"BÊN\s+(CHUYỂN\s+QUYỀN|BÁN)(\s*\([^)]+\))?");
            var buyerAnchor = FindBottomMostTextRect(lastPage, @"BÊN\s+(NHẬN\s+QUYỀN|MUA)(\s*\([^)]+\))?");
            var platformAnchor = FindBottomMostTextRect(lastPage, @"SÀN\s+TRUSTSIM(\s*\([^)]+\))?");

            const float margin = 36f;
            var usableWidth = pageSize.GetWidth() - margin * 2;
            var colWidth = usableWidth * 0.33f;
            var drawWidth = Math.Min(154f, colWidth - 14f);
            const float boxHeight = 48f;
            const float defaultBoxY = 64f;

            if (!partyVisualsAlreadyEmbedded)
            {
                foreach (var box in stampBoxes)
                {
                    float boxX;
                    float boxY;
                    if (box.SignerRole.Contains("BÁN", StringComparison.OrdinalIgnoreCase) ||
                        box.SignerRole.Contains("SELLER", StringComparison.OrdinalIgnoreCase))
                    {
                        boxX = ResolveCenteredColumnBoxX(sellerAnchor, margin + (colWidth - drawWidth) / 2f, margin, pageSize.GetWidth(), drawWidth);
                        boxY = sellerAnchor != null ? Math.Max(34f, sellerAnchor.GetY() - 78f) : defaultBoxY;
                    }
                    else if (box.SignerRole.Contains("MUA", StringComparison.OrdinalIgnoreCase) ||
                             box.SignerRole.Contains("BUYER", StringComparison.OrdinalIgnoreCase))
                    {
                        boxX = ResolveCenteredColumnBoxX(buyerAnchor, margin + colWidth + (colWidth - drawWidth) / 2f, margin, pageSize.GetWidth(), drawWidth);
                        boxY = buyerAnchor != null ? Math.Max(34f, buyerAnchor.GetY() - 78f) : defaultBoxY;
                    }
                    else
                    {
                        continue;
                    }

                    StampPartySignatureBox(pdfDoc, canvas, box, boxX, boxY, drawWidth, boxHeight, regularFont, boldFont);
                }
            }

            if (platformAnchor != null)
            {
                var platformX = ResolveCenteredColumnBoxX(platformAnchor, margin + colWidth * 2 + (colWidth - drawWidth) / 2f, margin, pageSize.GetWidth(), drawWidth);
                var platformY = Math.Max(34f, platformAnchor.GetY() - 78f);
                StampPlatformSealBox(pdfDoc, canvas, platformX, platformY, drawWidth, boxHeight, regularFont, boldFont);
            }

            pdfDoc.Close();
            return outputStream.ToArray();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[PdfSigner] Không thể chèn chữ ký lên PDF, tiếp tục niêm phong PAdES trên PDF gốc.");
            return sourcePdfBytes;
        }
    }

    private static float ResolveCenteredColumnBoxX(
        PdfRectangle? anchor,
        float fallbackX,
        float margin,
        float pageWidth,
        float drawWidth)
    {
        if (anchor == null)
        {
            return fallbackX;
        }

        var anchorCenterX = anchor.GetX() + anchor.GetWidth() / 2f;
        return Math.Clamp(anchorCenterX - drawWidth / 2f, margin, pageWidth - margin - drawWidth);
    }

    private static void StampPartySignatureBox(
        PdfDocument pdfDoc,
        PdfCanvas canvas,
        SignatureStampBoxDto box,
        float boxX,
        float boxY,
        float drawWidth,
        float boxHeight,
        PdfFont? regularFont,
        PdfFont? boldFont)
    {
        var borderColor = box.IsAutoEnforced ? new DeviceRgb(220, 38, 38) : new DeviceRgb(147, 197, 253);
        var titleColor = box.IsAutoEnforced ? new DeviceRgb(185, 28, 28) : new DeviceRgb(30, 64, 175);

        DrawSealFrame(canvas, boxX, boxY, drawWidth, boxHeight, borderColor);

        var hasStrokes = !string.IsNullOrWhiteSpace(box.HandwrittenStrokesJson);
        var hasImage = !string.IsNullOrWhiteSpace(box.HandwrittenSignatureImageBase64);
        var methodLabel = PdfFontHelper.ResolveAuthMethodBadgeLabel(box.AuthMethod, box.IsAutoEnforced);
        var signedAtLocal = box.SignedAt.AddHours(7);

        if (hasStrokes)
        {
            DrawVectorStrokes(canvas, box.HandwrittenStrokesJson!, boxX + 2f, boxY + 16f, drawWidth - 4f, boxHeight - 18f);
            DrawEmbeddedBadgeText(
                pdfDoc,
                canvas,
                new PdfRectangle(boxX + 2f, boxY + 2f, drawWidth - 4f, 14f),
                boldFont,
                regularFont,
                titleColor,
                $"ĐÃ KÝ ({methodLabel}) • {signedAtLocal:dd/MM/yyyy HH:mm}",
                null,
                null);
            return;
        }

        if (hasImage)
        {
            TryDrawRasterImage(canvas, box.HandwrittenSignatureImageBase64!, boxX + 2f, boxY + 16f, drawWidth - 4f, boxHeight - 18f);
            DrawEmbeddedBadgeText(
                pdfDoc,
                canvas,
                new PdfRectangle(boxX + 2f, boxY + 2f, drawWidth - 4f, 14f),
                boldFont,
                regularFont,
                titleColor,
                $"ĐÃ KÝ ({methodLabel}) • {signedAtLocal:dd/MM/yyyy HH:mm}",
                null,
                null);
            return;
        }

        DrawEmbeddedBadgeText(
            pdfDoc,
            canvas,
            new PdfRectangle(boxX + 4f, boxY + 2f, drawWidth - 8f, boxHeight - 4f),
            boldFont,
            regularFont,
            titleColor,
            $"ĐÃ KÝ SỐ ({methodLabel})",
            box.FullName,
            $"{signedAtLocal:dd/MM/yyyy HH:mm} (UTC+7)");
    }

    private static void StampPlatformSealBox(
        PdfDocument pdfDoc,
        PdfCanvas canvas,
        float boxX,
        float boxY,
        float drawWidth,
        float boxHeight,
        PdfFont? regularFont,
        PdfFont? boldFont)
    {
        DrawSealFrame(canvas, boxX, boxY, drawWidth, boxHeight, new DeviceRgb(59, 130, 246));
        DrawEmbeddedBadgeText(
            pdfDoc,
            canvas,
            new PdfRectangle(boxX + 4f, boxY + 2f, drawWidth - 8f, boxHeight - 4f),
            boldFont,
            regularFont,
            new DeviceRgb(30, 58, 138),
            "NIÊM PHONG PAdES X.509",
            "TRUSTSIM PLATFORM",
            $"{DateTime.UtcNow.AddHours(7):dd/MM/yyyy HH:mm} (UTC+7)");
    }

    private static void DrawSealFrame(PdfCanvas canvas, float boxX, float boxY, float drawWidth, float boxHeight, Color borderColor)
    {
        canvas.SaveState();
        canvas.SetFillColor(new DeviceRgb(248, 250, 252));
        canvas.SetStrokeColor(borderColor);
        canvas.SetLineWidth(0.8f);
        canvas.Rectangle(boxX, boxY, drawWidth, boxHeight);
        canvas.FillStroke();
        canvas.RestoreState();
    }

    private static void DrawEmbeddedBadgeText(
        PdfDocument pdfDoc,
        PdfCanvas canvas,
        PdfRectangle rect,
        PdfFont? boldFont,
        PdfFont? regularFont,
        Color titleColor,
        string headline,
        string? signerLine,
        string? timestampLine)
    {
        var primaryFont = boldFont ?? regularFont;
        var secondaryFont = regularFont ?? boldFont;
        if (primaryFont == null || secondaryFont == null)
        {
            return;
        }

        using var layoutCanvas = new LayoutCanvas(canvas, rect);

        if (string.IsNullOrWhiteSpace(signerLine) && string.IsNullOrWhiteSpace(timestampLine))
        {
            layoutCanvas.Add(new Paragraph(headline)
                .SetFont(primaryFont)
                .SetFontSize(6.2f)
                .SetFontColor(titleColor)
                .SetTextAlignment(TextAlignment.CENTER)
                .SetMargin(0));
            return;
        }

        layoutCanvas.Add(new Paragraph(headline)
            .SetFont(primaryFont)
            .SetFontSize(6.8f)
            .SetFontColor(titleColor)
            .SetTextAlignment(TextAlignment.CENTER)
            .SetMarginTop(3f)
            .SetMarginBottom(1f));

        if (!string.IsNullOrWhiteSpace(signerLine))
        {
            layoutCanvas.Add(new Paragraph(signerLine)
                .SetFont(primaryFont)
                .SetFontSize(7.4f)
                .SetFontColor(new DeviceRgb(15, 23, 42))
                .SetTextAlignment(TextAlignment.CENTER)
                .SetMargin(0));
        }

        if (!string.IsNullOrWhiteSpace(timestampLine))
        {
            layoutCanvas.Add(new Paragraph(timestampLine)
                .SetFont(secondaryFont)
                .SetFontSize(6.4f)
                .SetFontColor(new DeviceRgb(71, 85, 105))
                .SetTextAlignment(TextAlignment.CENTER)
                .SetMarginTop(1f)
                .SetMarginBottom(0));
        }
    }

    private static PdfRectangle? FindBottomMostTextRect(PdfPage page, string pattern)
    {
        try
        {
            var strategy = new RegexBasedLocationExtractionStrategy(pattern);
            var processor = new PdfCanvasProcessor(strategy);
            processor.ProcessPageContent(page);
            var locations = strategy.GetResultantLocations();
            return locations?
                .Select(l => l.GetRectangle())
                .Where(r => r != null)
                .OrderBy(r => r.GetY())
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static void DrawVectorStrokes(PdfCanvas canvas, string strokesJson, float boxX, float boxY, float boxWidth, float boxHeight)
    {
        List<List<SignaturePointDto>>? strokes;
        try
        {
            strokes = JsonSerializer.Deserialize<List<List<SignaturePointDto>>>(
                strokesJson,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch
        {
            return;
        }

        if (strokes == null || strokes.Count == 0) return;

        var allPts = strokes.SelectMany(s => s).ToList();
        if (allPts.Count == 0) return;

        var minX = allPts.Min(p => p.X);
        var maxX = allPts.Max(p => p.X);
        var minY = allPts.Min(p => p.Y);
        var maxY = allPts.Max(p => p.Y);

        var spanX = Math.Max(maxX - minX, 1e-4);
        var spanY = Math.Max(maxY - minY, 1e-4);
        var pad = 4f;
        var scale = Math.Min((boxWidth - pad * 2) / (float)spanX, (boxHeight - pad * 2) / (float)spanY);
        var offsetX = boxX + (boxWidth - (float)spanX * scale) / 2f;
        var offsetY = boxY + (boxHeight - (float)spanY * scale) / 2f;

        canvas.SaveState();
        canvas.SetStrokeColor(new DeviceRgb(30, 58, 138));
        canvas.SetLineWidth(1.4f);
        canvas.SetLineCapStyle(PdfCanvasConstants.LineCapStyle.ROUND);
        canvas.SetLineJoinStyle(PdfCanvasConstants.LineJoinStyle.ROUND);

        foreach (var stroke in strokes)
        {
            if (stroke.Count == 0) continue;

            float MapX(double x) => offsetX + (float)(x - minX) * scale;
            // Tọa độ màn hình Y tăng từ trên xuống, tọa độ PDF Y tăng từ dưới lên -> đảo trục Y
            float MapY(double y) => offsetY + (float)(maxY - y) * scale;

            canvas.MoveTo(MapX(stroke[0].X), MapY(stroke[0].Y));
            if (stroke.Count == 1)
            {
                canvas.LineTo(MapX(stroke[0].X) + 0.5f, MapY(stroke[0].Y));
            }
            else
            {
                for (var i = 1; i < stroke.Count; i++)
                {
                    canvas.LineTo(MapX(stroke[i].X), MapY(stroke[i].Y));
                }
            }
            canvas.Stroke();
        }

        canvas.RestoreState();
    }

    private static void TryDrawRasterImage(PdfCanvas canvas, string dataUriOrBase64, float boxX, float boxY, float boxWidth, float boxHeight)
    {
        if (dataUriOrBase64.Contains("image/svg+xml", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var base64Part = dataUriOrBase64.Contains(',')
                ? dataUriOrBase64[(dataUriOrBase64.IndexOf(',') + 1)..]
                : dataUriOrBase64;
            var imgBytes = Convert.FromBase64String(base64Part);
            var imgData = ImageDataFactory.Create(imgBytes);
            canvas.AddImageFittedIntoRectangle(imgData, new PdfRectangle(boxX, boxY, boxWidth, boxHeight), false);
        }
        catch
        {
            // Bỏ qua nếu ảnh không hợp lệ
        }
    }

    private static readonly Regex BoundRawHashRegex = new(
        @"(?:SHA-256\s+tài\s+liệu\s+gốc|SmartCA\s+Raw\s+SHA-256)\s*:\s*([0-9a-fA-F]{64})",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public Task<PadesVerificationResult> VerifyPdfPadesAsync(
        byte[] pdfBytes,
        string? expectedCertificateSerial = null,
        string? expectedRawDocumentHash = null,
        CancellationToken cancellationToken = default)
    {
        if (pdfBytes == null || pdfBytes.Length == 0)
        {
            return Task.FromResult(new PadesVerificationResult(
                IsValid: false,
                CertificateSerial: null,
                SignatureReason: null,
                SignatureCount: 0,
                ErrorMessage: "Dữ liệu tệp PDF rỗng, không thể xác minh chữ ký số PAdES."));
        }

        try
        {
            using var ms = new MemoryStream(pdfBytes, writable: false);
            using var reader = new PdfReader(ms);
            using var pdfDoc = new PdfDocument(reader);
            var signatureUtil = new SignatureUtil(pdfDoc);
            var signatureNames = signatureUtil.GetSignatureNames();

            if (signatureNames == null || signatureNames.Count == 0)
            {
                return Task.FromResult(new PadesVerificationResult(
                    IsValid: false,
                    CertificateSerial: null,
                    SignatureReason: null,
                    SignatureCount: 0,
                    ErrorMessage: "Tệp PDF không chứa chữ ký số PAdES nào."));
            }

            string? lastSerial = null;
            string? lastReason = null;
            var coversWholeDocument = false;

            foreach (var name in signatureNames)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var pkcs7 = signatureUtil.ReadSignatureData(name);
                if (pkcs7 == null)
                {
                    return Task.FromResult(new PadesVerificationResult(
                        IsValid: false,
                        CertificateSerial: null,
                        SignatureReason: null,
                        SignatureCount: signatureNames.Count,
                        ErrorMessage: $"Không thể đọc dữ liệu chữ ký PAdES '{name}'."));
                }

                if (!pkcs7.VerifySignatureIntegrityAndAuthenticity())
                {
                    return Task.FromResult(new PadesVerificationResult(
                        IsValid: false,
                        CertificateSerial: null,
                        SignatureReason: pkcs7.GetReason(),
                        SignatureCount: signatureNames.Count,
                        ErrorMessage: $"Chữ ký số PAdES '{name}' không hợp lệ hoặc tệp PDF đã bị chỉnh sửa sau khi niêm phong."));
                }

                if (signatureUtil.SignatureCoversWholeDocument(name))
                {
                    coversWholeDocument = true;
                }

                var signingCert = pkcs7.GetSigningCertificate();
                if (signingCert != null)
                {
                    lastSerial = signingCert.GetSerialNumber().ToString(16);
                }

                lastReason = pkcs7.GetReason();
            }

            var boundRawHash = ExtractBoundRawDocumentHash(lastReason);

            if (!coversWholeDocument)
            {
                return Task.FromResult(new PadesVerificationResult(
                    IsValid: false,
                    CertificateSerial: lastSerial,
                    SignatureReason: lastReason,
                    SignatureCount: signatureNames.Count,
                    ErrorMessage: "Chữ ký số PAdES không bao phủ toàn bộ tài liệu PDF (có thay đổi chưa được ký sau dấu niêm phong).",
                    BoundRawDocumentHash: boundRawHash));
            }

            if (!string.IsNullOrWhiteSpace(expectedCertificateSerial))
            {
                var normalizedExpected = expectedCertificateSerial.Trim().TrimStart('0').ToLowerInvariant();
                var normalizedActual = (lastSerial ?? string.Empty).Trim().TrimStart('0').ToLowerInvariant();
                if (!string.Equals(normalizedExpected, normalizedActual, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new PadesVerificationResult(
                        IsValid: false,
                        CertificateSerial: lastSerial,
                        SignatureReason: lastReason,
                        SignatureCount: signatureNames.Count,
                        ErrorMessage: $"Serial chứng thư PAdES trên PDF ({lastSerial}) không khớp hồ sơ niêm phong ({expectedCertificateSerial}).",
                        BoundRawDocumentHash: boundRawHash));
                }
            }

            if (!string.IsNullOrWhiteSpace(expectedRawDocumentHash))
            {
                var normalizedExpectedRawHash = expectedRawDocumentHash.Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(boundRawHash))
                {
                    return Task.FromResult(new PadesVerificationResult(
                        IsValid: false,
                        CertificateSerial: lastSerial,
                        SignatureReason: lastReason,
                        SignatureCount: signatureNames.Count,
                        ErrorMessage: "Dấu niêm phong PAdES trên PDF không chứa mã băm ràng buộc tới tài liệu gốc đã ký VNPT SmartCA.",
                        BoundRawDocumentHash: null));
                }

                if (!string.Equals(boundRawHash, normalizedExpectedRawHash, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new PadesVerificationResult(
                        IsValid: false,
                        CertificateSerial: lastSerial,
                        SignatureReason: lastReason,
                        SignatureCount: signatureNames.Count,
                        ErrorMessage: $"Mã băm tài liệu gốc ràng buộc trong dấu niêm phong PAdES ({boundRawHash}) không khớp mã băm đã ký VNPT SmartCA ({normalizedExpectedRawHash}).",
                        BoundRawDocumentHash: boundRawHash));
                }

                if (!VerifyImmediatePreSealRevisionMatchesHash(pdfBytes, pdfDoc, reader, normalizedExpectedRawHash))
                {
                    return Task.FromResult(new PadesVerificationResult(
                        IsValid: false,
                        CertificateSerial: lastSerial,
                        SignatureReason: lastReason,
                        SignatureCount: signatureNames.Count,
                        ErrorMessage: "Nội dung byte của phiên bản PDF ngay trước lần niêm phong PAdES cuối cùng không khớp mã băm SHA-256 đã ký VNPT SmartCA (tệp PDF được niêm phong không phải là bản PDF hai bên đã ký).",
                        BoundRawDocumentHash: boundRawHash));
                }
            }

            return Task.FromResult(new PadesVerificationResult(
                IsValid: true,
                CertificateSerial: lastSerial,
                SignatureReason: lastReason,
                SignatureCount: signatureNames.Count,
                ErrorMessage: null,
                BoundRawDocumentHash: boundRawHash));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[PdfSigner] Xác minh chữ ký số PAdES trên PDF thất bại.");
            return Task.FromResult(new PadesVerificationResult(
                IsValid: false,
                CertificateSerial: null,
                SignatureReason: null,
                SignatureCount: 0,
                ErrorMessage: $"Lỗi xác minh cấu trúc/chữ ký PDF PAdES: {ex.Message}"));
        }
    }

    private static readonly byte[] PdfEofMarker = "%%EOF"u8.ToArray();
    private static readonly byte[] PdfStartXrefMarker = "startxref"u8.ToArray();

    /// <summary>
    /// Xác định ranh giới CHÍNH XÁC của phiên bản PDF NGAY TRƯỚC lần niêm phong PAdES cuối cùng dựa trên cấu trúc PDF:
    /// đọc /Prev trong trailer của bản cập nhật cuối cùng (trỏ tới bảng/stream xref của phiên bản ngay trước đó),
    /// xác nhận mốc startxref và %%EOF đầu tiên thuộc đúng phiên bản đó (nằm trước lastXref), rồi băm SHA-256 đúng lát cắt [0..end].
    /// Tuyệt đối không quét các phiên bản cũ hơn nằm trước /Prev, nên nếu A → cập nhật incremental thành B → niêm phong B,
    /// chỉ hash(B) được đối chiếu và hash(A) sẽ bị từ chối.
    /// </summary>
    private static bool VerifyImmediatePreSealRevisionMatchesHash(
        byte[] signedPdfBytes,
        PdfDocument pdfDoc,
        PdfReader reader,
        string expectedRawHashHex)
    {
        var lastXref = reader.GetLastXref();
        var prevNumber = pdfDoc.GetTrailer()?.GetAsNumber(PdfName.Prev);
        if (prevNumber == null)
        {
            return false;
        }

        var prevXrefOffset = prevNumber.LongValue();
        if (prevXrefOffset <= 0 || lastXref <= prevXrefOffset || lastXref > signedPdfBytes.Length)
        {
            return false;
        }

        var span = signedPdfBytes.AsSpan();
        var immediateRevRegion = span.Slice((int)prevXrefOffset, (int)(lastXref - prevXrefOffset));

        // Xác nhận tồn tại từ khóa startxref trong phần trailer của đúng phiên bản ngay trước đó
        var startXrefRelIdx = immediateRevRegion.IndexOf(PdfStartXrefMarker);
        if (startXrefRelIdx < 0)
        {
            return false;
        }

        var afterStartXref = immediateRevRegion.Slice(startXrefRelIdx + PdfStartXrefMarker.Length);
        var eofRelIdx = afterStartXref.IndexOf(PdfEofMarker);
        if (eofRelIdx < 0)
        {
            return false;
        }

        // Đây là ranh giới %%EOF duy nhất của phiên bản ngay trước bước niêm phong PAdES cuối cùng
        var immediatePreSealEofEnd = (int)prevXrefOffset + startXrefRelIdx + PdfStartXrefMarker.Length + eofRelIdx + PdfEofMarker.Length;

        // Cho phép đúng ký tự kết thúc dòng chuẩn PDF ngay sau %%EOF: không EOL, \n, \r, hoặc \r\n
        var candidateLengths = new List<int>(4) { immediatePreSealEofEnd };
        if (immediatePreSealEofEnd < lastXref &&
            (span[immediatePreSealEofEnd] == (byte)'\n' || span[immediatePreSealEofEnd] == (byte)'\r'))
        {
            candidateLengths.Add(immediatePreSealEofEnd + 1);
            if (span[immediatePreSealEofEnd] == (byte)'\r' &&
                immediatePreSealEofEnd + 1 < lastXref &&
                span[immediatePreSealEofEnd + 1] == (byte)'\n')
            {
                candidateLengths.Add(immediatePreSealEofEnd + 2);
            }
        }

        foreach (var len in candidateLengths)
        {
            if (len >= signedPdfBytes.Length)
            {
                continue;
            }

            var candidateHash = Convert.ToHexString(SHA256.HashData(span.Slice(0, len))).ToLowerInvariant();
            if (string.Equals(candidateHash, expectedRawHashHex, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ExtractBoundRawDocumentHash(string? signatureReason)
    {
        if (string.IsNullOrWhiteSpace(signatureReason))
        {
            return null;
        }

        var match = BoundRawHashRegex.Match(signatureReason);
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    /// <summary>
    /// Kiểm tra và tự động sinh chứng thư X.509 RSA 2048-bit nếu file .pfx chưa tồn tại trên ổ đĩa.
    /// </summary>
    private static string ResolveCertPath(string configuredPath)
    {
        if (Path.IsPathRooted(configuredPath) && File.Exists(configuredPath))
        {
            return configuredPath;
        }

        var candidateBases = new[]
        {
            Directory.GetCurrentDirectory(),
            AppContext.BaseDirectory,
            Path.Combine(Directory.GetCurrentDirectory(), ".."),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..")
        };

        foreach (var b in candidateBases)
        {
            try
            {
                var candidate = Path.GetFullPath(Path.Combine(b, configuredPath));
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch { }
        }

        return Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), configuredPath));
    }

    private void EnsureCertificateExists(string pfxPath, string pfxPassword)
    {
        if (File.Exists(pfxPath)) return;

        try
        {
            var dir = Path.GetDirectoryName(pfxPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            _logger.LogInformation("[PdfSigner] 🔨 Chưa tìm thấy chứng thư tại '{Path}'. Đang tự động sinh chứng thư X.509 mới...", pfxPath);

            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest(
                "CN=TrustSim Platform Authority, O=TrustSim Inc, C=VN",
                rsa,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);

            req.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation, 
                critical: true));

            var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
            var pfxBytes = cert.Export(X509ContentType.Pfx, pfxPassword);

            File.WriteAllBytes(pfxPath, pfxBytes);
            _logger.LogInformation("[PdfSigner] ✅ Đã tự động tạo và lưu trữ chứng thư số tại '{Path}'.", pfxPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[PdfSigner] ❌ Lỗi khi tự động sinh chứng thư số: {Msg}", ex.Message);
            throw;
        }
    }
}
