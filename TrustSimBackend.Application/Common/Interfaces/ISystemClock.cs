namespace TrustSimBackend.Application.Common.Interfaces;

/// <summary>
/// Đồng hồ hệ thống UTC dùng chung cho tính toán SLA, kiểm tra quá hạn và kiểm thử deterministic.
/// </summary>
public interface ISystemClock
{
    DateTime UtcNow { get; }
}
