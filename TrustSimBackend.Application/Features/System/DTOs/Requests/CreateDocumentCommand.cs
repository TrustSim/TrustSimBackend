using MediatR;
using TrustSimBackend.Application.Features.System.DTOs.Responses;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Application.Features.System.DTOs.Requests;

public record CreateDocumentCommand(
    string DocumentName,
    string LinkUrl,
    DocumentType DocumentType = DocumentType.GENERAL
) : IRequest<DocumentDto>;
