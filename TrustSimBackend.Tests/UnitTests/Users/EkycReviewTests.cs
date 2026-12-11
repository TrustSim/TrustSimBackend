using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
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
    public async Task Confirm_HighFaceScoreWithIncompleteOcr_RejectsWithGuidanceWithoutPublishingIdentity()
    {
        var raw = _verification.OcrRawData;
        await Confirm();
        _user.UserProfile!.FullName.Should().Be("Tên cũ");
        _user.UserProfile.IdentityNumber.Should().BeEmpty();
        _user.UserProfile.Address.Should().Be("Địa chỉ cũ");
        _user.UserProfile.VerificationStatus.Should().Be(VerificationStatus.REJECTED);
        _verification.VerificationStatus.Should().Be(VerificationStatus.REJECTED);
        _verification.RejectionReason.Should().Contain("OCR");
        EkycReviewedData.Read(_verification.ReviewedDataJson).Should().Be(_data);
        _verification.OcrRawData.Should().Be(raw);
        _verification.UserConfirmedAt.Should().NotBeNull();
        _user.UserSecurityProfile.Should().BeNull();
    }

    [Theory]
    [InlineData(79.99f, false, VerificationStatus.REJECTED)]
    [InlineData(80.0f, false, VerificationStatus.VERIFIED)]
    [InlineData(85.1f, false, VerificationStatus.VERIFIED)]
    [InlineData(99f, true, VerificationStatus.REJECTED)]
    public async Task Confirm_AutoApprovesAtOrAbove80PercentWithMatchingOcr(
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
        _verification.VerifiedAt.Should().NotBeNull();
        if (expectedStatus == VerificationStatus.VERIFIED)
        {
            _verification.RejectionReason.Should().BeNull();
            _user.UserProfile.IdentityNumber.Should().Be(_data.IdentityNumber);
            _user.UserProfile.FullName.Should().Be(_data.FullName);
        }
        else
        {
            _verification.RejectionReason.Should().NotBeNullOrWhiteSpace();
            _user.UserProfile.IdentityNumber.Should().BeEmpty();
        }
    }

    private static IFormFile CreateFakeImage(string fileName)
    {
        var bytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 };
        var stream = new MemoryStream(bytes);
        return new FormFile(stream, 0, bytes.Length, "file", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = "image/jpeg"
        };
    }

    [Fact]
    public async Task Submit_FaceSimilarityBelow80_ThrowsFaceMismatchAndSavesRejectedHistory()
    {
        var rekognition = new Mock<IAwsRekognitionService>();
        var storage = new Mock<ICloudStorageService>();
        rekognition.Setup(x => x.ValidateSelfieFaceAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FaceDetectionResult { IsValid = true, FaceCount = 1 });
        rekognition.Setup(x => x.ExtractDocumentTextAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OcrExtractionResult { IsSuccess = true, FullName = _data.FullName, IdentityNumber = _data.IdentityNumber, RawJson = "{}" });
        rekognition.Setup(x => x.CompareFacesAsync(It.IsAny<byte[]>(), It.IsAny<byte[]>(), 80.0f, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FaceMatchResult { IsMatched = false, SimilarityScore = 79.9f });
        storage.Setup(x => x.UploadImageBytesAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("kyc/temp.jpg");
        _verifications.Setup(x => x.GetLatestByUserIdAsync(_user.Id, It.IsAny<CancellationToken>())).ReturnsAsync((IdentityVerification?)null);

        IdentityVerification? saved = null;
        _verifications.Setup(x => x.AddAsync(It.IsAny<IdentityVerification>(), It.IsAny<CancellationToken>()))
            .Callback<IdentityVerification, CancellationToken>((v, _) => saved = v)
            .Returns(Task.CompletedTask);

        var handler = new SubmitEkycVerificationCommandHandler(
            rekognition.Object, storage.Object, _pki.Object, _uow.Object,
            Options.Create(new AwsRekognitionSettings()), NullLogger<SubmitEkycVerificationCommandHandler>.Instance);

        await Assert.ThrowsAsync<KycFaceMismatchException>(() => handler.Handle(
            new SubmitEkycVerificationCommand(CreateFakeImage("front.jpg"), null, CreateFakeImage("selfie.jpg"), _user.Id), default));

        saved.Should().NotBeNull();
        saved!.VerificationStatus.Should().Be(VerificationStatus.REJECTED);
        saved.FaceSimilarityScore.Should().Be(79.9f);
        _user.UserProfile!.VerificationStatus.Should().Be(VerificationStatus.REJECTED);
        storage.Verify(x => x.DeleteFileAsync("kyc/temp.jpg", It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task Submit_AwsServiceError_ThrowsKycServiceUnavailable_NotFaceMismatch()
    {
        var rekognition = new Mock<IAwsRekognitionService>();
        var storage = new Mock<ICloudStorageService>();
        rekognition.Setup(x => x.ValidateSelfieFaceAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FaceDetectionResult { IsValid = true, FaceCount = 1 });
        rekognition.Setup(x => x.ExtractDocumentTextAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OcrExtractionResult { IsSuccess = true, FullName = _data.FullName, IdentityNumber = _data.IdentityNumber, RawJson = "{}" });
        rekognition.Setup(x => x.CompareFacesAsync(It.IsAny<byte[]>(), It.IsAny<byte[]>(), 80.0f, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FaceMatchResult { IsMatched = false, IsServiceError = true, ErrorMessage = "AWS timeout" });
        _verifications.Setup(x => x.GetLatestByUserIdAsync(_user.Id, It.IsAny<CancellationToken>())).ReturnsAsync((IdentityVerification?)null);

        var handler = new SubmitEkycVerificationCommandHandler(
            rekognition.Object, storage.Object, _pki.Object, _uow.Object,
            Options.Create(new AwsRekognitionSettings()), NullLogger<SubmitEkycVerificationCommandHandler>.Instance);

        await Assert.ThrowsAsync<KycServiceUnavailableException>(() => handler.Handle(
            new SubmitEkycVerificationCommand(CreateFakeImage("front.jpg"), null, CreateFakeImage("selfie.jpg"), _user.Id), default));
        _verifications.Verify(x => x.AddAsync(It.IsAny<IdentityVerification>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Submit_InvalidImageError_ThrowsKycImageQualityException()
    {
        var rekognition = new Mock<IAwsRekognitionService>();
        var storage = new Mock<ICloudStorageService>();
        rekognition.Setup(x => x.ValidateSelfieFaceAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FaceDetectionResult { IsValid = true, FaceCount = 1 });
        rekognition.Setup(x => x.ExtractDocumentTextAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OcrExtractionResult { IsSuccess = false, IsInvalidImage = true, ErrorMessage = "Invalid format" });
        _verifications.Setup(x => x.GetLatestByUserIdAsync(_user.Id, It.IsAny<CancellationToken>())).ReturnsAsync((IdentityVerification?)null);

        var handler = new SubmitEkycVerificationCommandHandler(
            rekognition.Object, storage.Object, _pki.Object, _uow.Object,
            Options.Create(new AwsRekognitionSettings()), NullLogger<SubmitEkycVerificationCommandHandler>.Instance);

        await Assert.ThrowsAsync<KycImageQualityException>(() => handler.Handle(
            new SubmitEkycVerificationCommand(CreateFakeImage("front.jpg"), null, CreateFakeImage("selfie.jpg"), _user.Id), default));
    }

    [Fact]
    public async Task Submit_LegacyPendingVerification_ClosesOldRecordAndAllowsAutomatedSubmissionAt80Percent()
    {
        _verification.VerificationStatus = VerificationStatus.PENDING_VERIFICATION;
        _verification.UserConfirmedAt = DateTime.UtcNow.AddDays(-1);
        _user.UserProfile!.VerificationStatus = VerificationStatus.PENDING_VERIFICATION;

        var rekognition = new Mock<IAwsRekognitionService>();
        var storage = new Mock<ICloudStorageService>();
        rekognition.Setup(x => x.ValidateSelfieFaceAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FaceDetectionResult { IsValid = true, FaceCount = 1 });
        rekognition.Setup(x => x.ExtractDocumentTextAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OcrExtractionResult { IsSuccess = true, FullName = _data.FullName, IdentityNumber = _data.IdentityNumber, DateOfBirth = new DateTime(1995, 3, 25), Address = _data.Address, RawJson = "{}" });
        rekognition.Setup(x => x.CompareFacesAsync(It.IsAny<byte[]>(), It.IsAny<byte[]>(), 80.0f, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FaceMatchResult { IsMatched = true, SimilarityScore = 80.0f });
        storage.Setup(x => x.UploadImageBytesAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("kyc/new.jpg");
        storage.Setup(x => x.GetImageReadUrl(It.IsAny<string>())).Returns<string>(u => u);

        var handler = new SubmitEkycVerificationCommandHandler(
            rekognition.Object, storage.Object, _pki.Object, _uow.Object,
            Options.Create(new AwsRekognitionSettings()), NullLogger<SubmitEkycVerificationCommandHandler>.Instance);

        var result = await handler.Handle(
            new SubmitEkycVerificationCommand(CreateFakeImage("front.jpg"), null, CreateFakeImage("selfie.jpg"), _user.Id), default);

        _verification.VerificationStatus.Should().Be(VerificationStatus.REJECTED);
        _verification.RejectionReason.Should().Contain("tự động");
        result.FaceSimilarityScore.Should().Be(80.0f);
        result.VerificationStatus.Should().Be(VerificationStatus.PENDING_VERIFICATION);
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
        _verification.ReviewedDataJson = JsonSerializer.Serialize(_data);
        _verification.UserConfirmedAt = DateTime.UtcNow;
        _verification.VerificationStatus = VerificationStatus.PENDING_VERIFICATION;
        await Review();
        _user.UserProfile!.FullName.Should().Be(_data.FullName);
        _user.UserProfile.IdentityNumber.Should().Be(_data.IdentityNumber);
        _user.UserProfile.VerificationStatus.Should().Be(VerificationStatus.VERIFIED);
        _verification.OcrRawData.Should().Contain("OCR gốc");
        _pki.Verify(x => x.GenerateKeyPair(It.IsAny<string?>()), Times.Never);
    }
    [Fact]
    public async Task Reviewer_RejectionDoesNotPublishUnverifiedIdentity()
    {
        _verification.ReviewedDataJson = JsonSerializer.Serialize(_data);
        _verification.UserConfirmedAt = DateTime.UtcNow;
        _verification.VerificationStatus = VerificationStatus.PENDING_VERIFICATION;
        await Review(VerificationStatus.REJECTED);
        _user.UserProfile!.FullName.Should().Be("Tên cũ");
        _user.UserProfile.IdentityNumber.Should().BeEmpty();
    }
    [Fact]
    public async Task Reviewer_ChecksDuplicateIdentityAgainAtApproval()
    {
        _verification.ReviewedDataJson = JsonSerializer.Serialize(_data);
        _verification.UserConfirmedAt = DateTime.UtcNow;
        _verification.VerificationStatus = VerificationStatus.PENDING_VERIFICATION;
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
