using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Infrastructure.Services;

/// <summary>
/// Kiểm tra người dùng đã thiết lập Mã PIN và có ít nhất 1 Chữ ký số đang kích hoạt trước khi tham gia/tổ chức đấu giá SIM.
/// </summary>
public sealed class UserSigningEligibilityService : IUserSigningEligibilityService
{
    private readonly IUnitOfWork _unitOfWork;

    public UserSigningEligibilityService(IUnitOfWork unitOfWork)
    {
        _unitOfWork = unitOfWork;
    }

    public async Task EnsureCanParticipateInAuctionAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await _unitOfWork.Users.GetByIdAsync(userId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy thông tin tài khoản người dùng.");

        var hasPin = !string.IsNullOrWhiteSpace(user.TransactionPinHash);
        var hasActiveSignature = user.UserSecurityProfiles.Any(
            p => p.IsActive && p.UserSecurityProfileStatus == UserSecurityProfileStatus.ACTIVE);

        if (!hasPin && !hasActiveSignature)
        {
            throw new BadRequestException(
                "Bạn bắt buộc phải thiết lập Mã PIN 6 số và kích hoạt ít nhất 1 Chữ ký số trước khi tham gia hoặc tổ chức đấu giá SIM. [MISSING_PIN_AND_SIGNATURE]");
        }

        if (!hasPin)
        {
            throw new BadRequestException(
                "Bạn bắt buộc phải thiết lập Mã PIN 6 số trước khi tham gia hoặc tổ chức đấu giá SIM. [MISSING_PIN]");
        }

        if (!hasActiveSignature)
        {
            throw new BadRequestException(
                "Bạn bắt buộc phải tạo và kích hoạt ít nhất 1 Chữ ký số trước khi tham gia hoặc tổ chức đấu giá SIM. [MISSING_ACTIVE_SIGNATURE]");
        }
    }
}
