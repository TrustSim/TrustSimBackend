using TrustSimBackend.Domain.Base;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Domain.Entities.Sim;

/// <summary>
/// Danh mục phân loại số SIM theo đặc tính phong thủy / số học (VD: Thần tài, Tứ quý, Ngũ quý, Lục quý...).
/// Một số SIM có thể thuộc nhiều danh mục cùng lúc (quan hệ N-N thông qua <see cref="SimCategoryMapping"/>).
/// Hệ số <see cref="ValuationMultiplier"/> ảnh hưởng đến giá ước tính tổng thể của SIM.
/// </summary>
public class SimCategory : FullAuditableEntity
{

    /// <summary>Mã định danh ngắn của danh mục dùng trong hệ thống (VD: "THAN_TAI", "TU_QUY").</summary>
    public string CategoryCode { get; set; } = string.Empty;

    /// <summary>Tên hiển thị của danh mục (VD: "SIM Thần tài", "SIM Tứ quý 8888").</summary>
    public string CategoryName { get; set; } = string.Empty;

    /// <summary>Mô tả chi tiết về tiêu chí phân loại của danh mục này.</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// Hệ số nhân định giá của danh mục. Được dùng trong công thức tính giá ước tính.
    /// </summary>
    public float ValuationMultiplier { get; set; } = 1.0f;

    /// <summary>
    /// Biểu thức chính quy (.NET Regex) dùng để tự động nhận diện tổ hợp số khớp danh mục này
    /// trên từng cụm ngắt nhịp hoặc trên toàn bộ số SIM (null đối với danh mục mặc định SIM_THUONG).
    /// </summary>
    public string? PatternRegex { get; set; }

    /// <summary>
    /// Phạm vi áp dụng <see cref="PatternRegex"/> khi đánh giá các phương án tách nhịp số SIM.
    /// </summary>
    public SimCategoryMatchScope MatchScope { get; set; } = SimCategoryMatchScope.ANY_BLOCK;

    // --- Navigation Property ---
    /// <summary>Danh sách ánh xạ liên kết danh mục này với các số SIM thuộc về nó (quan hệ N-N).</summary>
    public virtual ICollection<SimCategoryMapping> SimCategoryMappings { get; set; } = new List<SimCategoryMapping>();
}