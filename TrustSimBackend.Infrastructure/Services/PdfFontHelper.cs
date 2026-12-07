using iText.IO.Font;
using iText.Kernel.Font;

namespace TrustSimBackend.Infrastructure.Services;

/// <summary>
/// Helper dùng chung giúp nạp Font TrueType tiếng Việt nhúng hoàn toàn (FORCE_EMBEDDED, IDENTITY_H)
/// và chuẩn hóa nhãn hiển thị phương thức ký số trên tài liệu PDF đa thiết bị.
/// </summary>
internal static class PdfFontHelper
{
    public static (PdfFont? Regular, PdfFont? Bold, PdfFont? Italic) ResolveVietnameseFonts()
    {
        try
        {
            var bundledFontsDir = Path.Combine(AppContext.BaseDirectory, "Resources", "Fonts");
            var windowsFontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);

            var regularCandidates = new[]
            {
                Path.Combine(bundledFontsDir, "times.ttf"),
                Path.Combine(bundledFontsDir, "DejaVuSans.ttf"),
                Path.Combine(bundledFontsDir, "Roboto-Regular.ttf"),
                Path.Combine(windowsFontsDir, "times.ttf"),
                @"C:\Windows\Fonts\times.ttf",
                Path.Combine(windowsFontsDir, "arial.ttf"),
                @"C:\Windows\Fonts\arial.ttf",
                "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
                "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf",
                "/System/Library/Fonts/Supplemental/Times New Roman.ttf",
                "/System/Library/Fonts/Supplemental/Arial.ttf"
            };

            var boldCandidates = new[]
            {
                Path.Combine(bundledFontsDir, "timesbd.ttf"),
                Path.Combine(bundledFontsDir, "DejaVuSans-Bold.ttf"),
                Path.Combine(bundledFontsDir, "Roboto-Bold.ttf"),
                Path.Combine(windowsFontsDir, "timesbd.ttf"),
                @"C:\Windows\Fonts\timesbd.ttf",
                Path.Combine(windowsFontsDir, "arialbd.ttf"),
                @"C:\Windows\Fonts\arialbd.ttf",
                "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
                "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf",
                "/System/Library/Fonts/Supplemental/Times New Roman Bold.ttf",
                "/System/Library/Fonts/Supplemental/Arial Bold.ttf"
            };

            var italicCandidates = new[]
            {
                Path.Combine(bundledFontsDir, "timesi.ttf"),
                Path.Combine(bundledFontsDir, "DejaVuSans-Oblique.ttf"),
                Path.Combine(bundledFontsDir, "Roboto-Italic.ttf"),
                Path.Combine(windowsFontsDir, "timesi.ttf"),
                @"C:\Windows\Fonts\timesi.ttf",
                Path.Combine(windowsFontsDir, "ariali.ttf"),
                @"C:\Windows\Fonts\ariali.ttf",
                "/usr/share/fonts/truetype/dejavu/DejaVuSans-Oblique.ttf",
                "/System/Library/Fonts/Supplemental/Times New Roman Italic.ttf",
                "/System/Library/Fonts/Supplemental/Arial Italic.ttf"
            };

            string? regPath = regularCandidates.FirstOrDefault(File.Exists);
            string? boldPath = boldCandidates.FirstOrDefault(File.Exists);
            string? italicPath = italicCandidates.FirstOrDefault(File.Exists);

            PdfFont? regular = regPath != null
                ? PdfFontFactory.CreateFont(regPath, PdfEncodings.IDENTITY_H, PdfFontFactory.EmbeddingStrategy.FORCE_EMBEDDED)
                : null;
            regular?.SetSubset(true);

            PdfFont? bold = boldPath != null
                ? PdfFontFactory.CreateFont(boldPath, PdfEncodings.IDENTITY_H, PdfFontFactory.EmbeddingStrategy.FORCE_EMBEDDED)
                : regular;
            bold?.SetSubset(true);

            PdfFont? italic = italicPath != null
                ? PdfFontFactory.CreateFont(italicPath, PdfEncodings.IDENTITY_H, PdfFontFactory.EmbeddingStrategy.FORCE_EMBEDDED)
                : regular;
            italic?.SetSubset(true);

            return (regular, bold, italic);
        }
        catch
        {
            return (null, null, null);
        }
    }

    public static string ResolveAuthMethodBadgeLabel(string? authMethod, bool isAutoEnforced)
    {
        if (isAutoEnforced || string.Equals(authMethod, "POWER_OF_ATTORNEY_FORCED", StringComparison.OrdinalIgnoreCase))
        {
            return "ỦY QUYỀN TRUSTSIM";
        }

        if (!string.IsNullOrWhiteSpace(authMethod))
        {
            if (authMethod.Contains("SMARTCA", StringComparison.OrdinalIgnoreCase))
            {
                return "VNPT SMARTCA";
            }

            if (authMethod.Contains("SOFTHSM", StringComparison.OrdinalIgnoreCase) ||
                authMethod.Contains("PIN", StringComparison.OrdinalIgnoreCase))
            {
                return "SOFTHSM PIN";
            }

            if (authMethod.Contains("OTP", StringComparison.OrdinalIgnoreCase))
            {
                return "XÁC THỰC OTP";
            }
        }

        return "CHỮ KÝ ĐIỆN TỬ";
    }
}
