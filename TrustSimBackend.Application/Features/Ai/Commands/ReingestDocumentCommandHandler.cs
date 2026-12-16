using MediatR;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Features.Ai.DTOs.Requests;
using TrustSimBackend.Application.Features.Ai.DTOs.Responses;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Ai.Commands;

public class ReingestDocumentCommandHandler : IRequestHandler<ReingestDocumentCommand, IngestDocumentResponseDto>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IDocumentIngestionQueue _ingestionQueue;

    public ReingestDocumentCommandHandler(
        IUnitOfWork unitOfWork,
        IDocumentIngestionQueue ingestionQueue)
    {
        _unitOfWork = unitOfWork;
        _ingestionQueue = ingestionQueue;
    }

    public async Task<IngestDocumentResponseDto> Handle(ReingestDocumentCommand request, CancellationToken cancellationToken)
    {
        var doc = await _unitOfWork.Documents.GetByIdAsync(request.DocumentId, cancellationToken);
        if (doc == null)
        {
            throw new NotFoundException($"Không tìm thấy tài liệu ID {request.DocumentId}");
        }

        if (doc.LinkUrl.StartsWith("uploaded://", StringComparison.OrdinalIgnoreCase))
        {
            throw new BadRequestException("Tài liệu được tải lên trực tiếp từ tệp cục bộ không lưu tệp gốc để nạp lại tự động. Vui lòng tải lên lại tệp mới qua endpoint /api/documents/ai/upload.");
        }

        if (doc.Status is DocumentStatus.CRAWLING or DocumentStatus.PROCESSING ||
            _ingestionQueue.IsQueuedOrProcessing(doc.Id))
        {
            throw new BadRequestException("Tài liệu đang nằm trong hàng đợi hoặc đang được xử lý nền. Vui lòng đợi hoàn tất.");
        }

        doc.Status = DocumentStatus.PENDING;
        doc.ErrorMessage = null;
        _unitOfWork.Documents.Update(doc);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        if (!_ingestionQueue.TryEnqueueUrl(doc.Id))
        {
            throw new BadRequestException("Tài liệu đang nằm trong hàng đợi xử lý nền.");
        }

        return IngestDocumentResponseDto.FromEntity(doc);
    }
}
