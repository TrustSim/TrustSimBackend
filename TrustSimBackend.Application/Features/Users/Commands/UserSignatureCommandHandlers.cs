using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Users.DTOs;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Users.Commands;

public sealed class UserSignatureCommandHandlers :
    IRequestHandler<GetMySignaturesQuery, IReadOnlyList<UserDigitalSignatureDto>>,
    IRequestHandler<GetMySigningEligibilityQuery, SigningEligibilityDto>,
    IRequestHandler<CreateUserSignatureCommand, UserDigitalSignatureDto>,
    IRequestHandler<UpdateUserSignatureCommand, UserDigitalSignatureDto>,
    IRequestHandler<ActivateUserSignatureCommand, UserDigitalSignatureDto>,
    IRequestHandler<DeleteUserSignatureCommand, bool>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IUserPinService _pinService;
    private readonly IUserMobileSigningService _mobileSigningService;
    private readonly IHandwrittenSignatureMatcher _signatureMatcher;

    public UserSignatureCommandHandlers(
        IUnitOfWork unitOfWork,
        IUserPinService pinService,
        IUserMobileSigningService mobileSigningService,
        IHandwrittenSignatureMatcher signatureMatcher)
    {
        _unitOfWork = unitOfWork;
        _pinService = pinService;
        _mobileSigningService = mobileSigningService;
        _signatureMatcher = signatureMatcher;
    }

    public async Task<IReadOnlyList<UserDigitalSignatureDto>> Handle(
        GetMySignaturesQuery request,
        CancellationToken cancellationToken)
    {
        var profiles = await _unitOfWork.Users.GetSecurityProfilesByUserIdAsync(request.UserId, cancellationToken);
        return profiles
            .Where(p => p.UserSecurityProfileStatus == UserSecurityProfileStatus.ACTIVE)
            .Select(MapDto)
            .ToList();
    }

    public async Task<SigningEligibilityDto> Handle(
        GetMySigningEligibilityQuery request,
        CancellationToken cancellationToken)
    {
        var user = await _unitOfWork.Users.GetByIdAsync(request.UserId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy tài khoản người dùng.");

        var hasPin = !string.IsNullOrWhiteSpace(user.TransactionPinHash);
        var activeSig = user.UserSecurityProfiles.FirstOrDefault(
            p => p.IsActive && p.UserSecurityProfileStatus == UserSecurityProfileStatus.ACTIVE);

        return new SigningEligibilityDto(
            HasPin: hasPin,
            HasActiveSignature: activeSig != null,
            CanParticipateInAuction: hasPin && activeSig != null,
            ActiveSignatureId: activeSig?.Id,
            ActiveSignatureName: activeSig?.SignatureName,
            RequireHandwrittenMatch: activeSig?.RequireHandwrittenMatch ?? false);
    }

    public async Task<UserDigitalSignatureDto> Handle(
        CreateUserSignatureCommand request,
        CancellationToken cancellationToken)
    {
        var user = await _unitOfWork.Users.GetByIdAsync(request.UserId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy tài khoản người dùng.");

        await _pinService.VerifyAndEnforcePinAsync(user, request.Pin, cancellationToken);

        var name = string.IsNullOrWhiteSpace(request.SignatureName)
            ? $"Chữ ký #{user.UserSecurityProfiles.Count(p => p.UserSecurityProfileStatus == UserSecurityProfileStatus.ACTIVE) + 1}"
            : request.SignatureName.Trim();

        string? serializedStrokes = null;
        if (request.BaselineStrokes is { Count: > 0 })
        {
            serializedStrokes = _signatureMatcher.SerializeStrokes(request.BaselineStrokes);
        }

        if (string.IsNullOrWhiteSpace(serializedStrokes))
        {
            throw new BadRequestException("Bắt buộc phải vẽ chữ ký tay mẫu ban đầu khi tạo chữ ký số.");
        }

        var profileId = Guid.NewGuid();
        var (keyLabel, publicKeyPem) = await _mobileSigningService.CreateKeyPairAsync(user.Id, profileId, cancellationToken);

        var existingActive = user.UserSecurityProfiles
            .Where(p => p.IsActive && p.UserSecurityProfileStatus == UserSecurityProfileStatus.ACTIVE)
            .ToList();

        var shouldActivate = request.ActivateImmediately || existingActive.Count == 0;

        await _unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            if (shouldActivate && existingActive.Count > 0)
            {
                foreach (var old in existingActive)
                {
                    old.IsActive = false;
                }
                // Flush deactivation first so PostgreSQL partial unique index is never violated by EF Core statement ordering
                await _unitOfWork.SaveChangesAsync(cancellationToken);
            }

            var profile = new UserSecurityProfile
            {
                Id = profileId,
                UserAccountId = user.Id,
                SignatureName = name,
                IsActive = shouldActivate,
                HsmKeyLabel = keyLabel,
                KeyAlgorithm = "ECDSA-secp256r1",
                PublicKey = publicKeyPem,
                EncryptedPrivateKey = string.Empty,
                KeyHash = string.Empty,
                RequireHandwrittenMatch = true,
                BaselineSignatureImageBase64 = request.BaselineSignatureImageBase64,
                BaselineSignatureStrokesJson = serializedStrokes,
                KeyGeneratedAt = DateTime.UtcNow,
                UserSecurityProfileStatus = UserSecurityProfileStatus.ACTIVE
            };

            await _unitOfWork.Users.AddSecurityProfileAsync(profile, cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            await _unitOfWork.CommitTransactionAsync(cancellationToken);

            return MapDto(profile);
        }
        catch
        {
            await _unitOfWork.RollbackTransactionAsync(cancellationToken);
            throw;
        }
    }

    public async Task<UserDigitalSignatureDto> Handle(
        UpdateUserSignatureCommand request,
        CancellationToken cancellationToken)
    {
        var user = await _unitOfWork.Users.GetByIdAsync(request.UserId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy tài khoản người dùng.");

        await _pinService.VerifyAndEnforcePinAsync(user, request.Pin, cancellationToken);

        var profile = await _unitOfWork.Users.GetSecurityProfileByIdAsync(request.SignatureId, cancellationToken);
        if (profile == null || profile.UserAccountId != user.Id || profile.UserSecurityProfileStatus != UserSecurityProfileStatus.ACTIVE)
        {
            throw new NotFoundException("Không tìm thấy chữ ký số cần cập nhật.");
        }

        if (!string.IsNullOrWhiteSpace(request.SignatureName))
        {
            profile.SignatureName = request.SignatureName.Trim();
        }

        if (request.BaselineStrokes is { Count: > 0 })
        {
            profile.BaselineSignatureStrokesJson = _signatureMatcher.SerializeStrokes(request.BaselineStrokes);
        }

        if (!string.IsNullOrWhiteSpace(request.BaselineSignatureImageBase64))
        {
            profile.BaselineSignatureImageBase64 = request.BaselineSignatureImageBase64;
        }

        if (request.RequireHandwrittenMatch && string.IsNullOrWhiteSpace(profile.BaselineSignatureStrokesJson))
        {
            throw new BadRequestException("Khi bật đối chiếu chữ ký vẽ tay, bạn cần vẽ chữ ký mẫu.");
        }

        profile.RequireHandwrittenMatch = request.RequireHandwrittenMatch;

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return MapDto(profile);
    }

    public async Task<UserDigitalSignatureDto> Handle(
        ActivateUserSignatureCommand request,
        CancellationToken cancellationToken)
    {
        var user = await _unitOfWork.Users.GetByIdAsync(request.UserId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy tài khoản người dùng.");

        await _pinService.VerifyAndEnforcePinAsync(user, request.Pin, cancellationToken);

        var profiles = await _unitOfWork.Users.GetSecurityProfilesByUserIdAsync(user.Id, cancellationToken);
        var target = profiles.FirstOrDefault(p => p.Id == request.SignatureId && p.UserSecurityProfileStatus == UserSecurityProfileStatus.ACTIVE)
            ?? throw new NotFoundException("Không tìm thấy chữ ký số cần kích hoạt.");

        await _unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            var activeOthers = profiles.Where(p => p.IsActive && p.Id != target.Id).ToList();
            if (activeOthers.Count > 0)
            {
                foreach (var p in activeOthers)
                {
                    p.IsActive = false;
                }
                // Flush deactivation first so PostgreSQL partial unique index is never violated by EF Core statement ordering
                await _unitOfWork.SaveChangesAsync(cancellationToken);
            }

            target.IsActive = true;
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            await _unitOfWork.CommitTransactionAsync(cancellationToken);

            return MapDto(target);
        }
        catch
        {
            await _unitOfWork.RollbackTransactionAsync(cancellationToken);
            throw;
        }
    }

    public async Task<bool> Handle(
        DeleteUserSignatureCommand request,
        CancellationToken cancellationToken)
    {
        var user = await _unitOfWork.Users.GetByIdAsync(request.UserId, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy tài khoản người dùng.");

        await _pinService.VerifyAndEnforcePinAsync(user, request.Pin, cancellationToken);

        var profile = await _unitOfWork.Users.GetSecurityProfileByIdAsync(request.SignatureId, cancellationToken);
        if (profile == null || profile.UserAccountId != user.Id || profile.UserSecurityProfileStatus != UserSecurityProfileStatus.ACTIVE)
        {
            throw new NotFoundException("Không tìm thấy chữ ký số cần xóa.");
        }

        var hasSignedContract = await _unitOfWork.Users.HasUserSignedAnyContractWithProfileAsync(
            user.Id,
            profile.PublicKey,
            cancellationToken);

        if (hasSignedContract)
        {
            // Xóa mềm để bảo toàn PublicKey phục vụ kiểm toán hợp đồng cũ
            profile.IsActive = false;
            profile.UserSecurityProfileStatus = UserSecurityProfileStatus.REVOKED;
        }
        else
        {
            _unitOfWork.Users.RemoveSecurityProfile(profile);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return true;
    }

    private static UserDigitalSignatureDto MapDto(UserSecurityProfile p) => new(
        Id: p.Id,
        SignatureName: p.SignatureName,
        IsActive: p.IsActive,
        Status: p.UserSecurityProfileStatus.ToString(),
        HsmKeyLabel: p.HsmKeyLabel,
        KeyAlgorithm: p.KeyAlgorithm,
        PublicKey: p.PublicKey,
        RequireHandwrittenMatch: p.RequireHandwrittenMatch,
        HasBaselineSignature: !string.IsNullOrWhiteSpace(p.BaselineSignatureStrokesJson),
        BaselineSignatureImageBase64: p.BaselineSignatureImageBase64,
        CreatedAt: p.KeyGeneratedAt);
}
