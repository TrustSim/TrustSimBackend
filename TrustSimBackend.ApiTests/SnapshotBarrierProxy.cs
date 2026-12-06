using System.Reflection;
using TrustSimBackend.Application.Common.Interfaces;

namespace TrustSimBackend.ApiTests;

public sealed class SnapshotReadGate
{
    public bool Enabled { get; set; }
    private int arrivals;
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async Task<SmartCaContractPdfSnapshot?> Read(Task<SmartCaContractPdfSnapshot?> read)
    {
        var result = await read;
        if (!Enabled || Interlocked.Increment(ref arrivals) > 2) return result;
        if (Volatile.Read(ref arrivals) == 2) ready.TrySetResult();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10)); return result;
    }
}

/// <summary>Pass-through real Redis store; coordinates only the two initial reads to reproduce the race deterministically.</summary>
public class SnapshotBarrierProxy : DispatchProxy
{
    public ISmartCaSessionStore Target { get; set; } = null!;
    public SnapshotReadGate Gate { get; set; } = null!;
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var result = targetMethod!.Invoke(Target, args);
        return targetMethod.Name == nameof(ISmartCaSessionStore.GetContractSnapshotAsync)
            ? Gate.Read((Task<SmartCaContractPdfSnapshot?>)result!) : result;
    }
}
