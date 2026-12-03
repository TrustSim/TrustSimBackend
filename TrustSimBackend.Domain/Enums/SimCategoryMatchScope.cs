namespace TrustSimBackend.Domain.Enums;

/// <summary>
/// Phạm vi áp dụng biểu thức chính quy (<c>PatternRegex</c>) của <see cref="Entities.Sim.SimCategory"/>
/// khi đánh giá các phương án tách nhịp số SIM.
/// </summary>
public enum SimCategoryMatchScope
{
    /// <summary>Khớp trọn trên bất kỳ cụm con nào được tách ra bởi nhịp (VD: xxxx, yyyy, zz).</summary>
    ANY_BLOCK = 0,

    /// <summary>Chỉ khớp trọn trên cụm cuối cùng (đuôi số) của nhịp (VD: SIM_NAM_SINH, đuôi lẻ chứa 68/79).</summary>
    TAIL_BLOCK = 1,

    /// <summary>Khớp trên chuỗi số đã định dạng dấu chấm theo nhịp (VD: 09.86.86.86.86 cho Đại Taxi).</summary>
    FORMATTED_CADENCE = 2,

    /// <summary>Khớp trên toàn bộ chuỗi 10 chữ số gốc không phụ thuộc nhịp (VD: KHONG_THAT_BAT).</summary>
    FULL_NUMBER = 3,

    /// <summary>Danh mục mặc định (VD: SIM_THUONG) chỉ gán khi không khớp bất kỳ danh mục nào khác.</summary>
    FALLBACK_DEFAULT = 4
}
