namespace TrustSimBackend.Application.Common.Exceptions;

/// <summary>
/// Ngoại lệ khi dịch vụ bên ngoài phục vụ eKYC (AWS Rekognition) tạm thời gián đoạn hoặc quá thời gian phản hồi.
/// Tách biệt rõ ràng với lỗi độ tương đồng khuôn mặt thấp hoặc ảnh không hợp lệ.
/// </summary>
public class KycServiceUnavailableException : Exception
{
    public KycServiceUnavailableException(string message) : base(message) { }
}
