using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http;
using TrustSimBackend.Application.Common.Interfaces;

namespace TrustSimBackend.ApiTests;

/// <summary>Storage adapter only: authorization, upload validators and DB changes remain production code.</summary>
public sealed class TestStorage : ICloudStorageService
{
    public readonly ConcurrentDictionary<string, (byte[] Content, string ContentType)> Files = new();
    public bool FailUploads { get; set; }
    public string GetImageReadUrl(string reference) => reference;
    public async Task<string> UploadImageAsync(IFormFile file, string folder, CancellationToken cancellationToken = default)
    { using var stream = new MemoryStream(); await file.CopyToAsync(stream, cancellationToken); return await UploadImageBytesAsync(stream.ToArray(), file.FileName, folder, file.ContentType, cancellationToken); }
    public Task<string> UploadImageBytesAsync(byte[] imageBytes, string fileName, string folder, string contentType = "image/jpeg", CancellationToken cancellationToken = default)
    {
        if (FailUploads) throw new IOException("Injected isolated storage failure");
        var url = "https://storage.apitests.invalid/" + folder + "/" + Guid.NewGuid().ToString("N");
        Files[url] = (imageBytes.ToArray(), contentType); return Task.FromResult(url);
    }
    public Task<string> UploadChatImageAsync(IFormFile file, Guid conversationId, CancellationToken cancellationToken = default) => UploadImageAsync(file, "chat/" + conversationId, cancellationToken);
    public Task<int> CleanupExpiredChatImagesAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    public Task<(byte[] Content, string ContentType)?> GetFileAsync(string fileUrl, CancellationToken cancellationToken = default)
        => Task.FromResult<(byte[] Content, string ContentType)?>(Files.TryGetValue(fileUrl, out var result) ? result : null);
    public Task<bool> DeleteFileAsync(string fileUrl, CancellationToken cancellationToken = default) => Task.FromResult(Files.TryRemove(fileUrl, out _));
    public Task<int> CleanAllTempUploadsAsync(string folder = "kyc", CancellationToken cancellationToken = default) => Task.FromResult(0);
}
