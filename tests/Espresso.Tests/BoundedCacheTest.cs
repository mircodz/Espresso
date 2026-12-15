using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Espresso.Internal;
using Xunit;

namespace Espresso.Tests;

public sealed class BoundedCacheTest : CacheTestBase
{
    [Fact]
    public void Put_ThenGet_ReturnsValue()
    {
        var cache = SizeCache(100);

        cache.Put(1, "a");

        Assert.Equal("a", cache.GetIfPresent(1));
        Assert.Null(cache.GetIfPresent(2));
    }

    [Theory]
    [InlineData(50)]
    [InlineData(100)]
    [InlineData(1000)]
    public void Put_BeyondMaximum_RespectsBoundAfterCleanUp(int max)
    {
        var cache = SizeCache(max);

        Fill(cache, 10 * max);
        cache.CleanUp();

        Assert.True(cache.EstimatedSize() <= max, $"size {cache.EstimatedSize()} exceeds {max}");
    }

    [Fact]
    public void Get_WithFactory_ComputesOnceAndCaches()
    {
        var cache = SizeCache(100);
        int calls = 0;

        Assert.Equal("v1", cache.Get(1, k => { calls++; return "v" + k; }));
        Assert.Equal("v1", cache.Get(1, _ => { calls++; return "other"; }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Invalidate_RemovesEntry()
    {
        var cache = SizeCache(100);
        cache.Put(1, "a");

        cache.Invalidate(1);

        Assert.Null(cache.GetIfPresent(1));
        cache.CleanUp();
        Assert.Equal(0, cache.EstimatedSize());
    }

    [Fact]
    public void FrequentKeys_SurviveColdFlood()
    {
        const int max = 100;
        var cache = SizeCache(max);

        // Establish a hot set and raise its frequency.
        for (int round = 0; round < 20; round++)
        {
            for (int i = 0; i < 10; i++)
            {
                cache.Put(i, "hot" + i);
                cache.GetIfPresent(i);
            }
        }
        cache.CleanUp();

        // Flood with cold one-shot keys.
        for (int i = 1000; i < 1000 + 5 * max; i++)
        {
            cache.Put(i, "cold" + i);
        }
        cache.CleanUp();

        int survivors = 0;
        for (int i = 0; i < 10; i++)
        {
            if (cache.GetIfPresent(i) != null) survivors++;
        }
        Assert.True(survivors >= 7, $"expected most hot keys to survive, got {survivors}/10");
    }

    [Fact]
    public void WeightedCache_RespectsMaximumWeight()
    {
        const int maxWeight = 1000;
        var cache = WeightCache(maxWeight, (_, v) => v.Length);

        for (int i = 0; i < 500; i++)
        {
            cache.Put(i, new string('x', 10)); // weight 10 each
        }
        cache.CleanUp();

        // Total weight stays bounded: at most ~maxWeight/10 entries.
        Assert.True(cache.EstimatedSize() <= (maxWeight / 10) + 1,
            $"size {cache.EstimatedSize()} exceeds weight bound");
    }

    [Fact]
    public void ZeroWeightEntry_IsPinnedAgainstEviction()
    {
        var cache = WeightCache(100, (k, _) => k == 0 ? 0 : 10);

        cache.Put(0, "pinned");
        for (int i = 1; i < 200; i++)
        {
            cache.Put(i, "v" + i);
        }
        cache.CleanUp();

        Assert.Equal("pinned", cache.GetIfPresent(0));
    }

    [Fact]
    public void Eviction_IsRecordedInStats()
    {
        const int max = 50;
        var cache = SizeCache(max);

        Fill(cache, 10 * max);
        cache.CleanUp();

        Assert.True(cache.Stats().EvictionCount > 0);
    }

    [Fact]
    public void IntKeys_RoundTripThroughBoxedKeyPath()
    {
        var cache = SizeCache(1000);

        Fill(cache, 500);

        Assert.Equal("v250", cache.GetIfPresent(250));
    }

    // --- eviction, policy weights, AddTask, and maintenance dispatch ---

    private static Node<K, V> NodeOf<K, V>(BoundedLocalCache<K, V> cache, K key)
        where K : notnull where V : class
        => Field<ConcurrentHashMap<K, Node<K, V>>>(cache, "_data").GetOrDefault(key)!;

    private static long SumPolicyWeights(object cache, string dequeField)
        => ((IEnumerable)Field<object>(cache, dequeField)).Cast<Node<int, string>>().Sum(n => n.PolicyWeight);

    [Fact]
    public void EvictEntry_OnRetiredNode_StringKey_DoesNotThrow()
    {
        var cache = (BoundedLocalCache<string, string>)Cache.NewBuilder<string, string>()
            .MaximumSize(100).Executor(DirectExecutor.Instance).Build();
        ((ICache<string, string>)cache).Put("a", "1");
        Node<string, string> node = NodeOf(cache, "a");

        node.Retire();

        Assert.True(cache.EvictEntry(node, RemovalCause.Expired, 0L));
        Assert.True(node.IsDead);
    }

    [Fact]
    public void EvictEntry_DiscardsTheEvictedKeysRefreshToken()
    {
        var clock = new FakeClock();
        var cache = (BoundedLocalCache<int, string>)Cache.NewBuilder<int, string>()
            .ExpireAfterWrite(TimeSpan.FromMinutes(10))
            .RefreshAfterWrite(TimeSpan.FromMinutes(1))
            .Ticker(clock.Read)
            .Executor(new DroppingExecutor())
            .Build(k => "L" + k);
        ILoadingCache<int, string> api = cache;
        api.Put(1, "v1");
        api.CleanUp();

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("v1", api.GetIfPresent(1));
        var refreshes = Field<ConcurrentHashMap<object, object>>(cache, "_refreshes");
        Assert.Equal(1, refreshes.Count);

        clock.Advance(TimeSpan.FromMinutes(10));
        api.CleanUp();

        Assert.Null(api.GetIfPresent(1));
        Assert.Equal(0, refreshes.Count);
    }

    [Fact]
    public void SizeEviction_OfAnExpiredEntry_IsReportedAsExpired()
    {
        var removals = new List<(int Key, string? Value, RemovalCause Cause)>();
        var cache = Cache.NewBuilder<int, string>()
            .MaximumWeight(3)
            .Weigher((_, v) => v.Length)
            .ExpireAfter(new LifetimeByValue())
            .Ticker(() => 0L)
            .Executor(DirectExecutor.Instance)
            .RemovalListener((k, v, c) => removals.Add((k, v, c)))
            .RecordStats()
            .Build();

        cache.Put(3, "aa");
        cache.Put(2, "bbb");

        Assert.Equal([(2, (string?)"bbb", RemovalCause.Expired)], removals);
        Assert.Equal(1, cache.Stats().EvictionCount);
        Assert.Equal(3, cache.Stats().EvictionWeight);
        Assert.Equal("aa", cache.GetIfPresent(3));
    }

    [Fact]
    public void SizeEviction_OfALiveEntry_IsReportedAsSize()
    {
        var removals = new List<(int Key, string? Value, RemovalCause Cause)>();
        var cache = Cache.NewBuilder<int, string>()
            .MaximumWeight(3)
            .Weigher((_, v) => v.Length)
            .ExpireAfter(new LifetimeByValue())
            .Ticker(() => 0L)
            .Executor(DirectExecutor.Instance)
            .RemovalListener((k, v, c) => removals.Add((k, v, c)))
            .Build();

        cache.Put(3, "aa");
        cache.Put(2, "cc");

        Assert.Single(removals);
        Assert.Equal(RemovalCause.Size, removals[0].Cause);
    }

    [Fact]
    public async Task PolicyWeight_ReorderedUpdates_LeaveNoRegionResidue()
    {
        const int big = int.MaxValue - 1;
        string original = big.ToString();
        using var arrived = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var cache = Cache.NewBuilder<int, string>()
            .MaximumWeight(10_000_000_000L)
            .Weigher(new FuncWeigher<int, string>((_, v) => int.Parse(v)))
            .RemovalListener(new FuncRemovalListener<int, string>((_, v, _) =>
            {
                if (ReferenceEquals(v, original))
                {
                    arrived.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                }
            }))
            .Executor(DirectExecutor.Instance).Build();
        cache.Put(1, original);

        Task writer = DedicatedThread.Run(() => cache.Put(1, "1"));
        try
        {
            Assert.True(arrived.Wait(TimeSpan.FromSeconds(10)));
            cache.Put(1, new string(big.ToString().AsSpan()));
        }
        finally
        {
            release.Set();
            await writer;
        }
        cache.CleanUp();

        Node<int, string> node = ((IEnumerable)Field<object>(cache, "_windowDeque")).Cast<Node<int, string>>()
            .Concat(((IEnumerable)Field<object>(cache, "_probationDeque")).Cast<Node<int, string>>())
            .Concat(((IEnumerable)Field<object>(cache, "_protectedDeque")).Cast<Node<int, string>>())
            .Single();
        Assert.Equal((long)big, node.PolicyWeight);
        Assert.Equal((long)big, Field<long>(cache, "_weightedSize"));
        Assert.Equal(Field<long>(cache, "_windowWeightedSize"), SumPolicyWeights(cache, "_windowDeque"));
        Assert.Equal(Field<long>(cache, "_mainProtectedWeightedSize"), SumPolicyWeights(cache, "_protectedDeque"));
    }

    [Fact]
    public void AddTask_OversizedAddition_ChangedToZeroBeforeDrain_StaysLinked()
    {
        var executor = new ManualExecutor();
        var cache = Cache.NewBuilder<int, string>()
            .MaximumWeight(10)
            .Weigher((_, v) => int.Parse(v))
            .Executor(executor)
            .Build();
        cache.Put(1, "100");
        cache.Put(1, "0");
        executor.RunAll();
        cache.CleanUp();

        Assert.Equal("0", cache.GetIfPresent(1));
        var window = Field<AccessOrderDeque<Node<int, string>>>(cache, "_windowDeque");
        var probation = Field<AccessOrderDeque<Node<int, string>>>(cache, "_probationDeque");
        var prot = Field<AccessOrderDeque<Node<int, string>>>(cache, "_protectedDeque");
        Assert.Equal(1, window.Count + probation.Count + prot.Count);

        cache.Put(1, "5");
        cache.CleanUp();
        long policySum = 0;
        foreach (var n in window) policySum += n.PolicyWeight;
        foreach (var n in probation) policySum += n.PolicyWeight;
        foreach (var n in prot) policySum += n.PolicyWeight;
        Assert.Equal(Field<long>(cache, "_weightedSize"), policySum);
        Assert.Equal(5L, policySum);
    }

    [Fact]
    public void AddTask_OversizedAddition_ChangedToZeroBeforeDrain_StillExpires()
    {
        var clock = new FakeClock();
        var executor = new ManualExecutor();
        var cache = Cache.NewBuilder<int, string>()
            .MaximumWeight(1)
            .Weigher((_, v) => v.Length)
            .ExpireAfterAccess(TimeSpan.FromSeconds(1))
            .Ticker(clock.Read)
            .Executor(executor)
            .Build();
        cache.Put(1, "xx");
        cache.Put(1, "");
        executor.RunAll();
        clock.Advance(TimeSpan.FromSeconds(2));
        cache.CleanUp();
        Assert.Equal(0, cache.EstimatedSize());
    }

    private static readonly TimeSpan ThreadPoolDrainTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public void Maintenance_ExecutorTask_SwallowsFailure()
    {
        var executor = new ManualExecutor();
        var cache = Cache.NewBuilder<ArmableKey, string>().MaximumSize(1).Executor(executor).Build();
        var key = new ArmableKey(1);
        cache.Put(key, "a");
        key.Armed = true;

        Assert.Null(Record.Exception(executor.RunAll));

        key.Armed = false;
        cache.Put(new ArmableKey(2), "b");
        Assert.Null(Record.Exception(executor.RunAll));
        cache.CleanUp();
        Assert.Equal(1, cache.EstimatedSize());
    }

    [Fact]
    public void Maintenance_AfterWriteInline_DoesNotSurfaceFailureToWriter()
    {
        var cache = Cache.NewBuilder<ArmableKey, string>().MaximumSize(1).Executor(new DroppingExecutor()).Build();
        var poisoned = new ArmableKey(-1);
        cache.Put(poisoned, "p");
        poisoned.Armed = true;

        Exception? thrown = null;
        for (int i = 0; i < 100_000 && thrown == null; i++)
        {
            thrown = Record.Exception(() => cache.Put(new ArmableKey(i), "v"));
        }
        Assert.Null(thrown);
    }

    [Fact]
    public void Maintenance_CleanUp_SwallowsFailure()
    {
        var cache = Cache.NewBuilder<ArmableKey, string>().MaximumSize(1).Executor(new DroppingExecutor()).Build();
        var key = new ArmableKey(1);
        cache.Put(key, "a");
        key.Armed = true;
        Assert.Null(Record.Exception(cache.CleanUp));
    }

    [Fact]
    public void Maintenance_DefaultExecutorDrain_ReschedulesIncompleteExpiration()
    {
        var clock = new FakeClock();
        var cache = Cache.NewBuilder<int, string>()
            .ExpireAfterWrite(TimeSpan.FromSeconds(1))
            .Ticker(clock.Read)
            .Build();
        for (int i = 0; i < 2_500; i++)
        {
            cache.Put(i, "v");
        }
        cache.CleanUp();
        WaitForIdle(cache);

        clock.Advance(TimeSpan.FromSeconds(2));
        cache.Put(-1, "fresh");

        var sw = Stopwatch.StartNew();
        while (cache.EstimatedSize() != 1 && sw.Elapsed < ThreadPoolDrainTimeout)
        {
            Thread.Sleep(5);
        }
        Assert.Equal(1, cache.EstimatedSize());
    }

    [Fact]
    public void Maintenance_CallerRunsExecutor_IncompleteDrainIsNotResubmittedRecursively()
    {
        var clock = new FakeClock();
        var executor = new DepthTrackingDirectExecutor();
        var cache = Cache.NewBuilder<int, string>()
            .ExpireAfterWrite(TimeSpan.FromSeconds(1))
            .Ticker(clock.Read)
            .Executor(executor)
            .Build();
        for (int i = 0; i < 5_000; i++)
        {
            cache.Put(i, "v");
        }
        cache.CleanUp();
        clock.Advance(TimeSpan.FromSeconds(2));

        cache.Put(-1, "fresh");
        Assert.Equal(1, executor.MaxDepth);
        for (int i = 0; i < 10 && cache.EstimatedSize() > 1; i++)
        {
            cache.CleanUp();
        }
        Assert.Equal(1, cache.EstimatedSize());
    }

    [Fact]
    public void Maintenance_PendingSchedulerTimer_DoesNotRootDroppedCache()
    {
        WeakReference weak = CreateAndDropCacheWithPendingTimer();
        for (int i = 0; i < 5 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.False(weak.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateAndDropCacheWithPendingTimer()
    {
        var cache = Cache.NewBuilder<string, byte[]>()
            .ExpireAfterWrite(TimeSpan.FromHours(1))
            .Scheduler(Schedulers.System)
            .Executor(DirectExecutor.Instance)
            .Build();
        cache.Put("k", new byte[1024]);
        var pacer = Field<Pacer>(cache, "_pacer");
        Assert.True(pacer.IsScheduled);
        return new WeakReference(cache);
    }

    private static void WaitForIdle(object cache)
    {
        var sw = Stopwatch.StartNew();
        while (Field<int>(cache, "_drainStatus") != 0 && sw.Elapsed < ThreadPoolDrainTimeout)
        {
            Thread.Sleep(1);
        }
        Assert.Equal(0, Field<int>(cache, "_drainStatus"));
    }

    private sealed class LifetimeByValue : IExpiry<int, string>
    {
        private static long Lifetime(string value) => value == "bbb" ? 0L : TimeSpan.FromMinutes(6).Ticks * 100;
        public long ExpireAfterCreate(int key, string value, long currentTime) => Lifetime(value);
        public long ExpireAfterUpdate(int key, string value, long currentTime, long currentDuration) => Lifetime(value);
        public long ExpireAfterRead(int key, string value, long currentTime, long currentDuration) => currentDuration;
    }

    private sealed class ArmableKey(int id)
    {
        public volatile bool Armed;
        public int Id { get; } = id;
        public override int GetHashCode() => Armed ? throw new InvalidOperationException("armed") : Id;
        public override bool Equals(object? obj) => obj is ArmableKey k && k.Id == Id;
    }

    private sealed class DepthTrackingDirectExecutor : IExecutor
    {
        private int _depth;
        public int MaxDepth;
        public void Execute(Action command)
        {
            MaxDepth = Math.Max(MaxDepth, ++_depth);
            try { command(); }
            finally { _depth--; }
        }
    }
}
