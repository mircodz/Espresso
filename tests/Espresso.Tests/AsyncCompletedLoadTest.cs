using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Espresso.Internal;
using Xunit;

namespace Espresso.Tests;

/// <summary>
/// A load whose task has already completed when the insertion runs (an async function returning a
/// completed task, a synchronous function on a direct executor) is accounted for once, at its final
/// weight and expiration, by the insertion itself. The outcome must be exactly what the in-flight path
/// produces, where the insertion accounts for an in-flight placeholder and the completion finalizes it.
/// </summary>
public sealed class AsyncCompletedLoadTest
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private const long Minute = 60L * 1_000_000_000L;

    private sealed class Clock
    {
        public long Now = 1_000;

        public long Read() => Now;
    }

    /// <summary>One hour after a create, one minute after an update; reads keep the current duration.</summary>
    private sealed class CountingExpiry : IExpiry<int, string>
    {
        public int Creates;
        public int Updates;

        public long ExpireAfterCreate(int key, string value, long currentTime)
        {
            Interlocked.Increment(ref Creates);
            return 60 * Minute;
        }

        public long ExpireAfterUpdate(int key, string value, long currentTime, long currentDuration)
        {
            Interlocked.Increment(ref Updates);
            return Minute;
        }

        public long ExpireAfterRead(int key, string value, long currentTime, long currentDuration)
            => currentDuration;
    }

    /// <summary>Runs nothing until told to, so the policy work the operations submit can be inspected.</summary>
    private sealed class ParkingExecutor : IExecutor
    {
        private readonly ConcurrentQueue<Action> _parked = new();

        public void Execute(Action command) => _parked.Enqueue(command);

        public void RunAll()
        {
            while (_parked.TryDequeue(out Action? command))
            {
                command();
            }
        }
    }

    private sealed class Probe
    {
        public readonly Clock Clock = new();
        public readonly CountingExpiry Expiry = new();
        public readonly List<string> Notifications = new();
        public int Weighs;
    }

    public static TheoryData<string> Configurations() => new()
    {
        "size", "weight", "afterWrite", "afterAccess", "variable", "refresh", "weight+variable", "weight+afterWrite+afterAccess",
        "overweight",
    };

    private static IAsyncCache<int, string> NewCache(string configuration, Probe probe, IExecutor executor)
    {
        var builder = Cache.NewBuilder<int, string>()
            .Ticker(probe.Clock.Read)
            .Executor(executor)
            .RecordStats()
            .RemovalListener((k, v, cause) =>
            {
                lock (probe.Notifications)
                {
                    probe.Notifications.Add($"{k}={v}:{cause}");
                }
            });
        if (configuration.Contains("weight"))
        {
            builder.MaximumWeight(configuration == "overweight" ? 4 : 100).Weigher((_, v) =>
            {
                Interlocked.Increment(ref probe.Weighs);
                return v.Length;
            });
        }
        else
        {
            builder.MaximumSize(100);
        }
        if (configuration.Contains("afterWrite"))
        {
            builder.ExpireAfterWrite(TimeSpan.FromMinutes(1));
        }
        if (configuration.Contains("afterAccess"))
        {
            builder.ExpireAfterAccess(TimeSpan.FromMinutes(1));
        }
        if (configuration.Contains("variable"))
        {
            builder.ExpireAfter(probe.Expiry);
        }
        if (configuration.Contains("refresh"))
        {
            builder.RefreshAfterWrite(TimeSpan.FromMinutes(1));
        }
        // Refreshing needs a loader; the loads under test still go through Get(key, function).
        return configuration.Contains("refresh")
            ? builder.BuildAsync((int _, CancellationToken _) => Task.FromResult<string?>("loaded"))
            : builder.BuildAsync();
    }

    /// <summary>Everything the policy and the statistics recorded about the cache and key 1.</summary>
    private static string Snapshot(IAsyncCache<int, string> cache, Probe probe)
    {
        cache.CleanUp();
        var store = StoreOf(cache);
        var node = NodeOf(store, 1);
        var climber = Field<WindowClimber>(store, "_climber");
        var sketch = Field<FrequencySketch>(store, "_sketch");
        string entry = (node == null)
            ? "absent"
            : $"weight={node.Weight} policyWeight={node.PolicyWeight} write={node.WriteTime} "
                + $"access={node.AccessTime} variable={node.VariableTime} window={node.InWindow} "
                + $"frequency={sketch.Frequency(node.KeyReference)}";
        Espresso.Stats.CacheStats stats = cache.Stats();
        return $"{entry} | size={Field<long>(store, "_weightedSize")} "
            + $"windowSize={Field<long>(store, "_windowWeightedSize")} "
            + $"protectedSize={Field<long>(store, "_mainProtectedWeightedSize")} "
            + $"climber(hits={climber.sample.hits} misses={climber.sample.misses}) "
            + $"| hits={stats.HitCount} misses={stats.MissCount} loads={stats.LoadSuccessCount} "
            + $"failures={stats.LoadFailureCount} evictions={stats.EvictionCount}/{stats.EvictionWeight} "
            + $"| creates={probe.Expiry.Creates} updates={probe.Expiry.Updates} weighs={probe.Weighs} "
            + $"| notifications=[{string.Join(", ", probe.Notifications)}]";
    }

    [Theory]
    [MemberData(nameof(Configurations))]
    public async Task CompletedLoad_IsAccountedForLikeAnInFlightLoad(string configuration)
    {
        var completed = new Probe();
        var completedCache = NewCache(configuration, completed, DirectExecutor.Instance);
        var inFlight = new Probe();
        var inFlightCache = NewCache(configuration, inFlight, DirectExecutor.Instance);
        foreach (Probe probe in new[] { completed, inFlight })
        {
            probe.Clock.Now += Minute;
        }

        string? completedValue = await completedCache.Get(1, (_, _) => Task.FromResult<string?>("vvvvv"));
        var load = new TaskCompletionSource<string?>(); // completes the placeholder inline
        Task<string?> pending = inFlightCache.Get(1, (_, _) => load.Task);
        Assert.False(pending.IsCompleted);
        load.SetResult("vvvvv");
        string? inFlightValue = await pending.WaitAsync(Timeout);
        await WaitUntil(() => inFlightCache.Stats().LoadSuccessCount == 1);

        Assert.Equal("vvvvv", completedValue);
        Assert.Equal("vvvvv", inFlightValue);
        string expected = Snapshot(inFlightCache, inFlight);
        string actual = Snapshot(completedCache, completed);
        if (configuration == "overweight")
        {
            // The one difference: an insertion that carries its weight sizes the admission sketch once
            // the weighted size reaches half the maximum (Caffeine's AddTask), so the climber keeps its
            // sample, where an in-flight insertion carries no weight and the climber discards it.
            Assert.True(Field<FrequencySketch>(StoreOf(completedCache), "_sketch").table != null);
            Assert.Null(Field<FrequencySketch>(StoreOf(inFlightCache), "_sketch").table);
            expected = expected.Replace("climber(hits=0 misses=0)", "climber(hits=0 misses=1)");
        }
        Assert.Equal(expected, actual);
    }

    [Theory]
    [MemberData(nameof(Configurations))]
    public async Task SynchronousFunctionOnADirectExecutor_IsAccountedForLikeAReadyWrite(string configuration)
    {
        var completed = new Probe();
        var completedCache = NewCache(configuration, completed, DirectExecutor.Instance);
        var reference = new Probe();
        var referenceCache = NewCache(configuration, reference, DirectExecutor.Instance);

        Task<string?> result = completedCache.Get(1, _ => "vvvvv");
        referenceCache.Put(1, Task.FromResult("vvvvv")); // a ready write is accounted for at insertion

        Assert.True(result.IsCompletedSuccessfully);
        Assert.Equal("vvvvv", await result);
        // A write records no load and no miss; everything else matches.
        Assert.Equal(1, completedCache.Stats().MissCount);
        Assert.Equal(1, completedCache.Stats().LoadSuccessCount);
        string[] expected = Snapshot(referenceCache, reference).Split('|');
        string[] actual = Snapshot(completedCache, completed).Split('|');
        foreach (int part in new[] { 0, 1, 3, 4 })
        {
            Assert.Equal(expected[part], actual[part]);
        }
    }

    [Theory]
    [InlineData("weight")]
    [InlineData("weight+variable")]
    [InlineData("weight+afterWrite+afterAccess")]
    public void CompletedLoad_SubmitsOnlyItsInsertion_AtTheFinalWeight(string configuration)
    {
        var probe = new Probe();
        var executor = new ParkingExecutor();
        var cache = NewCache(configuration, probe, executor);
        var store = StoreOf(cache);

        Task<string?> result = cache.Get(1, (_, _) => Task.FromResult<string?>("vvvvv"));

        Assert.True(result.IsCompletedSuccessfully);
        var node = NodeOf(store, 1)!;
        Assert.Equal(5, node.Weight);
        if (configuration.Contains("afterAccess"))
        {
            Assert.Equal(1_000, node.AccessTime);
            Assert.Equal(1_000, node.WriteTime);
        }
        if (configuration.Contains("variable"))
        {
            Assert.Equal(1_000 + (60 * Minute), node.VariableTime);
        }
        object writes = typeof(BoundedLocalCache<int, Task<string>>)
            .GetField("_writeBuffer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
        Assert.Equal(1, (int)writes.GetType().GetProperty("Count")!.GetValue(writes)!);
        object task = writes.GetType().GetMethod("Peek")!.Invoke(writes, null)!;
        Assert.Equal("AddTask", task.GetType().Name);
        Assert.Equal(5, Field<int>(task, "_weight"));

        executor.RunAll();
        Assert.Equal(5, node.PolicyWeight);
        Assert.Equal(5, Field<long>(store, "_weightedSize"));
        Assert.Equal(1, cache.Stats().LoadSuccessCount);
        Assert.Equal(1, probe.Weighs);
        Assert.Equal(configuration.Contains("variable") ? 1 : 0, probe.Expiry.Creates);
        Assert.Equal(0, probe.Expiry.Updates);
    }

    [Fact]
    public async Task CompletedLoadWithoutAValue_IsRemovedAndRecordedAsAFailure()
    {
        var probe = new Probe();
        var cache = NewCache("weight", probe, DirectExecutor.Instance);

        Assert.Null(await cache.Get(1, (_, _) => Task.FromResult<string?>(null)));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => cache.Get(2, (_, _) => Task.FromException<string?>(new InvalidOperationException())));

        Assert.Null(cache.GetIfPresent(1));
        Assert.Null(cache.GetIfPresent(2));
        Assert.Equal(2, cache.Stats().LoadFailureCount);
        Assert.Equal(0, cache.Stats().LoadSuccessCount);
        Assert.Equal(0, Field<long>(StoreOf(cache), "_weightedSize"));
        Assert.Equal(0, probe.Weighs);
    }

    [Fact]
    public async Task CompletedLoad_WhoseWeigherThrows_IsRemovedAndRecordedAsAFailure()
    {
        var cache = Cache.NewBuilder<int, string>()
            .MaximumWeight(100)
            .Weigher((_, _) => throw new InvalidOperationException("weigher failure"))
            .Executor(DirectExecutor.Instance)
            .RecordStats()
            .BuildAsync();

        Task<string?> result = cache.Get(1, (_, _) => Task.FromResult<string?>("v"));
        await WaitUntil(() => cache.Stats().LoadFailureCount == 1);

        Assert.Equal("v", await result); // the caller still observes the loaded value, as before
        Assert.Null(cache.GetIfPresent(1));
        Assert.Equal(1, cache.Stats().LoadFailureCount);
        Assert.Equal(0, cache.Stats().LoadSuccessCount);
        Assert.Equal(0, Field<long>(StoreOf(cache), "_weightedSize"));
    }

    /// <summary>Throws from the first expiry evaluation only.</summary>
    private sealed class ThrowOnceExpiry : IExpiry<int, string>
    {
        private int _calls;

        public long ExpireAfterCreate(int key, string value, long currentTime) => Evaluate(Minute);

        public long ExpireAfterUpdate(int key, string value, long currentTime, long currentDuration) => Evaluate(Minute);

        public long ExpireAfterRead(int key, string value, long currentTime, long currentDuration) => currentDuration;

        private long Evaluate(long duration) => (Interlocked.Increment(ref _calls) == 1)
            ? throw new InvalidOperationException("expiry failure")
            : duration;
    }

    [Theory]
    [InlineData("weigher")]
    [InlineData("expiry")]
    public async Task CompletedLoad_WhoseCallbackThrowsOnce_IsRemovedAndRecordedAsAFailure(string callback)
    {
        int weighs = 0;
        var builder = Cache.NewBuilder<int, string>().Executor(DirectExecutor.Instance).RecordStats();
        if (callback == "weigher")
        {
            builder.MaximumWeight(100).Weigher((_, v) => (Interlocked.Increment(ref weighs) == 1)
                ? throw new InvalidOperationException("weigher failure")
                : v.Length);
        }
        else
        {
            builder.MaximumSize(100).ExpireAfter(new ThrowOnceExpiry());
        }
        var cache = builder.BuildAsync();

        Task<string?> result = cache.Get(1, (_, _) => Task.FromResult<string?>("v"));
        await WaitUntil(() => cache.Stats().LoadFailureCount == 1);

        Assert.Equal("v", await result);
        Assert.Null(cache.GetIfPresent(1)); // the callback is not retried, so the entry is not retained
        Assert.Equal(1, cache.Stats().LoadFailureCount);
        Assert.Equal(0, cache.Stats().LoadSuccessCount);
        Assert.Equal(0, Field<long>(StoreOf(cache), "_weightedSize"));
    }

    [Theory]
    [InlineData("replaced")]
    [InlineData("invalidated")]
    public async Task CompletedLoad_WhosePlaceholderIsNoLongerMapped_IsWeighedOnceAndRecordedAsASuccess(string change)
    {
        int weighs = 0;
        IAsyncCache<int, string> cache = null!;
        cache = Cache.NewBuilder<int, string>()
            .MaximumWeight(100)
            .Weigher((_, v) =>
            {
                if (v == "v") Interlocked.Increment(ref weighs);
                return v.Length;
            })
            .Executor(DirectExecutor.Instance)
            .RecordStats()
            .BuildAsync();

        Task<string?> result = cache.Get(1, (k, _) =>
        {
            if (change == "replaced")
            {
                cache.Put(k, Task.FromResult("other"));
            }
            else
            {
                cache.Invalidate(k);
            }
            return Task.FromResult<string?>("v");
        });
        await WaitUntil(() => cache.Stats().LoadSuccessCount == 1);

        Assert.Equal("v", await result);
        Task<string?>? current = cache.GetIfPresent(1);
        Assert.Equal(change == "replaced" ? "other" : null, current == null ? null : await current);
        Assert.Equal(1, Volatile.Read(ref weighs));
        Assert.Equal(1, cache.Stats().LoadSuccessCount);
        Assert.Equal(0, cache.Stats().LoadFailureCount);
    }

    [Fact]
    public async Task LoadsCompletingConcurrentlyWithTheirInsertion_AreFinalizedOnce()
    {
        const int Loads = 2_000;
        var probe = new Probe();
        var cache = NewCache("weight+variable", probe, ThreadPoolExecutor.Instance);
        var store = StoreOf(cache);
        var tasks = new Task<string?>[Loads];
        using var go = new Barrier(2);

        for (int n = 0; n < Loads; n++)
        {
            int i = n;
            var load = new TaskCompletionSource<string?>();
            string value = new string('v', 1 + (i % 7));
            var completer = new Thread(() =>
            {
                go.SignalAndWait();
                Thread.SpinWait(i % 64);
                load.SetResult(value);
            }) { IsBackground = true };
            completer.Start();
            go.SignalAndWait();
            Thread.SpinWait((i * 7) % 64);
            tasks[i] = cache.Get(i, (_, _) => load.Task);
            Assert.True(completer.Join(Timeout));
        }
        await Task.WhenAll(tasks).WaitAsync(Timeout);
        await WaitUntil(() => cache.Stats().LoadSuccessCount == Loads);
        cache.CleanUp();

        Assert.Equal(Loads, cache.Stats().LoadSuccessCount);
        Assert.Equal(0, cache.Stats().LoadFailureCount);
        Assert.Equal(Loads, probe.Expiry.Creates);
        Assert.Equal(0, probe.Expiry.Updates);
        long expected = 0;
        for (int i = 0; i < Loads; i++)
        {
            var node = NodeOf(store, i);
            if (node == null)
            {
                continue; // evicted
            }
            int weight = 1 + (i % 7);
            Assert.Equal(weight, node.Weight);
            Assert.Equal(weight, node.PolicyWeight);
            Assert.Equal(1_000 + (60 * Minute), node.VariableTime);
            expected += weight;
        }
        Assert.Equal(expected, Field<long>(store, "_weightedSize"));
    }

    private static BoundedLocalCache<int, Task<string>> StoreOf(IAsyncCache<int, string> cache)
        => (BoundedLocalCache<int, Task<string>>)typeof(LocalAsyncCache<int, string>)
            .GetField("Cache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cache)!;

    private static T Field<T>(object target, string name)
        => (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private static Node<int, Task<string>>? NodeOf(BoundedLocalCache<int, Task<string>> store, int key)
        => Field<ConcurrentHashMap<int, Node<int, Task<string>>>>(store, "_data").GetOrDefault(key);

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 2_000 && !condition(); i++)
        {
            await Task.Delay(5);
        }
    }
}
