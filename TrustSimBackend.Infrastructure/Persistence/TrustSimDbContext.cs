using System.Linq.Expressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using TrustSimBackend.Domain.Base;
using TrustSimBackend.Domain.Entities.Ai;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Chat;
using TrustSimBackend.Domain.Entities.Dispute;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Infrastructure.Persistence.Interceptors;
using TrustSimBackend.Application.Common.Exceptions;
using Microsoft.EntityFrameworkCore.Metadata;

namespace TrustSimBackend.Infrastructure.Persistence;

public class TrustSimDbContext : IdentityDbContext<UserAccount, IdentityRole<Guid>, Guid>
{
    public TrustSimDbContext(DbContextOptions<TrustSimDbContext> options) : base(options)
    {
    }

    #region Trade DbSets
    public DbSet<TradeTransaction> TradeTransactions => Set<TradeTransaction>();
    public DbSet<SimTransfer> SimTransfers => Set<SimTransfer>();
    public DbSet<TransferContract> TransferContracts => Set<TransferContract>();
    public DbSet<TransferProof> TransferProofs => Set<TransferProof>();
    public DbSet<TransferProofImage> TransferProofImages => Set<TransferProofImage>();
    public DbSet<TransferProofReviewEvent> TransferProofReviewEvents => Set<TransferProofReviewEvent>();
    public DbSet<TransferProofOutboxMessage> TransferProofOutboxMessages => Set<TransferProofOutboxMessage>();
    public DbSet<DigitalSignature> DigitalSignatures => Set<DigitalSignature>();
    #endregion

    #region Identity DbSets
    public DbSet<UserAccount> UserAccounts => Set<UserAccount>();
    public DbSet<UserProfile> UserProfiles => Set<UserProfile>();
    public DbSet<UserSecurityProfile> UserSecurityProfiles => Set<UserSecurityProfile>();
    public DbSet<IdentityVerification> IdentityVerifications => Set<IdentityVerification>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    #endregion

    #region Sim DbSets
    public DbSet<SimNumber> SimNumbers => Set<SimNumber>();
    public DbSet<SimCarrier> SimCarriers => Set<SimCarrier>();
    public DbSet<SimCategory> SimCategories => Set<SimCategory>();
    public DbSet<SimCategoryMapping> SimCategoryMappings => Set<SimCategoryMapping>();
    public DbSet<SimOwnership> SimOwnerships => Set<SimOwnership>();
    public DbSet<SimVerification> SimVerifications => Set<SimVerification>();
    public DbSet<PhonePrefix> PhonePrefixes => Set<PhonePrefix>();
    public DbSet<FormatRhythm> FormatRhythms => Set<FormatRhythm>();
    #endregion

    #region Financial DbSets
    public DbSet<Escrow> Escrows => Set<Escrow>();
    public DbSet<Wallet> Wallets => Set<Wallet>();
    public DbSet<WalletTransaction> WalletTransactions => Set<WalletTransaction>();
    public DbSet<AuctionTransaction> AuctionTransactions => Set<AuctionTransaction>();
    public DbSet<LedgerJournal> LedgerJournals => Set<LedgerJournal>();
    public DbSet<LedgerEntry> LedgerEntries => Set<LedgerEntry>();
    public DbSet<PaymentIntent> PaymentIntents => Set<PaymentIntent>();
    #endregion

    #region Auction DbSets
    public DbSet<AuctionAlertPreference> AuctionAlertPreferences => Set<AuctionAlertPreference>();
    public DbSet<AuctionAlertEvent> AuctionAlertEvents => Set<AuctionAlertEvent>();
    public DbSet<AuctionAlertDelivery> AuctionAlertDeliveries => Set<AuctionAlertDelivery>();
    public DbSet<Auction> Auctions => Set<Auction>();
    public DbSet<Bid> Bids => Set<Bid>();
    public DbSet<AuctionParticipant> AuctionParticipants => Set<AuctionParticipant>();
    public DbSet<AuctionDeposit> AuctionDeposits => Set<AuctionDeposit>();
    public DbSet<AuctionResult> AuctionResults => Set<AuctionResult>();
    public DbSet<AuctionRule> AuctionRules => Set<AuctionRule>();
    public DbSet<FraudAssessment> FraudAssessments => Set<FraudAssessment>();
    #endregion

    #region Dispute DbSets
    public DbSet<DisputeTicket> DisputeTickets => Set<DisputeTicket>();
    public DbSet<DisputeProof> DisputeProofs => Set<DisputeProof>();
    public DbSet<DisputeEvent> DisputeEvents => Set<DisputeEvent>();
    public DbSet<DisputeAsset> DisputeAssets => Set<DisputeAsset>();
    public DbSet<TradeDisputeHold> TradeDisputeHolds => Set<TradeDisputeHold>();
    public DbSet<DisputeOutboxMessage> DisputeOutboxMessages => Set<DisputeOutboxMessage>();
    public DbSet<DisputeFinancialSettlement> DisputeFinancialSettlements => Set<DisputeFinancialSettlement>();
    #endregion

    #region System DbSets
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    #endregion

    #region AI & RAG DbSets
    public DbSet<DocumentChunk> DocumentChunks => Set<DocumentChunk>();
    public DbSet<SimValuation> SimValuations => Set<SimValuation>();
    public DbSet<AiConsultationSession> AiConsultationSessions => Set<AiConsultationSession>();
    public DbSet<AiConsultationMessage> AiConsultationMessages => Set<AiConsultationMessage>();
    public DbSet<AiTelemetryLog> AiTelemetryLogs => Set<AiTelemetryLog>();
    public DbSet<AiEvaluationResult> AiEvaluationResults => Set<AiEvaluationResult>();
    #endregion

    #region Chat DbSets
    public DbSet<ChatConversation> ChatConversations => Set<ChatConversation>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();
    #endregion

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Ánh xạ lại các bảng Identity về tên chuẩn snake_case
        modelBuilder.Entity<UserAccount>().ToTable("user_account");
        modelBuilder.Entity<IdentityRole<Guid>>().ToTable("role");
        modelBuilder.Entity<IdentityUserRole<Guid>>().ToTable("user_role");
        modelBuilder.Entity<IdentityUserClaim<Guid>>().ToTable("user_claim");
        modelBuilder.Entity<IdentityUserLogin<Guid>>().ToTable("user_login");
        modelBuilder.Entity<IdentityRoleClaim<Guid>>().ToTable("role_claim");
        modelBuilder.Entity<IdentityUserToken<Guid>>().ToTable("user_token");

        // Kích hoạt extension pgvector trên PostgreSQL
        modelBuilder.HasPostgresExtension("vector");

        // Tự động quét và áp dụng tất cả các file cấu hình Fluent API (IEntityTypeConfiguration) nằm trong Assembly này.
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(TrustSimDbContext).Assembly);

        // Tự động cấu hình Global Query Filter cho tất cả các thực thể triển khai ISoftDelete
        // Chỉ áp dụng trên Root Entity Type (BaseType == null) để tránh lỗi runtime của EF Core
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            if (typeof(ISoftDelete).IsAssignableFrom(entityType.ClrType) && entityType.BaseType == null)
            {
                var parameter = Expression.Parameter(entityType.ClrType, "e");
                var isDeletedProperty = Expression.Property(parameter, nameof(ISoftDelete.IsDeleted));
                var compareExpression = Expression.Equal(isDeletedProperty, Expression.Constant(false));
                var lambda = Expression.Lambda(compareExpression, parameter);

                modelBuilder.Entity(entityType.ClrType).HasQueryFilter(lambda);
            }
        }
    }
    /// <summary>
    /// Kích hoạt tự động chuyển đổi tên Entity và Property sang snake_case
    /// </summary>
    /// <param name="optionsBuilder"></param>
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);
        
        // Kích hoạt tự động chuyển đổi tên Entity và Property sang snake_case
        optionsBuilder.UseSnakeCaseNamingConvention();

        // Kích hoạt bảo vệ tính bất biến của sổ cái (Append-Only)
        optionsBuilder.AddInterceptors(new LedgerImmutabilityInterceptor());
    }

    // Thực thi Interface IUnitOfWork
    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        => Database.CurrentTransaction == null
            ? await Database.CreateExecutionStrategy().ExecuteAsync(() => SaveGuardedAsync(cancellationToken))
            : await SaveGuardedAsync(cancellationToken);

    private async Task<int> SaveGuardedAsync(CancellationToken cancellationToken)
    {
        // This runs before the same SaveChanges transaction as auction creation, including non-HTTP writers.
        foreach (var entry in ChangeTracker.Entries<Auction>().Where(x => x.State == EntityState.Added).ToArray())
        {
            if (!AuctionAlertEvents.Local.Any(x => x.AuctionId == entry.Entity.Id))
                AuctionAlertEvents.Add(new AuctionAlertEvent { AuctionId = entry.Entity.Id,
                    DueAtUtc = entry.Entity.RegistrationStartAt, CreatedAtUtc = DateTime.UtcNow });
        }
        if (ChangeTracker.Entries<DisputeEvent>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Dispute events are append-only.");
        if (ChangeTracker.Entries<DisputeFinancialSettlement>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Dispute settlements are append-only.");
        var ids = ChangeTracker.Entries<TradeTransaction>().Where(x => x.State == EntityState.Modified).Select(x => x.Entity.Id)
            .Concat(ChangeTracker.Entries<SimTransfer>().Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).Select(x => x.Entity.TradeTransactionId))
            .Concat(ChangeTracker.Entries<Escrow>().Where(x => x.State is EntityState.Modified or EntityState.Deleted).Select(x => x.Entity.TradeTransactionId)).ToHashSet();
        var auctionIds = ChangeTracker.Entries<TransferProof>().Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Select(x => x.Entity.AuctionId).ToArray();
        if (auctionIds.Length > 0)
            foreach (var id in await TradeTransactions.Where(x => auctionIds.Contains(x.AuctionId)).Select(x => x.Id).ToListAsync(cancellationToken)) ids.Add(id);
        var escrowIds = ChangeTracker.Entries<LedgerJournal>().Where(x => x.State == EntityState.Added && x.Entity.ReferenceType == "Escrow"
                && x.Entity.ReferenceId.HasValue && x.Entity.TransactionType is Domain.Enums.LedgerTransactionType.ESCROW_RELEASE or Domain.Enums.LedgerTransactionType.ESCROW_REFUND)
            .Select(x => x.Entity.ReferenceId!.Value).ToArray();
        if (escrowIds.Length > 0)
            foreach (var id in await Escrows.Where(x => escrowIds.Contains(x.Id)).Select(x => x.TradeTransactionId).ToListAsync(cancellationToken)) ids.Add(id);
        await using var tx = ids.Count > 0 && Database.IsRelational() && Database.CurrentTransaction == null
            ? await Database.BeginTransactionAsync(cancellationToken) : null;
        try
        {
            foreach (var id in ids.OrderBy(x => x))
            {
                await LockDisputeTradeAsync(id, cancellationToken);
                if (DisputeResumeTradeId != id) await EnsureTradeNotHeldAsync(id, cancellationToken);
            }
            if (escrowIds.Length > 0)
            {
                if (escrowIds.Distinct().Count() != escrowIds.Length)
                    throw new DisputeStateConflictException("Không thể chi một khoản ký quỹ nhiều lần trong cùng giao dịch.", new { code = "ESCROW_ALREADY_SETTLED" });
                var settled = await Escrows.AsNoTracking().Where(x => escrowIds.Contains(x.Id)
                    && x.EscrowStatus != Domain.Enums.EscrowStatus.HELD && x.EscrowStatus != Domain.Enums.EscrowStatus.FROZEN)
                    .Select(x => new { EscrowId = x.Id, Status = x.EscrowStatus.ToString() }).FirstOrDefaultAsync(cancellationToken);
                var alreadyPosted = await LedgerJournals.AsNoTracking().AnyAsync(x => x.ReferenceType == "Escrow"
                    && x.ReferenceId.HasValue && escrowIds.Contains(x.ReferenceId.Value)
                    && (x.TransactionType == Domain.Enums.LedgerTransactionType.ESCROW_RELEASE || x.TransactionType == Domain.Enums.LedgerTransactionType.ESCROW_REFUND), cancellationToken);
                if (settled != null || alreadyPosted)
                    throw new DisputeStateConflictException("Khoản ký quỹ đã được xử lý hoặc không còn được giữ; không thể chi lần nữa.",
                        (object?)settled ?? new { code = "ESCROW_ALREADY_SETTLED" });
            }
            foreach (var escrowEntry in ChangeTracker.Entries<Escrow>().Where(x => x.State == EntityState.Modified))
            {
                var previous = await Escrows.AsNoTracking().Where(x => x.Id == escrowEntry.Entity.Id)
                    .Select(x => new { x.EscrowStatus, x.EscrowAmount }).SingleOrDefaultAsync(cancellationToken);
                if (previous != null && previous.EscrowStatus is Domain.Enums.EscrowStatus.RELEASED or Domain.Enums.EscrowStatus.REFUNDED
                    && (previous.EscrowStatus != escrowEntry.Entity.EscrowStatus || previous.EscrowAmount != escrowEntry.Entity.EscrowAmount))
                    throw new DisputeStateConflictException("Không được ghi đè khoản ký quỹ đã kết thúc.", new { escrowEntry.Entity.Id, Status = previous.EscrowStatus.ToString() });
            }
            var result = await base.SaveChangesAsync(acceptAllChangesOnSuccess: tx == null, cancellationToken);
            if (tx != null)
            {
                await tx.CommitAsync(cancellationToken);
                ChangeTracker.AcceptAllChanges();
            }
            return result;
        }
        finally { DisputeResumeTradeId = null; }
    }

    internal Guid? DisputeResumeTradeId { get; set; }
    internal Guid? DisputeSettlementTradeId { get; set; }

    public async Task LockDisputeTradeAsync(Guid tradeId, CancellationToken ct)
    {
        if (!Database.IsRelational()) return;
        if (Database.CurrentTransaction == null) throw new InvalidOperationException("Trade lock requires a transaction.");
        var entity = Model.FindEntityType(typeof(TradeTransaction))!;
        var table = entity.GetTableName()!;
        var schema = entity.GetSchema();
        var column = entity.FindProperty(nameof(TradeTransaction.Id))!.GetColumnName(StoreObjectIdentifier.Table(table, schema));
        static string Quote(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
        var qualified = schema == null ? Quote(table) : Quote(schema) + "." + Quote(table);
        var sql = $"SELECT {Quote(column!)} FROM {qualified} WHERE {Quote(column!)} = @p0 FOR UPDATE";
        await Database.SqlQueryRaw<Guid>(sql,
            new Npgsql.NpgsqlParameter("p0", tradeId)).ToListAsync(ct);
    }

    public async Task EnsureTradeNotHeldAsync(Guid tradeId, CancellationToken ct)
    {
        // Only the authorized settlement orchestrator sets this scope while owning the trade transaction.
        if (DisputeSettlementTradeId == tradeId && (!Database.IsRelational() || Database.CurrentTransaction != null)) return;
        var hold = await TradeDisputeHolds.AsNoTracking().Where(x => x.TradeId == tradeId && x.ReleasedAtUtc == null)
            .Select(x => new { x.TicketId, IsOnHold = true }).FirstOrDefaultAsync(ct);
        if (hold != null) throw new DisputeStateConflictException("Giao dịch đang tạm dừng để xử lý phản ánh.", hold, "TRADE_ON_DISPUTE_HOLD");
    }
}
