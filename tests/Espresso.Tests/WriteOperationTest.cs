using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Espresso.Internal;
using Xunit;

namespace Espresso.Tests;

/// <summary>
/// Write operations follow the entry lifecycle: a removed node is retired and unlinked,
/// an expired entry is reported as EXPIRED with an eviction stat, conditional operations respect
/// expiry, and a throwing loader is counted as a miss and a load failure.
/// </summary>
public class WriteOperationTest
{
    private sealed class Clock
    {
        public long Now;
        public long Read() => Interlocked.Read(ref Now);
        public void Advance(TimeSpan by) => Interlocked.Add(ref Now, by.Ticks * 100L);
    }

    private sealed class ManualExecutor : IExecutor
    {
        private readonly Queue<Action> _tasks = new();
        public void Execute(Action action) => _tasks.Enqueue(action);
        public void RunAll()
        {
            while (_tasks.Count != 0) _tasks.Dequeue()();
        }
    }

    private static long PolicyWeight<V>(object cache) where V : class
        => (long)typeof(BoundedLocalCache<int, V>)
            .GetField("_weightedSize", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(cache)!;

    private static ConcurrentHashMap<object, object> Refreshes(object cache)
        => (ConcurrentHashMap<object, object>)typeof(BoundedLocalCache<int, string>)
            .GetField("_refreshes", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(cache)!;

    private static Node<int, string>? NodeOf(object cache, int key)
        => ((ConcurrentHashMap<int, Node<int, string>>)typeof(BoundedLocalCache<int, string>)
            .GetField("_data", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(cache)!).GetOrDefault(key);

    // ----- an expired entry whose recomputation yields nothing is retired like a removal -----

    [Fact]
    public void ExpiredNullLoad_ReclaimsPolicyAndRecordsEviction()
    {
        var clock = new Clock();
        var executor = new ManualExecutor();
        var removals = new List<(string?, RemovalCause)>();
        var cache = Cache.NewBuilder<int, string>()
            .MaximumSize(10).ExpireAfterWrite(TimeSpan.FromSeconds(1))
            .Ticker(clock.Read).Executor(executor).RecordStats()
            .RemovalListener((_, v, c) => removals.Add((v, c)))
            .Build();
        cache.Put(1, "old");
        executor.RunAll();
        Node<int, string> node = NodeOf(cache, 1)!;
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.Null(cache.Get(1, _ => null));
        executor.RunAll();

        Assert.Equal(0, cache.EstimatedSize());
        Assert.False(node.IsAlive);
        Assert.Equal(0L, PolicyWeight<string>(cache));
        Assert.Equal(1, cache.Stats().EvictionCount);
        Assert.Equal(new[] { ((string?)"old", RemovalCause.Expired) }, removals);
    }

    [Fact]
    public void ExpiredThrowingLoad_RecordsFailureAndRetiresExpiredMapping()
    {
        var clock = new Clock();
        var executor = new ManualExecutor();
        var removals = new List<(string?, RemovalCause)>();
        var cache = Cache.NewBuilder<int, string>()
            .MaximumSize(10).ExpireAfterWrite(TimeSpan.FromSeconds(1))
            .Ticker(clock.Read).Executor(executor).RecordStats()
            .RemovalListener((_, v, c) => removals.Add((v, c)))
            .Build();
        cache.Put(1, "old");
        executor.RunAll();
        Node<int, string> node = NodeOf(cache, 1)!;
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.Throws<InvalidOperationException>(
            () => cache.Get(1, _ => throw new InvalidOperationException()));
        executor.RunAll();

        Assert.Equal(0, cache.EstimatedSize());
        Assert.False(node.IsAlive);
        Assert.Equal(0L, PolicyWeight<string>(cache));
        Assert.Equal(1, cache.Stats().MissCount);
        Assert.Equal(1, cache.Stats().LoadFailureCount);
        Assert.Equal(1, cache.Stats().EvictionCount);
        Assert.Equal(new[] { ((string?)"old", RemovalCause.Expired) }, removals);
    }

    [Fact]
    public void ExpiredLoad_WeigherThrows_RetiresExpiredMappingWithoutMutatingIt()
    {
        var clock = new Clock();
        var executor = new ManualExecutor();
        var removals = new List<(string?, RemovalCause)>();
        var cache = Cache.NewBuilder<int, string>()
            .MaximumWeight(100).ExpireAfterWrite(TimeSpan.FromSeconds(1))
            .Weigher((_, v) => v == "bad" ? throw new InvalidOperationException() : 1)
            .Ticker(clock.Read).Executor(executor)
            .RemovalListener((_, v, c) => removals.Add((v, c)))
            .Build();
        cache.Put(1, "old");
        executor.RunAll();
        Node<int, string> node = NodeOf(cache, 1)!;
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.Throws<InvalidOperationException>(() => cache.Get(1, _ => "bad"));
        executor.RunAll();

        Assert.Equal(0, cache.EstimatedSize());
        Assert.False(node.IsAlive);
        Assert.Equal(0L, PolicyWeight<string>(cache));
        Assert.Equal(new[] { ((string?)"old", RemovalCause.Expired) }, removals);
    }

    // ----- the expired-entry recomputation serializes with the node-locked Put -----

    [Fact]
    public async Task ExpiredCompute_SerializesLoaderWithPut()
    {
        var clock = new Clock();
        var cache = Cache.NewBuilder<int, string>()
            .MaximumSize(10).ExpireAfterWrite(TimeSpan.FromSeconds(1))
            .Ticker(clock.Read).Executor(DirectExecutor.Instance)
            .Build();
        cache.Put(1, "old");
        clock.Advance(TimeSpan.FromSeconds(2));

        using var loaderEntered = new ManualResetEventSlim();
        using var releaseLoader = new ManualResetEventSlim();
        Task<string?> loader = DedicatedThread.Run(() => cache.Get(1, _ =>
        {
            loaderEntered.Set();
            releaseLoader.Wait(TimeSpan.FromSeconds(10));
            return "loaded";
        }));
        Assert.True(loaderEntered.Wait(TimeSpan.FromSeconds(10)));

        Task put = DedicatedThread.Run(() => cache.Put(1, "put"));
        await Task.WhenAny(put, Task.Delay(200)); // the Put must wait for the in-flight recomputation
        releaseLoader.Set();
        await loader;
        await put;

        Assert.Equal("put", cache.GetIfPresent(1));
    }

    // ----- Remove / conditional Remove / Replace respect expiry and report it -----

    [Fact]
    public void ExpiredRemove_RecordsEviction()
    {
        var clock = new Clock();
        var cache = Cache.NewBuilder<int, string>()
            .ExpireAfterWrite(TimeSpan.FromSeconds(1))
            .Ticker(clock.Read).Executor(DirectExecutor.Instance)
            .RecordStats().Build();
        cache.Put(1, "old");
        clock.Advance(TimeSpan.FromSeconds(2));

        cache.Invalidate(1);

        Assert.Equal(1, cache.Stats().EvictionCount);
        Assert.Equal(1, cache.Stats().EvictionWeight);
    }

    [Fact]
    public void ExpiredConditionalRemove_IsFalseAndReportsExpired()
    {
        var clock = new Clock();
        var removals = new List<(string?, RemovalCause)>();
        var cache = Cache.NewBuilder<int, string>()
            .ExpireAfterWrite(TimeSpan.FromSeconds(1))
            .Ticker(clock.Read).Executor(DirectExecutor.Instance)
            .RemovalListener((_, v, c) => removals.Add((v, c)))
            .RecordStats().Build();
        cache.Put(1, "old");
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.False(((BoundedLocalCache<int, string>)cache).Remove(1, "old"));

        Assert.Equal(0, cache.EstimatedSize());
        Assert.Equal(new[] { ((string?)"old", RemovalCause.Expired) }, removals);
        Assert.Equal(1, cache.Stats().EvictionCount);
    }

    [Fact]
    public void ExpiredConditionalRemove_OfDifferentValue_StillRemovesAsExpired()
    {
        var clock = new Clock();
        var removals = new List<(string?, RemovalCause)>();
        var cache = Cache.NewBuilder<int, string>()
            .ExpireAfterWrite(TimeSpan.FromSeconds(1))
            .Ticker(clock.Read).Executor(DirectExecutor.Instance)
            .RemovalListener((_, v, c) => removals.Add((v, c)))
            .Build();
        cache.Put(1, "old");
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.False(((BoundedLocalCache<int, string>)cache).Remove(1, "other"));

        Assert.Equal(0, cache.EstimatedSize());
        Assert.Equal(new[] { ((string?)"old", RemovalCause.Expired) }, removals);
    }

    [Fact]
    public void ConditionalRemove_NotifiesTheStoredInstance()
    {
        string stored = new string('v', 3);
        string equal = new string('v', 3);
        object? observed = null;
        var cache = Cache.NewBuilder<int, string>()
            .MaximumSize(10).Executor(DirectExecutor.Instance)
            .RemovalListener((_, v, _) => observed = v)
            .Build();
        cache.Put(1, stored);

        Assert.True(((BoundedLocalCache<int, string>)cache).Remove(1, equal));

        Assert.Same(stored, observed);
    }

    [Fact]
    public void ExpiredReplace_DoesNotReviveEntry()
    {
        var clock = new Clock();
        var cache = Cache.NewBuilder<int, string>()
            .ExpireAfterWrite(TimeSpan.FromSeconds(1))
            .Ticker(clock.Read).Executor(DirectExecutor.Instance).Build();
        cache.Put(1, "old");
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.False(((BoundedLocalCache<int, string>)cache).Replace(1, "old", "new"));

        Assert.Null(cache.GetIfPresent(1));
    }

    [Fact]
    public void Replace_NotifiesOldValueAsReplaced()
    {
        var removals = new List<(string?, RemovalCause)>();
        var cache = Cache.NewBuilder<int, string>()
            .MaximumSize(10).Executor(DirectExecutor.Instance)
            .RemovalListener((_, v, c) => removals.Add((v, c)))
            .Build();
        cache.Put(1, "old");

        Assert.True(((BoundedLocalCache<int, string>)cache).Replace(1, "old", "new"));

        Assert.Equal(new[] { ((string?)"old", RemovalCause.Replaced) }, removals);
        Assert.Equal("new", cache.GetIfPresent(1));
    }

    [Fact]
    public void Replace_SameInstance_DoesNotNotify()
    {
        var removals = new List<(string?, RemovalCause)>();
        var cache = Cache.NewBuilder<int, string>()
            .MaximumSize(10).Executor(DirectExecutor.Instance)
            .RemovalListener((_, v, c) => removals.Add((v, c)))
            .Build();
        cache.Put(1, "old");

        Assert.True(((BoundedLocalCache<int, string>)cache).Replace(1, "old", "old"));

        Assert.Empty(removals);
    }

    [Fact]
    public void Replace_DiscardsAnInFlightRefresh()
    {
        var cache = Cache.NewBuilder<int, string>()
            .MaximumSize(10).RefreshAfterWrite(TimeSpan.FromMinutes(1))
            .Executor(DirectExecutor.Instance)
            .Build(k => "loaded");
        cache.Put(1, "old");
        Refreshes(cache).Put(1, new object()); // a reload registered for the key

        Assert.True(((BoundedLocalCache<int, string>)cache).Replace(1, "old", "new"));

        Assert.Equal(0, Refreshes(cache).Count);
    }

    // ----- a throwing loader records a miss and a load failure -----

    [Fact]
    public void Bounded_ThrowingLoader_RecordsMissAndLoadFailure()
    {
        var cache = Cache.NewBuilder<int, string>()
            .MaximumSize(10).Executor(DirectExecutor.Instance).RecordStats().Build();

        Assert.Throws<InvalidOperationException>(
            () => cache.Get(1, _ => throw new InvalidOperationException()));

        Assert.Equal(1, cache.Stats().MissCount);
        Assert.Equal(1, cache.Stats().LoadFailureCount);
    }

    [Fact]
    public void Unbounded_ThrowingLoader_RecordsMissAndLoadFailure()
    {
        var cache = Cache.NewBuilder<int, string>().RecordStats().Build();

        Assert.Throws<InvalidOperationException>(
            () => cache.Get(1, _ => throw new InvalidOperationException()));

        Assert.Equal(1, cache.Stats().MissCount);
        Assert.Equal(1, cache.Stats().LoadFailureCount);
    }

    [Fact]
    public void Async_SynchronouslyThrowingLoader_RecordsMissAndLoadFailure()
    {
        var cache = Cache.NewBuilder<int, string>()
            .Executor(DirectExecutor.Instance).RecordStats().BuildAsync();

        Func<int, CancellationToken, Task<string?>> loader = (_, _) => throw new InvalidOperationException();
        Exception? thrown = null;
        try
        {
            _ = cache.Get(1, loader); // the mapping function throws synchronously
        }
        catch (InvalidOperationException e)
        {
            thrown = e;
        }

        Assert.NotNull(thrown);

        Assert.Equal(1, cache.Stats().MissCount);
        Assert.Equal(1, cache.Stats().LoadFailureCount);
    }

    [Fact]
    public async Task BoundedRefresh_ThrowingLoader_RecordsLoadFailure()
    {
        var cache = Cache.NewBuilder<int, string>()
            .MaximumSize(10).Executor(DirectExecutor.Instance).RecordStats()
            .Build(k => throw new InvalidOperationException());

        // The failure faults the refresh's task rather than being thrown to the caller.
        Task<string?> refresh = cache.Refresh(1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => refresh);

        Assert.Equal(1, cache.Stats().LoadFailureCount);
    }

    [Fact]
    public async Task UnboundedRefresh_ThrowingLoader_RecordsLoadFailure()
    {
        var cache = Cache.NewBuilder<int, string>().RecordStats()
            .Build(k => throw new InvalidOperationException());

        Task<string?> refresh = cache.Refresh(1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => refresh);

        Assert.Equal(1, cache.Stats().LoadFailureCount);
    }

    // --- ComputeIfAbsent hit racing Invalidate ---

    private sealed class GatedReadExpiry : IExpiry<int, string>
    {
        private const long Hour = 3_600_000_000_000L;
        public volatile bool Armed;
        public readonly ManualResetEventSlim Entered = new();
        public readonly ManualResetEventSlim Release = new();

        public long ExpireAfterCreate(int key, string value, long currentTime) => Hour;
        public long ExpireAfterUpdate(int key, string value, long currentTime, long currentDuration) => Hour;
        public long ExpireAfterRead(int key, string value, long currentTime, long currentDuration)
        {
            if (Armed)
            {
                Armed = false;
                Entered.Set();
                Release.Wait(TimeSpan.FromSeconds(10));
            }
            return currentDuration;
        }
    }

    [Fact]
    public async Task Get_HitRacingInvalidate_NeverReturnsNullForNonNullLoader()
    {
        for (int i = 0; i < 200; i++)
        {
            var expiry = new GatedReadExpiry();
            ICache<int, string> cache = Cache.NewBuilder<int, string>()
                .ExpireAfter(expiry)
                .Executor(DirectExecutor.Instance)
                .Build();
            cache.Put(1, "old");

            expiry.Armed = true;
            Task<string?> reader = DedicatedThread.Run(() => cache.Get(1, _ => "loaded"));
            Assert.True(expiry.Entered.Wait(TimeSpan.FromSeconds(10)));

            cache.Invalidate(1);
            expiry.Release.Set();

            string? result = await reader;
            Assert.True(result is "old" or "loaded", $"iteration {i}: Get returned '{result ?? "null"}'");
        }
    }

    // --- in-flight async Put timestamps ---

    private sealed class InFlightSetup
    {
        private const long Second = 1_000_000_000L;
        public long Now;
        public required IAsyncCache<int, string> Async;
        public required BoundedLocalCache<int, Task<string>> Store;
        public void SetSeconds(double seconds) => Interlocked.Exchange(ref Now, (long)(seconds * Second));
    }

    private static InFlightSetup CreateInFlightSetup(Action<EspressoBuilder<int, string>> expiry)
    {
        InFlightSetup? setup = null;
        var builder = Cache.NewBuilder<int, string>()
            .Ticker(() => Interlocked.Read(ref setup!.Now))
            .Executor(DirectExecutor.Instance)
            .MaximumWeight(1_000)
            .Weigher((_, v) => v.Length);
        expiry(builder);
        IAsyncCache<int, string> async = builder.BuildAsync();
        var store = (BoundedLocalCache<int, Task<string>>)typeof(LocalAsyncCache<int, string>)
            .GetField("Cache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(async)!;
        setup = new InFlightSetup { Async = async, Store = store };
        return setup;
    }

    private static void AssertInFlightWeightsConsistent(InFlightSetup s)
    {
        s.Store.CleanUp();
        var data = (ConcurrentHashMap<int, Node<int, Task<string>>>)typeof(BoundedLocalCache<int, Task<string>>)
            .GetField("_data", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(s.Store)!;
        long expected = 0;
        foreach (int key in new[] { 1, 2, 3 })
        {
            Node<int, Task<string>>? node = data.GetOrDefault(key);
            if (node?.Value is { IsCompletedSuccessfully: true } done)
            {
                expected += done.Result.Length;
            }
        }
        long weightedSize = (long)typeof(BoundedLocalCache<int, Task<string>>)
            .GetField("_weightedSize", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(s.Store)!;
        Assert.Equal(expected, weightedSize);
    }

    [Fact]
    public async Task InFlightPut_ExpireAfterAccess_LoadOutlivingTheExpiry_IsKeptOnCompletion()
    {
        InFlightSetup s = CreateInFlightSetup(b => b.ExpireAfterAccess(TimeSpan.FromSeconds(10)));
        s.Async.Put(1, Task.FromResult("k"));
        s.Async.Put(2, Task.FromResult("x"));
        var load = new TaskCompletionSource<string>();

        s.SetSeconds(1);
        s.Async.Put(1, load.Task);
        s.SetSeconds(5);
        Assert.NotNull(s.Async.GetIfPresent(2));
        s.SetSeconds(6);
        s.Store.CleanUp();
        s.SetSeconds(9);
        Assert.Same(load.Task, s.Async.GetIfPresent(1));
        s.SetSeconds(9.5);
        s.Async.Put(3, Task.FromResult("y"));
        s.SetSeconds(11.5);
        s.Store.CleanUp();

        s.SetSeconds(12);
        load.SetResult("loaded");

        Task<string?>? hit = s.Async.GetIfPresent(1);
        Assert.NotNull(hit);
        Assert.Equal("loaded", await hit!);
        AssertInFlightWeightsConsistent(s);
    }

    [Fact]
    public async Task InFlightPut_ExpireAfterWrite_LoadOutlivingTheExpiry_IsKeptOnCompletion()
    {
        InFlightSetup s = CreateInFlightSetup(b => b.ExpireAfterWrite(TimeSpan.FromSeconds(10)));
        s.Async.Put(1, Task.FromResult("k"));
        var load = new TaskCompletionSource<string>();

        s.SetSeconds(1);
        s.Async.Put(1, load.Task);
        s.SetSeconds(2);
        s.Async.Put(2, Task.FromResult("x"));
        s.SetSeconds(6);
        s.Store.CleanUp();
        s.SetSeconds(9.5);
        s.Async.Put(3, Task.FromResult("y"));
        s.SetSeconds(11.5);
        s.Store.CleanUp();

        load.SetResult("loaded");

        Task<string?>? hit = s.Async.GetIfPresent(1);
        Assert.NotNull(hit);
        Assert.Equal("loaded", await hit!);
        AssertInFlightWeightsConsistent(s);
    }
}
