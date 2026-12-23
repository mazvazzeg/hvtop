global using System.Diagnostics;
using hvtop.Native;

using var release = new ManualResetEventSlim();
var calls = 0;
var warnings = new List<string>();
var cache = new InventoryCache<string>("pending", TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5), token =>
{
    if (!release.Wait(TimeSpan.FromSeconds(5), token)) throw new TimeoutException();
    return Interlocked.Increment(ref calls) switch
    {
        1 => "first",
        2 => throw new InvalidOperationException("timeout"),
        _ => "recovered"
    };
});

cache.Start(false, default);
cache.Start(true, default);
cache.Poll(false, warnings.Add);
if (!cache.Refreshing || cache.Current != "pending") throw new Exception("Sampling blocked.");
release.Set();
cache.Poll(true, warnings.Add);
cache.Start(false, default);
if (calls != 1 || cache.Refreshing || cache.Current != "first") throw new Exception("Duplicate refresh.");

cache.Start(true, default);
cache.Poll(true, warnings.Add);
cache.Start(false, default);
if (cache.Refreshing || cache.Current != "first" || warnings.Single() != "timeout")
    throw new Exception("Failed refresh lost data or retried immediately.");

cache.Start(true, default);
cache.Poll(true, warnings.Add);
if (cache.Current != "recovered") throw new Exception("Manual retry failed.");
Console.WriteLine("Inventory cache checks passed.");
