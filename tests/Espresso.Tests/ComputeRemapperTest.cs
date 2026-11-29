using System;
using Espresso.Internal;
using Xunit;

namespace Espresso.Tests;

/// <summary>
/// The map's struct-remapper compute behaves like the delegate overload (insert, update, remove, a
/// recursive update rejected), carries the caller's state out by reference, and lets the cache's
/// computing miss run without allocating a closure.
/// </summary>
public sealed class ComputeRemapperTest
{
    private struct Recording : ConcurrentHashMap<int, string>.IRemapper
    {
        public string? Result;
        public string? Seen;
        public int Calls;

        public string? Remap(int key, string? current)
        {
            Calls++;
            Seen = current;
            return Result;
        }
    }

    [Fact]
    public void Compute_WithAStructRemapper_InsertsUpdatesAndRemoves_AndReturnsItsState()
    {
        var map = new ConcurrentHashMap<int, string>();

        var insert = new Recording { Result = "a" };
        Assert.Equal("a", map.Compute(1, ref insert));
        Assert.Equal(1, insert.Calls);
        Assert.Null(insert.Seen);

        var update = new Recording { Result = "b" };
        Assert.Equal("b", map.Compute(1, ref update));
        Assert.Equal("a", update.Seen);
        Assert.Equal("b", map.GetOrDefault(1));

        var remove = new Recording { Result = null };
        Assert.Null(map.Compute(1, ref remove));
        Assert.Equal("b", remove.Seen);
        Assert.Equal(0, map.Count);

        var absent = new Recording { Result = null };
        Assert.Null(map.Compute(2, ref absent));
        Assert.Equal(1, absent.Calls);
        Assert.Equal(0, map.Count);
    }

    private struct Recursive(ConcurrentHashMap<int, string> map) : ConcurrentHashMap<int, string>.IRemapper
    {
        public string? Remap(int key, string? current)
        {
            var inner = new Recording { Result = "inner" };
            return map.Compute(key, ref inner);
        }
    }

    [Fact]
    public void Compute_WithAStructRemapper_RejectsARecursiveUpdate()
    {
        var map = new ConcurrentHashMap<int, string>();
        var recursive = new Recursive(map);

        var error = Assert.Throws<InvalidOperationException>(() => map.Compute(1, ref recursive));

        Assert.Equal("Recursive update", error.Message);
        Assert.Equal(0, map.Count);
    }

    [Fact]
    public void SyncGet_OnAMiss_DoesNotAllocateAClosureForTheComputation()
    {
        string[] values = new string[64];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = "v" + i;
        }
        var cache = Cache.NewBuilder<int, string>().MaximumSize(1_000).Executor(DirectExecutor.Instance).Build();
        Func<int, string?> load = k => values[k & 63];
        int next = 0;
        const int Iterations = 20_000;
        for (int i = 0; i < Iterations; i++)
        {
            cache.Get(next++, load);
        }

        long fewest = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Iterations; i++)
            {
                cache.Get(next++, load);
            }
            fewest = Math.Min(fewest, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        // The entry, its map node and its policy task take about 230 B; the computation's closure and
        // delegate added about 175 B more.
        Assert.InRange((double)fewest / Iterations, 0, 320);
    }
}
