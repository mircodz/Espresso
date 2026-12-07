using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Espresso.Internal;
using Xunit;

namespace Espresso.Tests;

/// <summary>
/// An async cache's load is a single placeholder that starts its mapping function once published (a
/// synchronous function on the cache's executor), completes from the function's outcome and finalizes
/// its entry once. These pin where the function and the finalization run, how a failure to start is
/// reported, and that a miss allocates far less than a placeholder with separate wrappers did.
/// </summary>
public sealed class AsyncLoadStartTest
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>Runs nothing until told to.</summary>
    private sealed class ParkingExecutor : IExecutor
    {
        private readonly ConcurrentQueue<Action> _parked = new();

        public int Count => _parked.Count;

        public void Execute(Action command) => _parked.Enqueue(command);

        public void RunAll()
        {
            while (_parked.TryDequeue(out Action? command))
            {
                command();
            }
        }
    }

    private sealed class ThrowingExecutor : IExecutor
    {
        public void Execute(Action command) => throw new InvalidOperationException("rejected");
    }

    [Fact]
    public async Task SynchronousFunction_RunsOnTheThreadPoolExecutor_OffTheCallingThread()
    {
        var cache = Cache.NewBuilder<int, string>().MaximumSize(100).RecordStats().BuildAsync();
        using var started = new ManualResetEventSlim();
        using var gate = new ManualResetEventSlim();
        int caller = Environment.CurrentManagedThreadId;
        int ranOn = -1;
        bool onPool = false;

        Task<string?> future = cache.Get(1, k =>
        {
            ranOn = Environment.CurrentManagedThreadId;
            onPool = Thread.CurrentThread.IsThreadPoolThread;
            started.Set();
            gate.Wait(Timeout);
            return "v" + k;
        });
        Assert.False(future.IsCompleted);
        // The calling thread blocks here until the function runs, so it cannot be the one running it.
        Assert.True(started.Wait(Timeout));
        gate.Set();

        Assert.Equal("v1", await future.WaitAsync(Timeout));
        Assert.NotEqual(caller, ranOn);
        Assert.True(onPool);
        await WaitUntil(() => cache.Stats().LoadSuccessCount == 1);
        Assert.Equal(1, cache.Stats().MissCount);
        Assert.Equal(1, cache.Stats().LoadSuccessCount);
    }

    [Fact]
    public async Task SynchronousFunction_RunsOnACustomExecutor_AndCoalescesCallers()
    {
        var executor = new ParkingExecutor();
        var cache = Cache.NewBuilder<int, string>().MaximumSize(100).Executor(executor).RecordStats().BuildAsync();
        int calls = 0;
        Func<int, string?> load = k =>
        {
            Interlocked.Increment(ref calls);
            return "v" + k;
        };

        Task<string?> first = cache.Get(1, load);
        Task<string?> second = cache.Get(1, load);
        Assert.Same(first, second);
        Assert.False(first.IsCompleted);
        Assert.Equal(0, Volatile.Read(ref calls));

        executor.RunAll();

        Assert.Equal("v1", await first.WaitAsync(Timeout));
        Assert.Equal(1, Volatile.Read(ref calls));
        executor.RunAll();
        await WaitUntil(() => cache.Stats().LoadSuccessCount == 1);
        var stats = cache.Stats();
        Assert.Equal(1, stats.MissCount);
        Assert.Equal(1, stats.HitCount);
        Assert.Equal(1, stats.LoadSuccessCount);
        Assert.Equal(0, stats.LoadFailureCount);
        executor.RunAll();
        Assert.Equal(1, NodeOf(StoreOf(cache), 1)!.Weight);
    }

    [Fact]
    public async Task SynchronousFunction_ThatThrowsOnTheExecutor_FailsTheLoadAndRemovesTheEntry()
    {
        var executor = new ParkingExecutor();
        var cache = Cache.NewBuilder<int, string>().MaximumSize(100).Executor(executor).RecordStats().BuildAsync();

        Task<string?> future = cache.Get(1, _ => throw new InvalidOperationException("boom"));
        executor.RunAll();

        await Assert.ThrowsAsync<InvalidOperationException>(() => future.WaitAsync(Timeout));
        executor.RunAll();
        Assert.Null(cache.GetIfPresent(1));
        Assert.Equal(1, cache.Stats().LoadFailureCount);
        Assert.Equal(0, cache.Stats().LoadSuccessCount);
    }

    [Fact]
    public void ExecutorThatRejectsTheFunction_FailsTheCallAndRemovesTheEntry()
    {
        var cache = Cache.NewBuilder<int, string>().MaximumSize(100).Executor(new ThrowingExecutor()).RecordStats().BuildAsync();

        Exception? error = null;
        try
        {
            _ = cache.Get(1, k => "v" + k);
        }
        catch (InvalidOperationException e)
        {
            error = e;
        }

        Assert.NotNull(error);

        Assert.Equal("rejected", error.Message);
        Assert.Null(StoreOf(cache).GetIfPresent(1, recordStats: false));
        Assert.Equal(1, cache.Stats().MissCount);
        Assert.Equal(1, cache.Stats().LoadFailureCount);
    }

    [Fact]
    public async Task InFlightSource_IsFinalizedOnce_OffTheThreadThatCompletesIt()
    {
        var weighedInline = new StrongBox<bool>();
        var completingThread = new StrongBox<int> { Value = -1 };
        int weighs = 0;
        var cache = Cache.NewBuilder<int, string>()
            .MaximumWeight(1_000)
            .Weigher((int _, string v) =>
            {
                Interlocked.Increment(ref weighs);
                if (Volatile.Read(ref completingThread.Value) == Environment.CurrentManagedThreadId)
                {
                    weighedInline.Value = true;
                }
                return v.Length;
            })
            .RecordStats()
            .BuildAsync();
        var source = new TaskCompletionSource<string?>(); // completes its continuations inline

        Task<string?> future = cache.Get(1, (_, _) => source.Task);
        Assert.False(future.IsCompleted);

        Volatile.Write(ref completingThread.Value, Environment.CurrentManagedThreadId);
        source.SetResult("value");
        Volatile.Write(ref completingThread.Value, -1);

        Assert.Equal("value", await future.WaitAsync(Timeout));
        await WaitUntil(() => cache.Stats().LoadSuccessCount == 1);
        var store = StoreOf(cache);
        await WaitUntil(() => NodeOf(store, 1)?.Weight == 5);
        Assert.False(weighedInline.Value);
        Assert.Equal(5, NodeOf(store, 1)!.Weight);
        Assert.Equal(1, Volatile.Read(ref weighs));
        Assert.Equal(1, cache.Stats().LoadSuccessCount);
        Assert.Equal(0, cache.Stats().LoadFailureCount);
    }

    [Fact]
    public async Task InFlightSource_ThatIsCanceled_IsRemovedAndRecordedAsAFailure()
    {
        var cache = Cache.NewBuilder<int, string>().MaximumSize(100).RecordStats().BuildAsync();
        var source = new TaskCompletionSource<string?>();

        Task<string?> future = cache.Get(1, (_, _) => source.Task);
        source.SetCanceled();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => future.WaitAsync(Timeout));
        await WaitUntil(() => StoreOf(cache).GetIfPresent(1, recordStats: false) == null);
        Assert.Null(cache.GetIfPresent(1));
        Assert.Equal(1, cache.Stats().LoadFailureCount);
    }

    // Before the placeholder was fused with its start and completion, a miss through either overload
    // allocated over 1 KB (the placeholder, an installing delegate, a linking continuation, a
    // finalizing continuation and its closure, plus the executor wrapper's own source and closures).
    private const long MissBudget = 800;

    [Fact]
    public void AsyncGet_WithACompletedAsyncFunction_AllocatesLittleOnAMiss()
    {
        Task<string?>[] values = CompletedValues();
        var cache = Cache.NewBuilder<int, string>().MaximumSize(1_000).Executor(DirectExecutor.Instance).BuildAsync();
        Func<int, CancellationToken, Task<string?>> load = (k, _) => values[k & 63];
        int next = 0;

        double perMiss = AllocatedPerCall(() => cache.Get(next++, load));

        Assert.InRange(perMiss, 0, MissBudget);
    }

    [Fact]
    public void AsyncGet_WithASynchronousFunctionOnADirectExecutor_AllocatesLittleOnAMiss()
    {
        string[] values = new string[64];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = "v" + i;
        }
        var cache = Cache.NewBuilder<int, string>().MaximumSize(1_000).Executor(DirectExecutor.Instance).BuildAsync();
        Func<int, string?> load = k => values[k & 63];
        int next = 0;

        double perMiss = AllocatedPerCall(() => cache.Get(next++, load));

        Assert.InRange(perMiss, 0, MissBudget);
    }

    private static Task<string?>[] CompletedValues()
    {
        var values = new Task<string?>[64];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = Task.FromResult<string?>("v" + i);
        }
        return values;
    }

    /// <summary>Returns the fewest bytes per call over several rounds, after a warm-up.</summary>
    private static double AllocatedPerCall(Action call)
    {
        const int Iterations = 20_000;
        for (int i = 0; i < Iterations; i++)
        {
            call();
        }
        long fewest = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Iterations; i++)
            {
                call();
            }
            fewest = Math.Min(fewest, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return (double)fewest / Iterations;
    }

    private static BoundedLocalCache<int, Task<string>> StoreOf(IAsyncCache<int, string> cache)
        => (BoundedLocalCache<int, Task<string>>)typeof(LocalAsyncCache<int, string>)
            .GetField("Cache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cache)!;

    private static Node<int, Task<string>>? NodeOf(BoundedLocalCache<int, Task<string>> store, int key)
        => ((ConcurrentHashMap<int, Node<int, Task<string>>>)typeof(BoundedLocalCache<int, Task<string>>)
            .GetField("_data", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!).GetOrDefault(key);

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 2_000 && !condition(); i++)
        {
            await Task.Delay(5);
        }
    }

    private sealed class StrongBox<T>
    {
        public T Value = default!;
    }
}
