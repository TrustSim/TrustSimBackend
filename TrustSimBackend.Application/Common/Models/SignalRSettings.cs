namespace TrustSimBackend.Application.Common.Models;

/// <summary>
/// Cấu hình kết nối WebSocket SignalR Hub.
/// </summary>
public class SignalRSettings
{
    public const string SectionName = "SignalR";

    public int KeepAliveSeconds { get; set; } = 15;
}
