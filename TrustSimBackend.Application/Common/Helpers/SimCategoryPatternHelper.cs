using System.Text.RegularExpressions;

namespace TrustSimBackend.Application.Common.Helpers;

/// <summary>
/// Tiện ích kiểm tra biểu thức chính quy (<c>PatternRegex</c>) an toàn chống ReDoS
/// và quản lý phiên bản cache danh mục SIM trên bộ nhớ.
/// </summary>
public static class SimCategoryPatternHelper
{
    private static long _catalogCacheVersion = 1;

    /// <summary>Phiên bản cache hiện tại của danh mục SIM (tự động tăng khi Admin thêm/sửa/xóa/import).</summary>
    public static long CatalogCacheVersion => Interlocked.Read(ref _catalogCacheVersion);

    /// <summary>Làm mới phiên bản cache danh mục SIM.</summary>
    public static void InvalidateCatalogCache() => Interlocked.Increment(ref _catalogCacheVersion);

    /// <summary>
    /// Kiểm tra tính hợp lệ của cú pháp .NET Regex với ngưỡng timeout an toàn 50ms.
    /// Chuỗi rỗng hoặc null được xem là hợp lệ (dùng cho danh mục mặc định SIM_THUONG).
    /// </summary>
    public static bool IsValidRegex(string? pattern)
    {
        return TryValidateRegex(pattern, out _);
    }

    public static bool TryValidateRegex(string? pattern, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return true;
        }

        try
        {
            var regex = new Regex(pattern.Trim(), RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
            _ = regex.IsMatch("0988888888");
            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            errorMessage = "Biểu thức PatternRegex quá phức tạp (vượt ngưỡng an toàn 50ms chống ReDoS).";
            return false;
        }
        catch (ArgumentException ex)
        {
            errorMessage = $"Biểu thức PatternRegex không hợp lệ: {ex.Message}";
            return false;
        }
    }
}
