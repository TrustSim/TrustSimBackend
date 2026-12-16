using System.Collections.Concurrent;
using System.Threading.Channels;
using TrustSimBackend.Application.Common.Interfaces;

namespace TrustSimBackend.Infrastructure.Workers.Ai;

/// <summary>
/// Hàng đợi in-memory dựa trên System.Threading.Channels kết hợp theo dõi ID đang xử lý để chống enqueue trùng lặp.
/// </summary>
public sealed class DocumentIngestionQueue : IDocumentIngestionQueue
{
    private readonly Channel<DocumentIngestionJob> _channel = Channel.CreateUnbounded<DocumentIngestionJob>(
        new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false
        });

    private readonly ConcurrentDictionary<Guid, byte> _activeDocumentIds = new();
    private int _hasActiveWorker;

    public bool HasActiveWorker
    {
        get => Volatile.Read(ref _hasActiveWorker) == 1;
        set => Interlocked.Exchange(ref _hasActiveWorker, value ? 1 : 0);
    }

    public bool TryEnqueueUrl(Guid documentId)
    {
        return TryEnqueueInternal(new DocumentIngestionJob(documentId));
    }

    public bool TryEnqueueTempFile(Guid documentId, string tempFilePath, string originalFileName)
    {
        return TryEnqueueInternal(new DocumentIngestionJob(documentId, tempFilePath, originalFileName));
    }

    public bool IsQueuedOrProcessing(Guid documentId)
    {
        return _activeDocumentIds.ContainsKey(documentId);
    }

    public ValueTask<DocumentIngestionJob> DequeueAsync(CancellationToken cancellationToken)
    {
        return _channel.Reader.ReadAsync(cancellationToken);
    }

    public void MarkCompleted(Guid documentId)
    {
        _activeDocumentIds.TryRemove(documentId, out _);
    }

    private bool TryEnqueueInternal(DocumentIngestionJob job)
    {
        if (!_activeDocumentIds.TryAdd(job.DocumentId, 0))
        {
            return false;
        }

        if (!_channel.Writer.TryWrite(job))
        {
            _activeDocumentIds.TryRemove(job.DocumentId, out _);
            return false;
        }

        return true;
    }
}
