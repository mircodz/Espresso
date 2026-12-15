using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

namespace Espresso.Tests;

/// <summary>
/// Shared builders and helpers for cache tests. Direct-executor caches make maintenance observable via
/// <see cref="ICache{K,V}.CleanUp"/>, so most tests can assert eviction/expiry synchronously.
/// </summary>
public abstract class CacheTestBase
{
    protected static T Field<T>(object target, string name)
        => (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;

    protected sealed class ManualExecutor : IExecutor
    {
        private readonly Queue<Action> _tasks = new();

        public int PendingCount { get { lock (_tasks) { return _tasks.Count; } } }

        public void Execute(Action command)
        {
            lock (_tasks) { _tasks.Enqueue(command); }
        }

        public void RunAll()
        {
            while (true)
            {
                Action? action;
                lock (_tasks) { action = _tasks.Count > 0 ? _tasks.Dequeue() : null; }
                if (action == null) return;
                action();
            }
        }
    }

    protected sealed class DroppingExecutor : IExecutor
    {
        public void Execute(Action command) { }
    }

    protected sealed class FakeClock
    {
        private const long NanosPerSecond = 1_000_000_000L;
        public long Now;
        public long Read() => Interlocked.Read(ref Now);
        public void SetSeconds(double seconds) => Interlocked.Exchange(ref Now, (long)(seconds * NanosPerSecond));
        public void Advance(TimeSpan delta) => Interlocked.Add(ref Now, delta.Ticks * 100L);
    }

    /// <summary>A size-bounded, stats-recording cache whose maintenance runs inline (DirectExecutor).</summary>
    protected static ICache<int, string> SizeCache(long maximumSize)
        => Cache.NewBuilder<int, string>()
            .MaximumSize(maximumSize)
            .Executor(DirectExecutor.Instance)
            .RecordStats()
            .Build();

    /// <summary>A weight-bounded cache whose maintenance runs inline (DirectExecutor).</summary>
    protected static ICache<int, string> WeightCache(long maximumWeight, Func<int, string, int> weigher)
        => Cache.NewBuilder<int, string>()
            .MaximumWeight(maximumWeight)
            .Weigher(new FuncWeigher<int, string>(weigher))
            .Executor(DirectExecutor.Instance)
            .Build();

    /// <summary>Inserts keys <c>[0, count)</c> mapped to <c>"v" + key</c>.</summary>
    protected static void Fill(ICache<int, string> cache, long count)
    {
        for (int i = 0; i < count; i++)
        {
            cache.Put(i, "v" + i);
        }
    }
}
