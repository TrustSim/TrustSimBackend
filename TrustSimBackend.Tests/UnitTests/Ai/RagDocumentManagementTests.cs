using System.IO.Compression;
using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Helpers;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Ai.Commands;
using TrustSimBackend.Application.Features.Ai.DTOs.Requests;
using TrustSimBackend.Application.Features.Ai.Validators;
using TrustSimBackend.Application.Features.System.Commands;
using TrustSimBackend.Application.Features.System.DTOs.Requests;
using TrustSimBackend.Application.Features.System.DTOs.Responses;
using TrustSimBackend.Application.Features.System.Queries;
using TrustSimBackend.Domain.Base;
using TrustSimBackend.Domain.Entities.Ai;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Filters;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Infrastructure.Persistence;
using TrustSimBackend.Infrastructure.Persistence.Interceptors;
using TrustSimBackend.Infrastructure.Persistence.Repositories;
using TrustSimBackend.Infrastructure.Services.Ai;
using TrustSimBackend.Infrastructure.Workers.Ai;
using TrustSimBackend.Tests.Common;
using Xunit;

namespace TrustSimBackend.Tests.UnitTests.Ai;

public class RagDocumentManagementTests
{
    [Fact]
    public void DocumentAndDocumentChunk_ShouldNotImplementISoftDelete()
    {
        typeof(ISoftDelete).IsAssignableFrom(typeof(Document)).Should().BeFalse();
        typeof(ISoftDelete).IsAssignableFrom(typeof(DocumentChunk)).Should().BeFalse();
    }

    [Fact]
    public async Task DeleteDocumentCommandHandler_ShouldHardDeleteDocumentAndChunks_RecordAuditLog_AndBumpCacheVersion()
    {
        var actorId = Guid.NewGuid();
        await using var ctx = TestTrustSimDbContext.CreateInMemory();
        await ctx.UserAccounts.AddAsync(new UserAccount
        {
            Id = actorId,
            UserName = "rag_admin",
            Email = "rag_admin@trustsim.local",
            Role = UserRole.ADMIN
        });

        var docId = Guid.NewGuid();
        await ctx.Documents.AddAsync(new Document
        {
            Id = docId,
            DocumentName = "Chính sách hoàn tiền",
            LinkUrl = "https://example.com/policy.pdf",
            DocumentType = DocumentType.GENERAL,
            Status = DocumentStatus.INDEXED,
            TotalChunks = 2,
            TotalTokens = 100
        });
        await ctx.DocumentChunks.AddRangeAsync(
            new DocumentChunk { Id = Guid.NewGuid(), DocumentId = docId, ChunkIndex = 0, Content = "Chunk 1", TokenCount = 50 },
            new DocumentChunk { Id = Guid.NewGuid(), DocumentId = docId, ChunkIndex = 1, Content = "Chunk 2", TokenCount = 50 });
        await ctx.SaveChangesAsync();

        var uow = BuildUnitOfWork(ctx);
        var userMock = new Mock<ICurrentUserService>();
        userMock.Setup(u => u.UserId).Returns(actorId);
        userMock.Setup(u => u.UserName).Returns("rag_admin");

        var cache = new RedisAndMemoryAiCacheService(
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new GeminiSettings()),
            NullLogger<RedisAndMemoryAiCacheService>.Instance);

        var queue = new DocumentIngestionQueue();
        var handler = new DeleteDocumentCommandHandler(uow, userMock.Object, queue, cache);

        var deleted = await handler.Handle(new DeleteDocumentCommand(docId), CancellationToken.None);

        deleted.Should().BeTrue();
        (await ctx.Documents.AnyAsync(d => d.Id == docId)).Should().BeFalse();
        (await ctx.DocumentChunks.AnyAsync(c => c.DocumentId == docId)).Should().BeFalse();

        var audit = await ctx.AuditLogs.SingleOrDefaultAsync(a => a.EntityId == docId && a.ActionType == ActionType.DELETE);
        audit.Should().NotBeNull();
        audit!.OldData.Should().Contain("Chính sách hoàn tiền");
        (await cache.GetRagCorpusVersionAsync()).Should().Be(1);
    }

    [Fact]
    public async Task DeleteDocumentCommandHandler_WhenProcessingOrQueued_ShouldThrowBadRequest()
    {
        await using var ctx = TestTrustSimDbContext.CreateInMemory();
        var docId = Guid.NewGuid();
        await ctx.Documents.AddAsync(new Document
        {
            Id = docId,
            DocumentName = "Đang nạp",
            LinkUrl = "https://example.com/busy.pdf",
            Status = DocumentStatus.PROCESSING
        });
        await ctx.SaveChangesAsync();

        var handler = new DeleteDocumentCommandHandler(BuildUnitOfWork(ctx));

        Func<Task> act = () => handler.Handle(new DeleteDocumentCommand(docId), CancellationToken.None);
        await act.Should().ThrowAsync<BadRequestException>();
    }

    [Fact]
    public async Task AuditableEntityInterceptor_ShouldNotCreateAuditLogsForDocumentChunks()
    {
        var userId = Guid.NewGuid();
        var currentUserMock = new Mock<ICurrentUserService>();
        currentUserMock.Setup(s => s.UserId).Returns(userId);
        currentUserMock.Setup(s => s.UserName).Returns("admin");

        var interceptor = new AuditableEntityInterceptor(currentUserMock.Object, new HttpContextAccessor());
        var options = new DbContextOptionsBuilder<TrustSimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .AddInterceptors(interceptor)
            .Options;

        await using var ctx = new TestTrustSimDbContext(options);
        ctx.Database.EnsureCreated();

        var doc = new Document
        {
            Id = Guid.NewGuid(),
            DocumentName = "Doc audit test",
            LinkUrl = "https://example.com/a.pdf"
        };
        await ctx.Documents.AddAsync(doc);
        await ctx.SaveChangesAsync();

        await ctx.DocumentChunks.AddAsync(new DocumentChunk
        {
            Id = Guid.NewGuid(),
            DocumentId = doc.Id,
            ChunkIndex = 0,
            Content = "Chunk text",
            TokenCount = 10
        });
        await ctx.SaveChangesAsync();

        (await ctx.AuditLogs.CountAsync(a => a.EntityName == nameof(Document))).Should().Be(1);
        (await ctx.AuditLogs.CountAsync(a => a.EntityName == nameof(DocumentChunk))).Should().Be(0);
    }

    [Fact]
    public async Task UpdateDocumentCommandHandler_ShouldUpdateMetadataOnlyAndKeepLinkUrlImmutable()
    {
        await using var ctx = TestTrustSimDbContext.CreateInMemory();
        var docId = Guid.NewGuid();
        await ctx.Documents.AddAsync(new Document
        {
            Id = docId,
            DocumentName = "Tên cũ",
            LinkUrl = "https://example.com/immutable.pdf",
            DocumentType = DocumentType.GENERAL,
            IsActive = true
        });
        await ctx.SaveChangesAsync();

        var cache = new RedisAndMemoryAiCacheService(
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new GeminiSettings()),
            NullLogger<RedisAndMemoryAiCacheService>.Instance);

        var handler = new UpdateDocumentCommandHandler(BuildUnitOfWork(ctx), cache);
        var updated = await handler.Handle(
            new UpdateDocumentCommand(docId, "Tên mới", DocumentType.FENG_SHUI_RULE, IsActive: false),
            CancellationToken.None);

        updated.DocumentName.Should().Be("Tên mới");
        updated.DocumentType.Should().Be(DocumentType.FENG_SHUI_RULE);
        updated.IsActive.Should().BeFalse();
        updated.LinkUrl.Should().Be("https://example.com/immutable.pdf");
        (await cache.GetRagCorpusVersionAsync()).Should().Be(1);
    }

    [Fact]
    public async Task GetDocumentsQueryHandler_PublicCaller_ShouldReturnOnlyActiveIndexedAndRedactInternalFields()
    {
        await using var ctx = TestTrustSimDbContext.CreateInMemory();
        await ctx.Documents.AddRangeAsync(
            new Document
            {
                Id = Guid.NewGuid(),
                DocumentName = "Tài liệu công khai",
                LinkUrl = "uploaded://abc_file.pdf",
                Status = DocumentStatus.INDEXED,
                IsActive = true,
                ErrorMessage = null,
                CreatedBy = "admin_user"
            },
            new Document
            {
                Id = Guid.NewGuid(),
                DocumentName = "Tài liệu lỗi",
                LinkUrl = "https://internal.example/fail",
                Status = DocumentStatus.FAILED,
                IsActive = true,
                ErrorMessage = "Internal HTTP 500 stacktrace"
            },
            new Document
            {
                Id = Guid.NewGuid(),
                DocumentName = "Tài liệu đã tắt",
                LinkUrl = "https://example.com/inactive.pdf",
                Status = DocumentStatus.INDEXED,
                IsActive = false
            });
        await ctx.SaveChangesAsync();

        var handler = new GetDocumentsQueryHandler(BuildUnitOfWork(ctx));
        var publicRes = await handler.Handle(
            new GetDocumentsQuery(new DocumentQueryFilter { ActiveOnly = false, Status = DocumentStatus.FAILED }, IncludeInternalDetails: false),
            CancellationToken.None);

        publicRes.TotalCount.Should().Be(1);
        publicRes.Items.Should().ContainSingle(d => d.DocumentName == "Tài liệu công khai");
        publicRes.Items[0].LinkUrl.Should().BeEmpty();
        publicRes.Items[0].CreatedBy.Should().BeNull();
        publicRes.Items[0].ErrorMessage.Should().BeNull();
    }

    [Fact]
    public async Task ExportDocumentsQueryHandler_ShouldExportMoreThan100Rows()
    {
        await using var ctx = TestTrustSimDbContext.CreateInMemory();
        var docs = Enumerable.Range(1, 120).Select(i => new Document
        {
            Id = Guid.NewGuid(),
            DocumentName = $"Policy {i:000}",
            LinkUrl = $"https://example.com/doc/{i}.pdf",
            DocumentType = DocumentType.GENERAL,
            Status = DocumentStatus.INDEXED
        });
        await ctx.Documents.AddRangeAsync(docs);
        await ctx.SaveChangesAsync();

        IReadOnlyList<DocumentExcelExportRow>? capturedRows = null;
        var excelMock = new Mock<IExcelService>();
        excelMock
            .Setup(e => e.WriteExcelAsync(It.IsAny<IEnumerable<DocumentExcelExportRow>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<DocumentExcelExportRow>, string, CancellationToken>((r, _, _) => capturedRows = r.ToList())
            .ReturnsAsync(new byte[] { 1, 2, 3 });

        var handler = new ExportDocumentsQueryHandler(BuildUnitOfWork(ctx), excelMock.Object);
        var bytes = await handler.Handle(new ExportDocumentsQuery(new DocumentQueryFilter()), CancellationToken.None);

        bytes.Should().NotBeEmpty();
        capturedRows.Should().NotBeNull();
        capturedRows!.Count.Should().Be(120);
    }

    [Fact]
    public async Task WebCrawlerService_ExtractTextFromDocxStream_ShouldExtractCleanText()
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry("word/document.xml");
            await using var entryStream = entry.Open();
            var xml = """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  <w:body>
                    <w:p><w:r><w:t>Quy tắc phong thủy SIM số đẹp TrustSim</w:t></w:r></w:p>
                    <w:p><w:r><w:t>Số 88 tượng trưng cho đại phát tài lộc.</w:t></w:r></w:p>
                  </w:body>
                </w:document>
                """;
            var bytes = Encoding.UTF8.GetBytes(xml);
            await entryStream.WriteAsync(bytes);
        }
        ms.Position = 0;

        var crawler = new WebCrawlerService(
            new HttpClient(),
            Options.Create(new GeminiSettings()),
            NullLogger<WebCrawlerService>.Instance);

        var extracted = await crawler.ExtractTextFromStreamAsync(ms, "phongthuy.docx");

        extracted.Should().Contain("Quy tắc phong thủy SIM số đẹp TrustSim");
        extracted.Should().Contain("Số 88 tượng trưng cho đại phát tài lộc.");
    }

    [Fact]
    public void TextChunkerService_SingleLargeParagraphWithoutDoubleNewline_ShouldSplitWithinChunkSize()
    {
        var words = Enumerable.Range(1, 1500).Select(i => $"word{i}");
        var hugeSingleParagraph = string.Join(" ", words);

        var chunker = new TextChunkerService();
        var chunks = chunker.ChunkText(hugeSingleParagraph, chunkSize: 600, overlapSize: 100, documentName: "LargeDoc");

        chunks.Count.Should().BeGreaterThanOrEqualTo(3);
        foreach (var chunk in chunks)
        {
            var count = chunk.Content.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            count.Should().BeLessThanOrEqualTo(600);
        }
    }

    [Fact]
    public async Task DocumentIngestionService_ShouldBatch50ChunksAndBumpCorpusVersion()
    {
        await using var ctx = TestTrustSimDbContext.CreateInMemory();
        var doc = new Document
        {
            Id = Guid.NewGuid(),
            DocumentName = "Large Policy",
            LinkUrl = "uploaded://large.txt",
            Status = DocumentStatus.PENDING
        };
        await ctx.Documents.AddAsync(doc);
        await ctx.SaveChangesAsync();

        var largeText = string.Join("\n\n", Enumerable.Range(1, 120).Select(i => string.Join(" ", Enumerable.Repeat($"token{i}", 600))));
        var crawlerMock = new Mock<IWebCrawlerService>();
        crawlerMock
            .Setup(c => c.ExtractTextFromStreamAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(largeText);

        var batchSizes = new List<int>();
        var embMock = new Mock<IGeminiEmbeddingService>();
        embMock
            .Setup(e => e.GetEmbeddingsBatchStrictAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<string>, CancellationToken>((texts, _) => batchSizes.Add(texts.Count))
            .ReturnsAsync((IReadOnlyList<string> texts, CancellationToken _) =>
                texts.Select(_ => (ReadOnlyMemory<float>)new float[2048]).ToList());

        var cache = new RedisAndMemoryAiCacheService(
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new GeminiSettings()),
            NullLogger<RedisAndMemoryAiCacheService>.Instance);

        var service = new DocumentIngestionService(
            new DocumentRepository(ctx),
            new DocumentChunkRepository(ctx),
            crawlerMock.Object,
            new TextChunkerService(),
            embMock.Object,
            BuildUnitOfWork(ctx),
            NullLogger<DocumentIngestionService>.Instance,
            cache);

        await using var dummyStream = new MemoryStream(Encoding.UTF8.GetBytes("dummy"));
        await service.IngestDocumentFromStreamAsync(doc.Id, dummyStream, "large.txt");

        var saved = await ctx.Documents.SingleAsync(d => d.Id == doc.Id);
        saved.Status.Should().Be(DocumentStatus.INDEXED);
        batchSizes.Should().AllSatisfy(s => s.Should().BeLessThanOrEqualTo(10));
        batchSizes.Count.Should().BeGreaterThanOrEqualTo(12);
        (await cache.GetRagCorpusVersionAsync()).Should().Be(1);
    }

    [Fact]
    public async Task GeminiEmbeddingService_WhenRateLimited429_ShouldRetryAndSucceed()
    {
        var callCount = 0;
        var handler = new StubHttpMessageHandler(_ =>
        {
            callCount++;
            if (callCount == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":{"code":429,"details":[{"retryDelay":"1s"}]}}""", Encoding.UTF8, "application/json")
                };
            }

            var vecJson = "[" + string.Join(",", Enumerable.Repeat("0.1", 4)) + "]";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"data\":[{{\"index\":0,\"embedding\":{vecJson}}}]}}", Encoding.UTF8, "application/json")
            };
        });

        var svc = new GeminiEmbeddingService(
            new HttpClient(handler),
            Options.Create(new GeminiSettings { ApiKey = "test-api-key-123456", EmbeddingDimension = 4 }),
            NullLogger<GeminiEmbeddingService>.Instance);

        var vectors = await svc.GetEmbeddingsBatchStrictAsync(new[] { "hello" });

        callCount.Should().Be(2);
        vectors.Should().HaveCount(1);
    }

    [Fact]
    public void SafeUrlValidatorAndIngestValidator_ShouldBlockSsrfAndOverlength()
    {
        SafeUrlValidator.IsSafeHttpUrlSyntax("https://docs.google.com/document/d/abc/edit").Should().BeTrue();
        SafeUrlValidator.IsSafeHttpUrlSyntax("http://127.0.0.1:5130/health").Should().BeFalse();
        SafeUrlValidator.IsSafeHttpUrlSyntax("http://169.254.169.254/latest/meta-data/").Should().BeFalse();
        SafeUrlValidator.IsSafeHttpUrlSyntax("http://localhost:9000/bucket").Should().BeFalse();
        SafeUrlValidator.IsSafeHttpUrlSyntax("file:///etc/passwd").Should().BeFalse();

        var validator = new IngestDocumentCommandValidator();
        validator.Validate(new IngestDocumentCommand(new string('a', 251), "https://example.com/doc")).IsValid.Should().BeFalse();
        validator.Validate(new IngestDocumentCommand("Valid", "http://127.0.0.1/secret")).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task ReingestDocumentCommandHandler_ShouldRejectUploadedUrlAndPreventDuplicateEnqueue()
    {
        await using var ctx = TestTrustSimDbContext.CreateInMemory();
        var uploadedDoc = new Document
        {
            Id = Guid.NewGuid(),
            DocumentName = "Local Upload",
            LinkUrl = "uploaded://123_test.pdf",
            Status = DocumentStatus.FAILED
        };
        var urlDoc = new Document
        {
            Id = Guid.NewGuid(),
            DocumentName = "Remote Url",
            LinkUrl = "https://example.com/guide.pdf",
            Status = DocumentStatus.FAILED
        };
        await ctx.Documents.AddRangeAsync(uploadedDoc, urlDoc);
        await ctx.SaveChangesAsync();

        var queue = new DocumentIngestionQueue { HasActiveWorker = true };
        var handler = new ReingestDocumentCommandHandler(BuildUnitOfWork(ctx), queue);

        Func<Task> uploadedAct = () => handler.Handle(new ReingestDocumentCommand(uploadedDoc.Id), CancellationToken.None);
        await uploadedAct.Should().ThrowAsync<BadRequestException>();

        var res1 = await handler.Handle(new ReingestDocumentCommand(urlDoc.Id), CancellationToken.None);
        res1.Status.Should().Be(DocumentStatus.PENDING);

        Func<Task> duplicateAct = () => handler.Handle(new ReingestDocumentCommand(urlDoc.Id), CancellationToken.None);
        await duplicateAct.Should().ThrowAsync<BadRequestException>();
    }

    [Fact]
    public async Task DocumentIngestionBackgroundWorker_ShouldRecoverStuckDocsAndCleanupTempFile()
    {
        var dbName = $"worker-test-{Guid.NewGuid():N}";
        await using var setupCtx = TestTrustSimDbContext.CreateInMemory(dbName);
        var stuckId = Guid.NewGuid();
        var uploadId = Guid.NewGuid();

        await setupCtx.Documents.AddRangeAsync(
            new Document { Id = stuckId, DocumentName = "Stuck", LinkUrl = "https://example.com/stuck.pdf", Status = DocumentStatus.PROCESSING },
            new Document { Id = uploadId, DocumentName = "Upload", LinkUrl = "uploaded://u.txt", Status = DocumentStatus.PENDING });
        await setupCtx.SaveChangesAsync();

        var tempFile = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempFile, "hello world");

        var ingestionMock = new Mock<IDocumentIngestionService>();
        ingestionMock
            .Setup(s => s.IngestDocumentFromStreamAsync(uploadId, It.IsAny<Stream>(), "u.txt", It.IsAny<CancellationToken>()))
            .Returns(async (Guid id, Stream _, string _, CancellationToken ct) =>
            {
                await using var innerCtx = TestTrustSimDbContext.CreateInMemory(dbName);
                var d = await innerCtx.Documents.SingleAsync(x => x.Id == id, ct);
                d.Status = DocumentStatus.INDEXED;
                await innerCtx.SaveChangesAsync(ct);
            });

        var queue = new DocumentIngestionQueue();
        var services = new ServiceCollection();
        services.AddScoped(_ => TestTrustSimDbContext.CreateInMemory(dbName));
        services.AddScoped<IDocumentRepository>(sp => new DocumentRepository(sp.GetRequiredService<TestTrustSimDbContext>()));
        services.AddScoped<IUnitOfWork>(sp => BuildUnitOfWork(sp.GetRequiredService<TestTrustSimDbContext>()));
        services.AddScoped(_ => ingestionMock.Object);
        await using var provider = services.BuildServiceProvider();

        var worker = new DocumentIngestionBackgroundWorker(
            queue,
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<DocumentIngestionBackgroundWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        queue.TryEnqueueTempFile(uploadId, tempFile, "u.txt").Should().BeTrue();

        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(50);
            if (!File.Exists(tempFile) && !queue.IsQueuedOrProcessing(uploadId))
            {
                break;
            }
        }

        await worker.StopAsync(CancellationToken.None);

        await using var verifyCtx = TestTrustSimDbContext.CreateInMemory(dbName);
        var recovered = await verifyCtx.Documents.SingleAsync(d => d.Id == stuckId);
        var uploaded = await verifyCtx.Documents.SingleAsync(d => d.Id == uploadId);

        recovered.Status.Should().Be(DocumentStatus.FAILED);
        uploaded.Status.Should().Be(DocumentStatus.INDEXED);
        File.Exists(tempFile).Should().BeFalse();
    }

    private static IUnitOfWork BuildUnitOfWork(TrustSimDbContext ctx)
    {
        var spMock = new Mock<IServiceProvider>();
        spMock.Setup(s => s.GetService(typeof(IDocumentRepository))).Returns(new DocumentRepository(ctx));
        spMock.Setup(s => s.GetService(typeof(IDocumentChunkRepository))).Returns(new DocumentChunkRepository(ctx));
        spMock.Setup(s => s.GetService(typeof(IAuditLogRepository))).Returns(new AuditLogRepository(ctx));
        spMock.Setup(s => s.GetService(typeof(IUserAccountRepository))).Returns(new UserAccountRepository(ctx));
        return new UnitOfWork(ctx, spMock.Object);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
