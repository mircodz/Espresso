using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Espresso.Tests;

/// <summary>
/// <see cref="CoalescingBulkLoader{K,V}"/> coalesces single-key loads into bulk calls (like Caffeine's
/// <c>examples/coalescing-bulkloader-reactor</c>). A manual scheduler makes the delay-driven flushes
/// deterministic: firing it runs the flush, and so the bulk call, inline.
/// </summary>
public sealed class CoalescingBulkLoaderTest
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Long = TimeSpan.FromHours(1);

    [ThreadStatic] private static bool t_inAsyncLoad;

    /// <summary>Records scheduled flushes; <see cref="Fire"/> runs the pending ones inline.</summary>
    private sealed class ManualScheduler : IScheduler
    {
        private readonly List<Future> _pending = new();
        private int _scheduleCount;
        private int _flowNotSuppressed;

        public int ScheduleCount => Volatile.Read(ref _scheduleCount);
        public bool FlowAlwaysSuppressed => Volatile.Read(ref _flowNotSuppressed) == 0;
        public TimeSpan LastDelay { get; private set; }

        public IScheduledFuture Schedule(IExecutor executor, Action command, TimeSpan delay)
        {
            var future = new Future(command);
            lock (_pending)
            {
                _pending.Add(future);
                LastDelay = delay;
            }
            if (!ExecutionContext.IsFlowSuppressed())
            {
                Interlocked.Increment(ref _flowNotSuppressed);
            }
            Interlocked.Increment(ref _scheduleCount);
            return future;
        }

        /// <summary>Runs every pending, uncanceled flush inline; returns how many ran.</summary>
        public int Fire()
        {
            Future[] due;
            lock (_pending)
            {
                due = _pending.ToArray();
                _pending.Clear();
            }
            return due.Count(f => f.TryRun());
        }

        private sealed class Future(Action command) : IScheduledFuture
        {
            private int _state;

            public bool TryRun()
            {
                if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
                {
                    return false;
                }
                command();
                return true;
            }

            public void Cancel() => Interlocked.CompareExchange(ref _state, 1, 0);

            public bool IsDone => Volatile.Read(ref _state) != 0;
        }
    }

    /// <summary>A bulk function that records its calls and maps key k to "v{k}" unless overridden.</summary>
    private sealed class Bulk
    {
        public readonly ConcurrentQueue<int[]> Calls = new();
        public Func<IReadOnlyCollection<int>, CancellationToken, Task<IReadOnlyDictionary<int, string>>?>? Override;
        public volatile bool CalledInsideAsyncLoad;

        public Task<IReadOnlyDictionary<int, string>> Load(IReadOnlyCollection<int> keys, CancellationToken ct)
        {
            if (t_inAsyncLoad)
            {
                CalledInsideAsyncLoad = true;
            }
            Calls.Enqueue(keys.ToArray());
            return (Override != null) ? Override(keys, ct)! : Task.FromResult(Values(keys));
        }

        public int[] SortedCall(int index) => Calls.ElementAt(index).OrderBy(k => k).ToArray();

        public static IReadOnlyDictionary<int, string> Values(IEnumerable<int> keys)
            => keys.ToDictionary(k => k, k => "v" + k);
    }

    private sealed class Clock
    {
        private long _nanos;
        public long Read() => Interlocked.Read(ref _nanos);
        public void Advance(TimeSpan by) => Interlocked.Add(ref _nanos, by.Ticks * 100L);
    }

    private static CoalescingBulkLoader<int, string> NewLoader(
        Bulk bulk, IScheduler? scheduler, int maxBatchSize = 100, TimeSpan? maxDelay = null,
        int maxConcurrentBatches = int.MaxValue)
        => new(bulk.Load, maxBatchSize, maxDelay ?? Long, maxConcurrentBatches, scheduler: scheduler);

    private static Task<string?> Load(CoalescingBulkLoader<int, string> loader, int key,
        CancellationToken cancellationToken = default)
    {
        t_inAsyncLoad = true;
        try
        {
            return loader.AsyncLoad(key, cancellationToken);
        }
        finally
        {
            t_inAsyncLoad = false;
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not reached in time");
            await Task.Delay(2);
        }
    }

    [Fact]
    public void Constructor_RejectsInvalidArguments()
    {
        var bulk = new Bulk();
        Assert.Throws<ArgumentNullException>(() => new CoalescingBulkLoader<int, string>(
            (Func<IReadOnlyCollection<int>, CancellationToken, Task<IReadOnlyDictionary<int, string>>>)null!, 1, Long));
        Assert.Throws<ArgumentNullException>(() => new CoalescingBulkLoader<int, string>(
            (Func<IReadOnlyCollection<int>, Task<IReadOnlyDictionary<int, string>>>)null!, 1, Long));
        Assert.Throws<ArgumentNullException>(() => new CoalescingBulkLoader<int, string>(
            (IAsyncCacheLoader<int, string>)null!, 1, Long));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CoalescingBulkLoader<int, string>(bulk.Load, 0, Long));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CoalescingBulkLoader<int, string>(bulk.Load, -1, Long));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new CoalescingBulkLoader<int, string>(bulk.Load, 1, TimeSpan.FromTicks(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new CoalescingBulkLoader<int, string>(bulk.Load, 1, System.Threading.Timeout.InfiniteTimeSpan));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new CoalescingBulkLoader<int, string>(bulk.Load, 1, Long, maxConcurrentBatches: 0));
        Assert.Throws<ArgumentException>(
            () => new CoalescingBulkLoader<int, string>(bulk.Load, 1, Long, scheduler: Schedulers.Disabled));
        using var zero = new CoalescingBulkLoader<int, string>(bulk.Load, 1, TimeSpan.Zero);
    }

    [Fact]
    public async Task FullBatch_IsFlushedWithoutWaitingForTheDelay()
    {
        var bulk = new Bulk();
        var scheduler = new ManualScheduler();
        using var loader = NewLoader(bulk, scheduler, maxBatchSize: 3);

        Task<string?>[] tasks = Enumerable.Range(0, 7).Select(k => Load(loader, k)).ToArray();
        await Task.WhenAll(tasks.Take(6)).WaitAsync(Timeout);

        Assert.Equal(2, bulk.Calls.Count);
        Assert.Equal(new[] { new[] { 0, 1, 2 }, new[] { 3, 4, 5 } },
            new[] { bulk.SortedCall(0), bulk.SortedCall(1) }.OrderBy(c => c[0]));
        Assert.False(tasks[6].IsCompleted);
        Assert.Equal(3, scheduler.ScheduleCount); // one timer per batch; the full ones were canceled

        Assert.Equal(1, scheduler.Fire());
        Assert.Equal("v6", await tasks[6].WaitAsync(Timeout));
        Assert.Equal(new[] { 6 }, bulk.SortedCall(2));
        for (int k = 0; k < 6; k++)
        {
            Assert.Equal("v" + k, await tasks[k]);
        }
        Assert.False(bulk.CalledInsideAsyncLoad);
    }

    [Fact]
    public async Task Batch_IsFlushedWhenTheDelayElapses()
    {
        var bulk = new Bulk();
        var scheduler = new ManualScheduler();
        using var loader = NewLoader(bulk, scheduler, maxDelay: TimeSpan.FromMilliseconds(5));

        Task<string?>[] tasks = { Load(loader, 1), Load(loader, 2), Load(loader, 3) };

        Assert.Empty(bulk.Calls);
        Assert.Equal(1, scheduler.ScheduleCount); // armed by the batch's first key only
        Assert.Equal(TimeSpan.FromMilliseconds(5), scheduler.LastDelay);
        Assert.Equal(1, scheduler.Fire());
        Assert.Equal(new[] { 1, 2, 3 }, Assert.Single(bulk.Calls).OrderBy(k => k));
        Assert.Equal(new[] { "v1", "v2", "v3" }, await Task.WhenAll(tasks).WaitAsync(Timeout));

        // The next key opens a new batch with its own timer.
        Task<string?> next = Load(loader, 4);
        Assert.Equal(2, scheduler.ScheduleCount);
        scheduler.Fire();
        Assert.Equal("v4", await next.WaitAsync(Timeout));
        Assert.True(scheduler.FlowAlwaysSuppressed);
    }

    [Fact]
    public async Task Batch_IsFlushedByTheSystemTimer()
    {
        var bulk = new Bulk();
        var maxDelay = TimeSpan.FromMilliseconds(50);
        using var loader = NewLoader(bulk, scheduler: null, maxDelay: maxDelay);

        var stopwatch = Stopwatch.StartNew();
        Assert.Equal("v1", await Load(loader, 1).WaitAsync(Timeout));

        Assert.True(stopwatch.Elapsed >= maxDelay / 2, $"flushed after {stopwatch.Elapsed}");
        Assert.Equal(new[] { 1 }, Assert.Single(bulk.Calls));
    }

    [Fact]
    public async Task ZeroDelay_GroupsAConcurrentBurst()
    {
        const int Threads = 8;
        const int KeysPerThread = 200;
        var bulk = new Bulk();
        var scheduler = new ManualScheduler();
        using var loader = NewLoader(bulk, scheduler, maxBatchSize: 10_000, maxDelay: TimeSpan.Zero);

        using var barrier = new Barrier(Threads);
        Task<Task<string?>[]>[] workers = Enumerable.Range(0, Threads).Select(t => DedicatedThread.Run(() =>
        {
            barrier.SignalAndWait();
            return Enumerable.Range(t * KeysPerThread, KeysPerThread).Select(k => Load(loader, k)).ToArray();
        })).ToArray();
        Task<string?>[] tasks = (await Task.WhenAll(workers).WaitAsync(Timeout)).SelectMany(t => t).ToArray();
        string?[] values = await Task.WhenAll(tasks).WaitAsync(Timeout);

        Assert.Equal(Enumerable.Range(0, Threads * KeysPerThread).Select(k => "v" + k), values);
        Assert.Equal(0, scheduler.ScheduleCount); // a zero delay flushes on the thread pool, not a timer
        Assert.Equal(Threads * KeysPerThread, bulk.Calls.Sum(c => c.Length));
        Assert.InRange(bulk.Calls.Count, 1, Threads * KeysPerThread);
        Assert.False(bulk.CalledInsideAsyncLoad);
    }

    [Fact]
    public async Task DuplicateKeys_AreLoadedOnceAndCompleteEveryWaiter()
    {
        var bulk = new Bulk();
        var scheduler = new ManualScheduler();
        using var loader = NewLoader(bulk, scheduler, maxBatchSize: 2);

        Task<string?> a = Load(loader, 1);
        Task<string?> b = Load(loader, 1); // a duplicate does not count towards the batch size
        Assert.Empty(bulk.Calls);
        Task<string?> c = Load(loader, 2);

        Assert.Equal(new[] { "v1", "v1", "v2" }, await Task.WhenAll(a, b, c).WaitAsync(Timeout));
        Assert.Equal(new[] { 1, 2 }, Assert.Single(bulk.Calls).OrderBy(k => k));
    }

    [Fact]
    public async Task DuplicateKeys_ThroughTheCache_CompleteBothFutures()
    {
        // As in Caffeine's duplicateKeysInBatch: invalidating the in-flight entry re-triggers a load, so
        // one batch holds the key twice.
        var bulk = new Bulk();
        var scheduler = new ManualScheduler();
        using var loader = NewLoader(bulk, scheduler, maxBatchSize: 2);
        IAsyncLoadingCache<int, string> cache = Cache.NewBuilder<int, string>().BuildAsync(loader);

        Task<string?> first = cache.Get(1);
        cache.Invalidate(1);
        Task<string?> second = cache.Get(1);
        Task<string?> third = cache.Get(2);

        Assert.Equal("v1", await first.WaitAsync(Timeout));
        Assert.Equal("v1", await second.WaitAsync(Timeout));
        Assert.Equal("v2", await third.WaitAsync(Timeout));
        Assert.Equal(new[] { 1, 2 }, Assert.Single(bulk.Calls).OrderBy(k => k));
    }

    [Fact]
    public async Task Comparer_DeduplicatesEquivalentKeys()
    {
        var calls = new ConcurrentQueue<string[]>();
        var scheduler = new ManualScheduler();
        using var loader = new CoalescingBulkLoader<string, string>(keys =>
        {
            calls.Enqueue(keys.ToArray());
            return Task.FromResult<IReadOnlyDictionary<string, string>>(
                keys.ToDictionary(k => k, k => k.ToUpperInvariant(), StringComparer.OrdinalIgnoreCase));
        }, maxBatchSize: 10, maxDelay: Long, comparer: StringComparer.OrdinalIgnoreCase, scheduler: scheduler);

        Task<string?> lower = loader.AsyncLoad("a", CancellationToken.None);
        Task<string?> upper = loader.AsyncLoad("A", CancellationToken.None);
        scheduler.Fire();

        Assert.Equal(new[] { "A", "A" }, await Task.WhenAll(lower, upper).WaitAsync(Timeout));
        Assert.Single(Assert.Single(calls));
    }

    private sealed class ThrowingComparer : IEqualityComparer<int>
    {
        public bool Equals(int x, int y) => x == y;
        public int GetHashCode(int key) => (key < 0) ? throw new InvalidOperationException("bad key") : key;
    }

    [Fact]
    public async Task ThrowingComparer_FailsOnlyThatLoad_AndLeavesNoUnarmedBatch()
    {
        var bulk = new Bulk();
        var scheduler = new ManualScheduler();
        using var loader = new CoalescingBulkLoader<int, string>(
            bulk.Load, 10, Long, comparer: new ThrowingComparer(), scheduler: scheduler);

        Assert.IsType<InvalidOperationException>(
            Record.Exception(() => { loader.AsyncLoad(-1, CancellationToken.None); }));
        Task<string?> task = loader.AsyncLoad(1, CancellationToken.None);
        Assert.IsType<InvalidOperationException>(
            Record.Exception(() => { loader.AsyncLoad(-2, CancellationToken.None); }));

        Assert.Equal(1, scheduler.Fire());
        Assert.Equal("v1", await task.WaitAsync(Timeout));
        Assert.Equal(new[] { 1 }, Assert.Single(bulk.Calls));
    }

    [Fact]
    public async Task ExtraKeys_AreIgnoredBySingleKeyLoads()
    {
        var bulk = new Bulk { Override = (keys, _) => Task.FromResult(Bulk.Values(keys.Append(99))) };
        var scheduler = new ManualScheduler();
        using var loader = NewLoader(bulk, scheduler);

        Task<string?> task = Load(loader, 1);
        scheduler.Fire();

        Assert.Equal("v1", await task.WaitAsync(Timeout));
    }

    [Fact]
    public async Task MissingKey_CompletesWithNull_AndTheCacheRemovesItAsALoadFailure()
    {
        var bulk = new Bulk
        {
            Override = (keys, _) => Task.FromResult(Bulk.Values(keys.Where(k => k % 2 == 0))),
        };
        var scheduler = new ManualScheduler();
        using var loader = NewLoader(bulk, scheduler);
        IAsyncLoadingCache<int, string> cache = Cache.NewBuilder<int, string>()
            .MaximumSize(100)
            .Executor(DirectExecutor.Instance)
            .RecordStats()
            .BuildAsync(loader);

        Task<string?> odd = cache.Get(1);
        Task<string?> even = cache.Get(2);
        scheduler.Fire();

        Assert.Null(await odd.WaitAsync(Timeout));
        Assert.Equal("v2", await even.WaitAsync(Timeout));
        await WaitUntil(() => cache.EstimatedSize() == 1 && cache.Stats().LoadCount == 2);
        Assert.Null(cache.GetIfPresent(1));
        Assert.Equal(1, cache.Stats().LoadFailureCount);
        Assert.Equal(1, cache.Stats().LoadSuccessCount);
        Assert.Single(bulk.Calls);
    }

    public static IEnumerable<object[]> FailureModes()
        => new[] { "throw", "fault", "faultLater", "nullTask", "nullResult", "cancel", "cancelThrow", "cancelLater" }
            .Select(m => new object[] { m });

    private static Task<IReadOnlyDictionary<int, string>>? Fail(string mode)
    {
        switch (mode)
        {
            case "throw":
                throw new InvalidOperationException("boom");
            case "fault":
                return Task.FromException<IReadOnlyDictionary<int, string>>(new InvalidOperationException("boom"));
            case "faultLater":
                return Later(() => throw new InvalidOperationException("boom"));
            case "nullTask":
                return null;
            case "nullResult":
                return Task.FromResult<IReadOnlyDictionary<int, string>>(null!);
            case "cancel":
                return Task.FromCanceled<IReadOnlyDictionary<int, string>>(new CancellationToken(canceled: true));
            case "cancelThrow":
                throw new OperationCanceledException(new CancellationToken(canceled: true));
            case "cancelLater":
                return Later(() => throw new OperationCanceledException());
            default:
                throw new ArgumentException(mode);
        }

        static async Task<IReadOnlyDictionary<int, string>> Later(Func<IReadOnlyDictionary<int, string>> result)
        {
            await Task.Yield();
            return result();
        }
    }

    [Theory]
    [MemberData(nameof(FailureModes))]
    public async Task FailedBulkLoad_FailsEveryKeyOfItsBatch_AndNotTheNext(string mode)
    {
        int calls = 0;
        var bulk = new Bulk
        {
            Override = (keys, _) => Interlocked.Increment(ref calls) == 1
                ? Fail(mode)
                : Task.FromResult(Bulk.Values(keys)),
        };
        var scheduler = new ManualScheduler();
        using var loader = NewLoader(bulk, scheduler);

        Task<string?>[] failed = { Load(loader, 1), Load(loader, 2), Load(loader, 2) };
        scheduler.Fire();

        foreach (Task<string?> task in failed)
        {
            if (mode.StartsWith("cancel", StringComparison.Ordinal))
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(Timeout));
                Assert.True(task.IsCanceled);
            }
            else
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => task.WaitAsync(Timeout));
                Assert.Contains(mode.StartsWith("null", StringComparison.Ordinal) ? "null" : "boom", error.Message);
            }
        }
        if (mode is "throw" or "fault" or "faultLater")
        {
            // Every waiter observes the same failure.
            Assert.Single(failed.Select(t => t.Exception!.InnerException).Distinct());
        }

        Task<string?> next = Load(loader, 3);
        scheduler.Fire();
        Assert.Equal("v3", await next.WaitAsync(Timeout));
        Assert.Equal(2, bulk.Calls.Count);
    }

    [Fact]
    public async Task FailedBulkLoad_ThroughTheCache_FaultsTheGetAndRemovesTheEntry()
    {
        var bulk = new Bulk { Override = (_, _) => throw new InvalidOperationException("boom") };
        var scheduler = new ManualScheduler();
        using var loader = NewLoader(bulk, scheduler);
        IAsyncLoadingCache<int, string> cache = Cache.NewBuilder<int, string>()
            .Executor(DirectExecutor.Instance)
            .RecordStats()
            .BuildAsync(loader);

        Task<string?> a = cache.Get(1);
        Task<string?> b = cache.Get(2);
        scheduler.Fire();

        await Assert.ThrowsAsync<InvalidOperationException>(() => a.WaitAsync(Timeout));
        await Assert.ThrowsAsync<InvalidOperationException>(() => b.WaitAsync(Timeout));
        await WaitUntil(() => cache.EstimatedSize() == 0 && cache.Stats().LoadFailureCount == 2);
    }

    [Fact]
    public async Task CanceledToken_CancelsOnlyItsKey_AndDropsItFromAnUnflushedBatch()
    {
        var bulk = new Bulk();
        var scheduler = new ManualScheduler();
        using var loader = NewLoader(bulk, scheduler);
        using var cts = new CancellationTokenSource();

        Task<string?> canceled = Load(loader, 1, cts.Token);
        Task<string?> shared = Load(loader, 2, cts.Token);
        Task<string?> sharedKept = Load(loader, 2);
        Task<string?> kept = Load(loader, 3);
        cts.Cancel();

        Assert.True(canceled.IsCanceled);
        Assert.True(shared.IsCanceled);
        scheduler.Fire();

        Assert.Equal(new[] { 2, 3 }, Assert.Single(bulk.Calls).OrderBy(k => k));
        Assert.Equal(new[] { "v2", "v3" }, await Task.WhenAll(sharedKept, kept).WaitAsync(Timeout));
        OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        Assert.Equal(cts.Token, error.CancellationToken);
    }

    [Fact]
    public async Task CanceledToken_AfterTheFlush_CancelsOnlyItsKey()
    {
        var gate = new TaskCompletionSource<IReadOnlyDictionary<int, string>>();
        var bulk = new Bulk { Override = (_, _) => gate.Task };
        var scheduler = new ManualScheduler();
        using var loader = NewLoader(bulk, scheduler);
        using var cts = new CancellationTokenSource();

        Task<string?> canceled = Load(loader, 1, cts.Token);
        Task<string?> kept = Load(loader, 2);
        scheduler.Fire();
        cts.Cancel();

        Assert.True(canceled.IsCanceled);
        Assert.False(kept.IsCompleted);
        gate.SetResult(Bulk.Values(new[] { 1, 2 }));
        Assert.Equal("v2", await kept.WaitAsync(Timeout));
        Assert.True(canceled.IsCanceled);
        Assert.Equal(new[] { 1, 2 }, Assert.Single(bulk.Calls).OrderBy(k => k));
    }

    [Fact]
    public async Task CanceledToken_BeforeTheLoad_ReturnsACanceledTask()
    {
        var bulk = new Bulk();
        var scheduler = new ManualScheduler();
        using var loader = NewLoader(bulk, scheduler);

        Task<string?> task = Load(loader, 1, new CancellationToken(canceled: true));

        Assert.True(task.IsCanceled);
        Assert.Equal(0, scheduler.ScheduleCount);
        OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => loader.AsyncLoadAll(new[] { 1 }, new CancellationToken(canceled: true)));
        Assert.True(error.CancellationToken.IsCancellationRequested);
        Assert.Empty(bulk.Calls);
    }

    [Fact]
    public async Task BatchWhoseKeysWereAllCanceled_SkipsTheBulkCallAndReleasesItsSlot()
    {
        var bulk = new Bulk();
        var scheduler = new ManualScheduler();
        using var loader = NewLoader(bulk, scheduler, maxConcurrentBatches: 1);
        using var cts = new CancellationTokenSource();

        Task<string?> canceled = Load(loader, 1, cts.Token);
        cts.Cancel();
        scheduler.Fire();
        Assert.True(canceled.IsCanceled);
        Assert.Empty(bulk.Calls);

        Task<string?> next = Load(loader, 2);
        scheduler.Fire();
        Assert.Equal("v2", await next.WaitAsync(Timeout));
    }

    [Fact]
    public async Task MaxConcurrentBatches_QueuesBulkCallsBeyondTheLimit()
    {
        int inFlight = 0;
        int maxInFlight = 0;
        var gates = new ConcurrentQueue<TaskCompletionSource<IReadOnlyDictionary<int, string>>>();
        var bulk = new Bulk
        {
            Override = (keys, _) =>
            {
                int now = Interlocked.Increment(ref inFlight);
                InterlockedMax(ref maxInFlight, now);
                var gate = new TaskCompletionSource<IReadOnlyDictionary<int, string>>();
                gates.Enqueue(gate);
                return gate.Task;
            },
        };
        var scheduler = new ManualScheduler();
        using var loader = NewLoader(bulk, scheduler, maxBatchSize: 2, maxConcurrentBatches: 1);

        Task<string?>[] tasks = Enumerable.Range(1, 6).Select(k => Load(loader, k)).ToArray(); // three full batches
        for (int call = 1; call <= 3; call++)
        {
            await WaitUntil(() => bulk.Calls.Count == call && gates.Count == 1);
            await Task.Delay(20);
            Assert.Equal(call, bulk.Calls.Count); // the next batch waits for this one's slot
            Assert.True(gates.TryDequeue(out var gate));
            Interlocked.Decrement(ref inFlight);
            gate!.SetResult(Bulk.Values(bulk.Calls.ElementAt(call - 1)));
        }

        Assert.Equal(Enumerable.Range(1, 6).Select(k => "v" + k), await Task.WhenAll(tasks).WaitAsync(Timeout));
        Assert.Equal(1, maxInFlight);
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, bulk.Calls.SelectMany(c => c).OrderBy(k => k));
    }

    private static void InterlockedMax(ref int location, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref location))
            && Interlocked.CompareExchange(ref location, value, current) != current)
        {
        }
    }

    [Fact]
    public async Task RefreshAfterWrite_CoalescesTheReloads()
    {
        var clock = new Clock();
        var bulk = new Bulk();
        var scheduler = new ManualScheduler();
        using var loader = NewLoader(bulk, scheduler);
        IAsyncLoadingCache<int, string> cache = Cache.NewBuilder<int, string>()
            .RefreshAfterWrite(TimeSpan.FromMinutes(1))
            .Ticker(clock.Read)
            .Executor(DirectExecutor.Instance)
            .BuildAsync(loader);
        for (int k = 1; k <= 3; k++)
        {
            cache.Put(k, Task.FromResult("old" + k));
        }

        clock.Advance(TimeSpan.FromMinutes(2));
        for (int k = 1; k <= 3; k++)
        {
            Assert.Equal("old" + k, await cache.Get(k)); // stale: served while the reload is batched
        }
        Assert.Empty(bulk.Calls);
        Assert.Equal(1, scheduler.Fire());

        Assert.Equal(new[] { 1, 2, 3 }, Assert.Single(bulk.Calls).OrderBy(k => k));
        await WaitUntil(() => Enumerable.Range(1, 3).All(k => cache.GetIfPresent(k)?.Result == "v" + k));
    }

    [Fact]
    public async Task GetAll_CallsTheBulkFunctionDirectlyInChunks()
    {
        var bulk = new Bulk();
        var scheduler = new ManualScheduler();
        using var loader = NewLoader(bulk, scheduler, maxBatchSize: 3);
        IAsyncLoadingCache<int, string> cache = Cache.NewBuilder<int, string>().RecordStats().BuildAsync(loader);

        IReadOnlyDictionary<int, string> result = await cache.GetAll(Enumerable.Range(1, 8)).WaitAsync(Timeout);

        Assert.Equal(Enumerable.Range(1, 8).ToDictionary(k => k, k => "v" + k), result);
        Assert.Equal(new[] { 2, 3, 3 }, bulk.Calls.Select(c => c.Length).OrderBy(n => n));
        Assert.Equal(Enumerable.Range(1, 8), bulk.Calls.SelectMany(c => c).OrderBy(k => k));
        Assert.Equal(0, scheduler.ScheduleCount);
    }

    [Fact]
    public async Task AsyncLoadAll_DeduplicatesMergesAndPassesExtrasThrough()
    {
        var bulk = new Bulk { Override = (keys, _) => Task.FromResult(Bulk.Values(keys.Append(100 + keys.First()))) };
        using var loader = NewLoader(bulk, new ManualScheduler(), maxBatchSize: 2);

        IReadOnlyDictionary<int, string> result =
            await loader.AsyncLoadAll(new[] { 1, 2, 1, 3 }, CancellationToken.None);

        Assert.Equal(new[] { 1, 2, 3 }, bulk.Calls.SelectMany(c => c).OrderBy(k => k));
        Assert.Equal(new[] { 1, 2, 3, 101, 103 }, result.Keys.OrderBy(k => k));
        Assert.Empty(await loader.AsyncLoadAll(Array.Empty<int>(), CancellationToken.None));
        Assert.Equal(2, bulk.Calls.Count); // an empty request makes no call
    }

    [Fact]
    public async Task AsyncLoadAll_FailsIfAnyChunkFails()
    {
        var bulk = new Bulk
        {
            Override = (keys, _) => keys.Contains(3)
                ? Task.FromException<IReadOnlyDictionary<int, string>>(new InvalidOperationException("boom"))
                : Task.FromResult(Bulk.Values(keys)),
        };
        using var loader = NewLoader(bulk, new ManualScheduler(), maxBatchSize: 2);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => loader.AsyncLoadAll(new[] { 1, 2, 3, 4 }, CancellationToken.None));
    }

    [Fact]
    public async Task AsyncLoadAll_RespectsMaxConcurrentBatches()
    {
        var gates = new ConcurrentQueue<TaskCompletionSource<IReadOnlyDictionary<int, string>>>();
        var bulk = new Bulk
        {
            Override = (keys, _) =>
            {
                var gate = new TaskCompletionSource<IReadOnlyDictionary<int, string>>();
                gates.Enqueue(gate);
                return gate.Task;
            },
        };
        using var loader = NewLoader(bulk, new ManualScheduler(), maxBatchSize: 2, maxConcurrentBatches: 1);

        Task<IReadOnlyDictionary<int, string>> all = loader.AsyncLoadAll(new[] { 1, 2, 3, 4 }, CancellationToken.None);
        Assert.Single(bulk.Calls); // the first chunk runs inline, the second waits for its slot
        Assert.True(gates.TryDequeue(out var first));
        first!.SetResult(Bulk.Values(bulk.Calls.ElementAt(0)));
        await WaitUntil(() => bulk.Calls.Count == 2 && !gates.IsEmpty);
        Assert.True(gates.TryDequeue(out var second));
        second!.SetResult(Bulk.Values(bulk.Calls.ElementAt(1)));

        Assert.Equal(new[] { 1, 2, 3, 4 }, (await all.WaitAsync(Timeout)).Keys.OrderBy(k => k));
    }

    [Fact]
    public async Task AsyncLoadAll_CanceledWhileQueued_CancelsAtOnce_AndKeepsTheSlotUntilItRuns()
    {
        var gates = new ConcurrentQueue<TaskCompletionSource<IReadOnlyDictionary<int, string>>>();
        var bulk = new Bulk
        {
            Override = (keys, _) =>
            {
                var gate = new TaskCompletionSource<IReadOnlyDictionary<int, string>>();
                gates.Enqueue(gate);
                return gate.Task;
            },
        };
        var scheduler = new ManualScheduler();
        using var loader = NewLoader(bulk, scheduler, maxConcurrentBatches: 1);
        using var cts = new CancellationTokenSource();

        Task<IReadOnlyDictionary<int, string>> stalled = loader.AsyncLoadAll(new[] { 1 }, CancellationToken.None);
        Task<IReadOnlyDictionary<int, string>> queued = loader.AsyncLoadAll(new[] { 2 }, cts.Token);
        cts.Cancel();

        OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => queued.WaitAsync(Timeout));
        Assert.Equal(cts.Token, error.CancellationToken);
        Task<string?> next = Load(loader, 3);
        scheduler.Fire(); // queued behind the canceled chunk, which still holds its place
        Assert.Single(bulk.Calls);

        Assert.True(gates.TryDequeue(out var gate));
        gate!.SetResult(Bulk.Values(new[] { 1 }));
        Assert.Equal("v1", (await stalled.WaitAsync(Timeout))[1]);
        await WaitUntil(() => bulk.Calls.Count == 2 && !gates.IsEmpty);
        Assert.Equal(new[] { 3 }, bulk.Calls.ElementAt(1)); // the canceled chunk never called the bulk function
        Assert.True(gates.TryDequeue(out gate));
        gate!.SetResult(Bulk.Values(new[] { 3 }));
        Assert.Equal("v3", await next.WaitAsync(Timeout));
    }

    [Fact]
    public async Task AsyncLoadAll_SynchronousCancellation_CancelsTheResult()
    {
        var token = new CancellationToken(canceled: true);
        var bulk = new Bulk { Override = (_, _) => throw new OperationCanceledException(token) };
        using var loader = NewLoader(bulk, new ManualScheduler());

        Task<IReadOnlyDictionary<int, string>> all = loader.AsyncLoadAll(new[] { 1, 2 }, CancellationToken.None);

        OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => all.WaitAsync(Timeout));
        Assert.True(all.IsCanceled);
        Assert.Equal(token, error.CancellationToken);
    }

    [Fact]
    public async Task IAsyncCacheLoaderOverload_UsesItsAsyncLoadAll()
    {
        var inner = new BulkOnlyLoader();
        var scheduler = new ManualScheduler();
        using var loader = new CoalescingBulkLoader<int, string>(
            inner, maxBatchSize: 10, maxDelay: Long, scheduler: scheduler);

        Task<string?> a = loader.AsyncLoad(1, CancellationToken.None);
        Task<string?> b = loader.AsyncLoad(2, CancellationToken.None);
        scheduler.Fire();

        Assert.Equal(new[] { "v1", "v2" }, await Task.WhenAll(a, b).WaitAsync(Timeout));
        Assert.Equal(1, inner.BulkCalls);
    }

    private sealed class BulkOnlyLoader : IAsyncCacheLoader<int, string>
    {
        public int BulkCalls;

        public Task<string?> AsyncLoad(int key, CancellationToken cancellationToken)
            => throw new InvalidOperationException("single-key load");

        public Task<IReadOnlyDictionary<int, string>> AsyncLoadAll(
            IReadOnlyCollection<int> keys, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref BulkCalls);
            return Task.FromResult(Bulk.Values(keys));
        }
    }

    [Fact]
    public async Task FailedBatches_DoNotRaiseUnobservedTaskExceptions()
    {
        string marker = Guid.NewGuid().ToString();
        var unobserved = new ConcurrentQueue<Exception>();
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, e) =>
        {
            if (e.Exception.Flatten().InnerExceptions.Any(x => x.Message == marker))
            {
                unobserved.Enqueue(e.Exception);
            }
        };
        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            await DropFailedLoads(marker);
            for (int i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            Assert.Empty(unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    /// <summary>Loads keys whose batches fail and drops their tasks unobserved.</summary>
    private static async Task DropFailedLoads(string marker)
    {
        int calls = 0;
        var bulk = new Bulk
        {
            Override = (_, _) => (Interlocked.Increment(ref calls) % 2 == 0)
                ? throw new InvalidOperationException(marker)
                : FaultLater(marker),
        };
        var scheduler = new ManualScheduler();
        using var loader = NewLoader(bulk, scheduler, maxBatchSize: 3);
        var completions = new List<Task>();
        for (int k = 0; k < 30; k++)
        {
            Task<string?> task = Load(loader, k);
            completions.Add(task.ContinueWith(_ => { }, TaskContinuationOptions.ExecuteSynchronously));
        }
        await Task.WhenAll(completions).WaitAsync(Timeout);
        Assert.Equal(10, bulk.Calls.Count);

        static async Task<IReadOnlyDictionary<int, string>> FaultLater(string marker)
        {
            await Task.Yield();
            throw new InvalidOperationException(marker);
        }
    }

    [Fact]
    public async Task Dispose_FlushesThePendingBatch_AndRejectsFurtherLoads()
    {
        var bulk = new Bulk();
        var scheduler = new ManualScheduler();
        var loader = NewLoader(bulk, scheduler);

        Task<string?> a = Load(loader, 1);
        Task<string?> b = Load(loader, 2);
        loader.Dispose();
        loader.Dispose();

        Assert.Equal(new[] { "v1", "v2" }, await Task.WhenAll(a, b).WaitAsync(Timeout));
        Assert.Equal(0, scheduler.Fire()); // the batch's timer was canceled
        Assert.Single(bulk.Calls);
        Assert.IsType<ObjectDisposedException>(
            Record.Exception(() => { loader.AsyncLoad(3, CancellationToken.None); }));
        Assert.IsType<ObjectDisposedException>(
            Record.Exception(() => { loader.AsyncLoadAll(new[] { 3 }, CancellationToken.None); }));
        await loader.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_WaitsForOutstandingBulkCalls()
    {
        var gate = new TaskCompletionSource<IReadOnlyDictionary<int, string>>();
        var bulk = new Bulk { Override = (_, _) => gate.Task };
        var scheduler = new ManualScheduler();
        var loader = NewLoader(bulk, scheduler);

        Task<string?> task = Load(loader, 1);
        Task disposing = loader.DisposeAsync().AsTask();
        await WaitUntil(() => bulk.Calls.Count == 1);
        await Task.Delay(20);
        Assert.False(disposing.IsCompleted);

        gate.SetResult(Bulk.Values(new[] { 1 }));
        await disposing.WaitAsync(Timeout);
        Assert.True(task.IsCompletedSuccessfully);
        Assert.Equal("v1", await task);

        await NewLoader(new Bulk(), scheduler).DisposeAsync(); // nothing outstanding: completes at once
    }

    [Fact]
    public async Task BulkFunction_DoesNotSeeTheCallersExecutionContext()
    {
        var local = new AsyncLocal<string>();
        var seen = new ConcurrentQueue<string?>();
        var bulk = new Bulk
        {
            Override = (keys, _) =>
            {
                seen.Enqueue(local.Value);
                return Task.FromResult(Bulk.Values(keys));
            },
        };
        using var timed = NewLoader(bulk, scheduler: null, maxDelay: TimeSpan.FromMilliseconds(1));
        using var zero = NewLoader(bulk, scheduler: null, maxDelay: TimeSpan.Zero);
        using var sized = NewLoader(bulk, scheduler: null, maxBatchSize: 1);

        local.Value = "caller";
        Assert.Equal(new[] { "v1", "v2", "v3" }, await Task.WhenAll(
            Load(timed, 1), Load(zero, 2), Load(sized, 3)).WaitAsync(Timeout));

        Assert.Equal(new string?[] { null, null, null }, seen);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cache_LoadsThroughTheBatches_WithEitherExecutor(bool direct)
    {
        var bulk = new Bulk();
        using var loader = NewLoader(bulk, scheduler: null, maxBatchSize: 16, maxDelay: TimeSpan.FromMilliseconds(1));
        IAsyncLoadingCache<int, string> cache = Cache.NewBuilder<int, string>()
            .MaximumSize(1_000)
            .Executor(direct ? DirectExecutor.Instance : ThreadPoolExecutor.Instance)
            .RecordStats()
            .BuildAsync(loader);

        Task<string?>[] gets = Enumerable.Range(0, 50).Select(k => cache.Get(k)).ToArray();
        Task<IReadOnlyDictionary<int, string>> all = cache.GetAll(Enumerable.Range(25, 50));

        string?[] values = await Task.WhenAll(gets).WaitAsync(Timeout);
        IReadOnlyDictionary<int, string> loaded = await all.WaitAsync(Timeout);

        Assert.Equal(Enumerable.Range(0, 50).Select(k => "v" + k), values);
        Assert.Equal(Enumerable.Range(25, 50).ToDictionary(k => k, k => "v" + k), loaded);
        Assert.Equal(Enumerable.Range(0, 75), bulk.Calls.SelectMany(c => c).OrderBy(k => k));
        Assert.All(bulk.Calls, c => Assert.InRange(c.Length, 1, 16));
    }

    [Fact]
    public async Task Stress_EveryGetCompletesWithItsValue_AndEveryKeyIsLoadedOnce()
    {
        const int MaxBatchSize = 32;
        int threads = Math.Max(8, Environment.ProcessorCount * 2);
        const int GetsPerThread = 4_000;
        const int KeySpace = 20_000;

        var badBatches = new ConcurrentQueue<string>();
        var loadedKeys = new ConcurrentDictionary<int, int>();
        long bulkCalls = 0;
        using var loader = new CoalescingBulkLoader<int, string>(async (keys, _) =>
        {
            Interlocked.Increment(ref bulkCalls);
            int[] array = keys.ToArray();
            if (array.Length is 0 or > MaxBatchSize || array.Distinct().Count() != array.Length)
            {
                badBatches.Enqueue(string.Join(",", array));
            }
            await Task.Yield();
            foreach (int key in array)
            {
                loadedKeys.AddOrUpdate(key, 1, (_, n) => n + 1);
            }
            return Bulk.Values(array);
        }, MaxBatchSize, TimeSpan.FromMilliseconds(1), maxConcurrentBatches: 8);
        IAsyncLoadingCache<int, string> cache = Cache.NewBuilder<int, string>().BuildAsync(loader);

        var requested = new ConcurrentDictionary<int, bool>();
        var wrong = new ConcurrentQueue<string>();
        using var barrier = new Barrier(threads);
        Task[] workers = Enumerable.Range(0, threads).Select(t => DedicatedThread.Run(() =>
        {
            var random = new Random(t);
            var pending = new List<(int Key, Task<string?> Task)>(GetsPerThread);
            barrier.SignalAndWait();
            for (int i = 0; i < GetsPerThread; i++)
            {
                int key = random.Next(KeySpace);
                requested[key] = true;
                pending.Add((key, cache.Get(key)));
                if (i % 256 == 255)
                {
                    Thread.Yield();
                }
            }
            foreach ((int key, Task<string?> task) in pending)
            {
                if (!task.Wait(Timeout) || task.Result != "v" + key)
                {
                    wrong.Enqueue($"{key}: {task.Status}");
                }
            }
        })).ToArray();
        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromMinutes(2));

        Assert.Empty(wrong);
        Assert.Empty(badBatches);
        Assert.Equal(requested.Count, loadedKeys.Count);
        Assert.All(loadedKeys, entry => Assert.Equal(1, entry.Value));
        Assert.True(Interlocked.Read(ref bulkCalls) < requested.Count, $"{bulkCalls} calls for {requested.Count} keys");
    }

    [Fact]
    public async Task Stress_DirectLoadsWithDuplicatesAndCancellation()
    {
        const int MaxBatchSize = 16;
        const int Threads = 8;
        const int LoadsPerThread = 5_000;

        var badBatches = new ConcurrentQueue<string>();
        using var loader = new CoalescingBulkLoader<int, string>((keys, _) =>
        {
            int[] array = keys.ToArray();
            if (array.Length is 0 or > MaxBatchSize || array.Distinct().Count() != array.Length)
            {
                badBatches.Enqueue(string.Join(",", array));
            }
            return Task.FromResult(Bulk.Values(array));
        }, MaxBatchSize, TimeSpan.Zero, maxConcurrentBatches: 2);

        var wrong = new ConcurrentQueue<string>();
        Task[] workers = Enumerable.Range(0, Threads).Select(t => DedicatedThread.Run(() =>
        {
            var random = new Random(t);
            var pending = new List<(int Key, CancellationTokenSource? Cts, Task<string?> Task)>(LoadsPerThread);
            for (int i = 0; i < LoadsPerThread; i++)
            {
                int key = random.Next(64); // many duplicates per batch
                CancellationTokenSource? cts = (i % 7 == 0) ? new CancellationTokenSource() : null;
                pending.Add((key, cts, loader.AsyncLoad(key, cts?.Token ?? CancellationToken.None)));
                if (i % 14 == 0 && i >= 7)
                {
                    pending[i - 7].Cts!.Cancel(); // an earlier load, possibly already flushed
                }
            }
            foreach ((int key, CancellationTokenSource? cts, Task<string?> task) in pending)
            {
                try
                {
                    if (!task.Wait(Timeout) || task.Result != "v" + key)
                    {
                        wrong.Enqueue($"{key}: {task.Status}");
                    }
                }
                catch (AggregateException e) when (cts is { IsCancellationRequested: true }
                    && e.InnerException is OperationCanceledException)
                {
                }
                cts?.Dispose();
            }
        })).ToArray();
        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromMinutes(2));

        Assert.Empty(wrong);
        Assert.Empty(badBatches);
    }
}
