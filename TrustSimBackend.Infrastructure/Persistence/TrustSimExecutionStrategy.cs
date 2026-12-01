using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql.EntityFrameworkCore.PostgreSQL;

namespace TrustSimBackend.Infrastructure.Persistence;

// Select at execution time, not while EF is constructing its service graph.
// Individual statements inside an explicit transaction must not be retried independently.
public sealed class TrustSimExecutionStrategy(ExecutionStrategyDependencies dependencies) : IExecutionStrategy
{
    private readonly IExecutionStrategy retry = new NpgsqlRetryingExecutionStrategy(dependencies, 3, TimeSpan.FromSeconds(5), null);
    private readonly IExecutionStrategy single = new NonRetryingExecutionStrategy(dependencies);
    private IExecutionStrategy Current => dependencies.CurrentContext.Context.Database.CurrentTransaction == null ? retry : single;
    public bool RetriesOnFailure => true;
    public TResult Execute<TState, TResult>(TState state, Func<DbContext, TState, TResult> operation,
        Func<DbContext, TState, ExecutionResult<TResult>>? verifySucceeded) => Current.Execute(state, operation, verifySucceeded);
    public Task<TResult> ExecuteAsync<TState, TResult>(TState state,
        Func<DbContext, TState, CancellationToken, Task<TResult>> operation,
        Func<DbContext, TState, CancellationToken, Task<ExecutionResult<TResult>>>? verifySucceeded,
        CancellationToken cancellationToken = default) => Current.ExecuteAsync(state, operation, verifySucceeded, cancellationToken);
}
