using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Infrastructure.Workers.Ai;

/// <summary>
/// Background Worker điều phối tiến trình RAG Document Ingestion tuần tự (Max 1 job đồng thời)
/// nhằm tránh quá tải RAM / ThreadPool, hạn chế 429 quota và tự động dọn tệp tạm sau khi xử lý.
/// </summary>
public sealed class DocumentIngestionBackgroundWorker : BackgroundService
{
    private const int MaxConcurrentJobs = 1;

    private readonly IDocumentIngestionQueue _queue;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<DocumentIngestionBackgroundWorker> _logger;
    private readonly SemaphoreSlim _concurrencyGate = new(MaxConcurrentJobs, MaxConcurrentJobs);

    public DocumentIngestionBackgroundWorker(
        IDocumentIngestionQueue queue,
        IServiceScopeFactory scopeFactory,
        ILogger<DocumentIngestionBackgroundWorker> logger)
    {
        _queue = queue;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _queue.HasActiveWorker = true;
        return base.StartAsync(cancellationToken);
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _queue.HasActiveWorker = false;
        return base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverStuckDocumentsAsync(stoppingToken);

        var runningTasks = new List<Task>();

        while (!stoppingToken.IsCancellationRequested)
        {
            DocumentIngestionJob job;
            try
            {
                job = await _queue.DequeueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await _concurrencyGate.WaitAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                CleanupTempFile(job.TempFilePath);
                _queue.MarkCompleted(job.DocumentId);
                break;
            }

            var task = ProcessJobAsync(job, stoppingToken);
            runningTasks.Add(task);
            runningTasks.RemoveAll(t => t.IsCompleted);
        }

        if (runningTasks.Count > 0)
        {
            await Task.WhenAll(runningTasks);
        }
    }

    private async Task RecoverStuckDocumentsAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var docRepo = scope.ServiceProvider.GetRequiredService<IDocumentRepository>();
            var recovered = await docRepo.ResetStuckIngestingDocumentsAsync(stoppingToken);
            if (recovered > 0)
            {
                _logger.LogWarning(
                    "[DocumentIngestionWorker] Đã chuyển {Count} tài liệu bị kẹt ở trạng thái CRAWLING/PROCESSING sau khi khởi động lại sang FAILED.",
                    recovered);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[DocumentIngestionWorker] Không thể kiểm tra khôi phục tài liệu kẹt lúc khởi động.");
        }
    }

    private async Task ProcessJobAsync(DocumentIngestionJob job, CancellationToken stoppingToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var ingestionService = scope.ServiceProvider.GetRequiredService<IDocumentIngestionService>();

            if (!string.IsNullOrWhiteSpace(job.TempFilePath))
            {
                if (!File.Exists(job.TempFilePath))
                {
                    throw new FileNotFoundException("Không tìm thấy tệp tạm để trích xuất RAG.", job.TempFilePath);
                }

                await using var fileStream = new FileStream(
                    job.TempFilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 81920,
                    options: FileOptions.Asynchronous | FileOptions.SequentialScan);

                await ingestionService.IngestDocumentFromStreamAsync(
                    job.DocumentId,
                    fileStream,
                    job.OriginalFileName ?? Path.GetFileName(job.TempFilePath),
                    stoppingToken);
            }
            else
            {
                await ingestionService.IngestDocumentAsync(job.DocumentId, stoppingToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[DocumentIngestionWorker] Lỗi xử lý tài liệu ID {DocumentId}", job.DocumentId);
            await TryMarkDocumentFailedAsync(job.DocumentId, ex.Message);
        }
        finally
        {
            CleanupTempFile(job.TempFilePath);
            _queue.MarkCompleted(job.DocumentId);
            _concurrencyGate.Release();
        }
    }

    private async Task TryMarkDocumentFailedAsync(Guid documentId, string errorMessage)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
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
            _logger.LogWarning(fallbackEx, "[DocumentIngestionWorker] Không thể cập nhật trạng thái FAILED cho tài liệu ID {DocumentId}", documentId);
        }
    }

    private void CleanupTempFile(string? tempFilePath)
    {
        if (string.IsNullOrWhiteSpace(tempFilePath))
        {
            return;
        }

        try
        {
            if (File.Exists(tempFilePath))
            {
                File.Delete(tempFilePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[DocumentIngestionWorker] Không thể xóa tệp tạm '{Path}'", tempFilePath);
        }
    }
}
