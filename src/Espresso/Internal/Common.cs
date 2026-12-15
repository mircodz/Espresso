using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Espresso.Internal;

/// <summary>
/// Internal numeric, validation, and notification helpers used across the cache internals.
/// </summary>
internal static class Common
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ThrowIfKeyNull<K>(K key, [CallerArgumentExpression(nameof(key))] string? param = null)
    {
        if (default(K) is null && key is null)
        {
            throw new ArgumentNullException(param);
        }
    }

    internal static List<K> DeduplicateKeys<K>(IEnumerable<K> keys)
        where K : notnull
    {
        ArgumentNullException.ThrowIfNull(keys);
        int capacity = keys is ICollection<K> c ? c.Count : 0;
        var unique = new List<K>(capacity);
        var seen = new HashSet<K>(capacity);
        foreach (K key in keys)
        {
            ThrowIfKeyNull(key);
            if (seen.Add(key))
            {
                unique.Add(key);
            }
        }
        return unique;
    }

    internal static void RequireLoader(object? loader)
    {
        if (loader == null)
        {
            throw new InvalidOperationException("this cache was built without a loader");
        }
    }

    internal static ConcurrentHashMap<object, object> GetOrCreateRefreshes(ref ConcurrentHashMap<object, object>? field)
    {
        ConcurrentHashMap<object, object>? refreshes = Volatile.Read(ref field);
        if (refreshes == null)
        {
            var created = new ConcurrentHashMap<object, object>();
            refreshes = Interlocked.CompareExchange(ref field, created, null) ?? created;
        }
        return refreshes;
    }

    internal static void NotifyRemoval<K, V>(IRemovalListener<K, V>? listener, IExecutor executor,
        K? key, V? value, RemovalCause cause)
        where K : notnull
        where V : class
    {
        if (listener == null)
        {
            return;
        }
        if (ReferenceEquals(executor, ThreadPoolExecutor.Instance))
        {
            ThreadPool.UnsafeQueueUserWorkItem(
                static s =>
                {
                    try { s.listener.OnRemoval(s.key, s.value, s.cause); }
                    catch { /* a misbehaving listener must not disrupt the cache */ }
                },
                (listener, key, value, cause),
                preferLocal: false);
            return;
        }

        // Kept in a separate method so the display class is not allocated on the fast path above.
        NotifyRemovalViaExecutor(listener, executor, key, value, cause);
    }

    private static void NotifyRemovalViaExecutor<K, V>(IRemovalListener<K, V> listener, IExecutor executor,
        K? key, V? value, RemovalCause cause)
        where K : notnull
        where V : class
    {
        void Run()
        {
            try { listener.OnRemoval(key, value, cause); }
            catch { /* a misbehaving listener must not disrupt the cache */ }
        }
        try
        {
            executor.Execute(Run);
        }
        catch
        {
            Run();
        }
    }

    internal static long SaturatedToNanos(TimeSpan duration)
    {
        long ticks = duration.Ticks;
        return ticks > long.MaxValue / 100L ? long.MaxValue
            : ticks < long.MinValue / 100L ? long.MinValue
            : ticks * 100L;
    }

    /// <summary>Throws <see cref="InvalidOperationException"/> when the state expression is false.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RequireState(bool expression)
    {
        if (!expression)
        {
            throw new InvalidOperationException();
        }
    }

    /// <summary>Throws <see cref="InvalidOperationException"/> with a message when the state is false.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RequireState(bool expression, string message)
    {
        if (!expression)
        {
            throw new InvalidOperationException(message);
        }
    }

    /// <summary>
    /// Converts a double to a long by truncating toward zero, saturating at
    /// <see cref="long.MinValue"/>/<see cref="long.MaxValue"/>, and mapping NaN to zero. A plain cast
    /// leaves out-of-range and NaN conversions platform-dependent on .NET 8.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long ToLongSaturating(double value)
    {
        if (double.IsNaN(value))
        {
            return 0L;
        }
        if (value >= 9.2233720368547758E18) // 2^63
        {
            return long.MaxValue;
        }
        if (value <= -9.2233720368547758E18) // -2^63
        {
            return long.MinValue;
        }
        return (long)value;
    }

    /// <summary>
    /// Returns the smallest power of two greater than or equal to <paramref name="x"/>,
    /// else the maximum. (Hacker's Delight, ch.3.)
    /// </summary>
    public static int CeilingPowerOfTwo(int x)
    {
        if (x > 1 << 30)
        {
            return 1 << 30;
        }
        // A shift count is masked to 5 bits, so -nlz gives 32 - nlz.
        return 1 << (-BitOperations.LeadingZeroCount((uint)(x - 1)) & 31);
    }

    /// <summary>
    /// Returns the smallest power of two greater than or equal to <paramref name="x"/>,
    /// else the maximum. (Hacker's Delight, ch.3.)
    /// </summary>
    public static long CeilingPowerOfTwo(long x)
    {
        if (x > 1L << 62)
        {
            return 1L << 62;
        }
        return 1L << (-BitOperations.LeadingZeroCount((ulong)(x - 1)) & 63);
    }
}
