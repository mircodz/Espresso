using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Espresso.Tests;

public sealed class UnboundedCacheTest : CacheTestBase
{
    private static ICache<string, string> NewCache(bool stats = true)
    {
        var builder = Cache.NewBuilder<string, string>();
        if (stats) builder.RecordStats();
        return builder.Build();
    }

    [Theory]
    [InlineData("GetIfPresent")]
    [InlineData("GetWithMapping")]
    [InlineData("Put")]
    [InlineData("Invalidate")]
    [InlineData("GetAllPresent")]
    [InlineData("InvalidateAll")]
    [InlineData("Get")]
    [InlineData("GetAll")]
    [InlineData("Refresh")]
    public void NullKey_IsRejectedBeforeCallingUserCode(string operation)
    {
        int loads = 0;
        using var cache = Cache.NewBuilder<string, string>().RecordStats().Build(_ =>
        {
            loads++;
            return "loaded";
        });

        var error = Assert.Throws<ArgumentNullException>(() =>
        {
            switch (operation)
            {
                case "GetIfPresent": cache.GetIfPresent(null!); break;
                case "GetWithMapping": cache.Get(null!, _ => { loads++; return "mapped"; }); break;
                case "Put": cache.Put(null!, "value"); break;
                case "Invalidate": cache.Invalidate(null!); break;
                case "GetAllPresent": cache.GetAllPresent(new[] { (string)null! }); break;
                case "InvalidateAll": cache.InvalidateAll(new[] { (string)null! }); break;
                case "Get": cache.Get(null!); break;
                case "GetAll": cache.GetAll(new[] { (string)null! }); break;
                case "Refresh": cache.Refresh(null!); break;
                default: throw new InvalidOperationException("Unknown test operation.");
            }
        });

        Assert.Equal("key", error.ParamName);
        Assert.Equal(0, loads);
        Assert.Equal(0, cache.EstimatedSize());
        Assert.Equal(0, cache.Stats().HitCount);
        Assert.Equal(0, cache.Stats().MissCount);
    }

    [Fact]
    public void GetIfPresent_MissThenHit_RecordsStats()
    {
        var cache = NewCache();

        Assert.Null(cache.GetIfPresent("a"));
        cache.Put("a", "1");
        Assert.Equal("1", cache.GetIfPresent("a"));

        var stats = cache.Stats();
        Assert.Equal(1, stats.HitCount);
        Assert.Equal(1, stats.MissCount);
    }

    [Fact]
    public void Get_WithMappingFunction_ComputesOnMissThenReturnsCached()
    {
        var cache = NewCache();
        int calls = 0;

        Assert.Equal("loaded", cache.Get("k", _ => { calls++; return "loaded"; }));
        Assert.Equal(1, calls);

        Assert.Equal("loaded", cache.Get("k", _ => { calls++; return "again"; })); // present, function not called
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Get_NullResult_NotCachedAndRecordsFailure()
    {
        var cache = NewCache();

        Assert.Null(cache.Get("k", _ => null));
        Assert.Equal(0, cache.EstimatedSize());

        var stats = cache.Stats();
        Assert.Equal(1, stats.MissCount);
        Assert.Equal(1, stats.LoadFailureCount);
    }

    [Fact]
    public void Put_Replace_NotifiesRemovalWithReplacedCause()
    {
        var listener = new RecordingListener();
        var cache = Cache.NewBuilder<string, string>()
            .Executor(DirectExecutor.Instance)
            .RemovalListener(listener)
            .Build();

        cache.Put("a", "1");
        cache.Put("a", "2");
        Assert.Equal("2", cache.GetIfPresent("a"));

        var evt = Assert.Single(listener.Events);
        Assert.Equal(("a", "1", RemovalCause.Replaced), evt);
    }

    [Fact]
    public void Invalidate_NotifiesRemovalWithExplicitCause()
    {
        var listener = new RecordingListener();
        var cache = Cache.NewBuilder<string, string>()
            .Executor(DirectExecutor.Instance)
            .RemovalListener(listener)
            .Build();

        cache.Put("a", "1");
        cache.Invalidate("a");

        Assert.Null(cache.GetIfPresent("a"));
        var evt = Assert.Single(listener.Events);
        Assert.Equal(("a", "1", RemovalCause.Explicit), evt);
    }

    [Fact]
    public void GetAllPresent_ReturnsOnlyKnownKeys()
    {
        var cache = NewCache(stats: false);
        cache.PutAll(new Dictionary<string, string> { ["a"] = "1", ["b"] = "2", ["c"] = "3" });

        var present = cache.GetAllPresent(new[] { "a", "c", "x" });

        Assert.Equal(2, present.Count);
        Assert.Equal("1", present["a"]);
        Assert.Equal("3", present["c"]);
    }

    // Caffeine's getAllPresent counts each distinct key once, however often it is requested.
    [Fact]
    public void GetAllPresent_DuplicateKeys_RecordsStatsPerUniqueKey()
    {
        var cache = NewCache();
        cache.Put("a", "1");

        var present = cache.GetAllPresent(new[] { "a", "a", "x", "x", "a" });

        Assert.Single(present);
        Assert.Equal(1, cache.Stats().HitCount);
        Assert.Equal(1, cache.Stats().MissCount);
    }

    // Every key is validated before any lookup, so a null key records no statistics.
    [Fact]
    public void GetAllPresent_NullKey_RecordsNoStats()
    {
        var cache = NewCache();
        cache.Put("a", "1");

        Assert.Throws<ArgumentNullException>(() => cache.GetAllPresent(new[] { "a", "x", null! }));

        Assert.Equal(0, cache.Stats().HitCount);
        Assert.Equal(0, cache.Stats().MissCount);
    }

    [Fact]
    public void InvalidateAll_ClearsEverything()
    {
        var cache = NewCache(stats: false);
        cache.Put("a", "1");
        cache.Put("b", "2");

        cache.InvalidateAll();

        Assert.Equal(0, cache.EstimatedSize());
    }

    [Fact]
    public void EstimatedSize_TracksEntries()
    {
        var cache = NewCache(stats: false);

        Assert.Equal(0, cache.EstimatedSize());
        cache.Put("a", "1");
        cache.Put("b", "2");
        Assert.Equal(2, cache.EstimatedSize());
    }

    [Fact]
    public void Get_UnderContention_RunsFactoryAtMostOncePerKey()
    {
        var cache = NewCache(stats: false);
        int factoryCalls = 0;
        const int threads = 16;
        using var start = new Barrier(threads);

        Parallel.For(0, threads, _ =>
        {
            start.SignalAndWait();
            for (int i = 0; i < 500; i++)
            {
                cache.Get("k" + i, k =>
                {
                    Interlocked.Increment(ref factoryCalls);
                    return "v-" + k;
                });
            }
        });

        Assert.Equal(500, factoryCalls); // exactly one load per distinct key
        Assert.Equal(500, cache.EstimatedSize());
    }

    private sealed class RecordingListener : IRemovalListener<string, string>
    {
        public readonly List<(string?, string?, RemovalCause)> Events = new();
        public void OnRemoval(string? key, string? value, RemovalCause cause)
        {
            lock (Events) { Events.Add((key, value, cause)); }
        }
    }

    // --- removal notifications ---

    [Fact]
    public async Task RemovalNotifications_UseConfiguredExecutor()
    {
        var executor = new QueuedExecutor();
        var events = new List<(string?, string?, RemovalCause)>();
        using var cache = Cache.NewBuilder<string, string>()
            .Executor(executor)
            .RemovalListener((key, value, cause) => events.Add((key, value, cause)))
            .Build(_ => "refreshed");

        cache.Put("key", "first");
        cache.Put("key", "second");
        Task<string?> refresh = cache.Refresh("key");
        cache.Invalidate("key");
        cache.Put("another", "last");
        cache.InvalidateAll();

        Assert.Empty(events);
        Assert.False(refresh.IsCompleted);
        Assert.Equal(4, executor.Calls);
        executor.RunAll();
        Assert.True(refresh.IsCompletedSuccessfully);
        Assert.Equal("refreshed", await refresh);
        Assert.Equal(new (string?, string?, RemovalCause)[]
        {
            ("key", "first", RemovalCause.Replaced),
            ("key", "second", RemovalCause.Explicit),
            ("another", "last", RemovalCause.Explicit),
            ("key", "refreshed", RemovalCause.Explicit),
        }, events);
        Assert.Equal(0, cache.EstimatedSize());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThrowingListener_IsIsolatedWithQueuedOrRejectingExecutor(bool reject)
    {
        var executor = new QueuedExecutor { Reject = reject };
        int calls = 0;
        using var cache = Cache.NewBuilder<string, string>()
            .Executor(executor)
            .RemovalListener((_, _, _) =>
            {
                calls++;
                throw new InvalidOperationException("listener failed");
            })
            .Build();

        cache.Put("key", "first");
        Assert.Null(Record.Exception(() => cache.Put("key", "second")));
        Assert.Null(Record.Exception(() => cache.Invalidate("key")));
        Assert.Equal(2, executor.Calls);
        Assert.Equal(reject ? 2 : 0, calls);
        Assert.Null(Record.Exception(executor.RunAll));
        Assert.Equal(2, calls);
        Assert.Equal(0, cache.EstimatedSize());
    }

    [Fact]
    public void ThrowingListener_IsIsolatedWithDirectExecutor()
    {
        int calls = 0;
        using var cache = Cache.NewBuilder<string, string>()
            .Executor(DirectExecutor.Instance)
            .RemovalListener((_, _, _) =>
            {
                calls++;
                throw new InvalidOperationException("listener failed");
            })
            .Build();

        cache.Put("key", "first");
        Assert.Null(Record.Exception(() => cache.Put("key", "second")));
        Assert.Null(Record.Exception(() => cache.Invalidate("key")));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task RemovalNotification_DefaultExecutorRunsOnThreadPool()
    {
        var notificationThread = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cache = Cache.NewBuilder<string, string>()
            .RemovalListener((_, _, _) => notificationThread.SetResult(Environment.CurrentManagedThreadId))
            .Build();
        int callerThread = 0;
        var caller = new Thread(() =>
        {
            callerThread = Environment.CurrentManagedThreadId;
            cache.Put("key", "value");
            cache.Invalidate("key");
        }) { IsBackground = true };

        caller.Start();
        int observedThread = await notificationThread.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(caller.Join(TimeSpan.FromSeconds(10)));
        Assert.NotEqual(callerThread, observedThread);
    }

    [Fact]
    public void QueuedNotification_DoesNotRetainCache()
    {
        var executor = new QueuedExecutor();
        var events = new List<(string?, string?, RemovalCause)>();
        WeakReference cache = QueueNotification(executor, events);
        Assert.Single(executor.Tasks);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(cache.IsAlive);
        executor.RunAll();
        Assert.Equal(("key", "value", RemovalCause.Explicit), Assert.Single(events));
        GC.KeepAlive(executor);
    }

    [Fact]
    public void WithoutListener_DoesNotDispatchNotifications()
    {
        var executor = new QueuedExecutor();
        using var cache = Cache.NewBuilder<string, string>().Executor(executor).Build();
        cache.Put("key", "first");
        cache.Put("key", "second");
        cache.Invalidate("key");
        Assert.Equal(0, executor.Calls);
    }

    [Fact]
    public void InvalidateAll_WithKeys_RemovesOnlyThose()
    {
        var removed = new List<string>();
        var cache = Cache.NewBuilder<string, string>()
            .RemovalListener((k, _, c) => { if (c == RemovalCause.Explicit && k != null) removed.Add(k); })
            .Executor(DirectExecutor.Instance)
            .Build();
        cache.Put("a", "1");
        cache.Put("b", "2");
        cache.Put("c", "3");

        cache.InvalidateAll(new[] { "a", "c", "missing" });

        Assert.Null(cache.GetIfPresent("a"));
        Assert.Equal("2", cache.GetIfPresent("b"));
        Assert.Null(cache.GetIfPresent("c"));
        Assert.Equal(new[] { "a", "c" }, removed.OrderBy(x => x));
    }

    [Fact]
    public void CleanUp_IsNoOpAndKeepsEntries()
    {
        var cache = Cache.NewBuilder<int, string>().Build();
        cache.Put(1, "a");

        cache.CleanUp();

        Assert.Equal("a", cache.GetIfPresent(1));
        Assert.Equal(1, cache.EstimatedSize());
    }

    [Fact]
    public void GetAllPresent_ReturnsSnapshotOfKnownKeys()
    {
        var cache = Cache.NewBuilder<int, string>().Build();
        cache.Put(1, "a");
        cache.Put(2, "b");
        cache.Put(3, "c");

        IReadOnlyDictionary<int, string> present = cache.GetAllPresent(new[] { 1, 3, 99 });

        Assert.Equal(2, present.Count);
        Assert.Equal("a", present[1]);
        Assert.Equal("c", present[3]);
        Assert.False(present.ContainsKey(99));
    }

    [Fact]
    public void Loading_Refresh_ReloadsValue()
    {
        int loads = 0;
        var cache = Cache.NewBuilder<int, string>()
            .Executor(DirectExecutor.Instance)
            .Build(k => { loads++; return "load" + loads + "-" + k; });

        Assert.Equal("load1-1", cache.Get(1));

        cache.Refresh(1);

        Assert.Equal("load2-1", cache.GetIfPresent(1));
        Assert.Equal(2, loads);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference QueueNotification(QueuedExecutor executor,
        List<(string?, string?, RemovalCause)> events)
    {
        var cache = Cache.NewBuilder<string, string>()
            .Executor(executor)
            .RemovalListener((key, value, cause) => events.Add((key, value, cause)))
            .Build();
        cache.Put("key", "value");
        cache.Invalidate("key");
        return new WeakReference(cache);
    }

    private sealed class QueuedExecutor : IExecutor
    {
        internal readonly Queue<Action> Tasks = new();
        internal bool Reject;
        internal int Calls;

        public void Execute(Action command)
        {
            Calls++;
            if (Reject)
            {
                throw new InvalidOperationException("executor rejected notification");
            }
            Tasks.Enqueue(command);
        }

        internal void RunAll()
        {
            while (Tasks.TryDequeue(out Action? command))
            {
                command();
            }
        }
    }
}
