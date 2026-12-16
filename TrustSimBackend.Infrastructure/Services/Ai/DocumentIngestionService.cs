using Microsoft.Extensions.Logging;
using Pgvector;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Domain.Entities.Ai;
using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Infrastructure.Services.Ai;

public class DocumentIngestionService : IDocumentIngestionService
{
    private const int EmbeddingBatchSize = 10;

    private readonly IDocumentRepository _documentRepository;
    private readonly IDocumentChunkRepository _chunkRepository;
    private readonly IWebCrawlerService _crawlerService;
    private readonly ITextChunkerService _chunkerService;
    private readonly IGeminiEmbeddingService _embeddingService;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILogger<DocumentIngestionService> _logger;
    private readonly IAiCacheService? _aiCacheService;

    public DocumentIngestionService(
        IDocumentRepository documentRepository,
        IDocumentChunkRepository chunkRepository,
        IWebCrawlerService crawlerService,
        ITextChunkerService chunkerService,
        IGeminiEmbeddingService embeddingService,
        IUnitOfWork unitOfWork,
        ILogger<DocumentIngestionService> logger,
        IAiCacheService? aiCacheService = null)
    {
        _documentRepository = documentRepository;
        _chunkRepository = chunkRepository;
        _crawlerService = crawlerService;
        _chunkerService = chunkerService;
        _embeddingService = embeddingService;
        _unitOfWork = unitOfWork;
        _logger = logger;
        _aiCacheService = aiCacheService;
    }

    public async Task IngestDocumentAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        var doc = await _documentRepository.GetByIdAsync(documentId, cancellationToken);
        if (doc == null)
        {
            _logger.LogWarning("Không tìm thấy tài liệu ID {DocumentId} để thực hiện Ingestion.", documentId);
            return;
        }

        try
        {
            _logger.LogInformation("Bắt đầu quy trình RAG Ingestion cho tài liệu: {Name} (URL: {Url})", doc.DocumentName, doc.LinkUrl);

            doc.Status = DocumentStatus.CRAWLING;
            doc.ErrorMessage = null;
            _documentRepository.Update(doc);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            var cleanText = await _crawlerService.FetchAndExtractCleanTextAsync(doc.LinkUrl, cancellationToken);
            if (string.IsNullOrWhiteSpace(cleanText))
            {
                throw new InvalidOperationException("Nội dung tải về từ URL rỗng.");
            }

            doc.Status = DocumentStatus.PROCESSING;
            _documentRepository.Update(doc);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            await ProcessExtractedTextAsync(doc, cleanText, cancellationToken);
        }
        catch (Exception ex)
        {
            await MarkFailedSafelyAsync(documentId, ex);
        }
    }

    public async Task IngestDocumentFromStreamAsync(Guid documentId, Stream stream, string fileName, CancellationToken cancellationToken = default)
    {
        var doc = await _documentRepository.GetByIdAsync(documentId, cancellationToken);
        if (doc == null)
        {
            _logger.LogWarning("Không tìm thấy tài liệu ID {DocumentId} để thực hiện Ingestion.", documentId);
            return;
        }

        try
        {
            _logger.LogInformation("Bắt đầu quy trình RAG Ingestion cho tệp tải lên: {Name} ({FileName})", doc.DocumentName, fileName);

            doc.Status = DocumentStatus.PROCESSING;
            doc.ErrorMessage = null;
            _documentRepository.Update(doc);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            var cleanText = await _crawlerService.ExtractTextFromStreamAsync(stream, fileName, cancellationToken);
            if (string.IsNullOrWhiteSpace(cleanText))
            {
                throw new InvalidOperationException("Nội dung trích xuất từ tệp tin rỗng.");
            }

            await ProcessExtractedTextAsync(doc, cleanText, cancellationToken);
        }
        catch (Exception ex)
        {
            await MarkFailedSafelyAsync(documentId, ex);
        }
    }

    private async Task ProcessExtractedTextAsync(Document doc, string cleanText, CancellationToken cancellationToken)
    {
        var chunkItems = _chunkerService.ChunkText(cleanText, chunkSize: 600, overlapSize: 100, documentName: doc.DocumentName);
        if (chunkItems.Count == 0)
        {
            throw new InvalidOperationException("Không thể tạo Chunks từ văn bản.");
        }

        _logger.LogInformation("Tài liệu '{Name}' được chia thành {Count} đoạn chunks.", doc.DocumentName, chunkItems.Count);

        // Sinh Vector Embeddings theo từng batch cố định (50 chunks/batch) để tránh timeout và vượt giới hạn payload API
        var allVectors = new List<ReadOnlyMemory<float>>(chunkItems.Count);
        for (int start = 0; start < chunkItems.Count; start += EmbeddingBatchSize)
        {
            var batchTexts = chunkItems
                .Skip(start)
                .Take(EmbeddingBatchSize)
                .Select(c => c.Content)
                .ToList();

            var batchVectors = await _embeddingService.GetEmbeddingsBatchStrictAsync(batchTexts, cancellationToken);
            if (batchVectors.Count != batchTexts.Count)
            {
                throw new InvalidOperationException($"Số lượng vector nhúng không khớp với số đoạn chunk ({batchVectors.Count}/{batchTexts.Count}).");
            }

            allVectors.AddRange(batchVectors);
        }

        // Kiểm tra lại tài liệu có còn tồn tại trước khi xóa chunks cũ và ghi chunks mới
        if (!await _documentRepository.ExistsAsync(doc.Id, cancellationToken))
        {
            _logger.LogWarning("Tài liệu ID {DocumentId} đã bị xóa trong quá trình xử lý nền; hủy lưu chunks.", doc.Id);
            return;
        }

        await _chunkRepository.DeleteByDocumentIdAsync(doc.Id, cancellationToken);

        var documentChunks = new List<DocumentChunk>(chunkItems.Count);
        int totalTokens = 0;

        for (int i = 0; i < chunkItems.Count; i++)
        {
            var item = chunkItems[i];
            totalTokens += item.TokenCount;

            documentChunks.Add(new DocumentChunk
            {
                DocumentId = doc.Id,
                ChunkIndex = item.ChunkIndex,
                Content = item.Content,
                Embedding = new Vector(allVectors[i].ToArray()),
                TokenCount = item.TokenCount,
                MetadataJson = item.MetadataJson
            });
        }

        await _chunkRepository.AddRangeAsync(documentChunks, cancellationToken);

        doc.Status = DocumentStatus.INDEXED;
        doc.TotalChunks = documentChunks.Count;
        doc.TotalTokens = totalTokens;
        doc.CrawledAt = DateTime.UtcNow;
        doc.ErrorMessage = null;

        _documentRepository.Update(doc);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        if (_aiCacheService != null)
        {
            await _aiCacheService.BumpRagCorpusVersionAsync(cancellationToken);
        }

        _logger.LogInformation("Hoàn tất RAG Ingestion thành công cho tài liệu ID {DocumentId}: {Chunks} chunks, {Tokens} tokens.", doc.Id, doc.TotalChunks, doc.TotalTokens);
    }

    private async Task MarkFailedSafelyAsync(Guid documentId, Exception ex)
    {
        _logger.LogError(ex, "Lỗi trong quy trình RAG Ingestion cho tài liệu ID {DocumentId}: {Message}", documentId, ex.Message);

        try
        {
            _unitOfWork.ClearChangeTracker();

            var failedDoc = await _documentRepository.GetByIdAsync(documentId, CancellationToken.None);
            if (failedDoc != null)
            {
                failedDoc.Status = DocumentStatus.FAILED;
                failedDoc.ErrorMessage = ex.Message;
                _documentRepository.Update(failedDoc);
                await _unitOfWork.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception innerEx)
        {
            _logger.LogError(innerEx, "Không thể cập nhật trạng thái FAILED cho tài liệu ID {DocumentId}", documentId);
        }
    }
}
