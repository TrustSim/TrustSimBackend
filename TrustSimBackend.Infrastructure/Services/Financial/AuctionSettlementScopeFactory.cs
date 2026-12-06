using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.Infrastructure.Services.Financial;

public sealed class AuctionSettlementScopeFactory(TrustSimDbContext db) : IAuctionSettlementScopeFactory
{
    // Also keeps multi-journal settlements ordered with respect to each other in this process.
    private static readonly SemaphoreSlim Gate = new(1, 1);
    public async Task<IAuctionSettlementScope> BeginAsync(Guid auctionId, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        IDbContextTransaction? transaction = null;
        try
        {
            if (db.Database.IsRelational())
            {
                transaction = await db.Database.BeginTransactionAsync(ct);
                var entity = db.Model.FindEntityType(typeof(Auction))!;
                var table = entity.GetTableName()!;
                var schema = entity.GetSchema();
                var store = StoreObjectIdentifier.Table(table, schema);
                var column = entity.FindProperty(nameof(Auction.Id))!.GetColumnName(store)!;
                static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
                var qualified = schema == null ? Quote(table) : Quote(schema) + "." + Quote(table);
                // Identifiers come only from EF metadata and are quoted; the user value is a parameter.
                var sql = $"SELECT {Quote(column)} AS \"Value\" FROM {qualified} WHERE {Quote(column)} = @id FOR UPDATE";
                await db.Database.SqlQueryRaw<Guid>(sql, new NpgsqlParameter("id", auctionId)).ToListAsync(ct);
            }
            db.ChangeTracker.Clear();
            return new Scope(db, transaction);
        }
        catch
        {
            try { if (transaction != null) await transaction.DisposeAsync(); }
            finally { Gate.Release(); }
            throw;
        }
    }

    private sealed class Scope(TrustSimDbContext db, IDbContextTransaction? transaction) : IAuctionSettlementScope
    {
        private bool released;
        private bool committed;
        public async Task CommitAsync(CancellationToken ct)
        {
            if (transaction != null) await transaction.CommitAsync(ct);
            committed = true;
            await ReleaseAsync();
        }
        public async ValueTask DisposeAsync()
        {
            if (released) return;
            try { if (!committed && transaction != null) await transaction.RollbackAsync(CancellationToken.None); }
            finally { db.ChangeTracker.Clear(); await ReleaseAsync(); }
        }
        private async Task ReleaseAsync()
        {
            if (released) return;
            released = true;
            try { if (transaction != null) await transaction.DisposeAsync(); }
            finally { Gate.Release(); }
        }
    }
}
