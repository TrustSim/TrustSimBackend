using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Ai.DTOs.Requests;
using TrustSimBackend.Application.Features.Ai.DTOs.Responses;
using TrustSimBackend.Application.Features.Ai.Helpers;
using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Ai.Commands;

public class UploadDocumentCommandHandler : IRequestHandler<UploadDocumentCommand, IngestDocumentResponseDto>
{
    private const int MaxLinkUrlLength = 1000;
    private const int MaxDocumentNameLength = 250;
    private static readonly string[] AllowedExtensions = { ".pdf", ".txt", ".md", ".docx", ".html", ".htm", ".csv" };

    private readonly IUnitOfWork _unitOfWork;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly IPdfFontValidatorService _pdfFontValidatorService;
    private readonly ILogger<UploadDocumentCommandHandler> _logger;
    private readonly IDocumentIngestionQueue? _ingestionQueue;

    public UploadDocumentCommandHandler(
        IUnitOfWork unitOfWork,
        IServiceScopeFactory serviceScopeFactory,
        IPdfFontValidatorService pdfFontValidatorService,
        ILogger<UploadDocumentCommandHandler> logger,
        IDocumentIngestionQueue? ingestionQueue = null)
    {
        _unitOfWork = unitOfWork;
        _serviceScopeFactory = serviceScopeFactory;
        _pdfFontValidatorService = pdfFontValidatorService;
        _logger = logger;
        _ingestionQueue = ingestionQueue;
    }

    public async Task<IngestDocumentResponseDto> Handle(UploadDocumentCommand request, CancellationToken cancellationToken)
    {
        if (request.File == null || request.File.Length == 0)
        {
            throw new BadRequestException("Tệp tin tải lên không hợp lệ hoặc rỗng.");
        }

        var fileName = Path.GetFileName(request.File.FileName);
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (!AllowedExtensions.Contains(ext))
        {
            throw new BadRequestException($"Định dạng tệp '{ext}' không được hỗ trợ. Vui lòng tải lên file: {string.Join(", ", AllowedExtensions)}");
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "trustsim-rag-uploads");
        Directory.CreateDirectory(tempDir);
        var tempFilePath = Path.Combine(tempDir, $"{Guid.NewGuid():N}{ext}");

        try
        {
            await using (var fs = new FileStream(tempFilePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 81920, options: FileOptions.Asynchronous))
            {
                await request.File.CopyToAsync(fs, cancellationToken);
                if (ext == ".pdf")
                {
                    fs.Position = 0;
                    await _pdfFontValidatorService.EnsureCrossDeviceCompatibleAsync(fs, fileName, cancellationToken);
                }
            }

            var doc = new Document
            {
                DocumentName = ResolveDocumentName(request.DocumentName, fileName),
                LinkUrl = BuildSafeUploadedLinkUrl(fileName),
                DocumentType = request.DocumentType,
                Status = DocumentStatus.PENDING
            };

            await _unitOfWork.Documents.AddAsync(doc, cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            var docId = doc.Id;
            if (_ingestionQueue is { HasActiveWorker: true })
            {
                _ingestionQueue.TryEnqueueTempFile(docId, tempFilePath, fileName);
            }
            else
            {
                // Fallback cho các unit test không đăng ký Background Worker
                _ = Task.Run(() => DocumentIngestionBackgroundHelper.RunScopedIngestionAsync(
                    _serviceScopeFactory,
                    _logger,
                    docId,
                    async ingestionService =>
                    {
                        await using var readStream = new FileStream(tempFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, options: FileOptions.Asynchronous);
                        await ingestionService.IngestDocumentFromStreamAsync(docId, readStream, fileName, CancellationToken.None);
                    },
                    cleanupAsync: () =>
                    {
                        TryDeleteTempFile(tempFilePath);
                        return ValueTask.CompletedTask;
                    }));
            }

            return IngestDocumentResponseDto.FromEntity(doc);
        }
        catch
        {
            TryDeleteTempFile(tempFilePath);
            throw;
        }
    }

    private static string ResolveDocumentName(string? requestedName, string fileName)
    {
        var raw = string.IsNullOrWhiteSpace(requestedName)
            ? Path.GetFileNameWithoutExtension(fileName)
            : requestedName.Trim();

        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = "UploadedDocument";
        }

        return raw.Length <= MaxDocumentNameLength ? raw : raw[..MaxDocumentNameLength];
    }

    private static string BuildSafeUploadedLinkUrl(string fileName)
    {
        var prefix = $"uploaded://{Guid.NewGuid():N}_";
        var maxNameLen = MaxLinkUrlLength - prefix.Length;
        var safeName = fileName.Length <= maxNameLen ? fileName : fileName[..maxNameLen];
        return prefix + safeName;
    }

    private static void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup for aborted request
        }
    }
}
