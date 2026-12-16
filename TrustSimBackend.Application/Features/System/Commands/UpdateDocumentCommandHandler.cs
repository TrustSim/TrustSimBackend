using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.System.DTOs.Requests;
using TrustSimBackend.Application.Features.System.DTOs.Responses;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.System.Commands;

public class UpdateDocumentCommandHandler : IRequestHandler<UpdateDocumentCommand, DocumentDto>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IAiCacheService? _aiCacheService;

    public UpdateDocumentCommandHandler(
        IUnitOfWork unitOfWork,
        IAiCacheService? aiCacheService = null)
    {
        _unitOfWork = unitOfWork;
        _aiCacheService = aiCacheService;
    }

    public async Task<DocumentDto> Handle(UpdateDocumentCommand request, CancellationToken cancellationToken)
    {
        var doc = await _unitOfWork.Documents.GetByIdAsync(request.Id, cancellationToken);
        if (doc == null)
        {
            throw new NotFoundException($"Không tìm thấy văn bản với ID '{request.Id}'.");
        }

        doc.DocumentName = request.DocumentName.Trim();
        if (request.DocumentType.HasValue)
        {
            doc.DocumentType = request.DocumentType.Value;
        }
        if (request.IsActive.HasValue)
        {
            doc.IsActive = request.IsActive.Value;
        }

        _unitOfWork.Documents.Update(doc);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        if (_aiCacheService != null)
        {
            await _aiCacheService.BumpRagCorpusVersionAsync(cancellationToken);
        }

        return DocumentDto.FromEntity(doc);
    }
}
