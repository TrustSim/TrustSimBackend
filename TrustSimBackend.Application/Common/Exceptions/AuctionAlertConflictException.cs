namespace TrustSimBackend.Application.Common.Exceptions;

public sealed class AuctionAlertConflictException() : Exception("Nhu cầu đã thay đổi. Vui lòng tải lại trước khi sửa hoặc xóa.");
