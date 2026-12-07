using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Ai.Helpers;

/// <summary>
/// Shared runner for fire-and-forget RAG document ingestion using an independent DI scope
/// and persistent FAILED fallback state when initialization or ingestion throws.
/// </summary>
internal static class DocumentIngestionBackgroundHelper
{
    public static async Task RunScopedIngestionAsync(
        IServiceScopeFactory serviceScopeFactory,
        ILogger logger,
        Guid documentId,
        Func<IDocumentIngestionService, Task> ingestAction,
        Func<ValueTask>? cleanupAsync = null)
    {
        try
        {
            using var scope = serviceScopeFactory.CreateScope();
            var ingestionService = scope.ServiceProvider.GetRequiredService<IDocumentIngestionService>();
            await ingestAction(ingestionService);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Background Ingestion thất bại cho tài liệu ID {DocumentId}", documentId);
            await TryMarkDocumentFailedAsync(serviceScopeFactory, logger, documentId, ex.Message);
        }
        finally
        {
            if (cleanupAsync != null)
            {
                await cleanupAsync();
            }
        }
    }

    private static async Task TryMarkDocumentFailedAsync(
        IServiceScopeFactory serviceScopeFactory,
        ILogger logger,
        Guid documentId,
        string errorMessage)
    {
        try
        {
            using var scope = serviceScopeFactory.CreateScope();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var doc = await unitOfWork.Documents.GetByIdAsync(documentId, CancellationToken.None);
            if (doc != null && doc.Status != DocumentStatus.INDEXED)
            {
                doc.Status = DocumentStatus.FAILED;
                doc.ErrorMessage = string.IsNullOrWhiteSpace(errorMessage)
                    ? "Quá trình nạp tài liệu nền gặp lỗi không xác định."
                    : errorMessage;
                unitOfWork.Documents.Update(doc);
                await unitOfWork.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception fallbackEx)
        {
            logger.LogWarning(fallbackEx, "Không thể cập nhật trạng thái FAILED dự phòng cho tài liệu ID {DocumentId}", documentId);
        }
    }
}
