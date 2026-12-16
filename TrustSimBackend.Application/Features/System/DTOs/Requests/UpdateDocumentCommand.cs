using MediatR;
using TrustSimBackend.Application.Features.System.DTOs.Responses;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Application.Features.System.DTOs.Requests;

public record UpdateDocumentCommand(
    Guid Id = default,
    string DocumentName = "",
    DocumentType? DocumentType = null,
    bool? IsActive = null
) : IRequest<DocumentDto>;
