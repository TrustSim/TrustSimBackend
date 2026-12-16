using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Moq;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Users.Commands;
using TrustSimBackend.Application.Features.Users.DTOs;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Infrastructure.Services;
using Xunit;

namespace TrustSimBackend.Tests.UnitTests.Users;

public class UserPinAndSignatureManagementTests
{
    private readonly Mock<IUnitOfWork> _uow = new();
    private readonly Mock<IUserAccountRepository> _userRepo = new();
    private readonly Mock<IUserMobileSigningService> _mobileSigning = new();
    private readonly HandwrittenSignatureMatcher _matcher = new();
    private readonly UserPinService _pinService;

    public UserPinAndSignatureManagementTests()
    {
        _uow.Setup(u => u.Users).Returns(_userRepo.Object);
        _pinService = new UserPinService(_uow.Object, Options.Create(new SecurityPolicySettings()));
    }

    [Fact]
    public async Task PIN_01_SetupPin_ShouldHashPinAndNeverStorePlaintext()
    {
        var user = new UserAccount { Id = Guid.NewGuid(), Email = "a@test.com" };
        _userRepo.Setup(r => r.GetByIdAsync(user.Id, It.IsAny<CancellationToken>())).ReturnsAsync(user);

        var handler = new UserPinCommandHandlers(_uow.Object, _pinService);
        var result = await handler.Handle(new SetupPinCommand(user.Id, "123456"), CancellationToken.None);

        result.HasPin.Should().BeTrue();
        user.TransactionPinHash.Should().NotBeNullOrWhiteSpace();
        user.TransactionPinHash.Should().NotContain("123456");
        _pinService.VerifyPinHash("123456", user.TransactionPinHash!).Should().BeTrue();
    }

    [Fact]
    public async Task PIN_04_VerifyPin_ShouldLockAfterFiveFailedAttempts()
    {
        var user = new UserAccount
        {
            Id = Guid.NewGuid(),
            TransactionPinHash = _pinService.HashPin("123456")
        };
        _userRepo.Setup(r => r.GetByIdAsync(user.Id, It.IsAny<CancellationToken>())).ReturnsAsync(user);

        var handler = new UserPinCommandHandlers(_uow.Object, _pinService);

        for (var i = 0; i < 5; i++)
        {
            await Assert.ThrowsAsync<BadRequestException>(() =>
                handler.Handle(new VerifyPinCommand(user.Id, "000000"), CancellationToken.None));
        }

        user.PinFailedAttempts.Should().Be(5);
        user.PinLockedUntil.Should().NotBeNull();
        user.PinLockedUntil.Should().BeAfter(DateTime.UtcNow);

        // Lần thứ 6 dù nhập đúng PIN vẫn bị chặn do đang khóa
        await Assert.ThrowsAsync<BadRequestException>(() =>
            handler.Handle(new VerifyPinCommand(user.Id, "123456"), CancellationToken.None));
    }

    [Fact]
    public async Task SIG_01_03_CreateAndActivate_ShouldKeepOnlyOneActiveSignatureAtATime()
    {
        var user = new UserAccount
        {
            Id = Guid.NewGuid(),
            TransactionPinHash = _pinService.HashPin("123456")
        };

        var profiles = new List<UserSecurityProfile>();
        _userRepo.Setup(r => r.GetByIdAsync(user.Id, It.IsAny<CancellationToken>())).ReturnsAsync(user);
        _userRepo.Setup(r => r.GetSecurityProfilesByUserIdAsync(user.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => profiles);
        _userRepo.Setup(r => r.AddSecurityProfileAsync(It.IsAny<UserSecurityProfile>(), It.IsAny<CancellationToken>()))
            .Callback<UserSecurityProfile, CancellationToken>((p, _) =>
            {
                profiles.Add(p);
                user.UserSecurityProfiles.Add(p);
            })
            .Returns(Task.CompletedTask);

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pubPem = ecdsa.ExportSubjectPublicKeyInfoPem();
        _mobileSigning.Setup(s => s.CreateKeyPairAsync(user.Id, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid uid, Guid pid, CancellationToken _) => ($"trustsim:user:{uid:N}:{pid:N}", pubPem));

        var handler = new UserSignatureCommandHandlers(_uow.Object, _pinService, _mobileSigning.Object, _matcher);

        IReadOnlyList<IReadOnlyList<SignaturePointDto>> sampleStrokes =
        [
            new List<SignaturePointDto> { new(10, 10), new(50, 10), new(50, 50) }
        ];

        // Tạo chữ ký 1 (không cần CCCD/SĐT) -> tự động Active
        var sig1 = await handler.Handle(new CreateUserSignatureCommand(
            user.Id, "Chữ ký 1", "123456", true, true, null, sampleStrokes), CancellationToken.None);
        sig1.IsActive.Should().BeTrue();

        // Tạo chữ ký 2 không kích hoạt ngay
        var sig2 = await handler.Handle(new CreateUserSignatureCommand(
            user.Id, "Chữ ký 2", "123456", false, true, null, sampleStrokes), CancellationToken.None);
        sig2.IsActive.Should().BeFalse();

        // Kích hoạt chữ ký 2 -> chữ ký 1 phải tự tắt Active
        var activated = await handler.Handle(
            new ActivateUserSignatureCommand(user.Id, sig2.Id, "123456"), CancellationToken.None);

        activated.IsActive.Should().BeTrue();
        profiles.Count(p => p.IsActive).Should().Be(1);
        profiles.First(p => p.Id == sig1.Id).IsActive.Should().BeFalse();
        profiles.First(p => p.Id == sig2.Id).IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task SIG_07_DeleteUsedSignature_ShouldSoftRevokeInsteadOfHardDelete()
    {
        var userId = Guid.NewGuid();
        var profile = new UserSecurityProfile
        {
            Id = Guid.NewGuid(),
            UserAccountId = userId,
            SignatureName = "Chữ ký đã dùng",
            IsActive = true,
            PublicKey = "PEM_USED",
            UserSecurityProfileStatus = UserSecurityProfileStatus.ACTIVE
        };
        var user = new UserAccount
        {
            Id = userId,
            TransactionPinHash = _pinService.HashPin("123456"),
            UserSecurityProfiles = new List<UserSecurityProfile> { profile }
        };

        _userRepo.Setup(r => r.GetByIdAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync(user);
        _userRepo.Setup(r => r.GetSecurityProfileByIdAsync(profile.Id, It.IsAny<CancellationToken>())).ReturnsAsync(profile);
        _userRepo.Setup(r => r.HasUserSignedAnyContractWithProfileAsync(userId, "PEM_USED", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var handler = new UserSignatureCommandHandlers(_uow.Object, _pinService, _mobileSigning.Object, _matcher);
        var result = await handler.Handle(new DeleteUserSignatureCommand(userId, profile.Id, "123456"), CancellationToken.None);

        result.Should().BeTrue();
        profile.IsActive.Should().BeFalse();
        profile.UserSecurityProfileStatus.Should().Be(UserSecurityProfileStatus.REVOKED);
        _userRepo.Verify(r => r.RemoveSecurityProfile(It.IsAny<UserSecurityProfile>()), Times.Never);
    }
}
