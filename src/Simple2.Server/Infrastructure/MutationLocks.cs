using System.Collections.Concurrent;

namespace Simple2.Server.Infrastructure;

// Single-process deployment. A DB transaction remains the final serialization/constraint boundary.
public sealed class DatabaseWriteGate
{
    private readonly SemaphoreSlim gate = new(1, 1);
    public async ValueTask<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        return new Release(gate);
    }
    private sealed class Release(SemaphoreSlim gate) : IDisposable
    {
        private int disposed;
        public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) gate.Release(); }
    }
}

public sealed class ConversationLocks
{
    private readonly ConcurrentDictionary<Guid, object> active = new();
    internal int Count => active.Count;
    public IDisposable Enter(Guid id)
    {
        var token = new object();
        if (!active.TryAdd(id, token)) throw ApiFault.Busy();
        return new Release(active, id, token);
    }
    private sealed class Release(ConcurrentDictionary<Guid, object> active, Guid id, object token) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                ((ICollection<KeyValuePair<Guid, object>>)active).Remove(new(id, token));
        }
    }
}
