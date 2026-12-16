using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Ai.DTOs.Requests;
using TrustSimBackend.Application.Features.Ai.DTOs.Responses;
using TrustSimBackend.Application.Features.Ai.Helpers;
using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Ai.Commands;

public class IngestDocumentCommandHandler : IRequestHandler<IngestDocumentCommand, IngestDocumentResponseDto>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly ILogger<IngestDocumentCommandHandler> _logger;
    private readonly IDocumentIngestionQueue? _ingestionQueue;

    public IngestDocumentCommandHandler(
        IUnitOfWork unitOfWork,
        IServiceScopeFactory serviceScopeFactory,
        ILogger<IngestDocumentCommandHandler> logger,
        IDocumentIngestionQueue? ingestionQueue = null)
    {
        _unitOfWork = unitOfWork;
        _serviceScopeFactory = serviceScopeFactory;
        _logger = logger;
        _ingestionQueue = ingestionQueue;
    }

    public async Task<IngestDocumentResponseDto> Handle(IngestDocumentCommand request, CancellationToken cancellationToken)
    {
        var doc = new Document
        {
            DocumentName = request.DocumentName.Trim(),
            LinkUrl = request.LinkUrl.Trim(),
            DocumentType = request.DocumentType,
            Status = DocumentStatus.PENDING
        };

        await _unitOfWork.Documents.AddAsync(doc, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        var docId = doc.Id;
        if (_ingestionQueue is { HasActiveWorker: true })
        {
            _ingestionQueue.TryEnqueueUrl(docId);
        }
        else
        {
            // Fallback cho các unit test không đăng ký Background Worker
            _ = Task.Run(() => DocumentIngestionBackgroundHelper.RunScopedIngestionAsync(
                _serviceScopeFactory,
                _logger,
                docId,
                ingestionService => ingestionService.IngestDocumentAsync(docId, CancellationToken.None)));
        }

        return IngestDocumentResponseDto.FromEntity(doc);
    }
}
