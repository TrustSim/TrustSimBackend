using System.Text.Encodings.Web;
using System.Text.Json;
using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.System.DTOs.Requests;
using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.System.Commands;

public class DeleteDocumentCommandHandler : IRequestHandler<DeleteDocumentCommand, bool>
{
    private static readonly Guid SystemAdminFallbackId = Guid.Parse("11000000-0000-0000-0000-000000000001");

    private readonly IUnitOfWork _unitOfWork;
    private readonly ICurrentUserService? _currentUserService;
    private readonly IDocumentIngestionQueue? _ingestionQueue;
    private readonly IAiCacheService? _aiCacheService;

    public DeleteDocumentCommandHandler(
        IUnitOfWork unitOfWork,
        ICurrentUserService? currentUserService = null,
        IDocumentIngestionQueue? ingestionQueue = null,
        IAiCacheService? aiCacheService = null)
    {
        _unitOfWork = unitOfWork;
        _currentUserService = currentUserService;
        _ingestionQueue = ingestionQueue;
        _aiCacheService = aiCacheService;
    }

    public async Task<bool> Handle(DeleteDocumentCommand request, CancellationToken cancellationToken)
    {
        var doc = await _unitOfWork.Documents.GetByIdAsync(request.Id, cancellationToken);
        if (doc == null)
        {
            throw new NotFoundException($"Không tìm thấy tài liệu với ID '{request.Id}'.");
        }

        if (doc.Status is DocumentStatus.CRAWLING or DocumentStatus.PROCESSING ||
            (_ingestionQueue?.IsQueuedOrProcessing(doc.Id) ?? false))
        {
            throw new BadRequestException("Tài liệu đang trong hàng đợi hoặc đang được trích xuất dữ liệu nền. Vui lòng đợi hoàn tất rồi thử xóa lại.");
        }

        var oldMetadataJson = JsonSerializer.Serialize(new
        {
            doc.Id,
            doc.DocumentName,
            doc.LinkUrl,
            DocumentType = doc.DocumentType.ToString(),
            Status = doc.Status.ToString(),
            doc.TotalChunks,
            doc.TotalTokens,
            doc.IsActive
        }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

        await _unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            await TryRecordDeleteAuditLogAsync(doc, oldMetadataJson, cancellationToken);

            await _unitOfWork.DocumentChunks.DeleteByDocumentIdAsync(doc.Id, cancellationToken);
            var deletedDocs = await _unitOfWork.Documents.HardDeleteAsync(doc.Id, cancellationToken);
            if (deletedDocs == 0)
            {
                throw new NotFoundException($"Không tìm thấy tài liệu với ID '{request.Id}'.");
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);
            await _unitOfWork.CommitTransactionAsync(cancellationToken);
        }
        catch
        {
            await _unitOfWork.RollbackTransactionAsync(cancellationToken);
            throw;
        }

        if (_aiCacheService != null)
        {
            await _aiCacheService.BumpRagCorpusVersionAsync(cancellationToken);
        }

        return true;
    }

    private async Task TryRecordDeleteAuditLogAsync(Document doc, string oldMetadataJson, CancellationToken cancellationToken)
    {
        var actorId = (_currentUserService?.UserId is { } uid && uid != Guid.Empty)
            ? uid
            : SystemAdminFallbackId;

        var actor = await _unitOfWork.Users.GetByIdAsync(actorId, cancellationToken);
        if (actor == null)
        {
            return;
        }

        var actorName = _currentUserService?.UserName ?? actor.UserName ?? "System";
        var auditLog = new AuditLog
        {
            Id = Guid.NewGuid(),
            AuditLogName = $"Xóa cứng Document: {doc.DocumentName}",
            ActionType = ActionType.DELETE,
            EntityName = nameof(Document),
            EntityId = doc.Id,
            ActorId = actor.Id,
            IPAddress = "127.0.0.1",
            OldData = oldMetadataJson,
            NewData = "{}"
        };

        await _unitOfWork.AuditLogs.AddAsync(auditLog, cancellationToken);
    }
}
