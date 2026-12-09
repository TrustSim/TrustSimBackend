using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Npgsql;
using NpgsqlTypes;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;
using AuctionEntity = TrustSimBackend.Domain.Entities.Auctions.Auction;

namespace TrustSimBackend.Infrastructure.Persistence.Repositories;

/// <summary>
/// Triển khai các primitive nguyên tử (CAS/lock), audit append-only, durable outbox
/// và truy vấn hàng đợi 4 view cho luồng duyệt TransferProof.
/// </summary>
public class TransferProofReviewRepository : ITransferProofReviewRepository
{
    private readonly TrustSimDbContext _dbContext;
    private static readonly SemaphoreSlim InMemoryCasLock = new(1, 1);
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> InMemoryTradeLocks = new();

    public TransferProofReviewRepository(TrustSimDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<bool> TryAcquireTradeLockAsync(Guid tradeId, CancellationToken cancellationToken = default)
    {
        if (_dbContext.Database.IsRelational())
        {
            var entityType = _dbContext.Model.FindEntityType(typeof(TradeTransaction))
                ?? throw new InvalidOperationException("Không tìm thấy EF Core metadata cho TradeTransaction.");
            var tableName = entityType.GetTableName() ?? "trade_transactions";
            var schema = entityType.GetSchema();
            var storeObject = StoreObjectIdentifier.Table(tableName, schema);
            var idCol = entityType.FindProperty(nameof(TradeTransaction.Id))?.GetColumnName(storeObject) ?? "id";
            var qualifiedTable = FormatTable(tableName, schema);

            var sql = $"SELECT \"{idCol}\" FROM {qualifiedTable} WHERE \"{idCol}\" = @p0 FOR UPDATE";
            var param = new NpgsqlParameter("p0", NpgsqlDbType.Uuid) { Value = tradeId };
            var rows = await _dbContext.Database.SqlQueryRaw<Guid>(sql, param).ToListAsync(cancellationToken);
            await _dbContext.EnsureTradeNotHeldAsync(tradeId, cancellationToken);
            return rows.Count > 0;
        }

        var exists = await _dbContext.TradeTransactions.AsNoTracking().AnyAsync(t => t.Id == tradeId, cancellationToken);
        await _dbContext.EnsureTradeNotHeldAsync(tradeId, cancellationToken);
        return exists;
    }

    public async Task<TransferProofAtomicTransitionResult> TryClaimAsync(
        Guid proofId,
        long expectedVersion,
        Guid actorUserId,
        string actorDisplayName,
        DateTime claimedAtUtc,
        DateTime reviewDueAtUtc,
        CancellationToken cancellationToken = default)
    {
        var utcClaimed = EnsureUtc(claimedAtUtc);
        var utcDue = EnsureUtc(reviewDueAtUtc);
        var newVersion = expectedVersion + 1;

        if (_dbContext.Database.IsRelational())
        {
            var (table, cols) = ResolveTransferProofMapping(_dbContext.Model);
            var (auctionTable, auctionCols) = ResolveAuctionMapping(_dbContext.Model);

            var auctionId = await _dbContext.TransferProofs
                .AsNoTracking()
                .Where(p => p.Id == proofId)
                .Select(p => (Guid?)p.AuctionId)
                .FirstOrDefaultAsync(cancellationToken);

            if (!auctionId.HasValue)
            {
                return new TransferProofAtomicTransitionResult(false, expectedVersion);
            }

            if (_dbContext.Database.CurrentTransaction != null)
            {
                var lockSql = $"SELECT \"{auctionCols.Id}\" FROM {auctionTable} WHERE \"{auctionCols.Id}\" = @p0 FOR UPDATE";
                await _dbContext.Database.SqlQueryRaw<Guid>(
                    lockSql,
                    new NpgsqlParameter("p0", NpgsqlDbType.Uuid) { Value = auctionId.Value })
                    .ToListAsync(cancellationToken);
            }

            var sql = $"""
                UPDATE {table} p
                SET "{cols.AssignedToUserId}" = @p0,
                    "{cols.ClaimedAt}" = @p1,
                    "{cols.ReviewDueAt}" = @p2,
                    "{cols.Version}" = "{cols.Version}" + 1,
                    "{cols.UpdatedDate}" = @p1,
                    "{cols.UpdatedBy}" = @p3
                WHERE p."{cols.Id}" = @p4
                  AND p."{cols.ProofStatus}" = @p5
                  AND p."{cols.AssignedToUserId}" IS NULL
                  AND p."{cols.Version}" = @p6
                  AND EXISTS (
                      SELECT 1
                      FROM {auctionTable} a
                      WHERE a."{auctionCols.Id}" = p."{cols.AuctionId}"
                        AND (a."{auctionCols.AssignedProofReviewerId}" IS NULL OR a."{auctionCols.AssignedProofReviewerId}" = @p0)
                  )
                """;

            var parameters = new object[]
            {
                new NpgsqlParameter("p0", NpgsqlDbType.Uuid) { Value = actorUserId },
                new NpgsqlParameter("p1", NpgsqlDbType.TimestampTz) { Value = utcClaimed },
                new NpgsqlParameter("p2", NpgsqlDbType.TimestampTz) { Value = utcDue },
                new NpgsqlParameter("p3", NpgsqlDbType.Text) { Value = actorDisplayName },
                new NpgsqlParameter("p4", NpgsqlDbType.Uuid) { Value = proofId },
                new NpgsqlParameter("p5", NpgsqlDbType.Varchar) { Value = ProofStatus.PENDING.ToString() },
                new NpgsqlParameter("p6", NpgsqlDbType.Bigint) { Value = expectedVersion }
            };

            var affected = await _dbContext.Database.ExecuteSqlRawAsync(sql, parameters, cancellationToken);
            if (affected != 1)
            {
                return new TransferProofAtomicTransitionResult(false, expectedVersion);
            }

            var syncAuctionSql = $"""
                UPDATE {auctionTable}
                SET "{auctionCols.AssignedProofReviewerId}" = @p0,
                    "{auctionCols.ProofReviewClaimedAt}" = COALESCE("{auctionCols.ProofReviewClaimedAt}", @p1)
                WHERE "{auctionCols.Id}" = @p2
                """;

            await _dbContext.Database.ExecuteSqlRawAsync(
                syncAuctionSql,
                new object[]
                {
                    new NpgsqlParameter("p0", NpgsqlDbType.Uuid) { Value = actorUserId },
                    new NpgsqlParameter("p1", NpgsqlDbType.TimestampTz) { Value = utcClaimed },
                    new NpgsqlParameter("p2", NpgsqlDbType.Uuid) { Value = auctionId.Value }
                },
                cancellationToken);

            var syncSiblingsSql = $"""
                UPDATE {table}
                SET "{cols.AssignedToUserId}" = @p0,
                    "{cols.ClaimedAt}" = @p1,
                    "{cols.ReviewDueAt}" = @p2,
                    "{cols.Version}" = "{cols.Version}" + 1,
                    "{cols.UpdatedDate}" = @p1,
                    "{cols.UpdatedBy}" = @p3
                WHERE "{cols.AuctionId}" = @p4
                  AND "{cols.Id}" <> @p5
                  AND "{cols.ProofStatus}" = @p6
                  AND "{cols.AssignedToUserId}" IS NULL
                """;

            await _dbContext.Database.ExecuteSqlRawAsync(
                syncSiblingsSql,
                new object[]
                {
                    new NpgsqlParameter("p0", NpgsqlDbType.Uuid) { Value = actorUserId },
                    new NpgsqlParameter("p1", NpgsqlDbType.TimestampTz) { Value = utcClaimed },
                    new NpgsqlParameter("p2", NpgsqlDbType.TimestampTz) { Value = utcDue },
                    new NpgsqlParameter("p3", NpgsqlDbType.Text) { Value = actorDisplayName },
                    new NpgsqlParameter("p4", NpgsqlDbType.Uuid) { Value = auctionId.Value },
                    new NpgsqlParameter("p5", NpgsqlDbType.Uuid) { Value = proofId },
                    new NpgsqlParameter("p6", NpgsqlDbType.Varchar) { Value = ProofStatus.PENDING.ToString() }
                },
                cancellationToken);

            DetachTrackedProof(proofId);
            DetachTrackedAuction(auctionId.Value);
            await AppendEventInternalAsync(new TransferProofReviewEvent
            {
                Id = Guid.NewGuid(),
                TransferProofId = proofId,
                ActorUserId = actorUserId,
                ActorDisplayNameSnapshot = Truncate(actorDisplayName, 200),
                Action = TransferProofReviewAction.CLAIMED,
                FromStatus = ProofStatus.PENDING,
                ToStatus = ProofStatus.PENDING,
                FromAssigneeUserId = null,
                ToAssigneeUserId = actorUserId,
                OldReviewDueAt = null,
                NewReviewDueAt = utcDue,
                ProofVersion = newVersion,
                OccurredAtUtc = utcClaimed
            }, cancellationToken);

            return new TransferProofAtomicTransitionResult(true, newVersion);
        }

        await InMemoryCasLock.WaitAsync(cancellationToken);
        try
        {
            var proof = await _dbContext.TransferProofs.FirstOrDefaultAsync(p => p.Id == proofId, cancellationToken);
            if (proof == null || proof.ProofStatus != ProofStatus.PENDING || proof.AssignedToUserId.HasValue || proof.Version != expectedVersion)
            {
                return new TransferProofAtomicTransitionResult(false, proof?.Version ?? expectedVersion);
            }

            var auction = await _dbContext.Auctions.FirstOrDefaultAsync(a => a.Id == proof.AuctionId, cancellationToken);
            if (auction != null && auction.AssignedProofReviewerId.HasValue && auction.AssignedProofReviewerId.Value != actorUserId)
            {
                return new TransferProofAtomicTransitionResult(false, proof.Version);
            }

            proof.AssignedToUserId = actorUserId;
            proof.ClaimedAt = utcClaimed;
            proof.ReviewDueAt = utcDue;
            proof.Version = newVersion;
            proof.UpdatedDate = utcClaimed;
            proof.UpdatedBy = actorDisplayName;

            if (auction != null)
            {
                auction.AssignedProofReviewerId = actorUserId;
                auction.ProofReviewClaimedAt ??= utcClaimed;
            }

            var unassignedSiblings = await _dbContext.TransferProofs
                .Where(p => p.AuctionId == proof.AuctionId
                    && p.Id != proofId
                    && p.ProofStatus == ProofStatus.PENDING
                    && p.AssignedToUserId == null)
                .ToListAsync(cancellationToken);

            foreach (var sibling in unassignedSiblings)
            {
                sibling.AssignedToUserId = actorUserId;
                sibling.ClaimedAt = utcClaimed;
                sibling.ReviewDueAt = utcDue;
                sibling.Version += 1;
                sibling.UpdatedDate = utcClaimed;
                sibling.UpdatedBy = actorDisplayName;
            }

            _dbContext.TransferProofReviewEvents.Add(new TransferProofReviewEvent
            {
                Id = Guid.NewGuid(),
                TransferProofId = proofId,
                ActorUserId = actorUserId,
                ActorDisplayNameSnapshot = Truncate(actorDisplayName, 200),
                Action = TransferProofReviewAction.CLAIMED,
                FromStatus = ProofStatus.PENDING,
                ToStatus = ProofStatus.PENDING,
                FromAssigneeUserId = null,
                ToAssigneeUserId = actorUserId,
                OldReviewDueAt = null,
                NewReviewDueAt = utcDue,
                ProofVersion = newVersion,
                OccurredAtUtc = utcClaimed
            });

            await _dbContext.SaveChangesAsync(cancellationToken);
            return new TransferProofAtomicTransitionResult(true, newVersion);
        }
        finally
        {
            InMemoryCasLock.Release();
        }
    }

    public async Task<TransferProofAtomicTransitionResult> TryReassignAsync(
        Guid proofId,
        long expectedVersion,
        Guid expectedCurrentAssigneeId,
        Guid newAssigneeUserId,
        Guid actorUserId,
        string actorDisplayName,
        string reason,
        DateTime nowUtc,
        DateTime? newReviewDueAtUtc,
        CancellationToken cancellationToken = default)
    {
        var utcNow = EnsureUtc(nowUtc);
        DateTime? utcNewDue = newReviewDueAtUtc.HasValue ? EnsureUtc(newReviewDueAtUtc.Value) : null;
        var newVersion = expectedVersion + 1;

        var currentSnapshot = await _dbContext.TransferProofs
            .AsNoTracking()
            .Where(p => p.Id == proofId)
            .Select(p => new { p.AuctionId, p.ReviewDueAt, p.AssignedToUserId })
            .FirstOrDefaultAsync(cancellationToken);

        if (currentSnapshot == null || currentSnapshot.AssignedToUserId != expectedCurrentAssigneeId)
        {
            return new TransferProofAtomicTransitionResult(false, expectedVersion);
        }

        var oldDueAt = currentSnapshot.ReviewDueAt;
        var effectiveNewDueAt = utcNewDue ?? oldDueAt;

        if (_dbContext.Database.IsRelational())
        {
            var (table, cols) = ResolveTransferProofMapping(_dbContext.Model);
            var (auctionTable, auctionCols) = ResolveAuctionMapping(_dbContext.Model);
            var sql = utcNewDue.HasValue
                ? $"""
                    UPDATE {table}
                    SET "{cols.AssignedToUserId}" = @p0,
                        "{cols.ClaimedAt}" = @p1,
                        "{cols.ReviewDueAt}" = @p2,
                        "{cols.Version}" = "{cols.Version}" + 1,
                        "{cols.UpdatedDate}" = @p1,
                        "{cols.UpdatedBy}" = @p3
                    WHERE "{cols.Id}" = @p4
                      AND "{cols.ProofStatus}" = @p5
                      AND "{cols.AssignedToUserId}" = @p6
                      AND "{cols.AssignedToUserId}" <> @p0
                      AND "{cols.Version}" = @p7
                    """
                : $"""
                    UPDATE {table}
                    SET "{cols.AssignedToUserId}" = @p0,
                        "{cols.ClaimedAt}" = @p1,
                        "{cols.Version}" = "{cols.Version}" + 1,
                        "{cols.UpdatedDate}" = @p1,
                        "{cols.UpdatedBy}" = @p3
                    WHERE "{cols.Id}" = @p4
                      AND "{cols.ProofStatus}" = @p5
                      AND "{cols.AssignedToUserId}" = @p6
                      AND "{cols.AssignedToUserId}" <> @p0
                      AND "{cols.Version}" = @p7
                    """;

            var parameters = utcNewDue.HasValue
                ? new object[]
                {
                    new NpgsqlParameter("p0", NpgsqlDbType.Uuid) { Value = newAssigneeUserId },
                    new NpgsqlParameter("p1", NpgsqlDbType.TimestampTz) { Value = utcNow },
                    new NpgsqlParameter("p2", NpgsqlDbType.TimestampTz) { Value = utcNewDue.Value },
                    new NpgsqlParameter("p3", NpgsqlDbType.Text) { Value = actorDisplayName },
                    new NpgsqlParameter("p4", NpgsqlDbType.Uuid) { Value = proofId },
                    new NpgsqlParameter("p5", NpgsqlDbType.Varchar) { Value = ProofStatus.PENDING.ToString() },
                    new NpgsqlParameter("p6", NpgsqlDbType.Uuid) { Value = expectedCurrentAssigneeId },
                    new NpgsqlParameter("p7", NpgsqlDbType.Bigint) { Value = expectedVersion }
                }
                : new object[]
                {
                    new NpgsqlParameter("p0", NpgsqlDbType.Uuid) { Value = newAssigneeUserId },
                    new NpgsqlParameter("p1", NpgsqlDbType.TimestampTz) { Value = utcNow },
                    new NpgsqlParameter("p3", NpgsqlDbType.Text) { Value = actorDisplayName },
                    new NpgsqlParameter("p4", NpgsqlDbType.Uuid) { Value = proofId },
                    new NpgsqlParameter("p5", NpgsqlDbType.Varchar) { Value = ProofStatus.PENDING.ToString() },
                    new NpgsqlParameter("p6", NpgsqlDbType.Uuid) { Value = expectedCurrentAssigneeId },
                    new NpgsqlParameter("p7", NpgsqlDbType.Bigint) { Value = expectedVersion }
                };

            var affected = await _dbContext.Database.ExecuteSqlRawAsync(sql, parameters, cancellationToken);
            if (affected != 1)
            {
                return new TransferProofAtomicTransitionResult(false, expectedVersion);
            }

            var syncAuctionSql = $"""
                UPDATE {auctionTable}
                SET "{auctionCols.AssignedProofReviewerId}" = @p0,
                    "{auctionCols.ProofReviewClaimedAt}" = @p1
                WHERE "{auctionCols.Id}" = @p2
                """;
            await _dbContext.Database.ExecuteSqlRawAsync(
                syncAuctionSql,
                new object[]
                {
                    new NpgsqlParameter("p0", NpgsqlDbType.Uuid) { Value = newAssigneeUserId },
                    new NpgsqlParameter("p1", NpgsqlDbType.TimestampTz) { Value = utcNow },
                    new NpgsqlParameter("p2", NpgsqlDbType.Uuid) { Value = currentSnapshot.AuctionId }
                },
                cancellationToken);

            var syncSiblingsSql = utcNewDue.HasValue
                ? $"""
                    UPDATE {table}
                    SET "{cols.AssignedToUserId}" = @p0,
                        "{cols.ClaimedAt}" = @p1,
                        "{cols.ReviewDueAt}" = @p2,
                        "{cols.Version}" = "{cols.Version}" + 1,
                        "{cols.UpdatedDate}" = @p1,
                        "{cols.UpdatedBy}" = @p3
                    WHERE "{cols.AuctionId}" = @p4
                      AND "{cols.Id}" <> @p5
                      AND "{cols.ProofStatus}" = @p6
                    """
                : $"""
                    UPDATE {table}
                    SET "{cols.AssignedToUserId}" = @p0,
                        "{cols.ClaimedAt}" = @p1,
                        "{cols.Version}" = "{cols.Version}" + 1,
                        "{cols.UpdatedDate}" = @p1,
                        "{cols.UpdatedBy}" = @p3
                    WHERE "{cols.AuctionId}" = @p4
                      AND "{cols.Id}" <> @p5
                      AND "{cols.ProofStatus}" = @p6
                    """;
            var siblingParams = utcNewDue.HasValue
                ? new object[]
                {
                    new NpgsqlParameter("p0", NpgsqlDbType.Uuid) { Value = newAssigneeUserId },
                    new NpgsqlParameter("p1", NpgsqlDbType.TimestampTz) { Value = utcNow },
                    new NpgsqlParameter("p2", NpgsqlDbType.TimestampTz) { Value = utcNewDue.Value },
                    new NpgsqlParameter("p3", NpgsqlDbType.Text) { Value = actorDisplayName },
                    new NpgsqlParameter("p4", NpgsqlDbType.Uuid) { Value = currentSnapshot.AuctionId },
                    new NpgsqlParameter("p5", NpgsqlDbType.Uuid) { Value = proofId },
                    new NpgsqlParameter("p6", NpgsqlDbType.Varchar) { Value = ProofStatus.PENDING.ToString() }
                }
                : new object[]
                {
                    new NpgsqlParameter("p0", NpgsqlDbType.Uuid) { Value = newAssigneeUserId },
                    new NpgsqlParameter("p1", NpgsqlDbType.TimestampTz) { Value = utcNow },
                    new NpgsqlParameter("p3", NpgsqlDbType.Text) { Value = actorDisplayName },
                    new NpgsqlParameter("p4", NpgsqlDbType.Uuid) { Value = currentSnapshot.AuctionId },
                    new NpgsqlParameter("p5", NpgsqlDbType.Uuid) { Value = proofId },
                    new NpgsqlParameter("p6", NpgsqlDbType.Varchar) { Value = ProofStatus.PENDING.ToString() }
                };
            await _dbContext.Database.ExecuteSqlRawAsync(syncSiblingsSql, siblingParams, cancellationToken);

            DetachTrackedProof(proofId);
            DetachTrackedAuction(currentSnapshot.AuctionId);
            await AppendEventInternalAsync(new TransferProofReviewEvent
            {
                Id = Guid.NewGuid(),
                TransferProofId = proofId,
                ActorUserId = actorUserId,
                ActorDisplayNameSnapshot = Truncate(actorDisplayName, 200),
                Action = TransferProofReviewAction.REASSIGNED,
                Reason = Truncate(reason, 500),
                FromStatus = ProofStatus.PENDING,
                ToStatus = ProofStatus.PENDING,
                FromAssigneeUserId = expectedCurrentAssigneeId,
                ToAssigneeUserId = newAssigneeUserId,
                OldReviewDueAt = oldDueAt,
                NewReviewDueAt = effectiveNewDueAt,
                ProofVersion = newVersion,
                OccurredAtUtc = utcNow
            }, cancellationToken);

            return new TransferProofAtomicTransitionResult(true, newVersion);
        }

        await InMemoryCasLock.WaitAsync(cancellationToken);
        try
        {
            var proof = await _dbContext.TransferProofs.FirstOrDefaultAsync(p => p.Id == proofId, cancellationToken);
            if (proof == null
                || proof.ProofStatus != ProofStatus.PENDING
                || proof.AssignedToUserId != expectedCurrentAssigneeId
                || proof.AssignedToUserId == newAssigneeUserId
                || proof.Version != expectedVersion)
            {
                return new TransferProofAtomicTransitionResult(false, proof?.Version ?? expectedVersion);
            }

            var prevDue = proof.ReviewDueAt;
            proof.AssignedToUserId = newAssigneeUserId;
            proof.ClaimedAt = utcNow;
            if (utcNewDue.HasValue)
            {
                proof.ReviewDueAt = utcNewDue.Value;
            }
            proof.Version = newVersion;
            proof.UpdatedDate = utcNow;
            proof.UpdatedBy = actorDisplayName;

            var auction = await _dbContext.Auctions.FirstOrDefaultAsync(a => a.Id == proof.AuctionId, cancellationToken);
            if (auction != null)
            {
                auction.AssignedProofReviewerId = newAssigneeUserId;
                auction.ProofReviewClaimedAt = utcNow;
            }

            var siblingPending = await _dbContext.TransferProofs
                .Where(p => p.AuctionId == proof.AuctionId && p.Id != proofId && p.ProofStatus == ProofStatus.PENDING)
                .ToListAsync(cancellationToken);
            foreach (var sibling in siblingPending)
            {
                sibling.AssignedToUserId = newAssigneeUserId;
                sibling.ClaimedAt = utcNow;
                if (utcNewDue.HasValue)
                {
                    sibling.ReviewDueAt = utcNewDue.Value;
                }
                sibling.Version += 1;
                sibling.UpdatedDate = utcNow;
                sibling.UpdatedBy = actorDisplayName;
            }

            _dbContext.TransferProofReviewEvents.Add(new TransferProofReviewEvent
            {
                Id = Guid.NewGuid(),
                TransferProofId = proofId,
                ActorUserId = actorUserId,
                ActorDisplayNameSnapshot = Truncate(actorDisplayName, 200),
                Action = TransferProofReviewAction.REASSIGNED,
                Reason = Truncate(reason, 500),
                FromStatus = ProofStatus.PENDING,
                ToStatus = ProofStatus.PENDING,
                FromAssigneeUserId = expectedCurrentAssigneeId,
                ToAssigneeUserId = newAssigneeUserId,
                OldReviewDueAt = prevDue,
                NewReviewDueAt = proof.ReviewDueAt,
                ProofVersion = newVersion,
                OccurredAtUtc = utcNow
            });

            await _dbContext.SaveChangesAsync(cancellationToken);
            return new TransferProofAtomicTransitionResult(true, newVersion);
        }
        finally
        {
            InMemoryCasLock.Release();
        }
    }

    public async Task<TransferProofAtomicTransitionResult> TryUnassignAsync(
        Guid proofId,
        long expectedVersion,
        Guid actorUserId,
        string actorDisplayName,
        string reason,
        DateTime nowUtc,
        CancellationToken cancellationToken = default)
    {
        var utcNow = EnsureUtc(nowUtc);
        var newVersion = expectedVersion + 1;

        var currentSnapshot = await _dbContext.TransferProofs
            .AsNoTracking()
            .Where(p => p.Id == proofId)
            .Select(p => new { p.AuctionId, p.AssignedToUserId, p.ReviewDueAt })
            .FirstOrDefaultAsync(cancellationToken);

        if (currentSnapshot == null || !currentSnapshot.AssignedToUserId.HasValue)
        {
            return new TransferProofAtomicTransitionResult(false, expectedVersion);
        }

        if (_dbContext.Database.IsRelational())
        {
            var (table, cols) = ResolveTransferProofMapping(_dbContext.Model);
            var (auctionTable, auctionCols) = ResolveAuctionMapping(_dbContext.Model);
            var sql = $"""
                UPDATE {table}
                SET "{cols.AssignedToUserId}" = NULL,
                    "{cols.ClaimedAt}" = NULL,
                    "{cols.ReviewDueAt}" = NULL,
                    "{cols.Version}" = "{cols.Version}" + 1,
                    "{cols.UpdatedDate}" = @p0,
                    "{cols.UpdatedBy}" = @p1
                WHERE "{cols.Id}" = @p2
                  AND "{cols.ProofStatus}" = @p3
                  AND "{cols.AssignedToUserId}" IS NOT NULL
                  AND "{cols.Version}" = @p4
                """;

            var parameters = new object[]
            {
                new NpgsqlParameter("p0", NpgsqlDbType.TimestampTz) { Value = utcNow },
                new NpgsqlParameter("p1", NpgsqlDbType.Text) { Value = actorDisplayName },
                new NpgsqlParameter("p2", NpgsqlDbType.Uuid) { Value = proofId },
                new NpgsqlParameter("p3", NpgsqlDbType.Varchar) { Value = ProofStatus.PENDING.ToString() },
                new NpgsqlParameter("p4", NpgsqlDbType.Bigint) { Value = expectedVersion }
            };

            var affected = await _dbContext.Database.ExecuteSqlRawAsync(sql, parameters, cancellationToken);
            if (affected != 1)
            {
                return new TransferProofAtomicTransitionResult(false, expectedVersion);
            }

            var syncAuctionSql = $"""
                UPDATE {auctionTable}
                SET "{auctionCols.AssignedProofReviewerId}" = NULL,
                    "{auctionCols.ProofReviewClaimedAt}" = NULL
                WHERE "{auctionCols.Id}" = @p0
                """;
            await _dbContext.Database.ExecuteSqlRawAsync(
                syncAuctionSql,
                new object[] { new NpgsqlParameter("p0", NpgsqlDbType.Uuid) { Value = currentSnapshot.AuctionId } },
                cancellationToken);

            var syncSiblingsSql = $"""
                UPDATE {table}
                SET "{cols.AssignedToUserId}" = NULL,
                    "{cols.ClaimedAt}" = NULL,
                    "{cols.ReviewDueAt}" = NULL,
                    "{cols.Version}" = "{cols.Version}" + 1,
                    "{cols.UpdatedDate}" = @p0,
                    "{cols.UpdatedBy}" = @p1
                WHERE "{cols.AuctionId}" = @p2
                  AND "{cols.Id}" <> @p3
                  AND "{cols.ProofStatus}" = @p4
                  AND "{cols.AssignedToUserId}" IS NOT NULL
                """;
            await _dbContext.Database.ExecuteSqlRawAsync(
                syncSiblingsSql,
                new object[]
                {
                    new NpgsqlParameter("p0", NpgsqlDbType.TimestampTz) { Value = utcNow },
                    new NpgsqlParameter("p1", NpgsqlDbType.Text) { Value = actorDisplayName },
                    new NpgsqlParameter("p2", NpgsqlDbType.Uuid) { Value = currentSnapshot.AuctionId },
                    new NpgsqlParameter("p3", NpgsqlDbType.Uuid) { Value = proofId },
                    new NpgsqlParameter("p4", NpgsqlDbType.Varchar) { Value = ProofStatus.PENDING.ToString() }
                },
                cancellationToken);

            DetachTrackedProof(proofId);
            DetachTrackedAuction(currentSnapshot.AuctionId);
            await AppendEventInternalAsync(new TransferProofReviewEvent
            {
                Id = Guid.NewGuid(),
                TransferProofId = proofId,
                ActorUserId = actorUserId,
                ActorDisplayNameSnapshot = Truncate(actorDisplayName, 200),
                Action = TransferProofReviewAction.UNASSIGNED,
                Reason = Truncate(reason, 500),
                FromStatus = ProofStatus.PENDING,
                ToStatus = ProofStatus.PENDING,
                FromAssigneeUserId = currentSnapshot.AssignedToUserId,
                ToAssigneeUserId = null,
                OldReviewDueAt = currentSnapshot.ReviewDueAt,
                NewReviewDueAt = null,
                ProofVersion = newVersion,
                OccurredAtUtc = utcNow
            }, cancellationToken);

            return new TransferProofAtomicTransitionResult(true, newVersion);
        }

        await InMemoryCasLock.WaitAsync(cancellationToken);
        try
        {
            var proof = await _dbContext.TransferProofs.FirstOrDefaultAsync(p => p.Id == proofId, cancellationToken);
            if (proof == null || proof.ProofStatus != ProofStatus.PENDING || !proof.AssignedToUserId.HasValue || proof.Version != expectedVersion)
            {
                return new TransferProofAtomicTransitionResult(false, proof?.Version ?? expectedVersion);
            }

            var prevAssignee = proof.AssignedToUserId;
            var prevDue = proof.ReviewDueAt;
            proof.AssignedToUserId = null;
            proof.ClaimedAt = null;
            proof.ReviewDueAt = null;
            proof.Version = newVersion;
            proof.UpdatedDate = utcNow;
            proof.UpdatedBy = actorDisplayName;

            var auction = await _dbContext.Auctions.FirstOrDefaultAsync(a => a.Id == proof.AuctionId, cancellationToken);
            if (auction != null)
            {
                auction.AssignedProofReviewerId = null;
                auction.ProofReviewClaimedAt = null;
            }

            var siblingPending = await _dbContext.TransferProofs
                .Where(p => p.AuctionId == proof.AuctionId
                    && p.Id != proofId
                    && p.ProofStatus == ProofStatus.PENDING
                    && p.AssignedToUserId != null)
                .ToListAsync(cancellationToken);
            foreach (var sibling in siblingPending)
            {
                sibling.AssignedToUserId = null;
                sibling.ClaimedAt = null;
                sibling.ReviewDueAt = null;
                sibling.Version += 1;
                sibling.UpdatedDate = utcNow;
                sibling.UpdatedBy = actorDisplayName;
            }

            _dbContext.TransferProofReviewEvents.Add(new TransferProofReviewEvent
            {
                Id = Guid.NewGuid(),
                TransferProofId = proofId,
                ActorUserId = actorUserId,
                ActorDisplayNameSnapshot = Truncate(actorDisplayName, 200),
                Action = TransferProofReviewAction.UNASSIGNED,
                Reason = Truncate(reason, 500),
                FromStatus = ProofStatus.PENDING,
                ToStatus = ProofStatus.PENDING,
                FromAssigneeUserId = prevAssignee,
                ToAssigneeUserId = null,
                OldReviewDueAt = prevDue,
                NewReviewDueAt = null,
                ProofVersion = newVersion,
                OccurredAtUtc = utcNow
            });

            await _dbContext.SaveChangesAsync(cancellationToken);
            return new TransferProofAtomicTransitionResult(true, newVersion);
        }
        finally
        {
            InMemoryCasLock.Release();
        }
    }

    public async Task<TransferProofAtomicTransitionResult> TrySetPriorityAsync(
        Guid proofId,
        long expectedVersion,
        bool isPriority,
        string reason,
        Guid actorUserId,
        string actorDisplayName,
        DateTime nowUtc,
        CancellationToken cancellationToken = default)
    {
        var utcNow = EnsureUtc(nowUtc);
        var newVersion = expectedVersion + 1;

        var current = await _dbContext.TransferProofs
            .AsNoTracking()
            .Where(p => p.Id == proofId)
            .Select(p => new { p.ProofStatus, p.Version, p.IsPriority, p.AssignedToUserId })
            .FirstOrDefaultAsync(cancellationToken);

        if (current == null || current.ProofStatus != ProofStatus.PENDING || current.Version != expectedVersion)
        {
            return new TransferProofAtomicTransitionResult(false, current?.Version ?? expectedVersion);
        }

        // No-op priority không tạo transition/event và không tăng version
        if (current.IsPriority == isPriority)
        {
            return new TransferProofAtomicTransitionResult(true, current.Version, IsNoOp: true);
        }

        var metadata = JsonSerializer.Serialize(new
        {
            fromPriority = !isPriority,
            toPriority = isPriority
        });

        if (_dbContext.Database.IsRelational())
        {
            var (table, cols) = ResolveTransferProofMapping(_dbContext.Model);
            var sql = $"""
                UPDATE {table}
                SET "{cols.IsPriority}" = @p0,
                    "{cols.PriorityReason}" = @p1,
                    "{cols.PrioritySetAt}" = @p2,
                    "{cols.PrioritySetByUserId}" = @p3,
                    "{cols.Version}" = "{cols.Version}" + 1,
                    "{cols.UpdatedDate}" = @p2,
                    "{cols.UpdatedBy}" = @p4
                WHERE "{cols.Id}" = @p5
                  AND "{cols.ProofStatus}" = @p6
                  AND "{cols.IsPriority}" <> @p0
                  AND "{cols.Version}" = @p7
                """;

            var parameters = new object[]
            {
                new NpgsqlParameter("p0", NpgsqlDbType.Boolean) { Value = isPriority },
                new NpgsqlParameter("p1", NpgsqlDbType.Varchar) { Value = Truncate(reason, 500) },
                new NpgsqlParameter("p2", NpgsqlDbType.TimestampTz) { Value = utcNow },
                new NpgsqlParameter("p3", NpgsqlDbType.Uuid) { Value = actorUserId },
                new NpgsqlParameter("p4", NpgsqlDbType.Text) { Value = actorDisplayName },
                new NpgsqlParameter("p5", NpgsqlDbType.Uuid) { Value = proofId },
                new NpgsqlParameter("p6", NpgsqlDbType.Varchar) { Value = ProofStatus.PENDING.ToString() },
                new NpgsqlParameter("p7", NpgsqlDbType.Bigint) { Value = expectedVersion }
            };

            var affected = await _dbContext.Database.ExecuteSqlRawAsync(sql, parameters, cancellationToken);
            if (affected != 1)
            {
                return new TransferProofAtomicTransitionResult(false, expectedVersion);
            }

            DetachTrackedProof(proofId);
            await AppendEventInternalAsync(new TransferProofReviewEvent
            {
                Id = Guid.NewGuid(),
                TransferProofId = proofId,
                ActorUserId = actorUserId,
                ActorDisplayNameSnapshot = Truncate(actorDisplayName, 200),
                Action = TransferProofReviewAction.PRIORITY_CHANGED,
                Reason = Truncate(reason, 500),
                FromStatus = ProofStatus.PENDING,
                ToStatus = ProofStatus.PENDING,
                FromAssigneeUserId = current.AssignedToUserId,
                ToAssigneeUserId = current.AssignedToUserId,
                ProofVersion = newVersion,
                MetadataJson = metadata,
                OccurredAtUtc = utcNow
            }, cancellationToken);

            return new TransferProofAtomicTransitionResult(true, newVersion);
        }

        await InMemoryCasLock.WaitAsync(cancellationToken);
        try
        {
            var proof = await _dbContext.TransferProofs.FirstOrDefaultAsync(p => p.Id == proofId, cancellationToken);
            if (proof == null || proof.ProofStatus != ProofStatus.PENDING || proof.Version != expectedVersion)
            {
                return new TransferProofAtomicTransitionResult(false, proof?.Version ?? expectedVersion);
            }

            if (proof.IsPriority == isPriority)
            {
                return new TransferProofAtomicTransitionResult(true, proof.Version, IsNoOp: true);
            }

            proof.IsPriority = isPriority;
            proof.PriorityReason = Truncate(reason, 500);
            proof.PrioritySetAt = utcNow;
            proof.PrioritySetByUserId = actorUserId;
            proof.Version = newVersion;
            proof.UpdatedDate = utcNow;
            proof.UpdatedBy = actorDisplayName;

            _dbContext.TransferProofReviewEvents.Add(new TransferProofReviewEvent
            {
                Id = Guid.NewGuid(),
                TransferProofId = proofId,
                ActorUserId = actorUserId,
                ActorDisplayNameSnapshot = Truncate(actorDisplayName, 200),
                Action = TransferProofReviewAction.PRIORITY_CHANGED,
                Reason = Truncate(reason, 500),
                FromStatus = ProofStatus.PENDING,
                ToStatus = ProofStatus.PENDING,
                FromAssigneeUserId = proof.AssignedToUserId,
                ToAssigneeUserId = proof.AssignedToUserId,
                ProofVersion = newVersion,
                MetadataJson = metadata,
                OccurredAtUtc = utcNow
            });

            await _dbContext.SaveChangesAsync(cancellationToken);
            return new TransferProofAtomicTransitionResult(true, newVersion);
        }
        finally
        {
            InMemoryCasLock.Release();
        }
    }

    public async Task<TransferProofAtomicTransitionResult> TryCompleteReviewDecisionAsync(
        Guid proofId,
        long expectedVersion,
        Guid? requiredAssigneeUserId,
        ProofStatus targetStatus,
        string? rejectionReason,
        Guid actorUserId,
        string actorDisplayName,
        DateTime nowUtc,
        CancellationToken cancellationToken = default)
    {
        if (targetStatus != ProofStatus.APPROVED && targetStatus != ProofStatus.REJECTED)
        {
            throw new ArgumentException("Trạng thái đích review chỉ chấp nhận APPROVED hoặc REJECTED.", nameof(targetStatus));
        }

        var utcNow = EnsureUtc(nowUtc);
        var newVersion = expectedVersion + 1;
        var cleanReason = targetStatus == ProofStatus.REJECTED && !string.IsNullOrWhiteSpace(rejectionReason)
            ? Truncate(rejectionReason.Trim(), 500)
            : null;
        var action = targetStatus == ProofStatus.APPROVED
            ? TransferProofReviewAction.APPROVED
            : TransferProofReviewAction.REJECTED;

        if (_dbContext.Database.IsRelational())
        {
            var (table, cols) = ResolveTransferProofMapping(_dbContext.Model);
            var assigneeClause = requiredAssigneeUserId.HasValue
                ? $"AND \"{cols.AssignedToUserId}\" = @p7"
                : string.Empty;

            var sql = $"""
                UPDATE {table}
                SET "{cols.ProofStatus}" = @p0,
                    "{cols.RejectionReason}" = @p1,
                    "{cols.VerifiedAt}" = @p2,
                    "{cols.VerifiedByAdminId}" = @p3,
                    "{cols.Version}" = "{cols.Version}" + 1,
                    "{cols.UpdatedDate}" = @p2,
                    "{cols.UpdatedBy}" = @p4
                WHERE "{cols.Id}" = @p5
                  AND "{cols.ProofStatus}" = 'PENDING'
                  AND "{cols.Version}" = @p6
                  {assigneeClause}
                """;

            var paramList = new List<object>
            {
                new NpgsqlParameter("p0", NpgsqlDbType.Varchar) { Value = targetStatus.ToString() },
                new NpgsqlParameter("p1", NpgsqlDbType.Varchar) { Value = (object?)cleanReason ?? DBNull.Value },
                new NpgsqlParameter("p2", NpgsqlDbType.TimestampTz) { Value = utcNow },
                new NpgsqlParameter("p3", NpgsqlDbType.Uuid) { Value = actorUserId },
                new NpgsqlParameter("p4", NpgsqlDbType.Text) { Value = actorDisplayName },
                new NpgsqlParameter("p5", NpgsqlDbType.Uuid) { Value = proofId },
                new NpgsqlParameter("p6", NpgsqlDbType.Bigint) { Value = expectedVersion }
            };
            if (requiredAssigneeUserId.HasValue)
            {
                paramList.Add(new NpgsqlParameter("p7", NpgsqlDbType.Uuid) { Value = requiredAssigneeUserId.Value });
            }

            var affected = await _dbContext.Database.ExecuteSqlRawAsync(sql, paramList.ToArray(), cancellationToken);
            if (affected != 1)
            {
                return new TransferProofAtomicTransitionResult(false, expectedVersion);
            }

            DetachTrackedProof(proofId);
            await AppendEventInternalAsync(new TransferProofReviewEvent
            {
                Id = Guid.NewGuid(),
                TransferProofId = proofId,
                ActorUserId = actorUserId,
                ActorDisplayNameSnapshot = Truncate(actorDisplayName, 200),
                Action = action,
                Reason = cleanReason,
                FromStatus = ProofStatus.PENDING,
                ToStatus = targetStatus,
                FromAssigneeUserId = requiredAssigneeUserId,
                ToAssigneeUserId = requiredAssigneeUserId,
                ProofVersion = newVersion,
                OccurredAtUtc = utcNow
            }, cancellationToken);

            return new TransferProofAtomicTransitionResult(true, newVersion);
        }

        await InMemoryCasLock.WaitAsync(cancellationToken);
        try
        {
            var proof = await _dbContext.TransferProofs.FirstOrDefaultAsync(p => p.Id == proofId, cancellationToken);
            if (proof == null
                || proof.ProofStatus != ProofStatus.PENDING
                || proof.Version != expectedVersion
                || (requiredAssigneeUserId.HasValue && proof.AssignedToUserId != requiredAssigneeUserId.Value))
            {
                return new TransferProofAtomicTransitionResult(false, proof?.Version ?? expectedVersion);
            }

            proof.ProofStatus = targetStatus;
            proof.RejectionReason = cleanReason;
            proof.VerifiedAt = utcNow;
            proof.VerifiedByAdminId = actorUserId;
            proof.Version = newVersion;
            proof.UpdatedDate = utcNow;
            proof.UpdatedBy = actorDisplayName;

            _dbContext.TransferProofReviewEvents.Add(new TransferProofReviewEvent
            {
                Id = Guid.NewGuid(),
                TransferProofId = proofId,
                ActorUserId = actorUserId,
                ActorDisplayNameSnapshot = Truncate(actorDisplayName, 200),
                Action = action,
                Reason = cleanReason,
                FromStatus = ProofStatus.PENDING,
                ToStatus = targetStatus,
                FromAssigneeUserId = proof.AssignedToUserId,
                ToAssigneeUserId = proof.AssignedToUserId,
                ProofVersion = newVersion,
                OccurredAtUtc = utcNow
            });

            await _dbContext.SaveChangesAsync(cancellationToken);
            return new TransferProofAtomicTransitionResult(true, newVersion);
        }
        finally
        {
            InMemoryCasLock.Release();
        }
    }

    public async Task<TransferProofAtomicTransitionResult> TryWithdrawAsync(
        Guid proofId,
        long expectedVersion,
        Guid actorUserId,
        string actorDisplayName,
        string? reason,
        DateTime nowUtc,
        CancellationToken cancellationToken = default)
    {
        var utcNow = EnsureUtc(nowUtc);
        var newVersion = expectedVersion + 1;
        var cleanReason = string.IsNullOrWhiteSpace(reason) ? null : Truncate(reason.Trim(), 500);

        var currentAssignee = await _dbContext.TransferProofs
            .AsNoTracking()
            .Where(p => p.Id == proofId)
            .Select(p => p.AssignedToUserId)
            .FirstOrDefaultAsync(cancellationToken);

        if (_dbContext.Database.IsRelational())
        {
            var (table, cols) = ResolveTransferProofMapping(_dbContext.Model);
            var sql = $"""
                UPDATE {table}
                SET "{cols.ProofStatus}" = 'WITHDRAWN',
                    "{cols.WithdrawnAt}" = @p0,
                    "{cols.Version}" = "{cols.Version}" + 1,
                    "{cols.UpdatedDate}" = @p0,
                    "{cols.UpdatedBy}" = @p1
                WHERE "{cols.Id}" = @p2
                  AND "{cols.ProofStatus}" = 'PENDING'
                  AND "{cols.Version}" = @p3
                """;

            var parameters = new object[]
            {
                new NpgsqlParameter("p0", NpgsqlDbType.TimestampTz) { Value = utcNow },
                new NpgsqlParameter("p1", NpgsqlDbType.Text) { Value = actorDisplayName },
                new NpgsqlParameter("p2", NpgsqlDbType.Uuid) { Value = proofId },
                new NpgsqlParameter("p3", NpgsqlDbType.Bigint) { Value = expectedVersion }
            };

            var affected = await _dbContext.Database.ExecuteSqlRawAsync(sql, parameters, cancellationToken);
            if (affected != 1)
            {
                return new TransferProofAtomicTransitionResult(false, expectedVersion);
            }

            DetachTrackedProof(proofId);
            await AppendEventInternalAsync(new TransferProofReviewEvent
            {
                Id = Guid.NewGuid(),
                TransferProofId = proofId,
                ActorUserId = actorUserId,
                ActorDisplayNameSnapshot = Truncate(actorDisplayName, 200),
                Action = TransferProofReviewAction.WITHDRAWN,
                Reason = cleanReason,
                FromStatus = ProofStatus.PENDING,
                ToStatus = ProofStatus.WITHDRAWN,
                FromAssigneeUserId = currentAssignee,
                ToAssigneeUserId = currentAssignee,
                ProofVersion = newVersion,
                OccurredAtUtc = utcNow
            }, cancellationToken);

            return new TransferProofAtomicTransitionResult(true, newVersion);
        }

        await InMemoryCasLock.WaitAsync(cancellationToken);
        try
        {
            var proof = await _dbContext.TransferProofs.FirstOrDefaultAsync(p => p.Id == proofId, cancellationToken);
            if (proof == null || proof.ProofStatus != ProofStatus.PENDING || proof.Version != expectedVersion)
            {
                return new TransferProofAtomicTransitionResult(false, proof?.Version ?? expectedVersion);
            }

            proof.ProofStatus = ProofStatus.WITHDRAWN;
            proof.WithdrawnAt = utcNow;
            proof.Version = newVersion;
            proof.UpdatedDate = utcNow;
            proof.UpdatedBy = actorDisplayName;

            _dbContext.TransferProofReviewEvents.Add(new TransferProofReviewEvent
            {
                Id = Guid.NewGuid(),
                TransferProofId = proofId,
                ActorUserId = actorUserId,
                ActorDisplayNameSnapshot = Truncate(actorDisplayName, 200),
                Action = TransferProofReviewAction.WITHDRAWN,
                Reason = cleanReason,
                FromStatus = ProofStatus.PENDING,
                ToStatus = ProofStatus.WITHDRAWN,
                FromAssigneeUserId = proof.AssignedToUserId,
                ToAssigneeUserId = proof.AssignedToUserId,
                ProofVersion = newVersion,
                OccurredAtUtc = utcNow
            });

            await _dbContext.SaveChangesAsync(cancellationToken);
            return new TransferProofAtomicTransitionResult(true, newVersion);
        }
        finally
        {
            InMemoryCasLock.Release();
        }
    }

    public async Task<bool> TryAppendOpenedEventAsync(
        Guid proofId,
        Guid actorUserId,
        string actorDisplayName,
        Guid openRequestId,
        long proofVersion,
        ProofStatus currentStatus,
        Guid? currentAssigneeUserId,
        DateTime occurredAtUtc,
        CancellationToken cancellationToken = default)
    {
        var utcOccurred = EnsureUtc(occurredAtUtc);
        var eventId = Guid.NewGuid();
        var safeActorName = Truncate(actorDisplayName, 200);

        if (_dbContext.Database.IsRelational())
        {
            var entityType = _dbContext.Model.FindEntityType(typeof(TransferProofReviewEvent))
                ?? throw new InvalidOperationException("Không tìm thấy EF Core metadata cho TransferProofReviewEvent.");
            var tableName = entityType.GetTableName() ?? "transfer_proof_review_events";
            var schema = entityType.GetSchema();
            var storeObject = StoreObjectIdentifier.Table(tableName, schema);
            string Col(string prop) => entityType.FindProperty(prop)?.GetColumnName(storeObject)
                ?? throw new InvalidOperationException($"Thiếu cột {prop} cho TransferProofReviewEvent.");

            var table = FormatTable(tableName, schema);
            var sql = $"""
                INSERT INTO {table} (
                    "{Col(nameof(TransferProofReviewEvent.Id))}",
                    "{Col(nameof(TransferProofReviewEvent.IsActive))}",
                    "{Col(nameof(TransferProofReviewEvent.TransferProofId))}",
                    "{Col(nameof(TransferProofReviewEvent.ActorUserId))}",
                    "{Col(nameof(TransferProofReviewEvent.ActorDisplayNameSnapshot))}",
                    "{Col(nameof(TransferProofReviewEvent.Action))}",
                    "{Col(nameof(TransferProofReviewEvent.FromStatus))}",
                    "{Col(nameof(TransferProofReviewEvent.ToStatus))}",
                    "{Col(nameof(TransferProofReviewEvent.FromAssigneeUserId))}",
                    "{Col(nameof(TransferProofReviewEvent.ToAssigneeUserId))}",
                    "{Col(nameof(TransferProofReviewEvent.ProofVersion))}",
                    "{Col(nameof(TransferProofReviewEvent.OpenRequestId))}",
                    "{Col(nameof(TransferProofReviewEvent.OccurredAtUtc))}"
                )
                VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8, @p9, @p10, @p11, @p12)
                ON CONFLICT (
                    "{Col(nameof(TransferProofReviewEvent.TransferProofId))}",
                    "{Col(nameof(TransferProofReviewEvent.ActorUserId))}",
                    "{Col(nameof(TransferProofReviewEvent.OpenRequestId))}"
                ) WHERE "{Col(nameof(TransferProofReviewEvent.OpenRequestId))}" IS NOT NULL
                DO NOTHING
                """;

            var parameters = new object[]
            {
                new NpgsqlParameter("p0", NpgsqlDbType.Uuid) { Value = eventId },
                new NpgsqlParameter("p1", NpgsqlDbType.Boolean) { Value = true },
                new NpgsqlParameter("p2", NpgsqlDbType.Uuid) { Value = proofId },
                new NpgsqlParameter("p3", NpgsqlDbType.Uuid) { Value = actorUserId },
                new NpgsqlParameter("p4", NpgsqlDbType.Varchar) { Value = safeActorName },
                new NpgsqlParameter("p5", NpgsqlDbType.Varchar) { Value = TransferProofReviewAction.OPENED.ToString() },
                new NpgsqlParameter("p6", NpgsqlDbType.Varchar) { Value = currentStatus.ToString() },
                new NpgsqlParameter("p7", NpgsqlDbType.Varchar) { Value = currentStatus.ToString() },
                new NpgsqlParameter("p8", NpgsqlDbType.Uuid) { Value = (object?)currentAssigneeUserId ?? DBNull.Value },
                new NpgsqlParameter("p9", NpgsqlDbType.Uuid) { Value = (object?)currentAssigneeUserId ?? DBNull.Value },
                new NpgsqlParameter("p10", NpgsqlDbType.Bigint) { Value = proofVersion },
                new NpgsqlParameter("p11", NpgsqlDbType.Uuid) { Value = openRequestId },
                new NpgsqlParameter("p12", NpgsqlDbType.TimestampTz) { Value = utcOccurred }
            };

            var affected = await _dbContext.Database.ExecuteSqlRawAsync(sql, parameters, cancellationToken);
            return affected == 1;
        }

        await InMemoryCasLock.WaitAsync(cancellationToken);
        try
        {
            var exists = await _dbContext.TransferProofReviewEvents
                .AsNoTracking()
                .AnyAsync(e =>
                    e.TransferProofId == proofId &&
                    e.ActorUserId == actorUserId &&
                    e.OpenRequestId == openRequestId,
                    cancellationToken);

            if (exists)
            {
                return false;
            }

            _dbContext.TransferProofReviewEvents.Add(new TransferProofReviewEvent
            {
                Id = eventId,
                TransferProofId = proofId,
                ActorUserId = actorUserId,
                ActorDisplayNameSnapshot = safeActorName,
                Action = TransferProofReviewAction.OPENED,
                FromStatus = currentStatus,
                ToStatus = currentStatus,
                FromAssigneeUserId = currentAssigneeUserId,
                ToAssigneeUserId = currentAssigneeUserId,
                ProofVersion = proofVersion,
                OpenRequestId = openRequestId,
                OccurredAtUtc = utcOccurred
            });

            await _dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        finally
        {
            InMemoryCasLock.Release();
        }
    }

    public async Task<TransferProof?> GetProofFreshNoTrackingAsync(Guid proofId, CancellationToken cancellationToken = default)
    {
        return await _dbContext.TransferProofs
            .AsNoTracking()
            .Include(p => p.Images)
            .Include(p => p.AssignedToUser)
                .ThenInclude(u => u!.UserProfile)
            .Include(p => p.SubmittedByUser)
                .ThenInclude(u => u!.UserProfile)
            .Include(p => p.PrioritySetByUser)
                .ThenInclude(u => u!.UserProfile)
            .Include(p => p.Auction)
            .Include(p => p.SimTransfer)
            .FirstOrDefaultAsync(p => p.Id == proofId, cancellationToken);
    }

    public async Task<(IReadOnlyList<TransferProofQueueRow> Items, int TotalCount)> GetQueuePagedAsync(
        TransferProofQueueQuery query,
        CancellationToken cancellationToken = default)
    {
        var serverNow = EnsureUtc(query.ServerNowUtc);
        var baseQuery =
            from p in _dbContext.TransferProofs.AsNoTracking()
            join t in _dbContext.TradeTransactions.AsNoTracking() on p.AuctionId equals t.AuctionId
            where p.ProofStatus == ProofStatus.PENDING
            select new { Proof = p, Trade = t };

        baseQuery = query.View switch
        {
            TransferProofQueueView.UNASSIGNED => baseQuery.Where(x => x.Proof.AssignedToUserId == null),
            TransferProofQueueView.MINE => baseQuery.Where(x => x.Proof.AssignedToUserId == query.CurrentUserId),
            TransferProofQueueView.OVERDUE => baseQuery.Where(x => x.Proof.ReviewDueAt != null && x.Proof.ReviewDueAt < serverNow),
            TransferProofQueueView.PRIORITY => baseQuery.Where(x => x.Proof.IsPriority),
            _ => baseQuery
        };

        if (query.AuctionId.HasValue && query.AuctionId.Value != Guid.Empty)
        {
            var auctionId = query.AuctionId.Value;
            baseQuery = baseQuery.Where(x => x.Proof.AuctionId == auctionId);
        }

        if (!string.IsNullOrWhiteSpace(query.Keyword))
        {
            var kw = query.Keyword.Trim().ToLower();
            baseQuery = baseQuery.Where(x =>
                (x.Trade.TradeTransactionCode != null && x.Trade.TradeTransactionCode.ToLower().Contains(kw)) ||
                (x.Trade.Auction != null && x.Trade.Auction.AuctionCode != null && x.Trade.Auction.AuctionCode.ToLower().Contains(kw)) ||
                (x.Trade.SimNumber != null && x.Trade.SimNumber.PhoneNumber != null && x.Trade.SimNumber.PhoneNumber.ToLower().Contains(kw)) ||
                (x.Proof.SubmittedByUser != null && x.Proof.SubmittedByUser.UserName != null && x.Proof.SubmittedByUser.UserName.ToLower().Contains(kw)) ||
                (x.Proof.SubmittedByUser != null && x.Proof.SubmittedByUser.UserProfile != null && x.Proof.SubmittedByUser.UserProfile.FullName != null && x.Proof.SubmittedByUser.UserProfile.FullName.ToLower().Contains(kw)) ||
                (x.Proof.AssignedToUser != null && x.Proof.AssignedToUser.UserName != null && x.Proof.AssignedToUser.UserName.ToLower().Contains(kw)) ||
                (x.Proof.AssignedToUser != null && x.Proof.AssignedToUser.UserProfile != null && x.Proof.AssignedToUser.UserProfile.FullName != null && x.Proof.AssignedToUser.UserProfile.FullName.ToLower().Contains(kw)));
        }

        var totalCount = await baseQuery.CountAsync(cancellationToken);
        if (totalCount == 0)
        {
            return (Array.Empty<TransferProofQueueRow>(), 0);
        }

        var skip = (query.PageIndex - 1) * query.PageSize;
        var sortKey = query.SortBy?.Trim().ToLowerInvariant();
        var isAsc = string.Equals(query.SortOrder?.Trim(), "asc", StringComparison.OrdinalIgnoreCase);

        var orderedQuery = sortKey switch
        {
            "createdat" or "createddate" => isAsc
                ? baseQuery.OrderBy(x => x.Proof.CreatedDate).ThenBy(x => x.Proof.Id)
                : baseQuery.OrderByDescending(x => x.Proof.CreatedDate).ThenByDescending(x => x.Proof.Id),
            "reviewdueat" or "sla" => isAsc
                ? baseQuery.OrderBy(x => x.Proof.ReviewDueAt == null).ThenBy(x => x.Proof.ReviewDueAt).ThenBy(x => x.Proof.CreatedDate).ThenBy(x => x.Proof.Id)
                : baseQuery.OrderBy(x => x.Proof.ReviewDueAt == null).ThenByDescending(x => x.Proof.ReviewDueAt).ThenByDescending(x => x.Proof.CreatedDate).ThenByDescending(x => x.Proof.Id),
            "simphonenumber" or "phone" => isAsc
                ? baseQuery.OrderBy(x => x.Trade.SimNumber != null ? x.Trade.SimNumber.PhoneNumber : string.Empty).ThenBy(x => x.Proof.Id)
                : baseQuery.OrderByDescending(x => x.Trade.SimNumber != null ? x.Trade.SimNumber.PhoneNumber : string.Empty).ThenByDescending(x => x.Proof.Id),
            "tradecode" or "tradetransactioncode" => isAsc
                ? baseQuery.OrderBy(x => x.Trade.TradeTransactionCode).ThenBy(x => x.Proof.Id)
                : baseQuery.OrderByDescending(x => x.Trade.TradeTransactionCode).ThenByDescending(x => x.Proof.Id),
            _ => baseQuery
                .OrderByDescending(x => x.Proof.IsPriority)
                .ThenBy(x => x.Proof.ReviewDueAt == null)
                .ThenBy(x => x.Proof.ReviewDueAt)
                .ThenBy(x => x.Proof.CreatedDate)
                .ThenBy(x => x.Proof.Id)
        };

        var items = await orderedQuery
            .Skip(skip)
            .Take(query.PageSize)
            .Select(x => new TransferProofQueueRow(
                x.Proof.Id,
                x.Proof.AuctionId,
                x.Trade.Id,
                x.Trade.TradeTransactionCode,
                x.Trade.Auction != null ? x.Trade.Auction.AuctionCode : string.Empty,
                x.Trade.SimNumber != null ? x.Trade.SimNumber.PhoneNumber : string.Empty,
                x.Proof.ProofType,
                x.Proof.ProofStatus,
                x.Proof.Version,
                x.Proof.CreatedDate,
                x.Proof.UpdatedDate,
                x.Proof.AssignedToUserId,
                x.Proof.AssignedToUser != null && x.Proof.AssignedToUser.UserProfile != null ? x.Proof.AssignedToUser.UserProfile.FullName : null,
                x.Proof.AssignedToUser != null ? x.Proof.AssignedToUser.UserName : null,
                x.Proof.ClaimedAt,
                x.Proof.ReviewDueAt,
                x.Proof.IsPriority,
                x.Proof.PriorityReason,
                x.Proof.PrioritySetAt,
                x.Proof.Images.Count,
                x.Proof.Description,
                x.Proof.SubmittedByUserId,
                x.Proof.SubmittedByUser != null && x.Proof.SubmittedByUser.UserProfile != null ? x.Proof.SubmittedByUser.UserProfile.FullName : null,
                x.Proof.SubmittedByUser != null ? x.Proof.SubmittedByUser.UserName : null))
            .ToListAsync(cancellationToken);

        return (items, totalCount);
    }

    public async Task<(IReadOnlyList<TransferProofReviewEvent> Items, int TotalCount)> GetEventsPagedAsync(
        Guid proofId,
        int pageIndex,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var baseQuery = _dbContext.TransferProofReviewEvents
            .AsNoTracking()
            .Where(e => e.TransferProofId == proofId);

        var totalCount = await baseQuery.CountAsync(cancellationToken);
        if (totalCount == 0)
        {
            return (Array.Empty<TransferProofReviewEvent>(), 0);
        }

        var skip = (pageIndex - 1) * pageSize;
        var items = await baseQuery
            .OrderBy(e => e.OccurredAtUtc)
            .ThenBy(e => e.Id)
            .Skip(skip)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return (items, totalCount);
    }

    public async Task<bool> TryEnqueueOutboxMessageAsync(
        TransferProofOutboxMessage message,
        CancellationToken cancellationToken = default)
    {
        var utcCreated = EnsureUtc(message.CreatedAtUtc == default ? DateTime.UtcNow : message.CreatedAtUtc);
        if (message.Id == Guid.Empty)
        {
            message.Id = Guid.NewGuid();
        }
        message.CreatedAtUtc = utcCreated;

        if (_dbContext.Database.IsRelational())
        {
            var entityType = _dbContext.Model.FindEntityType(typeof(TransferProofOutboxMessage))
                ?? throw new InvalidOperationException("Không tìm thấy EF Core metadata cho TransferProofOutboxMessage.");
            var tableName = entityType.GetTableName() ?? "transfer_proof_outbox_messages";
            var schema = entityType.GetSchema();
            var storeObject = StoreObjectIdentifier.Table(tableName, schema);
            string Col(string prop) => entityType.FindProperty(prop)?.GetColumnName(storeObject)
                ?? throw new InvalidOperationException($"Thiếu cột {prop} cho TransferProofOutboxMessage.");

            var table = FormatTable(tableName, schema);
            var dedupCol = Col(nameof(TransferProofOutboxMessage.DeduplicationKey));
            var sql = $"""
                INSERT INTO {table} (
                    "{Col(nameof(TransferProofOutboxMessage.Id))}",
                    "{Col(nameof(TransferProofOutboxMessage.IsActive))}",
                    "{dedupCol}",
                    "{Col(nameof(TransferProofOutboxMessage.MessageType))}",
                    "{Col(nameof(TransferProofOutboxMessage.TradeId))}",
                    "{Col(nameof(TransferProofOutboxMessage.TransferProofId))}",
                    "{Col(nameof(TransferProofOutboxMessage.PayloadJson))}",
                    "{Col(nameof(TransferProofOutboxMessage.Status))}",
                    "{Col(nameof(TransferProofOutboxMessage.Attempts))}",
                    "{Col(nameof(TransferProofOutboxMessage.LastError))}",
                    "{Col(nameof(TransferProofOutboxMessage.CreatedAtUtc))}",
                    "{Col(nameof(TransferProofOutboxMessage.ProcessedAtUtc))}"
                )
                VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8, @p9, @p10, @p11)
                ON CONFLICT ("{dedupCol}") DO NOTHING
                """;

            var parameters = new object[]
            {
                new NpgsqlParameter("p0", NpgsqlDbType.Uuid) { Value = message.Id },
                new NpgsqlParameter("p1", NpgsqlDbType.Boolean) { Value = message.IsActive },
                new NpgsqlParameter("p2", NpgsqlDbType.Varchar) { Value = Truncate(message.DeduplicationKey, 200) },
                new NpgsqlParameter("p3", NpgsqlDbType.Varchar) { Value = Truncate(message.MessageType, 80) },
                new NpgsqlParameter("p4", NpgsqlDbType.Uuid) { Value = message.TradeId },
                new NpgsqlParameter("p5", NpgsqlDbType.Uuid) { Value = (object?)message.TransferProofId ?? DBNull.Value },
                new NpgsqlParameter("p6", NpgsqlDbType.Varchar) { Value = Truncate(message.PayloadJson, 4000) },
                new NpgsqlParameter("p7", NpgsqlDbType.Varchar) { Value = Truncate(message.Status, 30) },
                new NpgsqlParameter("p8", NpgsqlDbType.Integer) { Value = message.Attempts },
                new NpgsqlParameter("p9", NpgsqlDbType.Varchar) { Value = (object?)message.LastError ?? DBNull.Value },
                new NpgsqlParameter("p10", NpgsqlDbType.TimestampTz) { Value = utcCreated },
                new NpgsqlParameter("p11", NpgsqlDbType.TimestampTz) { Value = message.ProcessedAtUtc.HasValue ? EnsureUtc(message.ProcessedAtUtc.Value) : DBNull.Value }
            };

            var affected = await _dbContext.Database.ExecuteSqlRawAsync(sql, parameters, cancellationToken);
            return affected == 1;
        }

        await InMemoryCasLock.WaitAsync(cancellationToken);
        try
        {
            var exists = await _dbContext.TransferProofOutboxMessages
                .AsNoTracking()
                .AnyAsync(m => m.DeduplicationKey == message.DeduplicationKey, cancellationToken);
            if (exists)
            {
                return false;
            }

            _dbContext.TransferProofOutboxMessages.Add(message);
            await _dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        finally
        {
            InMemoryCasLock.Release();
        }
    }

    public async Task<IReadOnlyList<TransferProofOutboxMessage>> GetPendingOutboxMessagesAsync(
        int batchSize = 20,
        CancellationToken cancellationToken = default)
    {
        return await _dbContext.TransferProofOutboxMessages
            .Where(m => m.Status == "PENDING")
            .OrderBy(m => m.CreatedAtUtc)
            .Take(batchSize)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<TransferProofOutboxMessage>> ClaimOutboxBatchAsync(
        string workerId,
        DateTime nowUtc,
        TimeSpan leaseDuration,
        int batchSize = 10,
        CancellationToken cancellationToken = default)
    {
        var utcNow = EnsureUtc(nowUtc);
        var leaseUntil = utcNow.Add(leaseDuration);
        var safeWorker = Truncate(workerId, 100);

        if (_dbContext.Database.IsRelational())
        {
            var entityType = _dbContext.Model.FindEntityType(typeof(TransferProofOutboxMessage))
                ?? throw new InvalidOperationException("Không tìm thấy EF Core metadata cho TransferProofOutboxMessage.");
            var tableName = entityType.GetTableName() ?? "transfer_proof_outbox_messages";
            var schema = entityType.GetSchema();
            var storeObject = StoreObjectIdentifier.Table(tableName, schema);
            string Col(string prop) => entityType.FindProperty(prop)?.GetColumnName(storeObject)
                ?? throw new InvalidOperationException($"Thiếu cột {prop} cho TransferProofOutboxMessage.");

            var table = FormatTable(tableName, schema);
            var idCol = Col(nameof(TransferProofOutboxMessage.Id));
            var statusCol = Col(nameof(TransferProofOutboxMessage.Status));
            var lockedByCol = Col(nameof(TransferProofOutboxMessage.LockedBy));
            var lockedUntilCol = Col(nameof(TransferProofOutboxMessage.LockedUntilUtc));
            var nextAttemptCol = Col(nameof(TransferProofOutboxMessage.NextAttemptAtUtc));
            var createdCol = Col(nameof(TransferProofOutboxMessage.CreatedAtUtc));

            var sql = $"""
                WITH due AS (
                    SELECT "{idCol}"
                    FROM {table}
                    WHERE ("{statusCol}" = 'PENDING' AND ("{nextAttemptCol}" IS NULL OR "{nextAttemptCol}" <= @p0))
                       OR ("{statusCol}" = 'PROCESSING' AND ("{lockedUntilCol}" IS NULL OR "{lockedUntilCol}" < @p0))
                    ORDER BY "{createdCol}" ASC, "{idCol}" ASC
                    LIMIT @p1
                    FOR UPDATE SKIP LOCKED
                )
                UPDATE {table} m
                SET "{statusCol}" = 'PROCESSING',
                    "{lockedByCol}" = @p2,
                    "{lockedUntilCol}" = @p3
                FROM due
                WHERE m."{idCol}" = due."{idCol}"
                RETURNING m.*
                """;

            var parameters = new object[]
            {
                new NpgsqlParameter("p0", NpgsqlDbType.TimestampTz) { Value = utcNow },
                new NpgsqlParameter("p1", NpgsqlDbType.Integer) { Value = batchSize },
                new NpgsqlParameter("p2", NpgsqlDbType.Varchar) { Value = safeWorker },
                new NpgsqlParameter("p3", NpgsqlDbType.TimestampTz) { Value = leaseUntil }
            };

            return await _dbContext.TransferProofOutboxMessages
                .FromSqlRaw(sql, parameters)
                .AsNoTracking()
                .ToListAsync(cancellationToken);
        }

        await InMemoryCasLock.WaitAsync(cancellationToken);
        try
        {
            var candidates = await _dbContext.TransferProofOutboxMessages
                .Where(m =>
                    (m.Status == "PENDING" && (m.NextAttemptAtUtc == null || m.NextAttemptAtUtc <= utcNow)) ||
                    (m.Status == "PROCESSING" && (m.LockedUntilUtc == null || m.LockedUntilUtc < utcNow)))
                .OrderBy(m => m.CreatedAtUtc)
                .ThenBy(m => m.Id)
                .Take(batchSize)
                .ToListAsync(cancellationToken);

            foreach (var msg in candidates)
            {
                msg.Status = "PROCESSING";
                msg.LockedBy = safeWorker;
                msg.LockedUntilUtc = leaseUntil;
            }

            if (candidates.Count > 0)
            {
                await _dbContext.SaveChangesAsync(cancellationToken);
            }

            return candidates;
        }
        finally
        {
            InMemoryCasLock.Release();
        }
    }

    public async Task MarkOutboxProcessedAsync(
        Guid messageId,
        DateTime processedAtUtc,
        CancellationToken cancellationToken = default)
    {
        var utcProcessed = EnsureUtc(processedAtUtc);

        if (_dbContext.Database.IsRelational())
        {
            var entityType = _dbContext.Model.FindEntityType(typeof(TransferProofOutboxMessage))!;
            var tableName = entityType.GetTableName() ?? "transfer_proof_outbox_messages";
            var schema = entityType.GetSchema();
            var storeObject = StoreObjectIdentifier.Table(tableName, schema);
            string Col(string prop) => entityType.FindProperty(prop)!.GetColumnName(storeObject)!;
            var table = FormatTable(tableName, schema);

            var sql = $"""
                UPDATE {table}
                SET "{Col(nameof(TransferProofOutboxMessage.Status))}" = 'PROCESSED',
                    "{Col(nameof(TransferProofOutboxMessage.ProcessedAtUtc))}" = @p0,
                    "{Col(nameof(TransferProofOutboxMessage.LockedBy))}" = NULL,
                    "{Col(nameof(TransferProofOutboxMessage.LockedUntilUtc))}" = NULL,
                    "{Col(nameof(TransferProofOutboxMessage.LastError))}" = NULL
                WHERE "{Col(nameof(TransferProofOutboxMessage.Id))}" = @p1
                """;

            await _dbContext.Database.ExecuteSqlRawAsync(sql, new object[]
            {
                new NpgsqlParameter("p0", NpgsqlDbType.TimestampTz) { Value = utcProcessed },
                new NpgsqlParameter("p1", NpgsqlDbType.Uuid) { Value = messageId }
            }, cancellationToken);
            return;
        }

        await InMemoryCasLock.WaitAsync(cancellationToken);
        try
        {
            var msg = await _dbContext.TransferProofOutboxMessages.FirstOrDefaultAsync(m => m.Id == messageId, cancellationToken);
            if (msg != null)
            {
                msg.Status = "PROCESSED";
                msg.ProcessedAtUtc = utcProcessed;
                msg.LockedBy = null;
                msg.LockedUntilUtc = null;
                msg.LastError = null;
                await _dbContext.SaveChangesAsync(cancellationToken);
            }
        }
        finally
        {
            InMemoryCasLock.Release();
        }
    }

    public async Task MarkOutboxFailedAsync(
        Guid messageId,
        string errorMessage,
        DateTime nowUtc,
        int maxAttempts = 5,
        TimeSpan? retryDelay = null,
        CancellationToken cancellationToken = default)
    {
        var utcNow = EnsureUtc(nowUtc);
        var safeErr = Truncate(errorMessage ?? "Unknown outbox error", 1000);
        var delay = retryDelay ?? TimeSpan.FromSeconds(5);

        if (_dbContext.Database.IsRelational())
        {
            var entityType = _dbContext.Model.FindEntityType(typeof(TransferProofOutboxMessage))!;
            var tableName = entityType.GetTableName() ?? "transfer_proof_outbox_messages";
            var schema = entityType.GetSchema();
            var storeObject = StoreObjectIdentifier.Table(tableName, schema);
            string Col(string prop) => entityType.FindProperty(prop)!.GetColumnName(storeObject)!;
            var table = FormatTable(tableName, schema);

            var attemptsCol = Col(nameof(TransferProofOutboxMessage.Attempts));
            var statusCol = Col(nameof(TransferProofOutboxMessage.Status));
            var nextAttemptCol = Col(nameof(TransferProofOutboxMessage.NextAttemptAtUtc));
            var sql = $"""
                UPDATE {table}
                SET "{attemptsCol}" = "{attemptsCol}" + 1,
                    "{Col(nameof(TransferProofOutboxMessage.LastError))}" = @p0,
                    "{Col(nameof(TransferProofOutboxMessage.LockedBy))}" = NULL,
                    "{Col(nameof(TransferProofOutboxMessage.LockedUntilUtc))}" = NULL,
                    "{statusCol}" = CASE WHEN "{attemptsCol}" + 1 >= @p1 THEN 'MANUAL_RECOVERY_REQUIRED' ELSE 'PENDING' END,
                    "{nextAttemptCol}" = CASE WHEN "{attemptsCol}" + 1 >= @p1 THEN NULL ELSE @p2 END
                WHERE "{Col(nameof(TransferProofOutboxMessage.Id))}" = @p3
                """;

            await _dbContext.Database.ExecuteSqlRawAsync(sql, new object[]
            {
                new NpgsqlParameter("p0", NpgsqlDbType.Varchar) { Value = safeErr },
                new NpgsqlParameter("p1", NpgsqlDbType.Integer) { Value = maxAttempts },
                new NpgsqlParameter("p2", NpgsqlDbType.TimestampTz) { Value = utcNow.Add(delay) },
                new NpgsqlParameter("p3", NpgsqlDbType.Uuid) { Value = messageId }
            }, cancellationToken);
            return;
        }

        await InMemoryCasLock.WaitAsync(cancellationToken);
        try
        {
            var msg = await _dbContext.TransferProofOutboxMessages.FirstOrDefaultAsync(m => m.Id == messageId, cancellationToken);
            if (msg != null)
            {
                msg.Attempts += 1;
                msg.LastError = safeErr;
                msg.LockedBy = null;
                msg.LockedUntilUtc = null;
                if (msg.Attempts >= maxAttempts)
                {
                    msg.Status = "MANUAL_RECOVERY_REQUIRED";
                    msg.NextAttemptAtUtc = null;
                }
                else
                {
                    msg.Status = "PENDING";
                    msg.NextAttemptAtUtc = utcNow.Add(delay);
                }
                await _dbContext.SaveChangesAsync(cancellationToken);
            }
        }
        finally
        {
            InMemoryCasLock.Release();
        }
    }

    private async Task AppendEventInternalAsync(TransferProofReviewEvent reviewEvent, CancellationToken cancellationToken)
    {
        _dbContext.TransferProofReviewEvents.Add(reviewEvent);
        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    private void DetachTrackedProof(Guid proofId)
    {
        var tracked = _dbContext.ChangeTracker.Entries<TransferProof>()
            .FirstOrDefault(e => e.Entity.Id == proofId);
        if (tracked != null)
        {
            tracked.State = EntityState.Detached;
        }
    }

    private void DetachTrackedAuction(Guid auctionId)
    {
        var tracked = _dbContext.ChangeTracker.Entries<AuctionEntity>()
            .FirstOrDefault(e => e.Entity.Id == auctionId);
        if (tracked != null)
        {
            tracked.State = EntityState.Detached;
        }
    }

    private static DateTime EnsureUtc(DateTime dt) =>
        dt.Kind == DateTimeKind.Utc ? dt : DateTime.SpecifyKind(dt.ToUniversalTime(), DateTimeKind.Utc);

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen];

    private static string FormatTable(string tableName, string? schema) =>
        string.IsNullOrWhiteSpace(schema) ? $"\"{tableName}\"" : $"\"{schema}\".\"{tableName}\"";

    private sealed record TransferProofColumns(
        string Id,
        string AuctionId,
        string ProofStatus,
        string RejectionReason,
        string VerifiedAt,
        string VerifiedByAdminId,
        string WithdrawnAt,
        string AssignedToUserId,
        string ClaimedAt,
        string ReviewDueAt,
        string IsPriority,
        string PriorityReason,
        string PrioritySetAt,
        string PrioritySetByUserId,
        string Version,
        string UpdatedDate,
        string UpdatedBy);

    private sealed record AuctionColumns(
        string Id,
        string AssignedProofReviewerId,
        string ProofReviewClaimedAt);

    private static (string QualifiedTable, TransferProofColumns Columns) ResolveTransferProofMapping(IModel model)
    {
        var entityType = model.FindEntityType(typeof(TransferProof))
            ?? throw new InvalidOperationException("Không tìm thấy EF Core metadata cho TransferProof.");
        var tableName = entityType.GetTableName() ?? "transfer_proofs";
        var schema = entityType.GetSchema();
        var storeObject = StoreObjectIdentifier.Table(tableName, schema);

        string Col(string prop) => entityType.FindProperty(prop)?.GetColumnName(storeObject)
            ?? throw new InvalidOperationException($"Thiếu ánh xạ cột cho TransferProof.{prop}.");

        var cols = new TransferProofColumns(
            Id: Col(nameof(TransferProof.Id)),
            AuctionId: Col(nameof(TransferProof.AuctionId)),
            ProofStatus: Col(nameof(TransferProof.ProofStatus)),
            RejectionReason: Col(nameof(TransferProof.RejectionReason)),
            VerifiedAt: Col(nameof(TransferProof.VerifiedAt)),
            VerifiedByAdminId: Col(nameof(TransferProof.VerifiedByAdminId)),
            WithdrawnAt: Col(nameof(TransferProof.WithdrawnAt)),
            AssignedToUserId: Col(nameof(TransferProof.AssignedToUserId)),
            ClaimedAt: Col(nameof(TransferProof.ClaimedAt)),
            ReviewDueAt: Col(nameof(TransferProof.ReviewDueAt)),
            IsPriority: Col(nameof(TransferProof.IsPriority)),
            PriorityReason: Col(nameof(TransferProof.PriorityReason)),
            PrioritySetAt: Col(nameof(TransferProof.PrioritySetAt)),
            PrioritySetByUserId: Col(nameof(TransferProof.PrioritySetByUserId)),
            Version: Col(nameof(TransferProof.Version)),
            UpdatedDate: Col(nameof(TransferProof.UpdatedDate)),
            UpdatedBy: Col(nameof(TransferProof.UpdatedBy)));

        return (FormatTable(tableName, schema), cols);
    }

    private static (string QualifiedTable, AuctionColumns Columns) ResolveAuctionMapping(IModel model)
    {
        var entityType = model.FindEntityType(typeof(AuctionEntity))
            ?? throw new InvalidOperationException("Không tìm thấy EF Core metadata cho Auction.");
        var tableName = entityType.GetTableName() ?? "auctions";
        var schema = entityType.GetSchema();
        var storeObject = StoreObjectIdentifier.Table(tableName, schema);

        string Col(string prop) => entityType.FindProperty(prop)?.GetColumnName(storeObject)
            ?? throw new InvalidOperationException($"Thiếu ánh xạ cột cho Auction.{prop}.");

        var cols = new AuctionColumns(
            Id: Col(nameof(AuctionEntity.Id)),
            AssignedProofReviewerId: Col(nameof(AuctionEntity.AssignedProofReviewerId)),
            ProofReviewClaimedAt: Col(nameof(AuctionEntity.ProofReviewClaimedAt)));

        return (FormatTable(tableName, schema), cols);
    }
}
