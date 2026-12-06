namespace TrustSimBackend.Application.Common.Interfaces;

/// <summary>Lock the auction before reading its state; commit all settlement writes together.</summary>
public interface IAuctionSettlementScopeFactory
{
    Task<IAuctionSettlementScope> BeginAsync(Guid auctionId, CancellationToken cancellationToken);
}

public interface IAuctionSettlementScope : IAsyncDisposable
{
    Task CommitAsync(CancellationToken cancellationToken);
}
