namespace TrustSimBackend.Application.Common.Models;

/// <summary>
/// Toàn bộ tham số cấu hình cho thuật toán tách nhịp tổ hợp (Tầng 1),
/// mô hình toán học Power-Exponential (Tầng 2) và tham khảo giá thị trường Internet (Tầng 3B).
/// </summary>
public class SimValuationOptions
{
    public const string SectionName = "SimValuation";

    /// <summary>Đơn giá chuẩn cho một số SIM phổ thông cơ sở P0 (VNĐ).</summary>
    public decimal StandardBasePrice { get; set; } = 200_000m;

    /// <summary>Số mũ đa thức alpha trong công thức CategoryFactor = (1 + S)^alpha * exp(beta * S).</summary>
    public double CategoryPowerAlpha { get; set; } = 2.45;

    /// <summary>Hệ số mũ beta trong công thức CategoryFactor = (1 + S)^alpha * exp(beta * S).</summary>
    public double CategoryExponentialBeta { get; set; } = 0.19;

    /// <summary>Trọng số vị trí của cụm nằm ở đuôi số (cuối cùng).</summary>
    public float TailBlockWeight { get; set; } = 1.00f;

    /// <summary>Trọng số vị trí của các cụm nằm ở thân giữa số SIM.</summary>
    public float MiddleBlockWeight { get; set; } = 0.75f;

    /// <summary>Trọng số vị trí của cụm đầu khi cụm đầu dài >= 4 chữ số (chứa hậu tố ngoài đầu mạng).</summary>
    public float HeadBlockWeight { get; set; } = 0.55f;

    /// <summary>Trọng số đóng góp của các danh mục phạm vi FULL_NUMBER (như KHONG_THAT_BAT, PHONG_THUY).</summary>
    public float FullNumberScopeWeight { get; set; } = 0.50f;

    /// <summary>Hệ số cộng dồn suy giảm khi nhiều cụm rời cùng khớp một mã SimCategory (VD: Tứ quý kép 6666.8888).</summary>
    public float DuplicateCategoryDecay { get; set; } = 0.75f;

    /// <summary>Độ dài chuẩn tham chiếu để chuẩn hóa trọng số độ dài cụm cho dòng Sảnh tiến / Sảnh lùi.</summary>
    public float ReferenceSequenceLength { get; set; } = 4.0f;

    /// <summary>Hệ số phẩm chất khi chữ số chủ đạo của tổ hợp thuộc nhóm đại cát (8, 9).</summary>
    public float SuperAuspiciousDigitFactor { get; set; } = 1.30f;

    /// <summary>Hệ số phẩm chất khi chữ số chủ đạo của tổ hợp là số Lộc (6).</summary>
    public float AuspiciousSixDigitFactor { get; set; } = 1.15f;

    /// <summary>Hệ số phẩm chất khi chữ số chủ đạo của tổ hợp thuộc nhóm kiêng kỵ (4, 7).</summary>
    public float InauspiciousDigitFactor { get; set; } = 0.75f;

    /// <summary>Hệ số chiết khấu khi dãy số dính hạn dân gian (49, 53).</summary>
    public float AvoidNumbersPenaltyFactor { get; set; } = 0.70f;

    /// <summary>Hệ số thưởng khi kết thúc bằng đuôi vượng khí tài lộc (8, 9, 68, 86, 79, 39).</summary>
    public float LuckyEndBonusFactor { get; set; } = 1.12f;

    /// <summary>Biên độ điều chỉnh tối đa theo tổng nút (1 - 10 nút) quanh mốc trung bình 5 nút.</summary>
    public float TotalPointsMaxAdjustment { get; set; } = 0.08f;

    /// <summary>Ngưỡng timeout tối đa (ms) khi chạy mỗi biểu thức PatternRegex để chống ReDoS.</summary>
    public int RegexMatchTimeoutMs { get; set; } = 50;

    /// <summary>Bật/tắt tra cứu giá thị trường SIM bên ngoài Internet trong luồng định giá.</summary>
    public bool EnableInternetMarketSearch { get; set; } = true;

    /// <summary>Bật/tắt Google Search Grounding qua Gemini API (tắt khi dùng SearXNG để tránh lỗi 429 quota).</summary>
    public bool EnableGeminiSearchGrounding { get; set; } = false;

    /// <summary>Bật/tắt tìm kiếm web tổng quát qua instance SearXNG self-hosted.</summary>
    public bool EnableSearXngSearch { get; set; } = true;

    /// <summary>URL gốc của SearXNG nội bộ (VD: http://searxng:8080 trong Docker hoặc http://localhost:8082 ở local).</summary>
    public string? SearXngBaseUrl { get; set; } = "http://localhost:8082";

    /// <summary>Thời gian lưu cache (phút) cho kết quả tham khảo giá thị trường Internet theo cấu trúc số.</summary>
    public int InternetMarketCacheTtlMinutes { get; set; } = 360;

    /// <summary>Timeout tối đa (giây) dành riêng cho bước tra cứu giá thị trường Internet trước khi bỏ qua an toàn.</summary>
    public int InternetSearchTimeoutSeconds { get; set; } = 12;

    /// <summary>Thời gian giữ kết quả job định giá SIM nền trong Redis Cache (giờ).</summary>
    public int JobCacheTtlHours { get; set; } = 2;

    /// <summary>Thời gian giữ trạng thái job định giá trong bộ nhớ tiến trình phục vụ SSE (phút).</summary>
    public int JobInMemoryRetentionMinutes { get; set; } = 30;

    /// <summary>Timeout tối đa cho mỗi tác vụ định giá SIM chạy nền (giây).</summary>
    public int JobExecutionTimeoutSeconds { get; set; } = 120;

    /// <summary>Các bậc làm tròn giá thương mại theo ngưỡng giá trần (UpperBound -> Step).</summary>
    public List<SimPriceRoundingTier> RoundingTiers { get; set; } = new()
    {
        new() { MaxPriceExclusive = 1_000_000m, RoundStep = 10_000m },
        new() { MaxPriceExclusive = 10_000_000m, RoundStep = 50_000m },
        new() { MaxPriceExclusive = 100_000_000m, RoundStep = 500_000m },
        new() { MaxPriceExclusive = null, RoundStep = 1_000_000m }
    };
}

public class SimPriceRoundingTier
{
    /// <summary>Ngưỡng trên của bậc giá (null tương ứng mức vô cực cho bậc cuối cùng).</summary>
    public decimal? MaxPriceExclusive { get; set; }

    /// <summary>Bước làm tròn thương mại của bậc (VNĐ).</summary>
    public decimal RoundStep { get; set; } = 10_000m;
}
