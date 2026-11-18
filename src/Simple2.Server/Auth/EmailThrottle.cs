using Microsoft.Extensions.Caching.Memory;
using Simple2.Server.Infrastructure;

namespace Simple2.Server.Auth;

// Bounded, short-lived, single-host abuse protection in addition to IP limits and Identity lockout.
public sealed class EmailThrottle : IDisposable
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 5_000 });
    private readonly object sync = new();
    public void Check(string purpose, string normalizedEmail, int limit, HttpContext context)
    {
        lock (sync)
        {
            var key = purpose + ":" + normalizedEmail;
            if (!cache.TryGetValue<Counter>(key, out var counter))
            {
                counter = new Counter();
                cache.Set(key, counter, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15), Size = 1 });
            }
            if (++counter!.Value <= limit) return;
            context.Response.Headers.RetryAfter = "900";
            throw new ApiFault(429, "rate_limited", "Too many attempts. Try again later.");
        }
    }
    private sealed class Counter { public int Value; }
    public void Dispose() => cache.Dispose();
}
