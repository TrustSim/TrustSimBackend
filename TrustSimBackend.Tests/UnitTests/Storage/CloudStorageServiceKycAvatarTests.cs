using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Infrastructure.Services;
using Xunit;

namespace TrustSimBackend.Tests.UnitTests.Storage;

public class CloudStorageServiceKycAvatarTests
{
    private readonly Mock<IAmazonS3> _s3Mock;
    private readonly CloudStorageService _storageService;
    private readonly MinioSettings _settings;

    public CloudStorageServiceKycAvatarTests()
    {
        _settings = new MinioSettings
        {
            Endpoint = "http://localhost:9000",
            PublicUrl = "http://localhost:9000",
            AccessKey = "minioadmin",
            SecretKey = "minioadmin",
            Bucket = "pdf-files",
            UseSsl = false
        };

        _s3Mock = new Mock<IAmazonS3>();
        _s3Mock.Setup(s => s.PutBucketAsync(It.IsAny<PutBucketRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PutBucketResponse());
        _s3Mock.Setup(s => s.PutBucketPolicyAsync(It.IsAny<PutBucketPolicyRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PutBucketPolicyResponse());
        _s3Mock.Setup(s => s.PutObjectAsync(It.IsAny<PutObjectRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PutObjectResponse());
        _s3Mock.Setup(s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeleteObjectResponse());

        _storageService = new CloudStorageService(
            NullLogger<CloudStorageService>.Instance,
            _s3Mock.Object,
            Options.Create(_settings));
    }

    [Fact]
    public async Task UploadAvatar_ShouldUploadSuccessfully_AndReturnPublicMinioUrl()
    {
        // Arrange
        var content = "dummy-avatar-image-binary-data"u8.ToArray();
        var stream = new MemoryStream(content);
        var formFile = new FormFile(stream, 0, content.Length, "file", "my_avatar.png")
        {
            Headers = new HeaderDictionary(),
            ContentType = "image/png"
        };

        // Act
        var avatarUrl = await _storageService.UploadImageAsync(formFile, "avatars");

        // Assert
        avatarUrl.Should().NotBeNullOrWhiteSpace();
        avatarUrl.Should().StartWith("http://localhost:9000/pdf-files/avatars/");
        avatarUrl.Should().EndWith(".png");

        // Verify delete cleans up
        var deleted = await _storageService.DeleteFileAsync(avatarUrl);
        deleted.Should().BeTrue();
    }

    [Fact]
    public async Task UploadKycImages_ShouldUploadFrontAndSelfie_AndReturnValidUrls()
    {
        // Arrange
        var frontBytes = Encoding.UTF8.GetBytes("fake-cccd-front-card-bytes");
        var selfieBytes = Encoding.UTF8.GetBytes("fake-selfie-portrait-bytes");

        // Act - Simulate eKYC parallel upload in SubmitEkycVerificationCommandHandler
        var frontUrlTask = _storageService.UploadImageBytesAsync(frontBytes, "cccd_front.jpg", "kyc/front", "image/jpeg");
        var selfieUrlTask = _storageService.UploadImageBytesAsync(selfieBytes, "selfie.jpg", "kyc/selfie", "image/jpeg");

        await Task.WhenAll(frontUrlTask, selfieUrlTask);

        var frontUrl = await frontUrlTask;
        var selfieUrl = await selfieUrlTask;

        // Assert
        frontUrl.Should().StartWith("kyc://trustsim-kyc-private/kyc/front/");
        selfieUrl.Should().StartWith("kyc://trustsim-kyc-private/kyc/selfie/");
        _s3Mock.Verify(s => s.PutBucketPolicyAsync(It.Is<PutBucketPolicyRequest>(p => p.BucketName == "trustsim-kyc-private"), It.IsAny<CancellationToken>()), Times.Never);
        var signed = _storageService.GetImageReadUrl(frontUrl);
        signed.Should().StartWith("http://localhost:9000/trustsim-kyc-private/kyc/front/");
        signed.Should().Contain("X-Amz-Signature=");
        signed.Should().Contain("X-Amz-Expires=300");

        // Clean up
        var deleteFront = await _storageService.DeleteFileAsync(frontUrl);
        var deleteSelfie = await _storageService.DeleteFileAsync(selfieUrl);

        deleteFront.Should().BeTrue();
        deleteSelfie.Should().BeTrue();
        _s3Mock.Verify(s => s.DeleteObjectAsync(It.Is<DeleteObjectRequest>(p => p.BucketName == "trustsim-kyc-private" && p.Key == "kyc/front/cccd_front.jpg"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void ReadUrl_RejectsForeignBucket()
    {
        Action act = () => _storageService.GetImageReadUrl("kyc://another-bucket/kyc/front/photo.jpg");
        act.Should().Throw<InvalidOperationException>();
    }
}
