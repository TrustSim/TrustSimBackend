using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Ai.DTOs.Requests;
using TrustSimBackend.Application.Features.Ai.DTOs.Responses;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Infrastructure.Services.Ai;

/// <summary>
/// Kênh tiến trình theo phạm vi Scoped gắn với từng phiên chạy nền của <c>EvaluateSimPriceCommandHandler</c>.
/// </summary>
public class ScopedSimValuationProgressSink : ISimValuationProgressSink
{
    private Func<SimValuationProgressEvent, Task>? _handler;

    public void Attach(Func<SimValuationProgressEvent, Task> handler) => _handler = handler;

    public Task ReportAsync(SimValuationProgressEvent progressEvent, CancellationToken cancellationToken = default)
    {
        return _handler != null ? _handler(progressEvent) : Task.CompletedTask;
    }
}

/// <summary>
/// Điều phối tác vụ định giá SIM chạy nền:
/// - Stream tiến trình từng giai đoạn qua SSE (<c>StreamJobEventsAsync</c>).
/// - Tiếp tục chạy tới khi hoàn tất kể cả khi client ngắt kết nối SSE, lưu kết quả vào Cache L1/L2 (2 giờ).
/// - Gửi thông báo In-App + SignalR Real-time (<c>SIM_VALUATION_COMPLETED</c>) để người dùng quay lại xem.
/// </summary>
public class SimValuationJobCoordinator : ISimValuationJobCoordinator
{
    private const string JobCachePrefix = "trustsim:ai:val_job:";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SimValuationJobCoordinator> _logger;
    private readonly TimeSpan _jobCacheTtl;
    private readonly TimeSpan _inMemoryRetention;
    private readonly TimeSpan _jobExecutionTimeout;
    private readonly ConcurrentDictionary<Guid, ActiveValuationJob> _activeJobs = new();

    private sealed class ActiveValuationJob
    {
        public object SyncLock { get; } = new();
        public Guid? OwnerUserId { get; set; }
        public SimValuationJobStatusDto Status { get; set; } = new();
        public List<SimValuationProgressEvent> History { get; } = new();
        public List<Channel<SimValuationProgressEvent>> Subscribers { get; } = new();
        public bool IsTerminal { get; set; }
    }

    private sealed class CachedValuationJobRecord
    {
        public SimValuationJobStatusDto Status { get; set; } = new();
        public Guid? OwnerUserId { get; set; }
    }

    public SimValuationJobCoordinator(
        IServiceScopeFactory scopeFactory,
        IOptions<SimValuationOptions> valuationOptions,
        ILogger<SimValuationJobCoordinator> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        var opts = valuationOptions.Value;
        _jobCacheTtl = TimeSpan.FromHours(opts.JobCacheTtlHours > 0 ? opts.JobCacheTtlHours : 2);
        _inMemoryRetention = TimeSpan.FromMinutes(opts.JobInMemoryRetentionMinutes > 0 ? opts.JobInMemoryRetentionMinutes : 30);
        _jobExecutionTimeout = TimeSpan.FromSeconds(opts.JobExecutionTimeoutSeconds > 0 ? opts.JobExecutionTimeoutSeconds : 120);
    }

    public async Task<SimValuationJobStatusDto> StartJobAsync(
        Guid? simNumberId,
        string? phoneNumber,
        Guid? currentUserId,
        CancellationToken cancellationToken = default)
    {
        if ((!simNumberId.HasValue || simNumberId.Value == Guid.Empty) && string.IsNullOrWhiteSpace(phoneNumber))
        {
            throw new BadRequestException("Vui lòng cung cấp simNumberId hoặc chuỗi số điện thoại phoneNumber để định giá.");
        }

        PruneExpiredJobs();

        var jobId = Guid.NewGuid();
        var cleanPhone = phoneNumber?.Trim();
        var initialStatus = new SimValuationJobStatusDto
        {
            JobId = jobId,
            SimNumberId = simNumberId != Guid.Empty ? simNumberId : null,
            PhoneNumber = cleanPhone,
            Status = "PROCESSING",
            CurrentStep = 0,
            TotalSteps = 5,
            CurrentStage = "QUEUED",
            StatusMessage = "Đã khởi tạo tác vụ định giá SIM. Bạn có thể theo dõi trực tiếp hoặc quay lại khi có thông báo.",
            CreatedAtUtc = DateTime.UtcNow
        };

        var normalizedOwnerId = currentUserId.HasValue && currentUserId.Value != Guid.Empty
            ? currentUserId.Value
            : (Guid?)null;

        var job = new ActiveValuationJob
        {
            OwnerUserId = normalizedOwnerId,
            Status = initialStatus
        };
        var startEvent = new SimValuationProgressEvent
        {
            EventType = "job",
            JobId = jobId,
            Stage = "QUEUED",
            Step = 0,
            TotalSteps = 5,
            Message = initialStatus.StatusMessage,
            TimestampUtc = initialStatus.CreatedAtUtc,
            PartialData = new { jobId, phoneNumber = cleanPhone, simNumberId = initialStatus.SimNumberId }
        };
        job.History.Add(startEvent);
        _activeJobs[jobId] = job;

        await PersistJobStatusBestEffortAsync(initialStatus, normalizedOwnerId, cancellationToken);

        _ = Task.Run(() => ExecuteBackgroundJobAsync(job, simNumberId, cleanPhone, currentUserId), CancellationToken.None);

        return initialStatus;
    }

    public async Task EnsureJobAccessAsync(
        Guid jobId,
        Guid? callerUserId,
        bool isAdmin,
        CancellationToken cancellationToken = default)
    {
        bool exists = false;
        Guid? ownerUserId = null;

        if (_activeJobs.TryGetValue(jobId, out var activeJob))
        {
            exists = true;
            ownerUserId = activeJob.OwnerUserId;
        }
        else
        {
            var cachedRecord = await GetCachedJobRecordAsync(jobId, cancellationToken);
            if (cachedRecord != null)
            {
                exists = true;
                ownerUserId = cachedRecord.OwnerUserId;
            }
        }

        if (!exists)
        {
            throw new NotFoundException($"Không tìm thấy phiên định giá SIM với mã {jobId} hoặc phiên đã hết hạn.");
        }

        if (ownerUserId.HasValue)
        {
            if (!callerUserId.HasValue || callerUserId.Value == Guid.Empty)
            {
                throw new UnauthorizedException("Vui lòng đăng nhập để truy cập phiên định giá SIM này.");
            }

            if (!isAdmin && ownerUserId.Value != callerUserId.Value)
            {
                throw new ForbiddenAccessException("Bạn không có quyền truy cập phiên định giá SIM của tài khoản khác.");
            }
        }
    }

    public async IAsyncEnumerable<SimValuationProgressEvent> StreamJobEventsAsync(
        Guid jobId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!_activeJobs.TryGetValue(jobId, out var job))
        {
            var cached = await GetJobStatusAsync(jobId, cancellationToken);
            if (cached == null)
            {
                yield return new SimValuationProgressEvent
                {
                    EventType = "error",
                    JobId = jobId,
                    Stage = "FAILED",
                    Step = 0,
                    TotalSteps = 5,
                    Message = "Không tìm thấy phiên định giá hoặc phiên đã hết hạn.",
                    ErrorMessage = $"Không tìm thấy tác vụ định giá ID {jobId}."
                };
                yield break;
            }

            if (cached.Status == "COMPLETED" && cached.Result != null)
            {
                yield return new SimValuationProgressEvent
                {
                    EventType = "completed",
                    JobId = jobId,
                    Stage = "COMPLETED",
                    Step = 5,
                    TotalSteps = 5,
                    Message = cached.StatusMessage,
                    TimestampUtc = cached.CompletedAtUtc ?? DateTime.UtcNow,
                    Result = cached.Result
                };
            }
            else if (cached.Status == "FAILED")
            {
                yield return new SimValuationProgressEvent
                {
                    EventType = "error",
                    JobId = jobId,
                    Stage = "FAILED",
                    Step = cached.CurrentStep,
                    TotalSteps = cached.TotalSteps,
                    Message = cached.StatusMessage,
                    ErrorMessage = cached.ErrorMessage ?? "Tác vụ định giá thất bại."
                };
            }
            yield break;
        }

        List<SimValuationProgressEvent> snapshot;
        Channel<SimValuationProgressEvent>? channel = null;
        bool alreadyTerminal;

        lock (job.SyncLock)
        {
            snapshot = job.History.ToList();
            alreadyTerminal = job.IsTerminal;
            if (!alreadyTerminal)
            {
                channel = Channel.CreateUnbounded<SimValuationProgressEvent>(new UnboundedChannelOptions
                {
                    SingleReader = true,
                    SingleWriter = false
                });
                job.Subscribers.Add(channel);
            }
        }

        try
        {
            foreach (var past in snapshot)
            {
                if (cancellationToken.IsCancellationRequested) yield break;
                yield return past;
            }

            if (alreadyTerminal || channel == null)
            {
                yield break;
            }

            while (await channel.Reader.WaitToReadAsync(cancellationToken))
            {
                while (channel.Reader.TryRead(out var liveEvent))
                {
                    yield return liveEvent;
                    if (liveEvent.EventType is "completed" or "error")
                    {
                        yield break;
                    }
                }
            }
        }
        finally
        {
            if (channel != null)
            {
                lock (job.SyncLock)
                {
                    job.Subscribers.Remove(channel);
                }
                channel.Writer.TryComplete();
            }
        }
    }

    public async Task<SimValuationJobStatusDto?> GetJobStatusAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        if (_activeJobs.TryGetValue(jobId, out var job))
        {
            lock (job.SyncLock)
            {
                return new SimValuationJobStatusDto
                {
                    JobId = job.Status.JobId,
                    SimNumberId = job.Status.SimNumberId,
                    PhoneNumber = job.Status.PhoneNumber,
                    Status = job.Status.Status,
                    CurrentStep = job.Status.CurrentStep,
                    TotalSteps = job.Status.TotalSteps,
                    CurrentStage = job.Status.CurrentStage,
                    StatusMessage = job.Status.StatusMessage,
                    CreatedAtUtc = job.Status.CreatedAtUtc,
                    CompletedAtUtc = job.Status.CompletedAtUtc,
                    Result = job.Status.Result,
                    ErrorMessage = job.Status.ErrorMessage
                };
            }
        }

        var cachedRecord = await GetCachedJobRecordAsync(jobId, cancellationToken);
        return cachedRecord?.Status;
    }

    private async Task<CachedValuationJobRecord?> GetCachedJobRecordAsync(Guid jobId, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var cache = scope.ServiceProvider.GetService<IAiCacheService>();
            if (cache == null) return null;

            var cached = await cache.GetAsync<CachedValuationJobRecord>($"{JobCachePrefix}{jobId}", cancellationToken);
            if (cached.Found && cached.Value != null && cached.Value.Status.JobId != Guid.Empty)
            {
                return cached.Value;
            }

            var legacy = await cache.GetAsync<SimValuationJobStatusDto>($"{JobCachePrefix}{jobId}", cancellationToken);
            return legacy.Found && legacy.Value != null
                ? new CachedValuationJobRecord { Status = legacy.Value, OwnerUserId = null }
                : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task ExecuteBackgroundJobAsync(
        ActiveValuationJob job,
        Guid? simNumberId,
        string? phoneNumber,
        Guid? currentUserId)
    {
        var jobId = job.Status.JobId;
        using var jobCts = new CancellationTokenSource(_jobExecutionTimeout);

        try
        {
            using var scope = _scopeFactory.CreateScope();
            if (scope.ServiceProvider.GetService<ISimValuationProgressSink>() is ScopedSimValuationProgressSink sink)
            {
                sink.Attach(ev =>
                {
                    ev.JobId = jobId;
                    PublishEvent(job, ev, isTerminal: false);
                    return Task.CompletedTask;
                });
            }

            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
            var result = await mediator.Send(
                new EvaluateSimPriceCommand(simNumberId, phoneNumber, currentUserId),
                jobCts.Token);

            result.JobId = jobId;

            var completedAt = DateTime.UtcNow;
            var completedEvent = new SimValuationProgressEvent
            {
                EventType = "completed",
                JobId = jobId,
                Stage = "COMPLETED",
                Step = 5,
                TotalSteps = 5,
                Message = $"Hoàn tất thẩm định SIM {result.FormattedNumber}: {result.SuggestedPrice:N0} VNĐ",
                TimestampUtc = completedAt,
                Result = result
            };

            lock (job.SyncLock)
            {
                job.Status.Status = "COMPLETED";
                job.Status.CurrentStep = 5;
                job.Status.CurrentStage = "COMPLETED";
                job.Status.StatusMessage = completedEvent.Message;
                job.Status.CompletedAtUtc = completedAt;
                job.Status.Result = result;
                job.Status.PhoneNumber = result.PhoneNumber;
                job.Status.SimNumberId = result.SimNumberId;
            }

            await PersistJobStatusBestEffortAsync(job.Status, job.OwnerUserId, CancellationToken.None);
            await DispatchCompletionNotificationAsync(scope.ServiceProvider, currentUserId, jobId, result);
            PublishEvent(job, completedEvent, isTerminal: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[SIM-VALUATION-JOB] Lỗi khi xử lý job định giá {JobId}: {Msg}", jobId, ex.Message);

            var failedAt = DateTime.UtcNow;
            var errorEvent = new SimValuationProgressEvent
            {
                EventType = "error",
                JobId = jobId,
                Stage = "FAILED",
                Step = job.Status.CurrentStep,
                TotalSteps = 5,
                Message = $"Định giá SIM thất bại: {ex.Message}",
                TimestampUtc = failedAt,
                ErrorMessage = ex.Message
            };

            lock (job.SyncLock)
            {
                job.Status.Status = "FAILED";
                job.Status.CurrentStage = "FAILED";
                job.Status.StatusMessage = errorEvent.Message;
                job.Status.CompletedAtUtc = failedAt;
                job.Status.ErrorMessage = ex.Message;
            }

            await PersistJobStatusBestEffortAsync(job.Status, job.OwnerUserId, CancellationToken.None);
            await DispatchFailureNotificationAsync(currentUserId, jobId, phoneNumber, ex.Message);
            PublishEvent(job, errorEvent, isTerminal: true);
        }
    }

    private void PublishEvent(ActiveValuationJob job, SimValuationProgressEvent ev, bool isTerminal)
    {
        List<Channel<SimValuationProgressEvent>> subscribers;
        lock (job.SyncLock)
        {
            if (job.IsTerminal) return;

            if (!isTerminal && ev.EventType == "stage")
            {
                job.Status.CurrentStep = ev.Step;
                job.Status.CurrentStage = ev.Stage;
                job.Status.StatusMessage = ev.Message;
            }

            job.History.Add(ev);
            if (isTerminal)
            {
                job.IsTerminal = true;
            }
            subscribers = job.Subscribers.ToList();
        }

        foreach (var ch in subscribers)
        {
            ch.Writer.TryWrite(ev);
            if (isTerminal)
            {
                ch.Writer.TryComplete();
            }
        }
    }

    private async Task PersistJobStatusBestEffortAsync(SimValuationJobStatusDto status, Guid? ownerUserId, CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var cache = scope.ServiceProvider.GetService<IAiCacheService>();
            if (cache != null)
            {
                var record = new CachedValuationJobRecord
                {
                    Status = status,
                    OwnerUserId = ownerUserId
                };
                await cache.SetAsync($"{JobCachePrefix}{status.JobId}", record, _jobCacheTtl, ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("[SIM-VALUATION-JOB] Không lưu được cache trạng thái job {JobId}: {Msg}", status.JobId, ex.Message);
        }
    }

    private async Task DispatchCompletionNotificationAsync(
        IServiceProvider scopedServices,
        Guid? userId,
        Guid jobId,
        SimValuationResponseDto result)
    {
        if (!userId.HasValue || userId.Value == Guid.Empty)
        {
            return;
        }

        try
        {
            var notifService = scopedServices.GetService<INotificationService>();
            if (notifService == null) return;

            string title = $"Định giá SIM hoàn tất: {result.FormattedNumber}";
            string content = $"Giá P2P đề xuất: {result.SuggestedPrice:N0} VNĐ (Nhịp {result.SelectedRhythmValue}). Nhấn để quay lại xem giải trình chi tiết.";
            string actionUrl = $"/ai_studio.html?valuationJobId={jobId}&phone={Uri.EscapeDataString(result.PhoneNumber)}";
            Guid refId = result.ValuationId != Guid.Empty ? result.ValuationId : jobId;

            await notifService.SendNotificationAsync(
                userId.Value,
                NotificationType.SIM_VALUATION_COMPLETED,
                title,
                content,
                actionUrl: actionUrl,
                referenceType: "SimValuation",
                referenceId: refId,
                metadata: new
                {
                    jobId,
                    valuationId = result.ValuationId,
                    simNumberId = result.SimNumberId,
                    phoneNumber = result.PhoneNumber,
                    formattedNumber = result.FormattedNumber,
                    suggestedPrice = result.SuggestedPrice,
                    minPrice = result.MinPrice,
                    maxPrice = result.MaxPrice,
                    baselinePrice = result.BaselinePrice,
                    selectedRhythmValue = result.SelectedRhythmValue
                },
                sendEmail: false,
                cancellationToken: CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SIM-VALUATION-JOB] Gửi thông báo hoàn tất định giá thất bại cho User {UserId}, Job {JobId}", userId, jobId);
        }
    }

    private async Task DispatchFailureNotificationAsync(Guid? userId, Guid jobId, string? phoneNumber, string errorMessage)
    {
        if (!userId.HasValue || userId.Value == Guid.Empty)
        {
            return;
        }

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var notifService = scope.ServiceProvider.GetService<INotificationService>();
            if (notifService == null) return;

            await notifService.SendNotificationAsync(
                userId.Value,
                NotificationType.SIM_VALUATION_FAILED,
                $"Định giá SIM {(string.IsNullOrWhiteSpace(phoneNumber) ? "" : phoneNumber + " ")}không thành công",
                errorMessage,
                actionUrl: $"/ai_studio.html?valuationJobId={jobId}",
                referenceType: "SimValuation",
                referenceId: jobId,
                metadata: new { jobId, phoneNumber, errorMessage },
                sendEmail: false,
                cancellationToken: CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SIM-VALUATION-JOB] Gửi thông báo lỗi định giá thất bại cho User {UserId}, Job {JobId}", userId, jobId);
        }
    }

    private void PruneExpiredJobs()
    {
        var cutoff = DateTime.UtcNow - _inMemoryRetention;
        foreach (var kvp in _activeJobs)
        {
            if (kvp.Value.IsTerminal && (kvp.Value.Status.CompletedAtUtc ?? kvp.Value.Status.CreatedAtUtc) < cutoff)
            {
                _activeJobs.TryRemove(kvp.Key, out _);
            }
        }
    }
}
