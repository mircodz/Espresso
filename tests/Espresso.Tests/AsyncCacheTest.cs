using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Espresso.Internal;
using Xunit;

namespace Espresso.Tests;

public sealed class AsyncCacheTest : CacheTestBase
{
    private sealed class FakeTicker
    {
        private long _nanos;
        public long Read() => _nanos;
        public void Advance(TimeSpan by) => _nanos += by.Ticks * 100L;
    }

    private static IAsyncCache<int, string> NewCache()
        => Cache.NewBuilder<int, string>()
            .MaximumSize(1000)
            .Executor(DirectExecutor.Instance)
            .RecordStats()
            .BuildAsync();

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 200; i++)
        {
            if (condition()) return;
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task Get_WithLoader_CompletesWithValue()
    {
        var cache = NewCache();

        Task<string?> future = cache.Get(1, k => "v" + k);

        Assert.Equal("v1", await future);
    }

    [Fact]
    public async Task Get_ConcurrentSameKey_ReturnsSameFutureAndCoalescesLoad()
    {
        var cache = NewCache();
        var gate = new TaskCompletionSource<string>();
        int loaderCalls = 0;

        // Task-returning overload lets the test control completion timing.
        Task<string?> f1 = cache.Get(1, (_, _) => { Interlocked.Increment(ref loaderCalls); return gate.Task!; });
        Task<string?> f2 = cache.Get(1, (_, _) => { Interlocked.Increment(ref loaderCalls); return gate.Task!; });

        Assert.Same(f1, f2);
        Assert.Equal(1, loaderCalls);

        gate.SetResult("done");
        Assert.Equal("done", await f1);
    }

    [Fact]
    public async Task Get_WhileLoading_FutureIsVisibleAndCounted()
    {
        var cache = NewCache();
        var gate = new TaskCompletionSource<string>();
        Task<string?> f = cache.Get(1, (_, _) => gate.Task!);

        // While loading, the entry is present and counted.
        Assert.NotNull(cache.GetIfPresent(1));
        Assert.Same(f, cache.GetIfPresent(1));
        Assert.Equal(1, cache.EstimatedSize());

        gate.SetResult("v");
        Assert.Equal("v", await f);
    }

    [Fact]
    public async Task Get_FailedLoad_RemovesEntry()
    {
        var cache = NewCache();
        var gate = new TaskCompletionSource<string>();
        Task<string?> f = cache.Get(1, (_, _) => gate.Task!);

        Assert.NotNull(cache.GetIfPresent(1)); // present while loading
        gate.SetException(new InvalidOperationException("boom"));

        // Wait for the stored future to finish faulting, then for the removal continuation to run.
        await Assert.ThrowsAnyAsync<Exception>(async () => await f);
        await WaitUntil(() => cache.GetIfPresent(1) == null);

        Assert.Null(cache.GetIfPresent(1)); // removed after failure
        Assert.Equal(1, cache.Stats().LoadFailureCount);
    }

    [Fact]
    public async Task Get_NullLoad_CompletesWithNullAndRemovesEntry()
    {
        var cache = NewCache();

        Task<string?> f = cache.Get(1, k => null);

        Assert.Null(await f); // completes with null, as in Caffeine, rather than faulting
        Assert.Null(cache.GetIfPresent(1));
        Assert.Equal(1, cache.Stats().LoadFailureCount);
    }

    [Fact]
    public async Task Put_CompletedFuture_IsStored()
    {
        var cache = NewCache();

        cache.Put(1, Task.FromResult("v"));

        Task<string?>? f = cache.GetIfPresent(1);
        Assert.NotNull(f);
        Assert.Equal("v", await f!);
    }

    [Fact]
    public async Task Get_LongRunningLoad_ExpiryTimerStartsFromCompletionNotInsert()
    {
        var ticker = new FakeTicker();
        var cache = Cache.NewBuilder<int, string>()
            .ExpireAfterWrite(TimeSpan.FromMinutes(1))
            .Ticker(ticker.Read)
            .Executor(DirectExecutor.Instance)
            .BuildAsync();

        var gate = new TaskCompletionSource<string>();
        _ = cache.Get(1, (_, _) => gate.Task!);

        // Loads for longer than the expiry duration. The in-flight entry must NOT expire.
        ticker.Advance(TimeSpan.FromMinutes(5));
        Assert.NotNull(cache.GetIfPresent(1));

        // Completion happens at t=5m; the 1-minute timer starts NOW, not from insertion.
        gate.SetResult("v");
        Task<string> stored = cache.GetIfPresent(1)!;
        Assert.Equal("v", await stored);
        await WaitUntil(() => cache.Stats().LoadSuccessCount == 1);

        ticker.Advance(TimeSpan.FromSeconds(30)); // 30s after completion
        Assert.NotNull(cache.GetIfPresent(1));    // still valid

        ticker.Advance(TimeSpan.FromSeconds(31)); // 61s after completion
        cache.CleanUp();
        Assert.Null(cache.GetIfPresent(1));       // now expired (from completion time)
    }

    [Fact]
    public void Get_SlowLoad_PinnedAgainstSizeEviction()
    {
        var cache = Cache.NewBuilder<int, string>()
            .MaximumSize(10)
            .Executor(DirectExecutor.Instance)
            .BuildAsync();

        var gate = new TaskCompletionSource<string>();
        cache.Get(0, (_, _) => gate.Task!); // in-flight, weight 0 → pinned

        // Flood far past the size bound with completed entries.
        for (int i = 1; i < 500; i++)
        {
            cache.Put(i, Task.FromResult("v" + i));
        }
        cache.CleanUp();

        // The still-loading entry (weight 0) must survive size eviction.
        Assert.NotNull(cache.GetIfPresent(0));

        gate.SetResult("done");
    }

    [Fact]
    public async Task Stats_SuccessfulLoad_CountedExactlyOnce()
    {
        var cache = NewCache();
        Task<string?> f = cache.Get(1, k => "v" + k);
        await f;
        await WaitUntil(() => cache.Stats().LoadSuccessCount == 1);

        var stats = cache.Stats();
        Assert.Equal(1, stats.LoadSuccessCount);   // not double-counted
        Assert.Equal(0, stats.LoadFailureCount);
        Assert.Equal(1, stats.MissCount);
    }

    [Fact]
    public async Task Stats_FailedLoad_CountedAsFailureOnly()
    {
        var cache = NewCache();
        var gate = new TaskCompletionSource<string>();
        Task<string?> f = cache.Get(1, (_, _) => gate.Task!);
        gate.SetException(new InvalidOperationException("x"));

        await Assert.ThrowsAnyAsync<Exception>(async () => await f);
        await WaitUntil(() => cache.Stats().LoadFailureCount == 1);

        var stats = cache.Stats();
        Assert.Equal(0, stats.LoadSuccessCount);
        Assert.Equal(1, stats.LoadFailureCount);
    }

    // --- AsyncValue helpers ---

    private static Task<string> FaultedFuture()
        => Task.FromException<string>(new InvalidOperationException("boom"));

    private static Task<string> CanceledFuture()
    {
        var tcs = new TaskCompletionSource<string>();
        tcs.SetCanceled();
        return tcs.Task;
    }

    [Fact]
    public void AsyncValue_IsReady_CompletedSuccessfully_True()
    {
        Assert.True(AsyncValue.IsReady(Task.FromResult("x")));
    }

    [Fact]
    public void AsyncValue_IsReady_NullOrIncompleteOrFailed_False()
    {
        Assert.False(AsyncValue.IsReady<string>(null));
        Assert.False(AsyncValue.IsReady(new TaskCompletionSource<string>().Task));
        Assert.False(AsyncValue.IsReady(FaultedFuture()));
        Assert.False(AsyncValue.IsReady(CanceledFuture()));
    }

    [Fact]
    public void AsyncValue_IsReady_CompletedWithNull_False()
    {
        Assert.False(AsyncValue.IsReady(Task.FromResult<string>(null!)));
    }

    [Fact]
    public void AsyncValue_GetIfReady_ReadyNonNull_ReturnsValue()
    {
        Assert.Equal("x", AsyncValue.GetIfReady(Task.FromResult("x")));
    }

    [Fact]
    public void AsyncValue_GetIfReady_NullFutureOrInFlightOrFailed_ReturnsNull()
    {
        Assert.Null(AsyncValue.GetIfReady<string>(null));
        Assert.Null(AsyncValue.GetIfReady(new TaskCompletionSource<string>().Task));
        Assert.Null(AsyncValue.GetIfReady(FaultedFuture()));
    }

    [Fact]
    public void AsyncValue_GetIfReady_CompletedWithNull_ReturnsNull()
    {
        Assert.Null(AsyncValue.GetIfReady(Task.FromResult<string>(null!)));
    }

    [Fact]
    public void AsyncValue_GetWhenSuccessful_Success_ReturnsValue()
    {
        Assert.Equal("x", AsyncValue.GetWhenSuccessful(Task.FromResult("x")));
    }

    [Fact]
    public void AsyncValue_GetWhenSuccessful_NullOrFailed_ReturnsNull()
    {
        Assert.Null(AsyncValue.GetWhenSuccessful<string>(null));
        Assert.Null(AsyncValue.GetWhenSuccessful(FaultedFuture()));
        Assert.Null(AsyncValue.GetWhenSuccessful(CanceledFuture()));
    }

    [Fact]
    public async Task AsyncValue_GetWhenSuccessful_BlocksUntilCompletion()
    {
        var tcs = new TaskCompletionSource<string>();
        var reader = Task.Run(() => AsyncValue.GetWhenSuccessful(tcs.Task));

        Assert.False(reader.IsCompleted);
        tcs.SetResult("done");

        Assert.Equal("done", await reader);
    }

    // --- AsyncExpiry adapter ---

    private sealed class ConstExpiry : IExpiry<int, string>
    {
        public long ExpireAfterCreate(int key, string value, long now) => 1000;
        public long ExpireAfterUpdate(int key, string value, long now, long current) => 2000;
        public long ExpireAfterRead(int key, string value, long now, long current) => 3000;
    }

    [Fact]
    public void AsyncExpiry_ReadyFuture_ComputesRealDuration()
    {
        var expiry = new AsyncExpiry<int, string>(new ConstExpiry());
        var ready = Task.FromResult("v");

        Assert.Equal(1000, expiry.ExpireAfterCreate(1, ready, 0));
        Assert.Equal(3000, expiry.ExpireAfterRead(1, ready, 0, 500));
    }

    [Fact]
    public void AsyncExpiry_InFlightFuture_PinsWithSentinel()
    {
        var expiry = new AsyncExpiry<int, string>(new ConstExpiry());
        var inFlight = new TaskCompletionSource<string>().Task;

        Assert.Equal(BoundedLocalCache<int, string>.AsyncExpiry, expiry.ExpireAfterCreate(1, inFlight, 0));
        Assert.Equal(BoundedLocalCache<int, string>.AsyncExpiry, expiry.ExpireAfterUpdate(1, inFlight, 0, 0));
        Assert.Equal(BoundedLocalCache<int, string>.AsyncExpiry, expiry.ExpireAfterRead(1, inFlight, 0, 0));
    }

    [Fact]
    public void AsyncExpiry_UpdateFromSentinel_RoutesToCreate()
    {
        var expiry = new AsyncExpiry<int, string>(new ConstExpiry());
        var ready = Task.FromResult("v");

        long sentinel = BoundedLocalCache<int, string>.AsyncExpiry;
        Assert.Equal(1000, expiry.ExpireAfterUpdate(1, ready, 0, sentinel));
        Assert.Equal(2000, expiry.ExpireAfterUpdate(1, ready, 0, 500));
    }

    // --- async weighting ---

    private static BoundedLocalCache<int, Task<string>> StoreOf(IAsyncCache<int, string> cache)
        => (BoundedLocalCache<int, Task<string>>)typeof(LocalAsyncCache<int, string>)
            .GetField("Cache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cache)!;

    [Fact]
    public void UnweightedAsyncCache_IsNotWeighted_AndSizesSketchFromMaximum()
    {
        const int maximum = 10_000;
        var cache = Cache.NewBuilder<int, string>()
            .MaximumSize(maximum)
            .Executor(DirectExecutor.Instance)
            .BuildAsync();
        var store = StoreOf(cache);
        Assert.False(Field<bool>(store, "_isWeighted"));

        for (int i = 0; i <= maximum / 2; i++)
        {
            cache.Put(i, Task.FromResult("v"));
        }
        cache.CleanUp();

        var sketch = Field<FrequencySketch>(store, "_sketch");
        Assert.Equal(Common.CeilingPowerOfTwo(maximum), sketch.table!.Length);
    }

    [Fact]
    public void WeightedAsyncCache_IsWeighted()
    {
        var cache = Cache.NewBuilder<int, string>()
            .MaximumWeight(100)
            .Weigher((_, v) => v.Length)
            .Executor(DirectExecutor.Instance)
            .BuildAsync();

        var store = StoreOf(cache);
        Assert.True(Field<bool>(store, "_isWeighted"));
        Assert.True((Field<NodeFeature>(store, "_nodeFeatures") & NodeFeature.MaximumWeight) != 0);
    }

    [Fact]
    public void SizeBoundedAsyncCache_KeepsWeightedNodeForInFlightLoads()
    {
        var cache = Cache.NewBuilder<int, string>()
            .MaximumSize(10)
            .Executor(DirectExecutor.Instance)
            .BuildAsync();

        NodeFeature features = Field<NodeFeature>(StoreOf(cache), "_nodeFeatures");
        Assert.True((features & NodeFeature.MaximumWeight) != 0);
    }

    [Fact]
    public void NonEvictingAsyncCache_UsesUnweightedNode()
    {
        var cache = Cache.NewBuilder<int, string>()
            .ExpireAfterWrite(TimeSpan.FromMinutes(1))
            .Executor(DirectExecutor.Instance)
            .BuildAsync();

        NodeFeature features = Field<NodeFeature>(StoreOf(cache), "_nodeFeatures");
        Assert.Equal(NodeFeature.None, features & (NodeFeature.MaximumWeight | NodeFeature.MaximumSize));
    }

    // --- async listener adapters ---

    private sealed class ListenerRecorder : IRemovalListener<int, string>
    {
        public (int? Key, string? Value, RemovalCause Cause)? Last;
        public int Count;

        public void OnRemoval(int key, string? value, RemovalCause cause)
        {
            Last = (key, value, cause);
            Count++;
        }
    }

    private sealed class ThrowingListener : IRemovalListener<int, string>
    {
        public bool WasCalled;

        public void OnRemoval(int key, string? value, RemovalCause cause)
        {
            WasCalled = true;
            throw new InvalidOperationException("listener boom");
        }
    }

    [Fact]
    public void EvictionListener_ReadyFuture_ForwardsUnwrappedValue()
    {
        var recorder = new ListenerRecorder();
        var listener = new AsyncEvictionListener<int, string>(recorder);

        listener.OnRemoval(1, Task.FromResult("v"), RemovalCause.Size);

        Assert.Equal((1, "v", RemovalCause.Size), recorder.Last);
    }

    [Fact]
    public void EvictionListener_NonReadyFutures_DoNotFire()
    {
        var recorder = new ListenerRecorder();
        var listener = new AsyncEvictionListener<int, string>(recorder);

        listener.OnRemoval(1, new TaskCompletionSource<string>().Task, RemovalCause.Size);
        listener.OnRemoval(1, FaultedFuture(), RemovalCause.Size);
        listener.OnRemoval(1, null, RemovalCause.Explicit);

        Assert.Equal(0, recorder.Count);
    }

    [Fact]
    public void RemovalListener_ReadyFuture_ForwardsViaExecutor()
    {
        var recorder = new ListenerRecorder();
        var listener = new AsyncRemovalListener<int, string>(recorder, DirectExecutor.Instance);

        listener.OnRemoval(2, Task.FromResult("w"), RemovalCause.Explicit);

        Assert.Equal((2, "w", RemovalCause.Explicit), recorder.Last);
    }

    [Fact]
    public void RemovalListener_NullFaultedOrNullValueFuture_DoesNotFire()
    {
        var recorder = new ListenerRecorder();
        var listener = new AsyncRemovalListener<int, string>(recorder, DirectExecutor.Instance);

        listener.OnRemoval(2, null, RemovalCause.Explicit);
        listener.OnRemoval(2, FaultedFuture(), RemovalCause.Size);
        listener.OnRemoval(2, Task.FromResult<string>(null!), RemovalCause.Size);

        Assert.Equal(0, recorder.Count);
    }

    [Fact]
    public async Task RemovalListener_InFlightFuture_FiresOnceResolved()
    {
        var recorder = new ListenerRecorder();
        var listener = new AsyncRemovalListener<int, string>(recorder, DirectExecutor.Instance);
        var tcs = new TaskCompletionSource<string>();

        listener.OnRemoval(3, tcs.Task, RemovalCause.Replaced);
        Assert.Equal(0, recorder.Count);

        tcs.SetResult("late");
        await tcs.Task;

        Assert.Equal((3, "late", RemovalCause.Replaced), recorder.Last);
    }

    [Fact]
    public void RemovalListener_ThrowingDelegate_IsSwallowed()
    {
        var throwing = new ThrowingListener();
        var listener = new AsyncRemovalListener<int, string>(throwing, DirectExecutor.Instance);

        listener.OnRemoval(1, Task.FromResult("v"), RemovalCause.Size);

        Assert.True(throwing.WasCalled);
    }

    // --- GetAll setup, rollback, and cancellation ---

    private static readonly TimeSpan BulkTimeout = TimeSpan.FromSeconds(30);

    private sealed class FragileKey(int id, int hashBudget = int.MaxValue, Action? beforeThrow = null)
    {
        private int _hashBudget = hashBudget;
        public int Id { get; } = id;

        public override int GetHashCode()
        {
            if (_hashBudget-- <= 0)
            {
                beforeThrow?.Invoke();
                throw new InvalidOperationException("hash failure");
            }
            return Id;
        }

        public override bool Equals(object? obj) => obj is FragileKey other && other.Id == Id;
    }

    private static IAsyncCache<TKey, string> NewBulkCache<TKey>() where TKey : notnull
        => Cache.NewBuilder<TKey, string>().MaximumSize(100).Executor(DirectExecutor.Instance).BuildAsync();

    private static Task<IReadOnlyDictionary<TKey, string>> BulkValues<TKey>(IReadOnlyCollection<TKey> keys)
        where TKey : notnull
    {
        var result = new Dictionary<TKey, string>();
        foreach (TKey key in keys)
        {
            result[key] = "bulk-" + key;
        }
        return Task.FromResult<IReadOnlyDictionary<TKey, string>>(result);
    }

    private static IEnumerable<int> ThrowAfter(params int[] keys)
    {
        foreach (int key in keys)
        {
            yield return key;
        }
        throw new InvalidOperationException("enumeration failure");
    }

    [Fact]
    public async Task GetAll_NullKey_ThrowsWithoutLeavingProxies()
    {
        var cache = NewBulkCache<string>();

        Assert.Throws<ArgumentNullException>(() => { _ = cache.GetAll(new[] { "a", null! }, (k, _) => BulkValues(k)); });

        Assert.Null(cache.GetIfPresent("a"));
        Assert.Equal("loaded", await cache.Get("a", _ => "loaded").WaitAsync(BulkTimeout));
    }

    [Fact]
    public async Task GetAll_ThrowingKeyEnumeration_LeavesNoProxies()
    {
        var cache = NewBulkCache<int>();

        Assert.Throws<InvalidOperationException>(() => { _ = cache.GetAll(ThrowAfter(1, 2), (k, _) => BulkValues(k)); });

        Assert.Null(cache.GetIfPresent(1));
        Assert.Null(cache.GetIfPresent(2));
        Assert.Equal("loaded", await cache.Get(1, _ => "loaded").WaitAsync(BulkTimeout));
    }

    [Fact]
    public async Task GetAll_StoreSetupFailure_RollsBackAndFaultsOwnProxies()
    {
        var cache = NewBulkCache<FragileKey>();
        var first = new FragileKey(1);
        var second = new FragileKey(2);
        var broken = new FragileKey(3, hashBudget: 1);

        Assert.Throws<InvalidOperationException>(
            () => { _ = cache.GetAll(new[] { first, second, broken }, (k, _) => BulkValues(k)); });

        Assert.Null(cache.GetIfPresent(first));
        Assert.Null(cache.GetIfPresent(second));
        Assert.Equal("loaded", await cache.Get(new FragileKey(1), _ => "loaded").WaitAsync(BulkTimeout));
        Assert.Equal(1, cache.EstimatedSize());
    }

    [Fact]
    public void GetAll_StoreSetupFailure_DoesNotRemoveAConcurrentWrite()
    {
        var cache = NewBulkCache<FragileKey>();
        var first = new FragileKey(1);
        Task<string> concurrent = Task.FromResult("concurrent");
        var broken = new FragileKey(2, hashBudget: 1, beforeThrow: () => cache.Put(new FragileKey(1), concurrent));

        Assert.Throws<InvalidOperationException>(
            () => { _ = cache.GetAll(new[] { first, broken }, (k, _) => BulkValues(k)); });

        Assert.Same(concurrent, cache.GetIfPresent(first));
    }

    [Fact]
    public async Task GetAll_BulkFunctionReturnsNullTask_FaultsAndRollsBack()
    {
        var cache = NewBulkCache<int>();

        await Assert.ThrowsAnyAsync<Exception>(
            () => cache.GetAll(new[] { 1, 2 }, (_, _) => null!).WaitAsync(BulkTimeout));

        Assert.Null(cache.GetIfPresent(1));
        Assert.Null(cache.GetIfPresent(2));
        Assert.Equal("loaded", await cache.Get(1, _ => "loaded").WaitAsync(BulkTimeout));
    }

    [Fact]
    public async Task GetAll_CanceledBulkLoad_PropagatesOperationCanceledException()
    {
        var cache = NewBulkCache<int>();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cache.GetAll(new[] { 1, 2 }, (_, _) => Task.FromCanceled<IReadOnlyDictionary<int, string>>(cts.Token))
                .WaitAsync(BulkTimeout));

        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.Null(cache.GetIfPresent(1));
        Assert.Null(cache.GetIfPresent(2));
    }

    private sealed class NullBulkLoader : IAsyncCacheLoader<int, string>
    {
        public Task<string?> AsyncLoad(int key, CancellationToken ct) => Task.FromResult<string?>("single-" + key);
        public Task<IReadOnlyDictionary<int, string>> AsyncLoadAll(IReadOnlyCollection<int> keys, CancellationToken ct)
            => null!;
    }

    [Fact]
    public async Task LoadingGetAll_LoaderReturnsNullTask_FaultsAndRollsBack()
    {
        var cache = Cache.NewBuilder<int, string>()
            .MaximumSize(100)
            .Executor(DirectExecutor.Instance)
            .BuildAsync(new NullBulkLoader());

        await Assert.ThrowsAnyAsync<Exception>(() => cache.GetAll(new[] { 1, 2 }).WaitAsync(BulkTimeout));

        Assert.Null(cache.GetIfPresent(1));
        Assert.Equal("single-2", await cache.Get(2).WaitAsync(BulkTimeout));
    }
}
