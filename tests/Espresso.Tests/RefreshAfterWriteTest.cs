using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Espresso.Internal;
using Xunit;

namespace Espresso.Tests;

public sealed class RefreshAfterWriteTest : CacheTestBase
{
    private sealed class FakeTicker
    {
        private long _nanos;
        public long Read() => _nanos;
        public void Advance(TimeSpan by) => _nanos += by.Ticks * 100L;
        public void AdvanceNanos(long nanos) => _nanos += nanos;
    }

    private sealed class CountingLoader : ICacheLoader<int, string>
    {
        public int Calls;
        private readonly Func<int, string?> _fn;
        public CountingLoader(Func<int, string?> fn) => _fn = fn;
        public string? Load(int key) { Interlocked.Increment(ref Calls); return _fn(key); }
    }

    private static readonly TimeSpan OneMinute = TimeSpan.FromMinutes(1);

    [Fact]
    public void Refresh_ReloadsAfterThreshold_OnAccess()
    {
        var ticker = new FakeTicker();
        int version = 1;
        var loader = new CountingLoader(k => $"{k}-v{version}");
        var cache = Cache.NewBuilder<int, string>()
            .RefreshAfterWrite(OneMinute)
            .Ticker(ticker.Read)
            .Executor(DirectExecutor.Instance) // background reload runs inline
            .Build(loader);

        Assert.Equal("1-v1", cache.Get(1));
        Assert.Equal(1, loader.Calls);

        // Within the window: no refresh.
        ticker.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal("1-v1", cache.GetIfPresent(1));
        Assert.Equal(1, loader.Calls);

        // Past the window: the access triggers a reload; the new value replaces the old.
        version = 2;
        ticker.Advance(TimeSpan.FromSeconds(31)); // 61s since write
        cache.GetIfPresent(1); // triggers the refresh, which completes inline
        Assert.Equal(2, loader.Calls);
        Assert.Equal("1-v2", cache.GetIfPresent(1)); // now the refreshed value
    }

    [Fact]
    public void Refresh_OddWriteTimes_DoNotBlockLaterRefreshes()
    {
        var ticker = new FakeTicker();
        int version = 1;
        var loader = new CountingLoader(k => $"{k}-v{version}");
        var cache = Cache.NewBuilder<int, string>()
            .RefreshAfterWrite(OneMinute)
            .Ticker(ticker.Read)
            .Executor(DirectExecutor.Instance)
            .Build(loader);

        ticker.AdvanceNanos(1);
        cache.Put(1, "initial");
        cache.Put(1, "replacement");

        version = 2;
        ticker.Advance(TimeSpan.FromSeconds(61));
        cache.GetIfPresent(1);
        Assert.Equal("1-v2", cache.GetIfPresent(1));

        version = 3;
        ticker.Advance(TimeSpan.FromSeconds(61));
        cache.GetIfPresent(1);
        Assert.Equal("1-v3", cache.GetIfPresent(1));
        Assert.Equal(2, loader.Calls);
    }

    [Fact]
    public void Refresh_ServesStaleValueDuringReload()
    {
        var ticker = new FakeTicker();
        var loader = new CountingLoader(k => "new");
        var executor = new DeferredExecutor(); // keeps the reload in flight
        var cache = Cache.NewBuilder<int, string>()
            .RefreshAfterWrite(OneMinute)
            .Ticker(ticker.Read)
            .Executor(executor)
            .Build(loader);

        cache.Put(1, "old");
        ticker.Advance(TimeSpan.FromSeconds(61));

        // The triggering access, and those after it, return the old value until the reload completes.
        Assert.Equal("old", cache.GetIfPresent(1));
        Assert.Equal("old", cache.GetIfPresent(1));
        executor.Pending!();
        Assert.Equal("new", cache.GetIfPresent(1));
    }

    [Fact]
    public void Refresh_NotTriggeredWithinWindow()
    {
        var ticker = new FakeTicker();
        var loader = new CountingLoader(k => "reloaded");
        var cache = Cache.NewBuilder<int, string>()
            .RefreshAfterWrite(OneMinute)
            .Ticker(ticker.Read)
            .Executor(DirectExecutor.Instance)
            .Build(loader);

        cache.Put(1, "a");
        for (int i = 0; i < 5; i++)
        {
            ticker.Advance(TimeSpan.FromSeconds(10));
            cache.GetIfPresent(1);
        }

        Assert.Equal(0, loader.Calls); // 50s < 60s, never refreshed
    }

    [Fact]
    public void Refresh_Debounced_SingleReloadPerWindow()
    {
        var ticker = new FakeTicker();
        var loader = new CountingLoader(k => "v");
        var cache = Cache.NewBuilder<int, string>()
            .RefreshAfterWrite(OneMinute)
            .Ticker(ticker.Read)
            .Executor(DirectExecutor.Instance)
            .Build(loader);

        cache.Put(1, "a");
        ticker.Advance(TimeSpan.FromSeconds(61));

        // Multiple accesses at the same instant should coalesce into one reload.
        cache.GetIfPresent(1);
        cache.GetIfPresent(1);
        cache.GetIfPresent(1);
        Assert.Equal(1, loader.Calls);
    }

    [Fact]
    public void Refresh_FailedReload_RemovesEntry()
    {
        var ticker = new FakeTicker();
        var loader = new CountingLoader(k => null); // reload yields nothing
        var cache = Cache.NewBuilder<int, string>()
            .RefreshAfterWrite(OneMinute)
            .Ticker(ticker.Read)
            .Executor(DirectExecutor.Instance)
            .Build(loader);

        cache.Put(1, "old");
        ticker.Advance(TimeSpan.FromSeconds(61));
        cache.GetIfPresent(1);

        // A null reload removes the entry (does not keep the stale value).
        Assert.Null(cache.GetIfPresent(1));
    }

    [Fact]
    public void Refresh_WithMaximumSize_Coexist()
    {
        var ticker = new FakeTicker();
        int version = 1;
        var loader = new CountingLoader(k => $"{k}.{version}");
        var cache = Cache.NewBuilder<int, string>()
            .MaximumSize(100)
            .RefreshAfterWrite(OneMinute)
            .Ticker(ticker.Read)
            .Executor(DirectExecutor.Instance)
            .Build(loader);

        Assert.Equal("1.1", cache.Get(1));
        version = 2;
        ticker.Advance(TimeSpan.FromSeconds(61));
        cache.GetIfPresent(1);
        Assert.Equal("1.2", cache.GetIfPresent(1));
    }

    // refreshAfterWrite must fire on the LoadingCache.Get path, not only GetIfPresent: Get() is
    // routed through ComputeIfAbsent, whose hit path runs AfterRead, which calls RefreshIfNeeded so
    // a hot present key is refreshed.
    [Fact]
    public void Refresh_TriggeredVia_LoadingCacheGet()
    {
        var ticker = new FakeTicker();
        int version = 1;
        var loader = new CountingLoader(k => $"{k}-v{version}");
        var cache = Cache.NewBuilder<int, string>()
            .RefreshAfterWrite(OneMinute)
            .Ticker(ticker.Read)
            .Executor(DirectExecutor.Instance)
            .Build(loader);

        Assert.Equal("1-v1", cache.Get(1));
        Assert.Equal(1, loader.Calls);

        version = 2;
        ticker.Advance(TimeSpan.FromSeconds(61));
        cache.Get(1); // triggers reload (runs inline via DirectExecutor)
        Assert.Equal(2, loader.Calls);
        Assert.Equal("1-v2", cache.Get(1)); // reloaded value now visible
    }

    // A reload loader that THROWS must preserve the existing (stale) value — refresh is
    // best-effort. Only a null reload removes the entry.
    [Fact]
    public void Refresh_ThrowingReload_PreservesOldValue()
    {
        var ticker = new FakeTicker();
        bool shouldThrow = false;
        var loader = new CountingLoader(k => shouldThrow ? throw new InvalidOperationException("boom") : "v1");
        var cache = Cache.NewBuilder<int, string>()
            .RefreshAfterWrite(OneMinute)
            .Ticker(ticker.Read)
            .Executor(DirectExecutor.Instance)
            .RecordStats()
            .Build(loader);

        Assert.Equal("v1", cache.Get(1));
        shouldThrow = true;
        ticker.Advance(TimeSpan.FromSeconds(61));
        cache.GetIfPresent(1); // triggers a reload that throws

        Assert.Equal("v1", cache.GetIfPresent(1)); // stale value preserved
        Assert.True(cache.Stats().LoadFailureCount >= 1, $"LoadFailureCount {cache.Stats().LoadFailureCount} should be >= 1");
    }

    // A weighted sync refresh that changes the entry weight must propagate the weight delta to the
    // policy (RefreshSync enqueues an UpdateTask; without it weightedSize would drift and break the
    // weight bound). Behavioral check: the cache stays within its weight bound.
    [Fact]
    public void Refresh_WeightedReload_KeepsWeightBound()
    {
        var ticker = new FakeTicker();
        // Each key refreshes to a heavier value than it started with.
        int version = 1;
        var loader = new CountingLoader(k => version == 1 ? "x" : "xxxxxxxxxx"); // 1 -> 10
        var cache = Cache.NewBuilder<int, string>()
            .MaximumWeight(40)
            .Weigher(new FuncWeigher<int, string>((_, v) => v.Length))
            .RefreshAfterWrite(OneMinute)
            .Ticker(ticker.Read)
            .Executor(DirectExecutor.Instance)
            .Build(loader);

        for (int i = 0; i < 10; i++) { cache.Get(i); } // weight 1 each
        version = 2;
        ticker.Advance(TimeSpan.FromSeconds(61));
        for (int i = 0; i < 10; i++) { cache.Get(i); cache.Get(i); } // trigger + observe reloads
        cache.CleanUp();

        // If the weight delta were lost, weightedSize would under-count and the bound would blow past
        // 40. Summing actual entry weights must respect the configured bound.
        long totalWeight = 0;
        for (int i = 0; i < 10; i++)
        {
            string? v = cache.GetIfPresent(i);
            if (v != null) totalWeight += v.Length;
        }
        Assert.True(totalWeight <= 40, "live weight must respect bound 40 (no weightedSize drift)");
    }

    // When an EXPIRED entry is refreshed in place on the loader path, the old value's
    // expiration must fire a removal notification with cause Expired (and record the eviction).
    [Fact]
    public void ExpiredEntry_ReplacedOnGet_FiresExpiredNotification()
    {
        var ticker = new FakeTicker();
        RemovalCause? cause = null;
        string? removedValue = null;
        int version = 1;
        var loader = new CountingLoader(k => $"v{version}");
        var cache = Cache.NewBuilder<int, string>()
            .ExpireAfterWrite(OneMinute)
            .Ticker(ticker.Read)
            .Executor(DirectExecutor.Instance)
            .RemovalListener(new CaptureListener((k, v, c) => { cause = c; removedValue = v; }))
            .Build(loader);

        Assert.Equal("v1", cache.Get(1));
        version = 2;
        ticker.Advance(TimeSpan.FromSeconds(61)); // entry now expired
        Assert.Equal("v2", cache.Get(1));         // expired entry replaced in place

        Assert.Equal(RemovalCause.Expired, cause);
        Assert.Equal("v1", removedValue);
    }

    private sealed class CaptureListener : IRemovalListener<int, string>
    {
        private readonly Action<int, string?, RemovalCause> _on;
        public CaptureListener(Action<int, string?, RemovalCause> on) => _on = on;
        public void OnRemoval(int key, string? value, RemovalCause cause) => _on(key, value, cause);
    }

    // On a refresh-only cache (no expireAfterWrite), a Put over an existing key must reset the write
    // time so the refresh window is measured from that write: the put path resets the write time for
    // refreshAfterWrite just as for expireAfterWrite, so the next refresh is timed from the Put.
    [Fact]
    public void PutOverExisting_ResetsRefreshWindow()
    {
        var ticker = new FakeTicker();
        int version = 1;
        var loader = new CountingLoader(k => $"{k}-v{version}");
        var cache = Cache.NewBuilder<int, string>()
            .RefreshAfterWrite(OneMinute)
            .Ticker(ticker.Read)
            .Executor(DirectExecutor.Instance)
            .Build(loader);

        cache.Put(1, "manual");
        // Advance almost a full window, then overwrite: the write time must reset here.
        ticker.Advance(TimeSpan.FromSeconds(59));
        cache.Put(1, "manual2");

        // 30s after the second put (89s since the first) — within the window measured from the second
        // put, so no refresh fires and the manual value stands.
        version = 2;
        ticker.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal("manual2", cache.GetIfPresent(1));
        Assert.Equal(0, loader.Calls);

        // Past the window from the second put: now a refresh triggers.
        ticker.Advance(TimeSpan.FromSeconds(31)); // 61s since the second put
        cache.GetIfPresent(1);
        Assert.Equal(1, loader.Calls);
    }

    // A deferred executor holds the reload task without running it, so the refresh registration stays
    // pending. Invalidating the key must discard that registration; otherwise a later access for a
    // reinserted key is permanently debounced and never refreshes.
    private sealed class DeferredExecutor : IExecutor
    {
        public Action? Pending;
        public void Execute(Action command) => Pending = command;
    }

    [Fact]
    public void Invalidate_DiscardsPendingRefreshRegistration()
    {
        var ticker = new FakeTicker();
        int version = 1;
        var loader = new CountingLoader(k => $"{k}-v{version}");
        var executor = new DeferredExecutor();
        var cache = Cache.NewBuilder<int, string>()
            .RefreshAfterWrite(OneMinute)
            .Ticker(ticker.Read)
            .Executor(executor)
            .Build(loader);

        Assert.Equal("1-v1", cache.Get(1));

        // Past the window: this access schedules a reload, but the deferred executor parks it, so the
        // refresh registration for key 1 remains outstanding.
        ticker.Advance(TimeSpan.FromSeconds(61));
        cache.GetIfPresent(1);
        Assert.NotNull(executor.Pending);

        // Remove the entry while its refresh is pending. If the stale registration is not discarded,
        // it suppresses refreshes for the key forever.
        cache.Invalidate(1);
        executor.Pending = null;

        // Reinsert and cross the window again: a fresh refresh must be scheduled.
        version = 2;
        cache.Put(1, "1-manual");
        ticker.Advance(TimeSpan.FromSeconds(61));
        cache.GetIfPresent(1);

        Assert.NotNull(executor.Pending);
    }

    // --- refresh cleanup isolation & discard failure handling ---

    private sealed class HashSwitch
    {
        public volatile bool ThrowOnHash;
    }

    private sealed class FlakyKey(int id, HashSwitch @switch) : IEquatable<FlakyKey>
    {
        private readonly int _id = id;
        public override int GetHashCode()
            => @switch.ThrowOnHash ? throw new InvalidOperationException("hash boom") : _id;
        public bool Equals(FlakyKey? other) => other != null && other._id == _id;
        public override bool Equals(object? obj) => Equals(obj as FlakyKey);
    }

    private sealed class EscapeRecordingExecutor : IExecutor
    {
        public int Escaped;
        public void Execute(Action command)
        {
            try { command(); }
            catch { Interlocked.Increment(ref Escaped); }
        }
    }

    private sealed class RejectingExecutor : IExecutor
    {
        public required HashSwitch Switch;
        public volatile bool Reject;
        public void Execute(Action command)
        {
            if (!Reject) { command(); return; }
            Switch.ThrowOnHash = true;
            throw new InvalidOperationException("rejected");
        }
    }

    [Fact]
    public void RefreshWorkItem_ContainsAFailingRegistrationRelease()
    {
        var clock = new FakeClock();
        var hashes = new HashSwitch();
        var executor = new EscapeRecordingExecutor();
        var cache = Cache.NewBuilder<FlakyKey, string>()
            .Ticker(clock.Read).Executor(executor).RecordStats()
            .RefreshAfterWrite(TimeSpan.FromSeconds(1))
            .Build(_ =>
            {
                hashes.ThrowOnHash = true;
                return "reloaded";
            });

        cache.Put(new FlakyKey(1, hashes), "v");
        clock.SetSeconds(2);
        Assert.Equal("v", cache.GetIfPresent(new FlakyKey(1, hashes)));

        Assert.Equal(0, executor.Escaped);
        hashes.ThrowOnHash = false;
        Assert.Equal(1, cache.Stats().LoadFailureCount);
    }

    [Fact]
    public void RejectedRefresh_WithAFailingRegistrationRelease_DoesNotFailTheReader()
    {
        var clock = new FakeClock();
        var hashes = new HashSwitch();
        var executor = new RejectingExecutor { Switch = hashes };
        var cache = Cache.NewBuilder<FlakyKey, string>()
            .Ticker(clock.Read).Executor(executor)
            .RefreshAfterWrite(TimeSpan.FromSeconds(1))
            .Build(_ => "reloaded");

        cache.Put(new FlakyKey(1, hashes), "v");
        clock.SetSeconds(2);
        executor.Reject = true;
        Assert.Equal("v", cache.GetIfPresent(new FlakyKey(1, hashes)));
        hashes.ThrowOnHash = false;
    }

    private sealed class EvictionHookKey(int id) : IEquatable<EvictionHookKey>
    {
        public static volatile int EvictorThread = -1;
        public static readonly ManualResetEventSlim Parked = new();
        public static readonly ManualResetEventSlim Resume = new();
        private readonly int _id = id;

        public override int GetHashCode()
        {
            if (Environment.CurrentManagedThreadId == EvictorThread && IsRefreshDiscardUnderEviction())
            {
                EvictorThread = -1;
                Parked.Set();
                if (!Resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }
            return _id;
        }

        private static bool IsRefreshDiscardUnderEviction()
        {
            bool removing = false, evicting = false;
            foreach (StackFrame frame in new StackTrace(false).GetFrames())
            {
                MethodBase? method = frame.GetMethod();
                if (method == null) continue;
                if (method.Name == "ReplaceNode" && method.DeclaringType?.Name.StartsWith("ConcurrentHashMap", StringComparison.Ordinal) == true)
                    removing = true;
                else if (method.Name == "EvictEntry")
                    evicting = true;
            }
            return removing && evicting;
        }

        public bool Equals(EvictionHookKey? other) => other != null && other._id == _id;
        public override bool Equals(object? obj) => Equals(obj as EvictionHookKey);
    }

    [Fact]
    public async Task Eviction_DoesNotCancelARefreshOfAReinsertedEntry()
    {
        var clock = new FakeClock();
        var cache = (BoundedLocalCache<EvictionHookKey, string>)Cache.NewBuilder<EvictionHookKey, string>()
            .Ticker(clock.Read).Executor(new ManualExecutor())
            .ExpireAfterWrite(TimeSpan.FromSeconds(10)).RefreshAfterWrite(TimeSpan.FromSeconds(1))
            .Build(_ => "reloaded");

        cache.Put(new EvictionHookKey(1), "old");
        cache.CleanUp();
        clock.SetSeconds(20);

        Task evictor = DedicatedThread.Run(() =>
        {
            EvictionHookKey.EvictorThread = Environment.CurrentManagedThreadId;
            cache.CleanUp();
        });
        Assert.True(EvictionHookKey.Parked.Wait(TimeSpan.FromSeconds(10)), "the eviction never reached the refresh discard");

        Task successor = DedicatedThread.Run(() =>
        {
            cache.Put(new EvictionHookKey(1), "new");
            clock.SetSeconds(25);
            Assert.Equal("new", cache.GetIfPresent(new EvictionHookKey(1), recordStats: false));
        });
        await Task.WhenAny(successor, Task.Delay(300));

        EvictionHookKey.Resume.Set();
        await evictor;
        await successor;

        Assert.Equal("new", cache.GetIfPresentQuietly(new EvictionHookKey(1)));
        Assert.Equal(1, Field<ConcurrentHashMap<object, object>>(cache, "_refreshes").Count);
    }

    private sealed class HashFault
    {
        private int _countdown;
        public void FailOnHash(int n) => Volatile.Write(ref _countdown, n);

        public void OnHash()
        {
            if (Volatile.Read(ref _countdown) > 0 && Interlocked.Decrement(ref _countdown) == 0)
            {
                throw new InvalidOperationException("hash boom");
            }
        }
    }

    private sealed class FaultyKey(int id, HashFault fault) : IEquatable<FaultyKey>
    {
        private readonly int _id = id;
        public override int GetHashCode() { fault.OnHash(); return _id; }
        public bool Equals(FaultyKey? other) => other != null && other._id == _id;
        public override bool Equals(object? obj) => Equals(obj as FaultyKey);
    }

    private sealed class WriteDiscardSetup
    {
        public required FakeClock Clock;
        public required HashFault Fault;
        public required BoundedLocalCache<FaultyKey, string> Cache;
        public FaultyKey Key => new(1, Fault);
    }

    private static WriteDiscardSetup CreateWriteDiscardSetup(Func<HashFault, Func<FaultyKey, string, int>>? weigher = null)
    {
        var clock = new FakeClock();
        var fault = new HashFault();
        var cache = (BoundedLocalCache<FaultyKey, string>)Cache.NewBuilder<FaultyKey, string>()
            .Ticker(clock.Read).Executor(DirectExecutor.Instance)
            .MaximumWeight(100).Weigher(weigher?.Invoke(fault) ?? ((_, v) => v.Length))
            .ExpireAfterWrite(TimeSpan.FromSeconds(10)).RefreshAfterWrite(TimeSpan.FromMinutes(1))
            .Build(_ => "loaded");
        var setup = new WriteDiscardSetup { Clock = clock, Fault = fault, Cache = cache };
        cache.Put(setup.Key, "a");
        cache.CleanUp();
        return setup;
    }

    private static void AssertDiscardWeights(WriteDiscardSetup s, long expected)
    {
        s.Cache.CleanUp();
        Assert.Equal(expected, Field<long>(s.Cache, "_weightedSize"));
        Assert.InRange(Field<long>(s.Cache, "_windowWeightedSize"), 0, expected);
        Assert.InRange(Field<long>(s.Cache, "_mainProtectedWeightedSize"), 0, expected);
    }

    [Fact]
    public void ExpiredCompute_FailingRefreshInvalidation_RetiresAtTheCreditedWeight()
    {
        WriteDiscardSetup s = CreateWriteDiscardSetup();
        s.Clock.SetSeconds(20);

        Assert.Throws<InvalidOperationException>(() => s.Cache.ComputeIfAbsent(s.Key, _ =>
        {
            s.Fault.FailOnHash(1);
            return "bb";
        }, recordStats: false));

        Assert.Null(s.Cache.GetIfPresentQuietly(s.Key));
        AssertDiscardWeights(s, 0);

        s.Cache.Put(s.Key, "ccc");
        AssertDiscardWeights(s, 3);
    }

    [Fact]
    public void Put_FailingRefreshInvalidation_LeavesTheEntryUnchanged()
    {
        WriteDiscardSetup s = CreateWriteDiscardSetup(fault => (_, v) =>
        {
            if (v == "bb") fault.FailOnHash(1);
            return v.Length;
        });

        Assert.Throws<InvalidOperationException>(() => s.Cache.Put(s.Key, "bb"));

        Assert.Equal("a", s.Cache.GetIfPresentQuietly(s.Key));
        AssertDiscardWeights(s, 1);
        s.Cache.Remove(s.Key);
        AssertDiscardWeights(s, 0);
    }

    [Fact]
    public void Replace_FailingRefreshInvalidation_LeavesTheEntryUnchanged()
    {
        WriteDiscardSetup s = CreateWriteDiscardSetup(fault => (_, v) =>
        {
            if (v == "bb") fault.FailOnHash(2);
            return v.Length;
        });

        Assert.Throws<InvalidOperationException>(() => s.Cache.Replace(s.Key, "a", "bb"));

        Assert.Equal("a", s.Cache.GetIfPresentQuietly(s.Key));
        AssertDiscardWeights(s, 1);
        s.Cache.Remove(s.Key);
        AssertDiscardWeights(s, 0);
    }
}
