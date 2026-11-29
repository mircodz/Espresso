using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Espresso.Tests;

/// <summary>
/// A read that finds its key present allocates nothing: the get-or-load overloads probe the cache
/// before they build the wrapper that a miss needs, and a loading cache binds its loader once.
/// </summary>
public sealed class HitAllocationTest
{
    private const int Keys = 64;
    private const int Iterations = 20_000;

    private const int Rounds = 5;

    // The runtime itself may allocate a little now and then (e.g. while tiering code up); a per-call
    // allocation would cost at least Iterations * 24 bytes in every round.
    private const long Tolerance = 2_048;

    /// <summary>Returns the fewest bytes the thread allocated over a round of reads, after a warm-up.</summary>
    private static long AllocatedBy(Action<int> read)
    {
        for (int i = 0; i < Iterations; i++)
        {
            read(i); // warm up: tier up the path and let maintenance settle
        }
        long fewest = long.MaxValue;
        for (int round = 0; round < Rounds; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Iterations; i++)
            {
                read(i);
            }
            fewest = Math.Min(fewest, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return fewest;
    }

    private static EspressoBuilder<int, string> NewBuilder()
        => Cache.NewBuilder<int, string>()
            .MaximumSize(1_000)
            .Executor(DirectExecutor.Instance)
            .RecordStats();

    private static readonly string[] Values = CreateValues();

    private static string[] CreateValues()
    {
        var values = new string[Keys];
        for (int i = 0; i < Keys; i++)
        {
            values[i] = "v" + i;
        }
        return values;
    }

    private static void Fill(IAsyncCache<int, string> cache)
    {
        for (int i = 0; i < Keys; i++)
        {
            cache.Put(i, Task.FromResult(Values[i]));
        }
    }

    [Fact]
    public void AsyncGet_WithSynchronousFunction_AllocatesNothingOnAHit()
    {
        var cache = NewBuilder().BuildAsync();
        Fill(cache);
        Func<int, string?> load = _ => throw new InvalidOperationException("must not load");

        long allocated = AllocatedBy(i => cache.Get(i % Keys, load).GetAwaiter().GetResult());

        Assert.InRange(allocated, 0, Tolerance);
        Assert.Equal((1L + Rounds) * Iterations, cache.Stats().HitCount);
        Assert.Equal(0, cache.Stats().MissCount);
    }

    [Fact]
    public void AsyncGet_WithAsynchronousFunction_AllocatesNothingOnAHit()
    {
        var cache = NewBuilder().BuildAsync();
        Fill(cache);
        Func<int, CancellationToken, Task<string?>> load = (_, _) => throw new InvalidOperationException("must not load");

        long allocated = AllocatedBy(i => cache.Get(i % Keys, load).GetAwaiter().GetResult());

        Assert.InRange(allocated, 0, Tolerance);
        Assert.Equal((1L + Rounds) * Iterations, cache.Stats().HitCount);
    }

    [Fact]
    public async Task AsyncLoadingGet_AllocatesNothingOnAHit()
    {
        var cache = NewBuilder().BuildAsync((int k, CancellationToken _) => Task.FromResult<string?>(Values[k]));
        for (int i = 0; i < Keys; i++)
        {
            Assert.Equal(Values[i], await cache.Get(i));
        }

        long allocated = AllocatedBy(i => cache.Get(i % Keys).GetAwaiter().GetResult());

        Assert.InRange(allocated, 0, Tolerance);
        Assert.Equal((1L + Rounds) * Iterations, cache.Stats().HitCount);
        Assert.Equal(Keys, cache.Stats().MissCount);
    }

    [Fact]
    public void BoundedLoadingGet_AllocatesNothingOnAHit()
    {
        var cache = NewBuilder().Build(k => Values[k]);
        for (int i = 0; i < Keys; i++)
        {
            cache.Get(i);
        }

        long allocated = AllocatedBy(i => cache.Get(i % Keys));

        Assert.InRange(allocated, 0, Tolerance);
        Assert.Equal((1L + Rounds) * Iterations, cache.Stats().HitCount);
    }

    [Fact]
    public void UnboundedLoadingGet_AllocatesNothingOnAHit()
    {
        var cache = Cache.NewBuilder<int, string>().RecordStats().Build(k => Values[k]);
        for (int i = 0; i < Keys; i++)
        {
            cache.Get(i);
        }

        long allocated = AllocatedBy(i => cache.Get(i % Keys));

        Assert.InRange(allocated, 0, Tolerance);
        Assert.Equal((1L + Rounds) * Iterations, cache.Stats().HitCount);
    }

    [Fact]
    public async Task AsyncGetAll_AllHits_CompletesWithoutWaiting()
    {
        var cache = NewBuilder().BuildAsync((int k, CancellationToken _) => Task.FromResult<string?>(Values[k]));
        Fill((IAsyncCache<int, string>)cache);

        Task<System.Collections.Generic.IReadOnlyDictionary<int, string>> all = cache.GetAll(new[] { 1, 2, 3, 2 });

        Assert.True(all.IsCompletedSuccessfully);
        var result = await all;
        Assert.Equal(new[] { 1, 2, 3 }, result.Keys);
        Assert.Equal(Values[2], result[2]);
        Assert.Equal(3, cache.Stats().HitCount);
        Assert.Equal(0, cache.Stats().MissCount);
    }
}
