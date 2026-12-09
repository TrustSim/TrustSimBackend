using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Moq;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Identity.Commands;
using TrustSimBackend.Application.Features.Identity.DTOs.Requests;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Tests.Common;
using TrustSimBackend.Infrastructure.Persistence;
using Xunit;

namespace TrustSimBackend.Tests.UnitTests.Users;

public class EkycReviewTests
{
    private readonly Mock<IUnitOfWork> _uow = new();
    private readonly Mock<IUserAccountRepository> _users = new();
    private readonly Mock<IIdentityVerificationRepository> _verifications = new();
    private readonly Mock<IPkiKeyService> _pki = new();
    private readonly UserAccount _user;
    private readonly IdentityVerification _verification;
    private readonly EkycReviewedData _data = new("Nguyễn Văn An", "012345678901", "1995-03-25", "12 Nguyễn Huệ, TP Hồ Chí Minh");
    public EkycReviewTests()
    {
        _user = new UserAccount { Id = Guid.NewGuid(), UserName = "applicant", Email = "applicant@example.test", UserProfile = new UserProfile { Id = Guid.NewGuid(), FullName = "Tên cũ", IdentityNumber = "", Address = "Địa chỉ cũ" } };
        _user.UserProfile.UserAccountId = _user.Id;
        _verification = new IdentityVerification { Id = Guid.NewGuid(), UserProfileId = _user.UserProfile.Id, UserProfile = _user.UserProfile, FaceSimilarityScore = 99.9f, OcrRawData = "{\"extractedInfo\":{\"fullName\":\"OCR gốc\"}}", ReviewExpiresAt = DateTime.UtcNow.AddMinutes(30) };
        _uow.Setup(x => x.Users).Returns(_users.Object);
        _uow.Setup(x => x.IdentityVerifications).Returns(_verifications.Object);
        _users.Setup(x => x.GetByIdAsync(_user.Id, It.IsAny<CancellationToken>())).ReturnsAsync(_user);
        _verifications.Setup(x => x.GetByIdAsync(_verification.Id, It.IsAny<CancellationToken>())).ReturnsAsync(_verification);
        _verifications.Setup(x => x.GetLatestByUserIdAsync(_user.Id, It.IsAny<CancellationToken>())).ReturnsAsync(_verification);
    }
    private ConfirmEkycCommand Command() => new(_verification.Id, _user.Id, _data, _verification.ReviewVersion, true);
    private Task Confirm(ConfirmEkycCommand? command = null) =>
        new ConfirmEkycCommandHandler(_uow.Object, Options.Create(new AwsRekognitionSettings()))
            .Handle(command ?? Command(), default);
    private Task Review(VerificationStatus status = VerificationStatus.VERIFIED) => new ReviewKycCommandHandler(_uow.Object).Handle(new(status, "Giấy tờ cần chụp lại", _verification.Id, Guid.NewGuid(), _verification.ReviewVersion, true), default);

    [Fact]
    public async Task Confirm_HighFaceScoreWithIncompleteOcr_SealsAssertionsWithoutPublishingIdentity()
    {
        var raw = _verification.OcrRawData;
        await Confirm();
        _user.UserProfile!.FullName.Should().Be("Tên cũ");
        _user.UserProfile.IdentityNumber.Should().BeEmpty();
        _user.UserProfile.Address.Should().Be("Địa chỉ cũ");
        _user.UserProfile.VerificationStatus.Should().Be(VerificationStatus.PENDING_VERIFICATION);
        EkycReviewedData.Read(_verification.ReviewedDataJson).Should().Be(_data);
        _verification.OcrRawData.Should().Be(raw);
        _verification.UserConfirmedAt.Should().NotBeNull();
        _user.UserSecurityProfile.Should().BeNull();
    }

    [Theory]
    [InlineData(85f, false, VerificationStatus.PENDING_VERIFICATION)]
    [InlineData(85.1f, false, VerificationStatus.VERIFIED)]
    [InlineData(99f, true, VerificationStatus.PENDING_VERIFICATION)]
    public async Task Confirm_AutoApprovesOnlyStrictlyAboveThresholdWithMatchingOcr(
        float score, bool editIdentity, VerificationStatus expectedStatus)
    {
        _verification.FaceSimilarityScore = score;
        _verification.OcrRawData = JsonSerializer.Serialize(new
        {
            extractedInfo = new
            {
                fullName = _data.FullName,
                identityNumber = _data.IdentityNumber,
                dateOfBirth = "25/03/1995",
                placeOfResidence = _data.Address
            }
        });
        var data = editIdentity ? _data with { IdentityNumber = "012345678902" } : _data;

        await Confirm(Command() with { ReviewedData = data });

        _verification.VerificationStatus.Should().Be(expectedStatus);
        _user.UserProfile!.VerificationStatus.Should().Be(expectedStatus);
        _verification.VerifiedByUserId.Should().BeNull();
        if (expectedStatus == VerificationStatus.VERIFIED)
        {
            _verification.VerifiedAt.Should().NotBeNull();
            _user.UserProfile.IdentityNumber.Should().Be(_data.IdentityNumber);
        }
        else
        {
            _verification.VerifiedAt.Should().BeNull();
            _user.UserProfile.IdentityNumber.Should().BeEmpty();
        }
    }
    [Fact]
    public async Task Confirm_CannotUseAnotherUsersDraft()
    {
        _verification.UserProfileId = Guid.NewGuid();
        await Assert.ThrowsAsync<NotFoundException>(() => Confirm());
        _uow.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }
    [Fact]
    public async Task Confirm_RequiresExplicitConsent()
        => await Assert.ThrowsAsync<BadRequestException>(() => Confirm(Command() with { Accepted = false }));
    [Fact]
    public async Task Confirm_RejectsExpiredDraft()
    {
        _verification.ReviewExpiresAt = DateTime.UtcNow.AddSeconds(-1);
        await Assert.ThrowsAsync<BadRequestException>(() => Confirm());
    }
    [Fact]
    public async Task Confirm_RejectsStaleVersion()
        => await Assert.ThrowsAsync<BadRequestException>(() => Confirm(Command() with { ExpectedVersion = Guid.NewGuid() }));
    [Fact]
    public async Task Confirm_RejectsSupersededDraft()
    {
        _verifications.Setup(x => x.GetLatestByUserIdAsync(_user.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new IdentityVerification());
        await Assert.ThrowsAsync<BadRequestException>(() => Confirm());
    }
    [Fact]
    public async Task Confirm_RetrySamePayloadIsIdempotent_ChangedPayloadIsRejected()
    {
        var command = Command();
        await Confirm(command); await Confirm(command);
        _uow.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
        await Assert.ThrowsAsync<BadRequestException>(() => Confirm(command with { ReviewedData = _data with { FullName = "Người khác" } }));
    }
    [Theory]
    [InlineData("", "012345678901", "1995-03-25", "Địa chỉ")]
    [InlineData("Nguyễn Văn An", "123", "1995-03-25", "Địa chỉ")]
    [InlineData("Nguyễn Văn An", "012345678901", "1995-02-30", "Địa chỉ")]
    [InlineData("Nguyễn Văn An", "012345678901", "2995-01-01", "Địa chỉ")]
    [InlineData("Nguyễn Văn An", "012345678901", "1995-03-25", "")]
    public async Task Confirm_ValidatesAssertionsOnServer(string name, string number, string dob, string address)
        => await Assert.ThrowsAsync<BadRequestException>(() => Confirm(Command() with { ReviewedData = new(name, number, dob, address) }));
    [Fact]
    public async Task Reviewer_CannotApproveBeforeApplicantSubmits()
        => await Assert.ThrowsAsync<BadRequestException>(() => Review());
    [Fact]
    public async Task Reviewer_ApprovesCorrectedSnapshot_NotRawOcr_AndDoesNotIssueSmartCaCredentials()
    {
        await Confirm(); await Review();
        _user.UserProfile!.FullName.Should().Be(_data.FullName);
        _user.UserProfile.IdentityNumber.Should().Be(_data.IdentityNumber);
        _user.UserProfile.VerificationStatus.Should().Be(VerificationStatus.VERIFIED);
        _verification.OcrRawData.Should().Contain("OCR gốc");
        _pki.Verify(x => x.GenerateKeyPair(It.IsAny<string?>()), Times.Never);
    }
    [Fact]
    public async Task Reviewer_RejectionDoesNotPublishUnverifiedIdentity()
    {
        await Confirm(); await Review(VerificationStatus.REJECTED);
        _user.UserProfile!.FullName.Should().Be("Tên cũ");
        _user.UserProfile.IdentityNumber.Should().BeEmpty();
    }
    [Fact]
    public async Task Reviewer_ChecksDuplicateIdentityAgainAtApproval()
    {
        await Confirm();
        _users.Setup(x => x.ExistsByIdentityNumberAsync(_data.IdentityNumber, _user.Id, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await Assert.ThrowsAsync<BadRequestException>(() => Review());
        _user.UserProfile!.IdentityNumber.Should().BeEmpty();
    }
    [Fact]
    public async Task ProfileEndpoint_CannotBypassVerifiedIdentity()
    {
        _user.UserProfile!.VerificationStatus = VerificationStatus.VERIFIED;
        var command = new UpdateProfileCommand("Tên giả", null, _user.UserProfile.Address, "012345678901", "0912345678", _user.Id);
        await Assert.ThrowsAsync<BadRequestException>(() => new UpdateProfileCommandHandler(_uow.Object).Handle(command, default));
        _uow.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }
    [Fact]
    public async Task Persistence_RejectsConcurrentConfirmOrReview()
    {
        var database = Guid.NewGuid().ToString("N");
        using var first = TestTrustSimDbContext.CreateInMemory(database);
        first.IdentityVerifications.Add(_verification);
        await first.SaveChangesAsync();
        using var second = TestTrustSimDbContext.CreateInMemory(database);
        var stale = await second.IdentityVerifications.SingleAsync(x => x.Id == _verification.Id);
        _verification.ReviewVersion = Guid.NewGuid();
        await first.SaveChangesAsync();
        stale.ReviewVersion = Guid.NewGuid();
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
    }

    private sealed class PostgreSqlFact : FactAttribute
    {
        public PostgreSqlFact() { if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TRUSTSIM_TEST_POSTGRES_CONNECTION"))) Skip = "Requires isolated PostgreSQL test database."; }
    }

    [PostgreSqlFact]
    public async Task PostgreSql_ConcurrentDraftsCannotBypassAccountVersion_AndFailedSaveRollsBack()
    {
        var connection = Environment.GetEnvironmentVariable("TRUSTSIM_TEST_POSTGRES_CONNECTION")!;
        var schema = "ekyc_test_" + Guid.NewGuid().ToString("N");
        var scoped = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema + ",public" }.ConnectionString;
        TrustSimDbContext Context() => new(new DbContextOptionsBuilder<TrustSimDbContext>().UseNpgsql(scoped, options => options.UseVector()).Options);
        await using var control = new NpgsqlConnection(connection);
        await control.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", control);
        await create.ExecuteNonQueryAsync();
        try
        {
            await using var first = Context();
            await first.Database.ExecuteSqlRawAsync(first.Database.GenerateCreateScript());
            first.UserAccounts.Add(_user);
            first.IdentityVerifications.Add(_verification);
            await first.SaveChangesAsync();
            await using var second = Context();
            var stale = await second.UserProfiles.SingleAsync(x => x.Id == _user.UserProfile!.Id);
            _user.UserProfile!.KycVersion = Guid.NewGuid();
            await first.SaveChangesAsync();
            stale.KycVersion = Guid.NewGuid();
            var competingDraft = new IdentityVerification { UserProfileId = stale.Id, OcrRawData = "{}", ReviewExpiresAt = DateTime.UtcNow.AddMinutes(30) };
            second.IdentityVerifications.Add(competingDraft);
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
            await using var check = Context();
            (await check.IdentityVerifications.CountAsync()).Should().Be(1);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", control);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
