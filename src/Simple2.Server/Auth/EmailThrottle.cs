using System.Globalization;
using Microsoft.Extensions.Caching.Memory;
using Simple2.Server.Configuration;
using Simple2.Server.Infrastructure;

namespace Simple2.Server.Auth;

// Bounded, short-lived, single-host abuse protection in addition to IP limits and Identity lockout.
public sealed class EmailThrottle(ServerSettings settings) : IDisposable
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 5_000 });
    private readonly object sync = new();
    public void CheckVerification(string normalizedEmail, HttpContext context) =>
        Check("verification", normalizedEmail, settings.VerificationEmailRateLimit, context);

    public void CheckLogin(string normalizedEmail, HttpContext context) =>
        Check("login", normalizedEmail, settings.LoginEmailRateLimit, context);

    private void Check(string purpose, string normalizedEmail, RequestRateLimit limit, HttpContext context)
    {
        lock (sync)
        {
            var key = purpose + ":" + normalizedEmail;
            if (!cache.TryGetValue<Counter>(key, out var counter))
            {
                counter = new Counter();
                cache.Set(key, counter, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = limit.Window, Size = 1 });
            }
            if (counter!.Value < limit.Permits)
            {
                counter.Value++;
                return;
            }
            context.Response.Headers.RetryAfter = ((int)limit.Window.TotalSeconds).ToString(CultureInfo.InvariantCulture);
            throw new ApiFault(429, "rate_limited", "Too many attempts. Try again later.");
        }
    }
    private sealed class Counter { public int Value; }
    public void Dispose() => cache.Dispose();
}
