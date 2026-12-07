using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Espresso.Stats;

namespace Espresso.Internal;

/// <summary>
/// A cache bounded by a maximum size or weight, implementing the W-TinyLFU eviction policy driven by
/// a buffered, single-threaded maintenance pump.
/// <para>
/// Reads and writes are recorded into lossy/lossless buffers and applied later under an eviction
/// lock by <see cref="Maintenance"/>, which drains the buffers, then expires, evicts, and adapts.
/// Size/weight eviction, access/write/variable expiration, refresh-after-write, and the adaptive
/// window climber are all enabled; each is gated behind a predicate so a configuration only pays for
/// the features it uses.
/// </para>
/// </summary>
internal sealed class BoundedLocalCache<K, V>
    : ILocalCache<K, V>, ILoadingCache<K, V>, ITimerWheelCache<K, V>, IRefreshHost<K, V>
    where K : notnull
    where V : class
{
    // Eviction tuning constants.
    private const double PercentMain = 0.99;
    private const double PercentMainProtected = 0.80;
    private const int AdmitHashDosThreshold = 6;
    private const int WriteBufferMin = 4;
    // Per-CPU cap so writers rarely fill the buffer; also bounds tasks drained per maintenance cycle.
    private static readonly int WriteBufferMax = 128 * Common.CeilingPowerOfTwo(Environment.ProcessorCount);
    private const int MaxPutSpinWaitAttempts = 1024 - 1;
    private const long MaximumCapacity = long.MaxValue - int.MaxValue;

    // Expiration constants.
    private const int ExpirationThreshold = 1_000;      // expirations per policy after which a cycle defers the rest
    private const long ExpireTolerance = 1_000_000_000; // 1 second, in nanoseconds

    // The maximum number of entries that can be transferred between queues per maintenance cycle.
    private const int QueueTransferThreshold = 1_000;

    // Async future-value sentinels. An in-flight future's expiry timestamp is pushed ~220 years out
    // so it cannot expire while loading; on completion the real timestamps are restored. Detection of
    // "still in-flight" uses the range check `duration > MaximumExpiry`.
    internal const long MaximumExpiry = long.MaxValue >> 1;
    internal const long AsyncExpiry = (long.MaxValue >> 1) + (long.MaxValue >> 2);

    // Drain status state machine.
    private const int Idle = 0;
    private const int Required = 1;
    private const int ProcessingToIdle = 2;
    private const int ProcessingToRequired = 3;

    private readonly ConcurrentHashMap<K, Node<K, V>> _data;
    private readonly StatsCounter _statsCounter;
    private readonly IRemovalListener<K, V>? _removalListener;
    private readonly IExecutor _executor;
    private readonly Ticker _ticker;
    private readonly Ticker _statsTicker;
    private readonly IWeigher<K, V> _weigher;
    private readonly ICacheLoader<K, V>? _loader;
    private readonly Func<K, V?>? _load; // the loader's Load, bound once so a read allocates no delegate
    private readonly bool _hasLoadAll;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ThrowIfKeyNull(K key, [CallerArgumentExpression(nameof(key))] string? param = null)
    {
        if (default(K) is null && key is null)
        {
            throw new ArgumentNullException(param);
        }
    }

    /// <summary>Weighs an entry and validates the weigher's contract (weight must be non-negative).</summary>
    private int WeighEntry(K key, V value)
    {
        // Unweighted caches use the singleton weigher (always 1); skip the interface dispatch entirely so
        // the common case does not pay a vtable call on every insert/update.
        if (!_weighsEntries)
        {
            return 1;
        }
        int weight = _weigher.Weigh(key, value);
        if (weight < 0)
        {
            throw new ArgumentException($"The weigher returned a negative weight ({weight}).");
        }
        return weight;
    }

    // For an async cache, starts a reload given the key and the current (ready) stored future. The
    // returned task completes with the value to store (a completed future), with null when the reload
    // produced no value (the entry is removed), or faults when the reload failed (the entry is kept).
    // A null task means "not eligible" (e.g. the current future is not ready). Installed by the async
    // loading wrapper; null for sync caches.
    private volatile Func<K, V, Task<V?>?>? _asyncReload;

    // For an async cache, whether two stored futures hold the same ready value instance, so that a
    // discarded reload of a value that is still cached is not reported as removed.
    private Func<V, V, bool>? _holdsSameValue;

    internal void SetAsyncReload(Func<K, V, Task<V?>?> asyncReload, Func<V, V, bool> holdsSameValue)
    {
        _holdsSameValue = holdsSameValue;
        _asyncReload = asyncReload;
    }

    // Feature predicates: each gates the code for an enabled feature so a configuration only pays for
    // what it uses.
    private readonly bool _evicts;
    // Whether the user configured a weigher, so entries may have different weights (sizes the sketch).
    private readonly bool _isWeighted;
    // Whether entries are weighed: a weighted cache, or a size-bounded async cache, whose future-aware
    // weigher gives an in-flight load zero weight so it is not evicted while loading.
    private readonly bool _weighsEntries;
    private readonly bool _isAsync;
    private readonly Func<V, bool>? _isAsyncValueReady;
    private readonly bool _expiresAfterAccess;
    private readonly bool _expiresAfterWrite;
    private readonly bool _refreshAfterWrite;
    private readonly bool _expiresVariable;
    // Whether the policy consumes recorded reads; when false, nothing drains the read buffer, so reads
    // are not offered to it (otherwise it fills and every hit schedules a no-op maintenance cycle).
    private readonly bool _tracksAccess;
    private readonly IExpiry<K, V>? _expiry;
    private readonly TimerWheel<K, V>? _timerWheel;
    private readonly Pacer? _pacer;
    private readonly long _expiresAfterAccessNanos;
    private readonly long _expiresAfterWriteNanos;
    private readonly long _refreshAfterWriteNanos;
    private readonly NodeFeature _nodeFeatures;

    // In-flight refresh registrations (RefreshRegistration<V>), keyed by the node's key reference, so
    // concurrent reloads coalesce and a write can discard a reload that it supersedes. Created by the
    // constructor for refresh-after-write, otherwise by the first manual refresh (see Refreshes).
    private ConcurrentHashMap<object, object>? _refreshes;

    // Eviction policy state (guarded by _evictionLock).
    private readonly object _evictionLock = new();
    private readonly FrequencySketch _sketch = new();
    private readonly BoundedBuffer<Node<K, V>> _readBuffer = new();
    private readonly MpscGrowableArrayQueue<IWriteTask> _writeBuffer = new(WriteBufferMin, WriteBufferMax);
    private readonly AccessOrderDeque<Node<K, V>> _windowDeque = new();
    private readonly AccessOrderDeque<Node<K, V>> _probationDeque = new();
    private readonly AccessOrderDeque<Node<K, V>> _protectedDeque = new();
    private readonly WriteOrderDeque<Node<K, V>> _writeOrderDeque = new();

    private long _maximum;
    private long _weightedSize;
    private long _windowMaximum;
    private long _windowWeightedSize;
    private long _mainProtectedMaximum;
    private long _mainProtectedWeightedSize;

    // The adaptive window's hill climber; non-null iff the cache evicts (guarded by _evictionLock).
    private readonly WindowClimber? _climber;

    /// <summary>The adaptive window climber, or <c>null</c> when the cache does not evict (test hook).</summary>
    internal WindowClimber? Climber => _climber;

    private int _drainStatus = Idle;

    // A single reusable maintenance delegate, so scheduling a drain never allocates a fresh closure.
    // It is bound to a PerformCleanupTask that only weakly references this cache, so a pending
    // scheduler timer or queued work item does not keep a dropped cache alive.
    private readonly Action _drainBuffersTask;

    // Cached read-buffer consumer so draining never allocates a fresh Action<Node> per cycle.
    private readonly Action<Node<K, V>> _onAccess;

    internal BoundedLocalCache(in CacheConfiguration<K, V> config, ICacheLoader<K, V>? loader)
    {
        _drainBuffersTask = new PerformCleanupTask(this).Run;
        _onAccess = OnAccessHit;
        _data = new ConcurrentHashMap<K, Node<K, V>>(config.InitialCapacity);
        _statsCounter = config.StatsCounter;
        _removalListener = config.RemovalListener;
        _executor = config.Executor;
        _ticker = config.Ticker;
        _statsTicker = config.StatsTicker;
        _weigher = config.Weigher;
        _loader = loader;
        _load = (loader == null) ? null : loader.Load;
        _hasLoadAll = loader != null && LocalLoadingCache.HasLoadAll(loader);

        _evicts = config.Evicts;
        _isWeighted = config.IsWeighted;
        _isAsync = config.IsAsync;
        _isAsyncValueReady = _isAsync
            ? config.IsAsyncValueReady ?? throw new ArgumentException("An async cache requires a readiness test")
            : null;
        _weighsEntries = config.Evicts && (config.IsWeighted || config.IsAsync);
        _expiresAfterAccess = config.ExpiresAfterAccess;
        _expiresAfterWrite = config.ExpiresAfterWrite;
        _refreshAfterWrite = config.RefreshesAfterWrite;
        _expiresVariable = config.ExpiresVariable;
        _tracksAccess = _evicts || _expiresAfterAccess || _expiresVariable;
        _expiry = config.Expiry;
        _timerWheel = _expiresVariable ? new TimerWheel<K, V>() : null;
        IScheduler? scheduler = config.Scheduler;
        _pacer = scheduler != null ? new Pacer(scheduler) : null;
        _expiresAfterAccessNanos = config.ExpiresAfterAccessNanos;
        _expiresAfterWriteNanos = config.ExpiresAfterWriteNanos;
        _refreshAfterWriteNanos = config.RefreshAfterWriteNanos;
        if (_refreshAfterWrite)
        {
            _refreshes = new ConcurrentHashMap<object, object>();
        }

        // Select the smallest node variant that carries the fields this configuration needs.
        NodeFeature features = _weighsEntries ? NodeFeature.MaximumWeight
            : _evicts ? NodeFeature.MaximumSize : NodeFeature.None;
        if (_expiresAfterAccess) features |= NodeFeature.ExpireAccess;
        if (_expiresAfterWrite) features |= NodeFeature.ExpireWrite;
        if (_refreshAfterWrite) features |= NodeFeature.RefreshWrite;
        if (_expiresVariable) features |= NodeFeature.ExpireVariable;
        _nodeFeatures = features;

        SetMaximum(config.Maximum);
        if (_evicts)
        {
            // The climber does not exist during the initial sizing, so it is created afterwards and
            // replays the resize for the configured maximum.
            _climber = new WindowClimber();
            _climber.Resized(_maximum);
        }
    }

    // ----- feature predicates -----

    private bool Evicts => _evicts;
    private bool ExpiresAfterAccess => _expiresAfterAccess;
    private bool ExpiresAfterWrite => _expiresAfterWrite;
    private bool ExpiresVariable => _expiresVariable;
    private bool RefreshAfterWrite => _refreshAfterWrite;
    private bool CollectKeys => false;
    private bool CollectValues => false;

    private bool Expires => _expiresAfterAccess || _expiresAfterWrite || _expiresVariable;

    // ----- ILocalCache collaborators -----

    public StatsCounter StatsCounter => _statsCounter;
    public IExecutor Executor => _executor;
    public Ticker Ticker => _ticker;
    public Ticker StatsTicker => _statsTicker;
    public bool IsRecordingStats => _statsCounter.IsEnabled;

    // ----- sizing -----

    private void SetMaximum(long maximum)
    {
        if (!_evicts)
        {
            return; // an expiration-only cache has no size bound
        }
        long max = Math.Min(maximum, MaximumCapacity);
        if (max == _maximum)
        {
            return;
        }

        long window = max - (long)(PercentMain * max);
        long mainProtected = (long)(PercentMainProtected * (max - window));

        _maximum = max;
        _windowMaximum = window;
        _mainProtectedMaximum = mainProtected;

        // null during the constructor's initial sizing; the constructor replays this once created
        _climber?.Resized(_maximum);

        if (!_isWeighted && _weightedSize >= (max >>> 1))
        {
            _sketch.EnsureCapacity(max);
        }
    }

    // ----- read path -----

    public V? GetIfPresent(K key, bool recordStats)
    {
        ThrowIfKeyNull(key);
        Node<K, V>? node = _data.GetOrDefault(key);
        if (node == null)
        {
            if (recordStats) _statsCounter.RecordMisses(1);
            if (Volatile.Read(ref _drainStatus) == Required)
            {
                ScheduleDrainBuffers();
            }
            return null;
        }
        // Timestamps are sampled before the value so a concurrent rewrite (which stores the value
        // before publishing its timestamps) can never pair an old value with a fresh timestamp.
        long now = _ticker.Read();
        bool expired = HasExpired(node, now);
        V? value = node.Value;
        if (value == null || (expired && !IsComputingAsync(value)))
        {
            if (recordStats) _statsCounter.RecordMisses(1);
            ScheduleDrainBuffers(); // the dead/expired entry is reclaimed by maintenance
            return null;
        }
        if (recordStats) _statsCounter.RecordHits(1);
        if (!IsComputingAsync(value))
        {
            // An in-flight load keeps its async sentinel until it completes.
            SetAccessTime(node, now);
            TryExpireAfterRead(node, key, value, now);
        }
        V? refreshed = AfterRead(node, now);
        return refreshed ?? value;
    }

    /// <summary>
    /// Asynchronously reloads the entry if it is past its refresh-after-write threshold and no
    /// refresh is already in flight. The stale value keeps being served until the reload completes.
    /// The write-time low bit is used as an in-progress flag. Returns the value the refresh installed
    /// if it completed before this call returned (as Caffeine's <c>refreshIfNeeded</c> returns
    /// <c>Async.getIfReady</c> of the refresh), else null.
    /// </summary>
    private V? RefreshIfNeeded(Node<K, V> node, long now)
    {
        // The eligibility check is split into a separate, non-inlined method so its closure is only
        // allocated when a refresh is actually configured, keeping the read-hit path allocation-free.
        if (!_refreshAfterWrite)
        {
            return null;
        }
        // Async caches need the async-reload delegate installed; without it (e.g. a manual async
        // cache with no loader) there is nothing to refresh with.
        if (_isAsync && _asyncReload == null)
        {
            return null;
        }
        return RefreshTryStart(node, now);
    }

    /// <summary>
    /// Attempts to start a background refresh for an overdue entry. Returns the value now mapped if the
    /// refresh completed inline (null if it is still in flight, failed, or was not started).
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private V? RefreshTryStart(Node<K, V> node, long now)
    {
        long writeTime = node.WriteTime;
        long refreshWriteTime = writeTime | 1L;
        K? key = node.Key;
        V? oldValue = node.Value;

        // Eligible only if overdue, still alive, not already refreshing (low bit clear / not registered),
        // and we win the CAS that sets the in-progress flag.
        if ((now - writeTime) <= _refreshAfterWriteNanos
            || key == null || oldValue == null
            || (writeTime & 1L) != 0L
            || !node.IsAlive)
        {
            return null;
        }
        object keyRef = node.KeyReference;
        ConcurrentHashMap<object, object> refreshes = _refreshes!;
        if (refreshes.ContainsKey(keyRef))
        {
            return null;
        }
        if (!node.CasWriteTime(writeTime, refreshWriteTime))
        {
            return null;
        }

        // Register before reloading so concurrent readers debounce, a manual refresh of the key joins
        // this one, and a write while the reload is in flight discards it.
        var token = new RefreshRegistration<V>();
        try
        {
            object? registered = refreshes.ComputeIfAbsent(keyRef, _ =>
                (node.IsAlive && node.WriteTime == refreshWriteTime) ? token : null);
            if (!ReferenceEquals(registered, token))
            {
                return null; // another refresh owns the registration
            }
        }
        finally
        {
            node.CasWriteTime(refreshWriteTime, writeTime); // clear the in-progress flag
        }

        return _isAsync
            ? RefreshAsync(key, oldValue, keyRef, token, writeTime)
            : RefreshSync(key, oldValue, keyRef, token, writeTime);
    }

    /// <summary>
    /// Async refresh: the delegate starts a reload while the current completed future stays mapped, so
    /// readers keep being served the current value and never wait on the reload. When the reload
    /// completes it is committed like a synchronous reload (see <see cref="CommitRefresh"/>). A reload
    /// that fails to start, faults or is canceled leaves the entry untouched, including its write time.
    /// The registration stays in place until the reload settles, so later reads do not start another.
    /// A reload that is already complete is committed inline and the value now mapped is returned.
    /// </summary>
    private V? RefreshAsync(K key, V oldValue, object keyRef, RefreshRegistration<V> token, long writeTime)
    {
        long start = _statsTicker.Read();
        Task<V?>? reload;
        try
        {
            reload = _asyncReload!(key, oldValue);
        }
        catch (Exception e)
        {
            ReleaseRefresh(keyRef, token); // the reload failed to start
            FailRefresh(token, e);
            return null;
        }
        if (reload == null)
        {
            ReleaseRefresh(keyRef, token); // not eligible (e.g. current future not ready)
            token.TrySetResult(null);
            return null;
        }
        token.Publish();

        if (reload.IsCompleted)
        {
            return CompleteAsyncRefresh(reload, key, oldValue, keyRef, token, writeTime, start);
        }
        reload.ContinueWith(t => CompleteAsyncRefresh(t, key, oldValue, keyRef, token, writeTime, start),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return null;
    }

    /// <summary>
    /// Commits a settled async reload and releases its registration. Returns the value now mapped, or
    /// null if the reload failed or the entry is gone.
    /// </summary>
    private V? CompleteAsyncRefresh(
        Task<V?> reload, K key, V oldValue, object keyRef, RefreshRegistration<V> token, long writeTime, long start)
    {
        try
        {
            long loadTime = _statsTicker.Read() - start;
            if (reload.IsCompletedSuccessfully)
            {
                return CommitRefresh(key, oldValue, keyRef, token, writeTime, reload.Result, loadTime);
            }
            _ = reload.Exception; // observe the failure; a canceled reload has none
            _statsCounter.RecordLoadFailure(loadTime);
            return null;
        }
        catch
        {
            // A best-effort refresh must not fault its continuation (no logger is available).
            return null;
        }
        finally
        {
            ReleaseRefresh(keyRef, token);
            if (reload.IsCompletedSuccessfully)
            {
                token.TrySetResult(reload.Result);
            }
            else
            {
                FailRefresh(token, reload.Exception?.InnerException ?? new TaskCanceledException(reload));
            }
        }
    }

    /// <summary>
    /// Synchronous refresh: submits the reload to the executor. A rejected submission leaves nothing
    /// in flight, so it releases this refresh's registration and lets the reader proceed. Returns the
    /// value now mapped if the reload completed before the submission returned (e.g. an inline
    /// executor), else null.
    /// </summary>
    private V? RefreshSync(K key, V oldValue, object keyRef, RefreshRegistration<V> token, long writeTime)
    {
        var task = new RefreshSyncTask(this, key, oldValue, keyRef, token, writeTime);
        try
        {
            _executor.Execute(task.Run);
        }
        catch (Exception e)
        {
            if (task.TryReject())
            {
                ReleaseRefresh(keyRef, token);
                FailRefresh(token, e);
            }
            return null;
        }
        token.Publish();
        return task.ResultIfCompleted();
    }

    /// <summary>
    /// Loads a resolved value and commits it (see <see cref="CommitRefresh"/>). Nothing escapes the
    /// work item, and the registration is always released (by identity, so a successor's registration
    /// is never taken) and then settled with the loaded value or the load's failure, which is what a
    /// manual refresh that joined this one observes. The value the commit left mapped is published for
    /// the submitting reader.
    /// </summary>
    private sealed class RefreshSyncTask(
        BoundedLocalCache<K, V> cache, K key, V oldValue, object keyRef, RefreshRegistration<V> token, long writeTime)
    {
        private V? _result;
        private volatile bool _completed;
        private int _state; // 0 = idle, 1 = started, 2 = rejected by the executor

        /// <summary>The value the refresh left mapped, or null if it has not completed or installed nothing.</summary>
        public V? ResultIfCompleted() => _completed ? _result : null;

        /// <summary>Returns whether the executor refused this work before running it.</summary>
        public bool TryReject() => Interlocked.CompareExchange(ref _state, 2, 0) == 0;

        public void Run()
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
            {
                return;
            }
            Exception? failure = null;
            V? newValue = null;
            try
            {
                long start = cache._statsTicker.Read();
                try
                {
                    newValue = cache._loader!.Load(key);
                }
                catch (Exception e)
                {
                    failure = e;
                    cache._statsCounter.RecordLoadFailure(cache._statsTicker.Read() - start);
                    return;
                }
                _result = cache.CommitRefresh(key, oldValue, keyRef, token, writeTime, newValue,
                    cache._statsTicker.Read() - start);
                _completed = true;
            }
            catch (Exception e)
            {
                // A best-effort refresh must not fail the executor's thread (no logger is available).
                failure ??= e;
            }
            finally
            {
                cache.ReleaseRefresh(keyRef, token);
                if (failure == null)
                {
                    token.TrySetResult(newValue);
                }
                else
                {
                    FailRefresh(token, failure);
                }
            }
        }
    }

    /// <summary>
    /// Faults an automatic refresh's registration. Its failure is marked observed: unless a manual
    /// refresh joined it, nothing awaits the task, and the reload's failure is already recorded.
    /// </summary>
    private static void FailRefresh(RefreshRegistration<V> token, Exception error)
    {
        if (token.TrySetException(error))
        {
            _ = token.Task.Exception;
        }
    }

    /// <summary>
    /// Commits a reloaded value if the entry was not modified while the reload was in flight. The
    /// ownership/ABA check and every mutation happen under the entry's lock (which optimized puts use),
    /// and the expiry and weight are computed before the entry is mutated. A committed value restarts
    /// the entry's timers and reports the old value as replaced (unless it is the same instance); a
    /// null reload removes the entry; a discarded reload is reported. The caller releases the
    /// registration. Returns the value left mapped: the reloaded value, the value of a concurrent write
    /// that superseded the reload, or null if the entry is gone or a callback threw.
    /// </summary>
    private V? CommitRefresh(
        K key, V oldValue, object keyRef, RefreshRegistration<V> token, long writeTime, V? newValue, long loadTime)
    {
        Node<K, V>? updated = null;
        Node<K, V>? removed = null;
        Node<K, V>? expired = null;
        V? expiredValue = default;
        int expiredWeight = 0;
        int weightDifference = 0;
        RemovalCause? discardCause = null;
        V? mapped = null;
        try
        {
            _data.Compute(key, (_, current) =>
            {
                if (current == null)
                {
                    if (newValue != null)
                    {
                        discardCause = RemovalCause.Explicit; // the entry is gone; drop the reload
                    }
                    return null;
                }
                lock (current)
                {
                    long now = _ticker.Read();
                    V? currentValue = current.Value;
                    if (current.IsAlive && (currentValue != null)
                        && HasExpired(current, now) && !IsComputingAsync(currentValue))
                    {
                        // The entry expired while the reload was in flight: evict it as expired and
                        // drop the reload, as for an entry that is gone.
                        expired = current;
                        expiredValue = currentValue;
                        expiredWeight = current.Weight;
                        current.Retire();
                        if (newValue != null)
                        {
                            discardCause = RemovalCause.Explicit;
                        }
                        return null;
                    }
                    if (!IsUnmodifiedSinceRefresh(current, oldValue, keyRef, token, writeTime))
                    {
                        // Superseded by a concurrent write: discard the reload, preserving the entry.
                        if (newValue != null && !HoldsSameValue(currentValue, newValue))
                        {
                            discardCause = RemovalCause.Replaced;
                        }
                        mapped = currentValue;
                        return current;
                    }
                    if (newValue == null)
                    {
                        removed = current; // a null reload removes the entry
                        current.Retire();
                        return null;
                    }
                    // Evaluate the user callbacks before mutating so a throw leaves the node untouched.
                    long varTime = ExpireAfterUpdate(current, key, newValue, now);
                    int newWeight = WeighEntry(key, newValue);
                    weightDifference = newWeight - current.Weight;
                    current.Value = newValue;
                    current.Weight = newWeight;
                    if (_expiresAfterAccess) current.AccessTime = now;
                    if (_expiresAfterWrite || _refreshAfterWrite) current.WriteTime = now;
                    SetVariableTime(current, varTime);
                    updated = current;
                    return current;
                }
            });
        }
        catch
        {
            // A user callback (expiry, weigher, key equality) threw before the entry was mutated.
            _statsCounter.RecordLoadFailure(loadTime);
            return null;
        }

        if (updated != null)
        {
            mapped = newValue;
            // Propagate the weight change and wheel reschedule through the policy. A reload is not a
            // use of the entry, so neither the admission sketch nor the climber observes it.
            AfterWrite(new UpdateTask(this, updated, weightDifference, Access.Quiet));
            if (!ReferenceEquals(newValue, oldValue))
            {
                NotifyRemoval(key, oldValue, RemovalCause.Replaced);
            }
        }
        else if (removed != null)
        {
            AfterWrite(new RemovalTask(this, removed));
            NotifyRemoval(key, oldValue, RemovalCause.Explicit);
        }
        else if (expired != null)
        {
            AfterWrite(new RemovalTask(this, expired));
            _statsCounter.RecordEviction(expiredWeight, RemovalCause.Expired);
            NotifyRemoval(key, expiredValue, RemovalCause.Expired);
        }
        if (discardCause != null)
        {
            NotifyRemoval(key, newValue, discardCause.Value);
        }

        if (newValue == null)
        {
            _statsCounter.RecordLoadFailure(loadTime);
        }
        else
        {
            _statsCounter.RecordLoadSuccess(loadTime);
        }
        return mapped;
    }

    /// <summary>
    /// Releases a refresh's own registration (by identity, so a successor's is never taken). Hashing
    /// the key can throw; that must not escape a work item (on the thread pool it would terminate the
    /// process) nor fail a reader, so the failure is swallowed and the registration is left behind.
    /// </summary>
    private void ReleaseRefresh(object keyRef, object token)
    {
        try
        {
            Volatile.Read(ref _refreshes)?.Remove(keyRef, token);
        }
        catch
        {
            // No logger is available.
        }
    }

    /// <summary>
    /// Returns whether a refresh still owns its registration and the entry is unchanged since the
    /// reload started (same value instance and write time, ignoring the in-progress flag). Must be
    /// called under the entry's lock.
    /// </summary>
    private bool IsUnmodifiedSinceRefresh(Node<K, V> current, V oldValue, object keyRef, object token, long writeTime)
        => current.IsAlive
            && ReferenceEquals(Volatile.Read(ref _refreshes)?.GetOrDefault(keyRef), token)
            && ReferenceEquals(current.Value, oldValue)
            && (current.WriteTime & ~1L) == writeTime;

    /// <summary>
    /// Returns whether a reloaded value is the instance the entry already holds: the same stored value,
    /// or for an async cache a future that holds the same ready value.
    /// </summary>
    private bool HoldsSameValue(V? currentValue, V newValue)
        => ReferenceEquals(currentValue, newValue)
            || ((currentValue != null) && (_holdsSameValue != null) && _holdsSameValue(currentValue, newValue));

    public V? GetIfPresentQuietly(K key)
    {
        ThrowIfKeyNull(key);
        Node<K, V>? node = _data.GetOrDefault(key);
        if (node == null)
        {
            return null;
        }
        bool expired = HasExpired(node, _ticker.Read());
        V? value = node.Value;
        return (value == null || (expired && !IsComputingAsync(value))) ? null : value;
    }

    public IReadOnlyDictionary<K, V> GetAllPresent(IEnumerable<K> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        // Seed with the unique requested keys (de-duplicated), then
        // resolve each: drop absent/expired keys, and record live values with the read-path bookkeeping.
        var result = new Dictionary<K, V?>();
        foreach (K key in keys)
        {
            result[key] = null;
        }
        int uniqueKeys = result.Count;

        bool drain = false;
        long now = _ticker.Read();
        var toRemove = new List<K>();
        foreach (K key in result.Keys)
        {
            Node<K, V>? node = _data.GetOrDefault(key);
            if (node == null)
            {
                toRemove.Add(key);
                continue;
            }
            bool expired = HasExpired(node, now);
            V? value = node.Value;
            if (value == null || (expired && !IsComputingAsync(value)))
            {
                // Dead or logically expired: treat as a miss (do not leak the stale value), and
                // request a drain so the entry is reclaimed in the next maintenance cycle.
                drain = true;
                toRemove.Add(key);
                continue;
            }
            if (!IsComputingAsync(value))
            {
                SetAccessTime(node, now);
                TryExpireAfterRead(node, key, value, now);
            }
            result[key] = AfterRead(node, now) ?? value;
        }
        foreach (K key in toRemove)
        {
            result.Remove(key);
        }
        if (drain)
        {
            ScheduleDrainBuffers();
        }
        _statsCounter.RecordHits(result.Count);
        _statsCounter.RecordMisses(uniqueKeys - result.Count);

        var final = new Dictionary<K, V>(result.Count);
        foreach (KeyValuePair<K, V?> kv in result)
        {
            final[kv.Key] = kv.Value!;
        }
        return final;
    }

    /// <summary>
    /// Records a read into the (lossy) read buffer, schedules a maintenance drain per the drain-status
    /// state machine, and triggers an async refresh if the entry is overdue. A dropped read (buffer
    /// FULL) makes the drain non-delayable. Performs the
    /// refresh check on every read path (not just <see cref="GetIfPresent"/>), and returns the
    /// refreshed value if that refresh completed inline (see <see cref="RefreshIfNeeded"/>); a read
    /// returns it in place of the value it read, as in Caffeine's <c>afterRead</c>.
    /// </summary>
    private V? AfterRead(Node<K, V> node, long now)
    {
        bool delayable = !_tracksAccess || _readBuffer.Offer(node) != BufferResult.Full;
        if (ShouldDrainBuffers(delayable))
        {
            ScheduleDrainBuffers();
        }
        return RefreshIfNeeded(node, now);
    }

    /// <summary>
    /// Decides whether to schedule a drain given the current drain status. When IDLE, a drain is
    /// scheduled only if it is not delayable (i.e. the read buffer just overflowed); when REQUIRED it
    /// always schedules; while already processing it never does.
    /// </summary>
    private bool ShouldDrainBuffers(bool delayable)
    {
        return Volatile.Read(ref _drainStatus) switch
        {
            Idle => !delayable,
            Required => true,
            _ => false, // ProcessingToIdle / ProcessingToRequired: a drain is already running
        };
    }

    // ----- write path -----

    private void AfterWrite(IWriteTask task)
    {
        if (_writeBuffer.Offer(task))
        {
            ScheduleAfterWrite();
            return;
        }

        // The buffer is full, so the writer performs the maintenance itself rather than dropping the
        // task. This keeps writers making progress when the scheduled drain is stalled — the executor's
        // threads are all busy (perhaps writing into this cache), the write rate outpaces the drain, or
        // the maintenance task was silently discarded.
        lock (_evictionLock)
        {
            try { Maintenance(task); }
            catch { /* maintenance must not surface to the writer */ }
        }
        RescheduleDrainIfIncomplete();
    }

    /// <summary>
    /// If a concurrent writer left the drain status at <see cref="Required"/> (e.g. it enqueued a
    /// task while an inline maintenance cycle was finishing), schedule a drain so that task is not
    /// stranded in the buffer until the next unrelated read/write.
    /// </summary>
    private void RescheduleDrainIfIncomplete()
    {
        if (Volatile.Read(ref _drainStatus) != Required)
        {
            return;
        }

        // An immediate scheduling cannot be performed on a custom executor because it may use a
        // caller-runs policy (e.g. DirectExecutor). This could cause the caller's penalty to exceed the
        // amortized threshold, e.g. repeated concurrent writes could result in a retry loop.
        if (ReferenceEquals(_executor, ThreadPoolExecutor.Instance))
        {
            ScheduleDrainBuffers();
            return;
        }

        // If a scheduler was configured then the maintenance can be deferred onto the custom executor
        // and run in the near future via the pacer; otherwise it will be handled by other cache activity.
        if (_pacer != null && !_pacer.IsScheduled && Monitor.TryEnter(_evictionLock))
        {
            try
            {
                if (Volatile.Read(ref _drainStatus) == Required && !_pacer.IsScheduled)
                {
                    _pacer.Schedule(_executor, _drainBuffersTask, _ticker.Read(), Pacer.Tolerance);
                }
            }
            finally
            {
                Monitor.Exit(_evictionLock);
            }
        }
    }

    private void ScheduleAfterWrite()
    {
        while (true)
        {
            int status = Volatile.Read(ref _drainStatus);
            switch (status)
            {
                case Idle:
                    if (Interlocked.CompareExchange(ref _drainStatus, Required, Idle) == Idle)
                    {
                        ScheduleDrainBuffers();
                    }
                    return;
                case Required:
                    ScheduleDrainBuffers();
                    return;
                case ProcessingToIdle:
                    if (Interlocked.CompareExchange(ref _drainStatus, ProcessingToRequired, ProcessingToIdle) == ProcessingToIdle)
                    {
                        return;
                    }
                    continue; // lost race, re-read
                default: // ProcessingToRequired
                    return;
            }
        }
    }

    private void ScheduleDrainBuffers()
    {
        if (Volatile.Read(ref _drainStatus) >= ProcessingToIdle)
        {
            return;
        }
        if (Monitor.TryEnter(_evictionLock))
        {
            try
            {
                int status = Volatile.Read(ref _drainStatus);
                if (status >= ProcessingToIdle)
                {
                    return;
                }
                Volatile.Write(ref _drainStatus, ProcessingToIdle);
                try
                {
                    _executor.Execute(_drainBuffersTask);
                }
                catch
                {
                    // The executor rejected the task (saturated/shutdown). Run maintenance inline so
                    // the drain status is reset by Maintenance's finally block; otherwise the state
                    // machine would stay stuck at ProcessingToIdle forever and never schedule again.
                    try { Maintenance(null); }
                    catch { /* maintenance must not surface to the caller */ }
                }
            }
            finally
            {
                Monitor.Exit(_evictionLock);
            }
        }
    }

    // ----- maintenance pump -----

    /// <summary>The single-threaded maintenance cycle. Caller holds <see cref="_evictionLock"/>.</summary>
    private void Maintenance(IWriteTask? task)
    {
        Volatile.Write(ref _drainStatus, ProcessingToIdle);
        try
        {
            try
            {
                DrainReadBuffer();
                DrainWriteBuffer();
            }
            finally
            {
                task?.Run();
            }

            long now = _ticker.Read();
            ExpireEntries(now);     // access / write / variable expiration
            EvictEntries(now);      // size / weight eviction
            Climb();                // adaptive window climbing
        }
        finally
        {
            if (Volatile.Read(ref _drainStatus) != ProcessingToIdle
                || Interlocked.CompareExchange(ref _drainStatus, Idle, ProcessingToIdle) != ProcessingToIdle)
            {
                Volatile.Write(ref _drainStatus, Required);
            }
        }
    }

    private void DrainReadBuffer()
    {
        if (_tracksAccess)
        {
            _readBuffer.DrainTo(_onAccess);
        }
    }

    private void DrainWriteBuffer()
    {
        for (int i = 0; i <= WriteBufferMax; i++)
        {
            IWriteTask? task = _writeBuffer.Poll();
            if (task == null)
            {
                return;
            }
            task.Run();
        }
        Volatile.Write(ref _drainStatus, ProcessingToRequired);
    }

    private void ExpireEntries(long now)
    {
        ExpireAfterAccessEntries(now);
        ExpireAfterWriteEntries(now);
        ExpireVariableEntries(now);

        if (_pacer != null)
        {
            long delay = GetExpirationDelay(now);
            if (delay == long.MaxValue)
            {
                _pacer.Cancel();
            }
            else
            {
                _pacer.Schedule(_executor, _drainBuffersTask, now, delay);
            }
        }
    }

    /// <summary>
    /// Performs the maintenance work, blocking until the eviction lock is acquired, then schedules
    /// another cycle if work remains (a concurrent write during the cycle, or a per-cycle budget hit).
    /// </summary>
    private void PerformCleanUp()
    {
        lock (_evictionLock) { Maintenance(null); }
        RescheduleDrainIfIncomplete();
    }

    /// <summary>
    /// The maintenance task submitted to the executor and the pacer. It holds the cache only weakly
    /// and never lets a maintenance failure escape onto the executor's thread (on the thread pool an
    /// unhandled exception would terminate the process); <see cref="Maintenance"/> resets the drain
    /// status in its finally block, so a failed cycle does not wedge the state machine.
    /// </summary>
    private sealed class PerformCleanupTask
    {
        private readonly WeakReference<BoundedLocalCache<K, V>> _reference;

        public PerformCleanupTask(BoundedLocalCache<K, V> cache)
            => _reference = new WeakReference<BoundedLocalCache<K, V>>(cache);

        public void Run()
        {
            try
            {
                if (_reference.TryGetTarget(out BoundedLocalCache<K, V>? cache))
                {
                    cache.PerformCleanUp();
                }
            }
            catch
            {
                // Maintenance must not surface to the executor (no logger is available).
            }
        }
    }

    /// <summary>
    /// Returns the delay until the next entry expires across all expiration policies, or
    /// <see cref="long.MaxValue"/> if nothing is scheduled to expire.
    /// </summary>
    private long GetExpirationDelay(long now)
    {
        long delay = long.MaxValue;
        if (_expiresAfterAccess)
        {
            Node<K, V>? node = _windowDeque.PeekFirst;
            if (node != null)
            {
                long age = Math.Max(0, now - node.AccessTime);
                delay = Math.Min(delay, _expiresAfterAccessNanos - age);
            }
            if (_evicts)
            {
                node = _probationDeque.PeekFirst;
                if (node != null)
                {
                    long age = Math.Max(0, now - node.AccessTime);
                    delay = Math.Min(delay, _expiresAfterAccessNanos - age);
                }
                node = _protectedDeque.PeekFirst;
                if (node != null)
                {
                    long age = Math.Max(0, now - node.AccessTime);
                    delay = Math.Min(delay, _expiresAfterAccessNanos - age);
                }
            }
        }
        if (_expiresAfterWrite)
        {
            Node<K, V>? node = _writeOrderDeque.PeekFirst;
            if (node != null)
            {
                long age = Math.Max(0, now - node.WriteTime);
                delay = Math.Min(delay, _expiresAfterWriteNanos - age);
            }
        }
        if (_expiresVariable)
        {
            delay = Math.Min(delay, _timerWheel!.GetExpirationDelay(now));
        }
        return delay;
    }

    /// <summary>
    /// Advances the timer wheel, expiring entries whose variable duration has elapsed. Capped per
    /// cycle; a full budget re-arms the drain so the backlog is processed across cycles.
    /// </summary>
    private void ExpireVariableEntries(long now)
    {
        if (_expiresVariable && _timerWheel!.Advance(this, now, ExpirationThreshold) == 0)
        {
            Volatile.Write(ref _drainStatus, ProcessingToRequired);
        }
    }

    private void ExpireAfterAccessEntries(long now)
    {
        if (!_expiresAfterAccess)
        {
            return;
        }
        int remaining = ExpirationThreshold;
        remaining = ExpireAfterAccessEntries(_windowDeque, Node<K, V>.Window, now, remaining);
        if (_evicts)
        {
            remaining = ExpireAfterAccessEntries(_probationDeque, Node<K, V>.Probation, now, remaining);
            remaining = ExpireAfterAccessEntries(_protectedDeque, Node<K, V>.Protected, now, remaining);
        }
        if (remaining == 0)
        {
            Volatile.Write(ref _drainStatus, ProcessingToRequired); // re-arm to drain the backlog
        }
    }

    private int ExpireAfterAccessEntries(AccessOrderDeque<Node<K, V>> deque, int queueType, long now, int remaining)
    {
        Node<K, V>? head = deque.PeekFirst;
        if (head == null)
        {
            return remaining;
        }
        long duration = _expiresAfterAccessNanos;
        Node<K, V> last = deque.PeekLast!;
        for (Node<K, V>? node = head; node != null && remaining > 0;)
        {
            Node<K, V>? next = ReferenceEquals(node, last) ? null : node.GetNextInAccessOrder();
            if ((now - node.AccessTime) < duration)
            {
                // Only an in-flight head moves aside. These deques are also the eviction order, and
                // transfers into a region's tail and the access-time tolerance keep them out of time
                // order, so moving a live head that is fresher than the tail would reorder the LRU
                // with nothing expired. A head whose reorder was lost delays reaping the entries
                // behind it until it is read again or expires.
                if (IsComputingAsync(node))
                {
                    deque.MoveToBack(node);
                    node = next;
                    continue;
                }
                return remaining;
            }
            EvictEntry(node, RemovalCause.Expired, now);
            remaining--;

            // Inline callbacks can unlink successors or transfer the captured tail to another queue.
            node = ReferenceEquals(node, last) ? null : deque.PeekFirst;
            bool bounded = last.QueueType == queueType && deque.Contains(last);
            if (node != null && !bounded)
            {
                return 0;
            }
        }
        return remaining;
    }

    private void ExpireAfterWriteEntries(long now)
    {
        if (!_expiresAfterWrite)
        {
            return;
        }
        Node<K, V>? head = _writeOrderDeque.PeekFirst;
        if (head == null)
        {
            return;
        }
        long duration = _expiresAfterWriteNanos;
        int remaining = ExpirationThreshold;
        Node<K, V> last = _writeOrderDeque.PeekLast!;
        for (Node<K, V>? node = head; node != null && remaining > 0;)
        {
            Node<K, V>? next = ReferenceEquals(node, last) ? null : node.GetNextInWriteOrder();
            if ((now - node.WriteTime) < duration)
            {
                bool stalePosition = (last.WriteTime - node.WriteTime) < 0;
                if (stalePosition || IsComputingAsync(node))
                {
                    _writeOrderDeque.MoveToBack(node);
                    node = next;
                    continue;
                }
                return;
            }
            EvictEntry(node, RemovalCause.Expired, now);
            remaining--;

            // Resume from live links and stop if reentrant maintenance removed the scan's bound.
            node = ReferenceEquals(node, last) ? null : _writeOrderDeque.PeekFirst;
            if (node != null && !_writeOrderDeque.Contains(last))
            {
                remaining = 0;
                break;
            }
        }
        if (remaining == 0)
        {
            Volatile.Write(ref _drainStatus, ProcessingToRequired);
        }
    }

    /// <summary>
    /// Adapts the eviction policy toward the optimal recency/frequency configuration by resizing the
    /// admission window (the hill-climbing step of the maintenance cycle).
    /// </summary>
    private void Climb()
    {
        if (!_evicts)
        {
            return;
        }

        WindowClimber climber = _climber!;
        if (_sketch.IsNotInitialized)
        {
            climber.ResetSample();
        }
        else if (_weightedSize >= (_maximum >>> 1))
        {
            climber.DetermineAdjustment(_maximum, _windowMaximum,
                _mainProtectedMaximum, _sketch.sampleSize);
        }
        else
        {
            // A cache below half its maximum is not evicting, so its hit rate does not describe the
            // window/main split; discard full samples, keeping the hit rate from before the gap.
            climber.DiscardSample(_maximum, _sketch.sampleSize);
        }

        DemoteFromMainProtected();
        long amount = climber.Adjustment();
        if (amount == 0)
        {
            return;
        }
        else if (amount > 0)
        {
            IncreaseWindow();
        }
        else
        {
            DecreaseWindow();
        }
    }

    /// <summary>
    /// Increases the admission window by shrinking the main space's protected region, transferring
    /// nodes from probation/protected into the window (up to the per-cycle transfer cap), and carries
    /// any unfulfilled remainder over to the next cycle via <see cref="WindowClimber.CarryOver"/>.
    /// </summary>
    private void IncreaseWindow()
    {
        if (_mainProtectedMaximum == 0)
        {
            return;
        }

        long quota = Math.Min(_climber!.Adjustment(), _mainProtectedMaximum);
        _mainProtectedMaximum -= quota;
        _windowMaximum += quota;
        DemoteFromMainProtected();

        for (int i = 0; i < QueueTransferThreshold; i++)
        {
            Node<K, V>? candidate = _probationDeque.PeekFirst;
            bool probation = true;
            if (candidate == null || quota < candidate.PolicyWeight)
            {
                candidate = _protectedDeque.PeekFirst;
                probation = false;
            }
            if (candidate == null)
            {
                break;
            }

            long weight = candidate.PolicyWeight;
            if (quota < weight)
            {
                break;
            }

            quota -= weight;
            if (probation)
            {
                _probationDeque.Remove(candidate);
            }
            else
            {
                _mainProtectedWeightedSize -= weight;
                _protectedDeque.Remove(candidate);
            }
            _windowWeightedSize += weight;
            _windowDeque.OfferLast(candidate);
            candidate.MakeWindow();
        }

        _mainProtectedMaximum += quota;
        _windowMaximum -= quota;
        _climber.CarryOver(quota);
    }

    /// <summary>Decreases the admission window and grows the main space's protected region.</summary>
    private void DecreaseWindow()
    {
        if (_windowMaximum <= 1)
        {
            return;
        }

        long quota = Math.Min(-_climber!.Adjustment(), Math.Max(0, _windowMaximum - 1));
        _mainProtectedMaximum += quota;
        _windowMaximum -= quota;

        // Zero-weight entries (in-flight async loads) stay in the window, as when evicting from it. In
        // probation, a completing load would be promoted to protected at full weight without facing
        // admission.
        int remaining = QueueTransferThreshold;
        Node<K, V>? candidate = _windowDeque.PeekFirst;
        while (candidate != null && quota > 0 && remaining > 0)
        {
            Node<K, V>? next = candidate.GetNextInAccessOrder();
            long weight = candidate.PolicyWeight;
            if (weight != 0)
            {
                if (quota < weight)
                {
                    break;
                }

                quota -= weight;
                _windowWeightedSize -= weight;
                _windowDeque.Remove(candidate);
                _probationDeque.OfferLast(candidate);
                candidate.MakeMainProbation();
                remaining--;
            }
            candidate = next;
        }

        _mainProtectedMaximum -= quota;
        _windowMaximum += quota;
        _climber.CarryOver(-quota);
    }

    /// <summary>
    /// Transfers nodes from the protected to the probation region while it exceeds its maximum. The
    /// transfer is bounded per maintenance cycle; a remaining backlog re-arms the drain so it is
    /// processed across cycles rather than left until the next access.
    /// </summary>
    private void DemoteFromMainProtected()
    {
        long mainProtectedMaximum = _mainProtectedMaximum;
        int remaining = QueueTransferThreshold;
        while (_mainProtectedWeightedSize > mainProtectedMaximum)
        {
            Node<K, V>? demoted = _protectedDeque.PeekFirst;
            if (demoted == null)
            {
                break;
            }
            if (remaining == 0)
            {
                Volatile.Write(ref _drainStatus, ProcessingToRequired);
                break;
            }
            _mainProtectedWeightedSize -= demoted.PolicyWeight;
            _protectedDeque.Remove(demoted);
            _probationDeque.OfferLast(demoted);
            demoted.MakeMainProbation();
            remaining--;
        }
    }

    /// <summary>
    /// Returns whether the node's timestamps say it has expired by access, write, or variable time.
    /// This reads timestamps only; callers that must not expire an in-flight async future combine it
    /// with <see cref="IsComputingAsync(V)"/> on the value they captured <em>after</em> this check.
    /// </summary>
    private bool HasExpired(Node<K, V> node, long now)
    {
        return (_expiresAfterAccess && (now - node.AccessTime >= _expiresAfterAccessNanos))
            || (_expiresAfterWrite && (now - node.WriteTime >= _expiresAfterWriteNanos))
            || (_expiresVariable && (now - node.VariableTime >= 0));
    }

    /// <summary>Returns whether the node holds an async future that does not hold a value yet.</summary>
    private bool IsComputingAsync(Node<K, V> node)
        => IsComputingAsync(node.Value);

    /// <summary>
    /// Returns whether the value is an async future that does not hold a value: one still in flight, or
    /// one that failed or completed with null and is about to be removed (Caffeine's
    /// <c>!Async.isReady</c>).
    /// </summary>
    private bool IsComputingAsync(V? value)
        => _isAsync && (value != null) && !_isAsyncValueReady!(value);

    /// <summary>
    /// For an async cache, pushes a freshly-inserted in-flight future's expiry timestamps ~220 years
    /// out (the async sentinel) so it cannot expire while loading. The real timers are restored by
    /// <see cref="Replace(K, V, V, bool)"/> when the future completes. This keeps the design uniform for the future
    /// variable-expiration (timer-wheel) path, where the sentinel is the sole in-flight signal.
    /// </summary>
    private void StampAsyncExpiryIfComputing(Node<K, V> node, long now)
    {
        if (_isAsync && (_expiresAfterWrite || _refreshAfterWrite || _expiresAfterAccess)
            && IsComputingAsync(node))
        {
            long sentinel = now + AsyncExpiry;
            if (_expiresAfterWrite || _refreshAfterWrite) node.WriteTime = sentinel;
            if (_expiresAfterAccess) node.AccessTime = sentinel;
        }
    }

    /// <summary>Writes the async sentinel into every configured expiration timestamp of the node.</summary>
    private void StampAsyncExpiry(Node<K, V> node, long sentinel)
    {
        if (_expiresAfterWrite || _refreshAfterWrite) node.WriteTime = sentinel;
        if (_expiresAfterAccess) node.AccessTime = sentinel;
        if (_expiresVariable) node.VariableTime = sentinel;
    }

    /// <summary>Updates a node's access time on the read path, subject to the reorder tolerance.</summary>
    private void SetAccessTime(Node<K, V> node, long now)
    {
        if (!_expiresAfterAccess)
        {
            return;
        }
        long accessTime = node.AccessTime;
        // Skip updates within the tolerance window to avoid cache-line contention on hot entries.
        if (_expiresAfterAccessNanos <= ExpireTolerance || Math.Abs(now - accessTime) > ExpireTolerance)
        {
            node.AccessTime = now;
        }
    }

    /// <summary>Returns the variable expiration time for a newly created entry (0 if not configured).</summary>
    private long ExpireAfterCreate(K key, V value, long now)
    {
        if (_expiresVariable)
        {
            long duration = Math.Max(0L, _expiry!.ExpireAfterCreate(key, value, now));
            return _isAsync ? (now + duration) : (now + Math.Min(duration, MaximumExpiry));
        }
        return 0L;
    }

    /// <summary>Returns the variable expiration time for an updated entry (0 if not configured).</summary>
    private long ExpireAfterUpdate(Node<K, V> node, K key, V value, long now)
    {
        if (_expiresVariable)
        {
            long currentDuration = Math.Max(1, node.VariableTime - now);
            long duration = Math.Max(0L, _expiry!.ExpireAfterUpdate(key, value, now, currentDuration));
            return _isAsync ? (now + duration) : (now + Math.Min(duration, MaximumExpiry));
        }
        return 0L;
    }

    /// <summary>Returns the variable expiration time for a read entry (0 if not configured).</summary>
    private long ExpireAfterRead(Node<K, V> node, K key, V value, long now)
    {
        if (_expiresVariable)
        {
            long currentDuration = Math.Max(0L, node.VariableTime - now);
            long duration = Math.Max(0L, _expiry!.ExpireAfterRead(key, value, now, currentDuration));
            return _isAsync ? (now + duration) : (now + Math.Min(duration, MaximumExpiry));
        }
        return 0L;
    }

    /// <summary>
    /// Attempts to extend the entry's variable expiration on the read path via a lock-free CAS, subject
    /// to the reorder tolerance and a value-identity guard (so a read duration is never rebound onto a
    /// replaced value).
    /// </summary>
    private void TryExpireAfterRead(Node<K, V> node, K key, V value, long now)
    {
        if (!_expiresVariable)
        {
            return;
        }
        long variableTime = node.VariableTime;
        long currentDuration = Math.Max(1, variableTime - now);
        if (_isAsync && currentDuration > MaximumExpiry)
        {
            // ExpireAfterCreate has not yet stamped the real duration after completion.
            return;
        }
        long duration = Math.Max(0L, _expiry!.ExpireAfterRead(key, value, now, currentDuration));
        long expirationTime = _isAsync ? (now + duration) : (now + Math.Min(duration, MaximumExpiry));
        if ((duration <= ExpireTolerance || Math.Abs(expirationTime - variableTime) > ExpireTolerance)
            && ReferenceEquals(node.Value, value))
        {
            node.CasVariableTime(variableTime, expirationTime);
        }
    }

    /// <summary>Stamps a node's variable-expiration time when variable expiry is configured.</summary>
    private void SetVariableTime(Node<K, V> node, long expirationTime)
    {
        if (_expiresVariable)
        {
            node.VariableTime = expirationTime;
        }
    }

    /// <summary>
    /// Returns whether a write would move the entry far enough in its write/refresh ordering to be
    /// worth reordering the policy deque (i.e. exceeds <see cref="ExpireTolerance"/>).
    /// </summary>
    private bool ExceedsWriteTimeTolerance(Node<K, V> node, long now)
    {
        long writeTime = node.WriteTime;
        return (_expiresAfterWrite
                && (_expiresAfterWriteNanos <= ExpireTolerance || Math.Abs(now - writeTime) > ExpireTolerance))
            || (_refreshAfterWrite
                && (_refreshAfterWriteNanos <= ExpireTolerance || Math.Abs(now - writeTime) > ExpireTolerance));
    }

    // ----- access policy -----

    private void OnAccessHit(Node<K, V> node) => OnAccess(node, Access.Hit);

    private void OnAccess(Node<K, V> node, Access access)
    {
        if (Evicts)
        {
            if (!node.IsAlive)
            {
                return;
            }
            if (access.RecordsUsage())
            {
                _sketch.Increment(node.KeyReference);
            }
            bool inWindow = node.InWindow;
            bool inProbation = !inWindow && node.InMainProbation;
            if (inWindow)
            {
                Reorder(_windowDeque, node);
            }
            else if (inProbation)
            {
                ReorderProbation(node);
            }
            else
            {
                Reorder(_protectedDeque, node);
            }
            if (access.RecordsHit() && (node.PolicyWeight != 0))
            {
                // A zero-weight entry (an in-flight async load) earns hits with no capacity, so it must
                // not steer the sizing; the sketch still observes the key.
                _climber!.RecordHit(inWindow, inProbation);
            }
        }
        else if (ExpiresAfterAccess)
        {
            Reorder(_windowDeque, node);
        }
        if (ExpiresVariable)
        {
            _timerWheel!.Reschedule(node);
        }
    }

    private void ReorderProbation(Node<K, V> node)
    {
        if (!_probationDeque.Contains(node))
        {
            return; // stale access for a no-longer-present entry
        }
        if (node.PolicyWeight > _mainProtectedMaximum)
        {
            Reorder(_probationDeque, node);
            return;
        }
        _mainProtectedWeightedSize += node.PolicyWeight;
        _probationDeque.Remove(node);
        _protectedDeque.OfferLast(node);
        node.MakeMainProtected();
    }

    // Generic over the concrete deque type so the JIT specializes each call site instead of dispatching
    // through ILinkedDeque on every buffered read during a maintenance drain.
    private static void Reorder<TDeque>(TDeque deque, Node<K, V> node)
        where TDeque : ILinkedDeque<Node<K, V>>
    {
        if (deque.Contains(node))
        {
            deque.MoveToBack(node);
        }
    }

    // ----- eviction -----

    private void EvictEntries(long now)
    {
        if (!Evicts)
        {
            return;
        }
        Node<K, V>? candidate = EvictFromWindow();
        EvictFromMain(candidate, now);
    }

    private Node<K, V>? EvictFromWindow()
    {
        Node<K, V>? first = null;
        Node<K, V>? node = _windowDeque.PeekFirst;
        while (_windowWeightedSize > _windowMaximum)
        {
            if (node == null)
            {
                break;
            }
            Node<K, V>? next = node.GetNextInAccessOrder();
            if (node.PolicyWeight != 0)
            {
                node.MakeMainProbation();
                _windowDeque.Remove(node);
                _probationDeque.OfferLast(node);
                first ??= node;
                _windowWeightedSize -= node.PolicyWeight;
            }
            node = next;
        }
        return first;
    }

    private void EvictFromMain(Node<K, V>? candidate, long now)
    {
        int victimQueue = Node<K, V>.Probation;
        int candidateQueue = Node<K, V>.Probation;
        Node<K, V>? victim = _probationDeque.PeekFirst;
        while (_weightedSize > _maximum)
        {
            if (candidate == null && candidateQueue == Node<K, V>.Probation)
            {
                candidate = _windowDeque.PeekFirst;
                candidateQueue = Node<K, V>.Window;
            }

            if (candidate == null && victim == null)
            {
                if (victimQueue == Node<K, V>.Probation)
                {
                    victim = _protectedDeque.PeekFirst;
                    victimQueue = Node<K, V>.Protected;
                    continue;
                }
                if (victimQueue == Node<K, V>.Protected)
                {
                    victim = _windowDeque.PeekFirst;
                    victimQueue = Node<K, V>.Window;
                    continue;
                }
                break;
            }

            // Skip zero-weight (pinned) entries.
            if (victim != null && victim.PolicyWeight == 0)
            {
                victim = victim.GetNextInAccessOrder();
                continue;
            }
            if (candidate != null && candidate.PolicyWeight == 0)
            {
                candidate = candidate.GetNextInAccessOrder();
                continue;
            }

            // Only one side present.
            if (victim == null)
            {
                Node<K, V> evict = candidate!;
                candidate = candidate!.GetNextInAccessOrder();
                EvictEntry(evict, RemovalCause.Size, now);
                continue;
            }
            if (candidate == null)
            {
                Node<K, V> evict = victim;
                victim = victim.GetNextInAccessOrder();
                EvictEntry(evict, RemovalCause.Size, now);
                continue;
            }

            // Both selected the same node.
            if (ReferenceEquals(candidate, victim))
            {
                victim = victim.GetNextInAccessOrder();
                EvictEntry(candidate, RemovalCause.Size, now);
                candidate = null;
                continue;
            }

            // Dead entries evict immediately.
            if (!victim.IsAlive)
            {
                Node<K, V> evict = victim;
                victim = victim.GetNextInAccessOrder();
                EvictEntry(evict, RemovalCause.Size, now);
                continue;
            }
            if (!candidate.IsAlive)
            {
                Node<K, V> evict = candidate;
                candidate = candidate.GetNextInAccessOrder();
                EvictEntry(evict, RemovalCause.Size, now);
                continue;
            }

            // Oversized candidate evicts immediately.
            if (candidate.PolicyWeight > _maximum)
            {
                Node<K, V> evict = candidate;
                candidate = candidate.GetNextInAccessOrder();
                EvictEntry(evict, RemovalCause.Size, now);
                continue;
            }

            // Evict the lower-frequency entry.
            if (Admit(candidate.KeyReference, victim.KeyReference))
            {
                Node<K, V> evict = victim;
                victim = victim.GetNextInAccessOrder();
                EvictEntry(evict, RemovalCause.Size, now);
                candidate = candidate.GetNextInAccessOrder();
            }
            else
            {
                Node<K, V> evict = candidate;
                candidate = candidate.GetNextInAccessOrder();
                EvictEntry(evict, RemovalCause.Size, now);
            }
        }
    }

    private bool Admit(object candidateKeyRef, object victimKeyRef)
    {
        int candidateFreq = _sketch.Frequency(candidateKeyRef);
        int victimFreq = _sketch.Frequency(victimKeyRef);
        if (candidateFreq > victimFreq)
        {
            return true;
        }
        if (candidateFreq >= AdmitHashDosThreshold)
        {
            // Random tie-break to resist hash-collision attacks on the frequency filter.
            int random = Random.Shared.Next();
            return (random & 127) == 0;
        }
        return false;
    }

    /// <summary>Removes a victim from the map and policy. Caller holds the eviction lock.</summary>
    public bool EvictEntry(Node<K, V> node, RemovalCause cause, long now)
    {
        // Capture the key reference before the remap can retire the node (retiring swaps it for a
        // sentinel). A node already retired by a concurrent removal is no longer in the map under its
        // key, so the remap is skipped and only the policy unlink below runs.
        object keyRef = node.KeyReference;
        bool hasKey = !ReferenceEquals(keyRef, Node<K, V>.RetiredSentinel)
            && !ReferenceEquals(keyRef, Node<K, V>.DeadSentinel);
        K? key = hasKey ? (K)keyRef : default;

        // State-passing remap so the eviction path allocates no closure (it fires once per insert past
        // capacity and dominated the write-path allocation profile).
        var s = new EvictState { Cache = this, Node = node, Cause = cause, Now = now, ActualCause = cause };
        if (hasKey)
        {
            RemapForEviction(key!, ref s);
        }

        V? value = s.Value;
        bool removed = s.Removed;
        RemovalCause actualCause = s.ActualCause;

        if (s.Resurrect)
        {
            return false;
        }

        // Unlink from the policy deques (eagerly, before finalizing).
        if (node.InWindow && (Evicts || ExpiresAfterAccess))
        {
            _windowDeque.Remove(node);
        }
        else if (Evicts)
        {
            if (node.InMainProbation)
            {
                _probationDeque.Remove(node);
            }
            else
            {
                _protectedDeque.Remove(node);
            }
        }
        if (ExpiresAfterWrite)
        {
            _writeOrderDeque.Remove(node);
        }
        else if (ExpiresVariable)
        {
            _timerWheel!.Deschedule(node);
        }

        lock (node)
        {
            MakeDead(node);
        }

        if (removed)
        {
            _statsCounter.RecordEviction(node.Weight, actualCause);
            NotifyRemoval(key, value, actualCause);
        }
        return true;
    }

    private void RemapForEviction(K key, ref EvictState s)
    {
        _data.ComputeIfPresent(key, static (Node<K, V> current, ref EvictState st) =>
        {
            if (!ReferenceEquals(current, st.Node))
            {
                return current; // a different node now occupies the key; leave it
            }
            var n = st.Node;
            lock (n)
            {
                st.Value = n.Value;
                // Each predicate is evaluated once: a lock-free writer or a completing future could
                // otherwise make two evaluations disagree. An expired victim is reported as EXPIRED
                // whatever the reason it was chosen; an in-flight entry keeps the requested cause.
                bool expired = st.Cache.HasExpired(n, st.Now);
                bool computing = st.Cache.IsComputingAsync(st.Value);
                if (n.Key == null || st.Value == null)
                {
                    st.ActualCause = RemovalCause.Collected;
                }
                else if (expired && !computing)
                {
                    st.ActualCause = RemovalCause.Expired;
                }
                else
                {
                    st.ActualCause = st.Cause;
                }

                if (st.ActualCause == RemovalCause.Expired)
                {
                    // Re-verify: the entry may have been touched since it was queued for expiration.
                    if (!expired)
                    {
                        st.Resurrect = true;
                        return n;
                    }
                    if (computing)
                    {
                        // An in-flight async load never expires. Push its timestamps out to the async
                        // sentinel (restored when the load completes) so the expiration scans and the
                        // timer wheel move past it instead of finding it expired again.
                        st.Cache.StampAsyncExpiry(n, st.Now + AsyncExpiry);
                        st.Resurrect = true;
                        return n;
                    }
                }
                else if (st.ActualCause == RemovalCause.Size)
                {
                    if (n.Weight == 0)
                    {
                        st.Resurrect = true;
                        return n; // pinned entry, keep it
                    }
                }

                // Discard the evicted entry's refresh while the bin is still locked, so it can never
                // cancel the refresh of an entry re-inserted for the same key after the eviction.
                st.Cache.DiscardRefresh(n.KeyReference);
                st.Removed = true;
                n.Retire();
                return null; // remove from the map
            }
        }, ref s);
    }

    // State threaded through the eviction remap: the caller sets the inputs, the remap writes outputs back.
    private struct EvictState
    {
        public BoundedLocalCache<K, V> Cache;
        public Node<K, V> Node;
        public RemovalCause Cause;
        public long Now;
        public V? Value;
        public bool Removed;
        public bool Resurrect;
        public RemovalCause ActualCause;
    }

    private void MakeDead(Node<K, V> node)
    {
        if (node.IsDead)
        {
            return;
        }
        if (Evicts)
        {
            // Node weight is finalized here; adjust the region sizes using the entry's own weight.
            if (node.InWindow)
            {
                _windowWeightedSize -= node.Weight;
            }
            else if (node.InMainProtected)
            {
                _mainProtectedWeightedSize -= node.Weight;
            }
            _weightedSize -= node.Weight;
        }
        node.Die();
    }

    // ----- write tasks -----

    private interface IWriteTask
    {
        void Run();
    }

    /// <summary>Adds a newly inserted node to the eviction policy. Runs under the eviction lock.</summary>
    private sealed class AddTask : IWriteTask
    {
        private readonly BoundedLocalCache<K, V> _cache;
        private readonly Node<K, V> _node;
        private readonly int _weight;

        public AddTask(BoundedLocalCache<K, V> cache, Node<K, V> node, int weight)
        {
            _cache = cache;
            _node = node;
            _weight = weight;
        }

        public void Run()
        {
            var c = _cache;
            if (c.Evicts)
            {
                c._weightedSize += _weight;
                c._windowWeightedSize += _weight;
                _node.PolicyWeight += _weight;

                long maximum = c._maximum;
                if (c._weightedSize >= (maximum >>> 1))
                {
                    if (c._weightedSize > MaximumCapacity)
                    {
                        c.EvictEntries(c._ticker.Read());
                    }
                    else
                    {
                        long capacity = c._isWeighted ? c._data.Count : maximum;
                        c._sketch.EnsureCapacity(capacity);
                    }
                }
                c._climber!.RecordMiss();
            }

            bool isAlive;
            lock (_node) { isAlive = _node.IsAlive; }
            if (!isAlive)
            {
                return;
            }

            if (c.ExpiresAfterWrite)
            {
                c._writeOrderDeque.OfferLast(_node);
            }
            if (c.ExpiresVariable)
            {
                c._timerWheel!.Schedule(_node);
            }
            if (c.Evicts)
            {
                if (_node.IsAlive)
                {
                    c._sketch.Increment(_node.KeyReference);
                }
                // Link first so that a declined eviction (e.g. the node's weight dropped to zero
                // before this task ran) leaves the live entry tracked by the policy. The policy weight
                // includes any update that drained before this task, as UpdateTask checks it.
                long weight = _node.PolicyWeight;
                if (weight > c._windowMaximum)
                {
                    c._windowDeque.OfferFirst(_node);
                }
                else
                {
                    c._windowDeque.OfferLast(_node);
                }
                if (weight > c._maximum)
                {
                    c.EvictEntry(_node, RemovalCause.Size, c._ticker.Read());
                }
            }
            else if (c.ExpiresAfterAccess)
            {
                c._windowDeque.OfferLast(_node);
            }
        }
    }

    /// <summary>Removes a node from the eviction policy. Runs under the eviction lock.</summary>
    private sealed class RemovalTask : IWriteTask
    {
        private readonly BoundedLocalCache<K, V> _cache;
        private readonly Node<K, V> _node;

        public RemovalTask(BoundedLocalCache<K, V> cache, Node<K, V> node)
        {
            _cache = cache;
            _node = node;
        }

        public void Run()
        {
            var c = _cache;
            if (_node.InWindow && (c.Evicts || c.ExpiresAfterAccess))
            {
                c._windowDeque.Remove(_node);
            }
            else if (c.Evicts)
            {
                if (_node.InMainProbation)
                {
                    c._probationDeque.Remove(_node);
                }
                else
                {
                    c._protectedDeque.Remove(_node);
                }
            }
            if (c.ExpiresAfterWrite)
            {
                c._writeOrderDeque.Remove(_node);
            }
            else if (c.ExpiresVariable)
            {
                c._timerWheel!.Deschedule(_node);
            }
            lock (_node) { c.MakeDead(_node); }
        }
    }

    /// <summary>Applies a weight change from an update. Runs under the eviction lock.</summary>
    private sealed class UpdateTask : IWriteTask
    {
        private readonly BoundedLocalCache<K, V> _cache;
        private readonly Node<K, V> _node;
        private readonly int _weightDifference;
        private readonly Access _access;

        public UpdateTask(BoundedLocalCache<K, V> cache, Node<K, V> node, int weightDifference)
            : this(cache, node, weightDifference, Access.Hit)
        {
        }

        public UpdateTask(BoundedLocalCache<K, V> cache, Node<K, V> node, int weightDifference, Access access)
        {
            _cache = cache;
            _node = node;
            _weightDifference = weightDifference;
            _access = access;
        }

        // Deliberately no dead-guard: pairs with MakeDead's telescoping-sum subtraction.
        public void Run()
        {
            var c = _cache;
            if (c.ExpiresAfterWrite)
            {
                Reorder(c._writeOrderDeque, _node);
            }
            else if (c.ExpiresVariable)
            {
                c._timerWheel!.Reschedule(_node);
            }
            if (!c.Evicts)
            {
                if (c.ExpiresAfterAccess) { c.OnAccess(_node, _access); }
                return;
            }

            if (_access.RecordsMiss())
            {
                c._climber!.RecordMiss();
            }
            _node.PolicyWeight += _weightDifference;
            if (_node.InWindow)
            {
                c._windowWeightedSize += _weightDifference;
                if (_node.PolicyWeight > c._maximum)
                {
                    c.EvictEntry(_node, RemovalCause.Size, c._ticker.Read());
                }
                else if (_node.PolicyWeight <= c._windowMaximum)
                {
                    c.OnAccess(_node, _access);
                }
                else if (c._windowDeque.Contains(_node))
                {
                    c._windowDeque.MoveToFront(_node);
                }
            }
            else if (_node.InMainProbation)
            {
                if (_node.PolicyWeight <= c._maximum)
                {
                    c.OnAccess(_node, _access);
                }
                else
                {
                    c.EvictEntry(_node, RemovalCause.Size, c._ticker.Read());
                }
            }
            else
            {
                c._mainProtectedWeightedSize += _weightDifference;
                if (_node.PolicyWeight <= c._maximum)
                {
                    c.OnAccess(_node, _access);
                }
                else
                {
                    c.EvictEntry(_node, RemovalCause.Size, c._ticker.Read());
                }
            }

            c._weightedSize += _weightDifference;
            if (c._weightedSize > MaximumCapacity)
            {
                c.EvictEntries(c._ticker.Read());
            }
        }
    }

    // ----- mutations (public/internal write surface) -----

    public V? Put(K key, V value) => PutInternal(key, value, onlyIfAbsent: false);

    public V? PutIfAbsent(K key, V value) => PutInternal(key, value, onlyIfAbsent: true);

    private V? PutInternal(K key, V value, bool onlyIfAbsent)
    {
        ThrowIfKeyNull(key);
        ArgumentNullException.ThrowIfNull(value);

        int newWeight = -1;
        Node<K, V>? node = null;

        // A get / putIfAbsent + lock(node) retry loop, so the
        // mutation runs inline with local variables — no per-write closure allocation. The node is
        // built lazily and only when the bin is empty, so an overwrite never allocates one.
        for (int attempts = 1; ; attempts++)
        {
            Node<K, V>? prior = _data.GetOrDefault(key);
            if (prior == null)
            {
                if (node == null)
                {
                    if (newWeight < 0)
                    {
                        newWeight = WeighEntry(key, value);
                    }
                    long createNow = _ticker.Read();
                    node = NodeFactory.Create(_nodeFeatures, key, value, newWeight, createNow);
                    SetVariableTime(node, ExpireAfterCreate(key, value, createNow));
                    StampAsyncExpiryIfComputing(node, createNow);
                }
                Node<K, V> newNode = node;
                prior = _data.PutIfAbsent(key, newNode);
                if (prior == null || ReferenceEquals(prior, node))
                {
                    AfterWrite(new AddTask(this, node, newWeight));
                    return null;
                }
                if (onlyIfAbsent)
                {
                    // A live existing value short-circuits without locking. As in Caffeine, the value
                    // found is returned even if the read's refresh completed inline.
                    long readNow = _ticker.Read();
                    bool priorExpired = HasExpired(prior, readNow);
                    V? currentValue = prior.Value;
                    if (currentValue != null && (!priorExpired || IsComputingAsync(currentValue)))
                    {
                        if (!IsComputingAsync(currentValue))
                        {
                            TryExpireAfterRead(prior, key, currentValue, readNow);
                            SetAccessTime(prior, readNow);
                        }
                        AfterRead(prior, readNow);
                        return currentValue;
                    }
                }
            }
            else if (onlyIfAbsent)
            {
                long readNow = _ticker.Read();
                bool priorExpired = HasExpired(prior, readNow);
                V? currentValue = prior.Value;
                if (currentValue != null && (!priorExpired || IsComputingAsync(currentValue)))
                {
                    if (!IsComputingAsync(currentValue))
                    {
                        TryExpireAfterRead(prior, key, currentValue, readNow);
                        SetAccessTime(prior, readNow);
                    }
                    AfterRead(prior, readNow);
                    return currentValue;
                }
            }

            // The entry may have been removed between the read and the lock; spin briefly, then fall
            // back to a map computation to wait out an in-progress removal.
            if (!prior.IsAlive)
            {
                if ((attempts & MaxPutSpinWaitAttempts) != 0)
                {
                    Thread.SpinWait(1);
                    continue;
                }
                _data.ComputeIfPresent(key, static (_, n) => n);
                continue;
            }

            if (newWeight < 0)
            {
                newWeight = WeighEntry(key, value);
            }

            V? oldValue;
            long varTime;
            int oldWeight;
            long now;
            bool expired = false;
            bool mayUpdate = true;
            bool exceedsTolerance = false;
            lock (prior)
            {
                if (!prior.IsAlive)
                {
                    continue;
                }
                oldValue = prior.Value;
                oldWeight = prior.Weight;
                now = _ticker.Read();
                if (oldValue == null || (HasExpired(prior, now) && !IsComputingAsync(oldValue)))
                {
                    // The entry is expired (or being collected): treat this put as a re-creation.
                    expired = oldValue != null;
                    varTime = ExpireAfterCreate(key, value, now);
                }
                else if (onlyIfAbsent)
                {
                    mayUpdate = false;
                    varTime = ExpireAfterRead(prior, key, oldValue, now);
                }
                else
                {
                    varTime = ExpireAfterUpdate(prior, key, value, now);
                }

                // An in-flight future (the value being stored, or the retained one) records the async
                // sentinel rather than the current time, so it cannot expire while it is still loading.
                long expirationTime = IsComputingAsync(mayUpdate ? value : oldValue) ? (now + AsyncExpiry) : now;
                long oldVarTime = prior.VariableTime;
                if (mayUpdate)
                {
                    bool writeExceeds = ExceedsWriteTimeTolerance(prior, expirationTime);
                    bool varExceeds = _expiresVariable && Math.Abs(varTime - oldVarTime) > ExpireTolerance;
                    exceedsTolerance = writeExceeds || varExceeds;
                    // Invalidate the refresh (hashing the key can throw) before mutating the node.
                    DiscardRefresh(prior.KeyReference);
                    // Publish the value and weight before the timestamps: a lock-free reader samples
                    // the timestamps first, so it can never pair the old value with the new write time.
                    prior.Value = value;
                    prior.Weight = newWeight;
                    if (expired || exceedsTolerance)
                    {
                        if (_expiresAfterWrite || _refreshAfterWrite) prior.WriteTime = expirationTime;
                    }
                }

                SetVariableTime(prior, varTime);
                if (_expiresAfterAccess) prior.AccessTime = expirationTime;
            }

            if (expired)
            {
                _statsCounter.RecordEviction(oldWeight, RemovalCause.Expired);
                NotifyRemoval(key, oldValue, RemovalCause.Expired);
            }
            else if (mayUpdate && !ReferenceEquals(oldValue, value))
            {
                NotifyRemoval(key, oldValue, RemovalCause.Replaced);
            }

            int weightedDifference = mayUpdate ? (newWeight - oldWeight) : 0;
            if (weightedDifference != 0 || expired)
            {
                // An expired entry is reloaded in place: the climber takes the miss an insertion would
                // have recorded, rather than crediting a hit.
                Access access = expired ? Access.Reload : Access.Hit;
                AfterWrite(new UpdateTask(this, prior, weightedDifference, access));
            }
            else if (!onlyIfAbsent && exceedsTolerance)
            {
                AfterWrite(new UpdateTask(this, prior, weightedDifference));
            }
            else
            {
                AfterRead(prior, now);
            }

            return expired ? null : oldValue;
        }
    }

    public V? ComputeIfAbsent(K key, Func<K, V?> mappingFunction, bool recordStats, bool recordLoad = true)
    {
        ThrowIfKeyNull(key);
        ArgumentNullException.ThrowIfNull(mappingFunction);
        return ComputeIfAbsent(key, mappingFunction, recordStats, recordLoad, insertion: null);
    }

    /// <summary>
    /// Like <see cref="ComputeIfAbsent(K, Func{K, V}, bool, bool)"/>, but on a miss installs
    /// <paramref name="insertion"/>'s placeholder (recording the miss, but no load: the placeholder's own
    /// completion records it). Once the entry is published, <see cref="IInsertionCallback{V}.OnInserted"/>
    /// runs outside the map's lock but before the insertion's policy work is submitted, so work that it
    /// starts (an async load) is never queued behind that maintenance. If the placeholder has completed
    /// with a value by the time the callback returns, the insertion finalizes the entry's weight and
    /// expiration itself and reports it through <see cref="IInsertionCallback{V}.OnFinalized"/>.
    /// </summary>
    internal V? ComputeIfAbsent(K key, IInsertionCallback<V> insertion, bool recordStats)
    {
        ThrowIfKeyNull(key);
        return ComputeIfAbsent(key, mappingFunction: null, recordStats, recordLoad: false, insertion);
    }

    private V? ComputeIfAbsent(K key, Func<K, V?>? mappingFunction, bool recordStats, bool recordLoad, IInsertionCallback<V>? insertion)
    {
        Node<K, V>? existing = _data.GetOrDefault(key);
        long readNow = _ticker.Read();
        if (existing != null)
        {
            // Sample the timestamps, then read the value once: a concurrent removal may kill the node
            // (clearing its value) at any point, and a hit must return the value it established.
            bool expired = HasExpired(existing, readNow);
            V? hitValue = existing.Value;
            if (hitValue != null && (!expired || IsComputingAsync(hitValue)))
            {
                if (recordStats) _statsCounter.RecordHits(1);
                if (!IsComputingAsync(hitValue))
                {
                    SetAccessTime(existing, readNow);
                    TryExpireAfterRead(existing, key, hitValue, readNow);
                }
                V? refreshed = AfterRead(existing, readNow);
                return refreshed ?? hitValue;
            }
        }

        return DoComputeIfAbsent(key, mappingFunction, recordStats, recordLoad, readNow, insertion);
    }

    /// <summary>
    /// The mapping of <see cref="DoComputeIfAbsent"/>, run under the bin lock: an absent key (or one whose
    /// entry has expired or been collected) is computed; a live entry is returned as is.
    /// </summary>
    private Node<K, V>? ComputeAbsent(K k, Node<K, V>? n, ref AbsentComputation c)
    {
        if (n == null)
        {
            c.NewValue = Map(c.Key, c.MappingFunction, c.Insertion, c.RecordStats, c.RecordLoad);
            if (c.NewValue == null)
            {
                DiscardRefreshForKey(k);
                return null;
            }
            c.Now = _ticker.Read();
            c.NewWeight = WeighEntry(c.Key, c.NewValue);
            Node<K, V> created = NodeFactory.Create(_nodeFeatures, k, c.NewValue, c.NewWeight, c.Now);
            SetVariableTime(created, ExpireAfterCreate(c.Key, c.NewValue, c.Now));
            StampAsyncExpiryIfComputing(created, c.Now);
            DiscardRefreshForKey(k);
            return created;
        }

        lock (n)
        {
            c.OldValue = n.Value;
            c.OldWeight = n.Weight;
            if (c.OldValue == null)
            {
                c.Cause = RemovalCause.Collected;
            }
            else if (HasExpired(n, c.Now = _ticker.Read()) && !IsComputingAsync(c.OldValue))
            {
                c.Cause = RemovalCause.Expired;
            }
            else
            {
                return n; // a live entry won the race: this is a hit
            }

            object keyRef = n.KeyReference;
            try
            {
                c.NewValue = Map(c.Key, c.MappingFunction, c.Insertion, c.RecordStats, c.RecordLoad);
                if (c.NewValue == null)
                {
                    DiscardRefresh(keyRef);
                    c.Removed = n;
                    n.Retire();
                    return null;
                }
                c.Now = _ticker.Read();
                c.NewWeight = WeighEntry(c.Key, c.NewValue);
                long varTime = ExpireAfterCreate(c.Key, c.NewValue, c.Now);
                // Everything that can throw (user callbacks, and the refresh invalidation, which
                // hashes the key) runs before the node is mutated, so a failure retires the node
                // at the weight the policy credited.
                DiscardRefresh(keyRef);

                n.Value = c.NewValue;
                n.Weight = c.NewWeight;
                long expirationTime = IsComputingAsync(c.NewValue) ? (c.Now + AsyncExpiry) : c.Now;
                if (_expiresAfterAccess) n.AccessTime = expirationTime;
                if (_expiresAfterWrite || _refreshAfterWrite) n.WriteTime = expirationTime;
                SetVariableTime(n, varTime);
                return n;
            }
            catch (Exception e)
            {
                c.NewValue = null;
                c.Failure = ExceptionDispatchInfo.Capture(e);
                c.Removed = n;
                n.Retire();
                try
                {
                    DiscardRefresh(keyRef);
                }
                catch
                {
                    // The original failure is reported; the node is retired regardless.
                }
                return null;
            }
        }
    }

    /// <summary>The state of <see cref="DoComputeIfAbsent"/>'s mapping, passed by reference.</summary>
    private struct AbsentComputation(
        BoundedLocalCache<K, V> cache, K key, Func<K, V?>? mappingFunction, IInsertionCallback<V>? insertion,
        bool recordStats, bool recordLoad, long now) : ConcurrentHashMap<K, Node<K, V>>.IRemapper
    {
        public readonly K Key = key;
        public readonly Func<K, V?>? MappingFunction = mappingFunction;
        public readonly IInsertionCallback<V>? Insertion = insertion;
        public readonly bool RecordStats = recordStats;
        public readonly bool RecordLoad = recordLoad;
        public long Now = now;
        public V? OldValue;
        public V? NewValue;
        public int OldWeight;
        public int NewWeight;
        public RemovalCause? Cause;
        public Node<K, V>? Removed;
        public ExceptionDispatchInfo? Failure;

        public Node<K, V>? Remap(K k, Node<K, V>? n) => cache.ComputeAbsent(k, n, ref this);
    }

    /// <summary>
    /// The miss path of <see cref="ComputeIfAbsent(K, Func{K, V}, bool, bool, IInsertionCallback{V})"/>. An absent
    /// key is loaded under the bin lock. A present node is re-validated under its own monitor (which
    /// optimized puts use), and if it has expired it is recomputed while that monitor is held: a
    /// replacement is weighed and timed before the node is mutated, while a null or throwing
    /// recomputation retires the node and enqueues its removal. The expired value is reported as an
    /// eviction either way.
    /// </summary>
    private V? DoComputeIfAbsent(
        K key, Func<K, V?>? mappingFunction, bool recordStats, bool recordLoad, long now, IInsertionCallback<V>? insertion)
    {
        var c = new AbsentComputation(this, key, mappingFunction, insertion, recordStats, recordLoad, now);
        Node<K, V>? node = _data.Compute(key, ref c);
        V? oldValue = c.OldValue;
        V? newValue = c.NewValue;
        int oldWeight = c.OldWeight;
        int newWeight = c.NewWeight;
        RemovalCause? cause = c.Cause;
        Node<K, V>? removed = c.Removed;
        ExceptionDispatchInfo? failure = c.Failure;
        now = c.Now;

        if ((node != null) && (newValue != null) && (insertion != null))
        {
            // This call installed the placeholder: start the dependent work before the policy work below.
            insertion.OnInserted();
            if (_isAsync && !IsComputingAsync(newValue))
            {
                insertion.OnFinalized(TryFinalizeInsertion(node, key, newValue, ref newWeight));
            }
        }
        if (cause != null)
        {
            _statsCounter.RecordEviction(oldWeight, cause.Value);
            NotifyRemoval(key, oldValue, cause.Value);
        }
        if (node == null)
        {
            if (removed != null)
            {
                AfterWrite(new RemovalTask(this, removed));
            }
            failure?.Throw();
            return null;
        }
        if (oldValue != null && newValue == null)
        {
            // Contended hit: another writer installed a live value before this thread's computation.
            if (!IsComputingAsync(oldValue))
            {
                TryExpireAfterRead(node, key, oldValue, now);
                SetAccessTime(node, now);
            }
            if (recordStats) _statsCounter.RecordHits(1);
            V? refreshed = AfterRead(node, now);
            return refreshed ?? oldValue;
        }
        if (oldValue == null && cause == null)
        {
            AfterWrite(new AddTask(this, node, newWeight));
        }
        else
        {
            // An expired entry was reloaded in place: the climber takes the miss an insertion would
            // have recorded, rather than crediting a hit.
            AfterWrite(new UpdateTask(this, node, newWeight - oldWeight, Access.Reload));
        }
        return newValue;
    }

    /// <summary>
    /// Finalizes an inserted async future that completed with a value before its insertion submitted
    /// the policy work (a load that completed synchronously once it was started), exactly as
    /// <see cref="FinalizeAsyncCompletion"/> would once the completion ran: re-weighs the entry, starts
    /// its expiry timers, and adds the weight difference to <paramref name="weight"/>, the weight the
    /// insertion's task then credits. So the insertion is accounted for once, at its final weight,
    /// instead of at the in-flight weight followed by a quiet same-instance update. An entry that was
    /// changed or removed meanwhile, or has expired, is left as it is. Returns false if a user callback
    /// (weigher, ticker, expiry) throws, so the completion removes the entry and records the failure;
    /// nothing is mutated before those run. The node is locked under the bin lock, as by
    /// <see cref="FinalizeAsyncCompletion"/>.
    /// </summary>
    private bool TryFinalizeInsertion(Node<K, V> node, K key, V value, ref int weight)
    {
        try
        {
            var f = new InsertionFinalization { Cache = this, Node = node, Key = key, Value = value, Weight = WeighEntry(key, value) };
            _data.ComputeIfPresent(key, static (Node<K, V> current, ref InsertionFinalization st) =>
            {
                Node<K, V> n = st.Node;
                if (!ReferenceEquals(current, n))
                {
                    return current;
                }
                BoundedLocalCache<K, V> c = st.Cache;
                lock (n)
                {
                    if (!ReferenceEquals(n.Value, st.Value) || !n.IsAlive)
                    {
                        return current;
                    }
                    long now = c._ticker.Read();
                    if (c.HasExpired(n, now))
                    {
                        return current;
                    }
                    long oldVarTime = n.VariableTime;
                    long varTime = c.IsExpirationDeferred(oldVarTime, now)
                        ? c.ExpireAfterUpdate(n, st.Key, st.Value, now) // still the sentinel: charged as a create
                        : oldVarTime;

                    st.WeightDifference = st.Weight - n.Weight;
                    n.Weight = st.Weight;
                    bool writeExceeds = c.ExceedsWriteTimeTolerance(n, now);
                    bool varExceeds = c._expiresVariable && Math.Abs(varTime - oldVarTime) > ExpireTolerance;
                    if ((writeExceeds || varExceeds) && (c._expiresAfterWrite || c._refreshAfterWrite))
                    {
                        n.WriteTime = now;
                    }
                    if (c._expiresAfterAccess) n.AccessTime = now;
                    c.SetVariableTime(n, varTime);
                }
                return current;
            }, ref f);
            weight += f.WeightDifference;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The state of <see cref="TryFinalizeInsertion"/>, passed by reference.</summary>
    private struct InsertionFinalization
    {
        public BoundedLocalCache<K, V> Cache;
        public Node<K, V> Node;
        public K Key;
        public V Value;
        public int Weight;
        public int WeightDifference;
    }

    /// <summary>
    /// Produces the value a computing insertion installs: the insertion's placeholder (recording the
    /// miss) or the mapping function's value (see <see cref="LoadWithStats"/>).
    /// </summary>
    private V? Map(K key, Func<K, V?>? mappingFunction, IInsertionCallback<V>? insertion, bool recordStats, bool recordLoad)
    {
        if (insertion != null)
        {
            if (recordStats) _statsCounter.RecordMisses(1);
            return insertion.Placeholder;
        }
        return recordStats ? LoadWithStats(key, mappingFunction!, recordLoad) : mappingFunction!(key);
    }

    /// <summary>
    /// Invokes a loading function with load-statistics accounting: the miss is recorded
    /// before the call, a throw is recorded as a load failure, and (when <paramref name="recordLoad"/>)
    /// a returned value as a load success or, if null, a load failure.
    /// </summary>
    private V? LoadWithStats(K key, Func<K, V?> mappingFunction, bool recordLoad)
    {
        _statsCounter.RecordMisses(1);
        long start = _statsTicker.Read();
        V? value;
        try
        {
            value = mappingFunction(key);
        }
        catch
        {
            _statsCounter.RecordLoadFailure(_statsTicker.Read() - start);
            throw;
        }
        if (recordLoad)
        {
            long loadTime = _statsTicker.Read() - start;
            if (value == null)
            {
                _statsCounter.RecordLoadFailure(loadTime);
            }
            else
            {
                _statsCounter.RecordLoadSuccess(loadTime);
            }
        }
        return value;
    }

    public V? Remove(K key)
    {
        ThrowIfKeyNull(key);
        Node<K, V>? removed = null;
        V? oldValue = null;
        int oldWeight = 0;
        RemovalCause? cause = null;
        _data.Compute(key, (k, node) =>
        {
            if (node == null)
            {
                DiscardRefreshForKey(k);
                return null;
            }
            lock (node)
            {
                oldValue = node.Value;
                oldWeight = node.Weight;
                if (oldValue == null)
                {
                    cause = RemovalCause.Collected;
                }
                else if (HasExpired(node, _ticker.Read()) && !IsComputingAsync(oldValue))
                {
                    cause = RemovalCause.Expired;
                }
                else
                {
                    cause = RemovalCause.Explicit;
                }
                DiscardRefresh(node.KeyReference);
                removed = node;
                node.Retire();
            }
            return null;
        });

        if (cause == null)
        {
            return null;
        }
        AfterWrite(new RemovalTask(this, removed!));
        if (cause != RemovalCause.Explicit)
        {
            // An already-expired entry is an eviction, and its stale value is not returned.
            _statsCounter.RecordEviction(oldWeight, cause.Value);
        }
        NotifyRemoval(key, oldValue, cause.Value);
        return (cause == RemovalCause.Explicit) ? oldValue : null;
    }

    /// <summary>
    /// Removes the key only if it currently maps to <paramref name="value"/>. An expired entry is
    /// removed as <see cref="RemovalCause.Expired"/> regardless of its value, and the call returns
    /// <c>false</c> because no live mapping was removed.
    /// </summary>
    public bool Remove(K key, V value)
    {
        ThrowIfKeyNull(key);
        ArgumentNullException.ThrowIfNull(value);
        Node<K, V>? removed = null;
        V? oldValue = null;
        int oldWeight = 0;
        RemovalCause cause = RemovalCause.Explicit;
        _data.Compute(key, (_, node) =>
        {
            if (node == null)
            {
                return null;
            }
            lock (node)
            {
                oldValue = node.Value;
                oldWeight = node.Weight;
                if (oldValue == null)
                {
                    cause = RemovalCause.Collected;
                }
                else if (HasExpired(node, _ticker.Read()) && !IsComputingAsync(oldValue))
                {
                    cause = RemovalCause.Expired;
                }
                else if (ReferenceEquals(oldValue, value) || value.Equals(oldValue))
                {
                    cause = RemovalCause.Explicit;
                }
                else
                {
                    return node; // value no longer matches; leave it
                }
                DiscardRefresh(node.KeyReference);
                removed = node;
                node.Retire();
            }
            return null;
        });

        if (removed == null)
        {
            return false;
        }
        AfterWrite(new RemovalTask(this, removed));
        if (cause != RemovalCause.Explicit)
        {
            _statsCounter.RecordEviction(oldWeight, cause);
        }
        NotifyRemoval(key, oldValue, cause);
        return cause == RemovalCause.Explicit;
    }

    /// <summary>
    /// Replaces the value only if the key currently maps to a live (unexpired) <paramref name="oldValue"/>.
    /// When the new value is the same instance (the async completion case: replacing a future with
    /// itself), this still re-weighs the entry and resets its expiry timestamps, so the real timers start
    /// once the in-flight future has resolved; only a different instance is reported as replaced. A
    /// quiet replacement reorders but does not record a usage with the admission sketch or a hit with
    /// the window climber: a completion is bookkeeping, and counting it would double each load's
    /// admission frequency and record a synthetic hit for every miss.
    /// </summary>
    public bool Replace(K key, V oldValue, V newValue) => Replace(key, oldValue, newValue, quietly: false);

    public bool Replace(K key, V oldValue, V newValue, bool quietly)
        => ReplaceInternal(key, oldValue, newValue, quietly, finalizeCompletion: false);

    /// <summary>
    /// Finalizes an inserted async future whose insertion deferred its accounting to the completion,
    /// as a quiet same-instance replace once the future completes: re-weighs the entry and restarts its
    /// timers now that the value is ready, without recording a usage. A variable expiration is
    /// evaluated only while the entry still carries the async sentinel; if the value became available
    /// before the insertion evaluated it, the insertion already charged the creation and its expiration
    /// is kept. An in-flight refresh is preserved, because a same-instance finalization is not a
    /// modification.
    /// </summary>
    internal bool FinalizeAsyncCompletion(K key, V future)
        => ReplaceInternal(key, future, future, quietly: true, finalizeCompletion: true);

    /// <summary>Returns whether the entry's variable expiration is still deferred to its value's completion.</summary>
    private bool IsExpirationDeferred(long variableTime, long now)
        => _expiresVariable && (variableTime - now) > MaximumExpiry;

    private bool ReplaceInternal(K key, V oldValue, V newValue, bool quietly, bool finalizeCompletion)
    {
        ThrowIfKeyNull(key);
        ArgumentNullException.ThrowIfNull(oldValue);
        ArgumentNullException.ThrowIfNull(newValue);
        int weight = WeighEntry(key, newValue);

        V? replaced = null;
        int oldWeight = 0;
        long now = 0L;
        bool exceedsTolerance = false;
        Node<K, V>? node = _data.Compute(key, (_, n) =>
        {
            if (n == null)
            {
                return null;
            }
            lock (n)
            {
                V? current = n.Value;
                if (current == null
                    || (!ReferenceEquals(current, oldValue) && !oldValue.Equals(current))
                    || (HasExpired(n, now = _ticker.Read()) && !IsComputingAsync(current)))
                {
                    return n; // old value no longer present (or expired); leave it
                }
                oldWeight = n.Weight;
                long oldVarTime = n.VariableTime;
                long varTime = (finalizeCompletion && !IsExpirationDeferred(oldVarTime, now))
                    ? oldVarTime
                    : ExpireAfterUpdate(n, key, newValue, now);
                if (!finalizeCompletion)
                {
                    // Invalidate the refresh (hashing the key can throw) before mutating the node.
                    DiscardRefresh(n.KeyReference);
                }
                n.Value = newValue;
                n.Weight = weight;

                long expirationTime = IsComputingAsync(newValue) ? (now + AsyncExpiry) : now;
                bool writeExceeds = ExceedsWriteTimeTolerance(n, expirationTime);
                bool varExceeds = _expiresVariable && Math.Abs(varTime - oldVarTime) > ExpireTolerance;
                exceedsTolerance = writeExceeds || varExceeds;
                // Reset the write timers only when the reorder is worthwhile; for a completed async
                // future the variable delta always exceeds tolerance, so its wheel timer is rescheduled.
                if (exceedsTolerance)
                {
                    if (_expiresAfterWrite || _refreshAfterWrite) n.WriteTime = expirationTime;
                }
                if (_expiresAfterAccess) n.AccessTime = expirationTime;
                SetVariableTime(n, varTime);
                replaced = current;
            }
            return n;
        });

        if (replaced == null)
        {
            if (node != null)
            {
                ScheduleDrainBuffers(); // e.g. an expired entry is left for maintenance to evict
            }
            return false;
        }

        int weightDifference = weight - oldWeight;
        if (exceedsTolerance || weightDifference != 0)
        {
            AfterWrite(new UpdateTask(this, node!, weightDifference, quietly ? Access.Quiet : Access.Hit));
        }
        else if (!quietly)
        {
            AfterRead(node!, now);
        }
        if (!ReferenceEquals(replaced, newValue))
        {
            NotifyRemoval(key, replaced, RemovalCause.Replaced);
        }
        return true;
    }

    public void Clear()
    {
        // Discard every in-flight refresh, including those loading an absent key, as Caffeine's clear.
        Volatile.Read(ref _refreshes)?.Clear();
        foreach (KeyValuePair<K, V> entry in SnapshotEntries())
        {
            Remove(entry.Key);
        }
    }

    // ----- reads / size / stats (ILocalCache) -----

    public long EstimatedSize => _data.Count;

    public void CleanUp()
    {
        try
        {
            PerformCleanUp();
        }
        catch
        {
            // Maintenance must not surface to the caller (no logger is available).
        }
    }

    /// <summary>
    /// Releases background resources. Cancels any pending proactive-maintenance timer scheduled via a
    /// configured <see cref="IScheduler"/>. Idempotent; safe to call more than once. The cache's data
    /// is left intact and remains readable, but no further proactive maintenance is scheduled.
    /// </summary>
    public void Dispose()
    {
        if (_pacer != null)
        {
            lock (_evictionLock)
            {
                _pacer.Cancel();
            }
        }
    }

    public CacheStats StatsSnapshot() => _statsCounter.Snapshot();

    private IEnumerable<KeyValuePair<K, V>> SnapshotEntries()
    {
        var list = new List<KeyValuePair<K, V>>();
        var e = _data.GetEnumerator();
        while (e.MoveNext())
        {
            V? v = e.Current.Value.Value;
            if (v != null)
            {
                list.Add(new KeyValuePair<K, V>(e.Current.Key, v));
            }
        }
        return list;
    }

    private void NotifyRemoval(K? key, V? value, RemovalCause cause)
    {
        IRemovalListener<K, V>? listener = _removalListener;
        if (listener == null)
        {
            return;
        }
        // Default executor: dispatch via a state-passing work item so no capturing closure is allocated
        // per eviction/replacement.
        if (ReferenceEquals(_executor, ThreadPoolExecutor.Instance))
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

        // Custom executor: the closure lives in a separate method so it is not allocated on entry to the
        // hot NotifyRemoval body (a captured local would hoist the display class ahead of the guards above).
        NotifyRemovalViaExecutor(listener, key, value, cause);
    }

    private void NotifyRemovalViaExecutor(IRemovalListener<K, V> listener, K? key, V? value, RemovalCause cause)
    {
        void Run()
        {
            try { listener.OnRemoval(key, value, cause); }
            catch { /* a misbehaving listener must not disrupt the cache */ }
        }
        try
        {
            _executor.Execute(Run);
        }
        catch
        {
            Run(); // executor rejected the task; run inline so the notification is not lost
        }
    }

    /// <summary>
    /// Clears any in-flight refresh registration for the key. Called on every mutation so a
    /// concurrent write is not shadowed by a stale reload, and so a dropped executor task cannot
    /// leak a token that permanently suppresses future refreshes. A no-op until a refresh has
    /// created the registry.
    /// </summary>
    private void DiscardRefresh(object keyReference)
    {
        Volatile.Read(ref _refreshes)?.Remove(keyReference);
    }

    /// <summary>
    /// <see cref="DiscardRefresh(object)"/> for a key that has no node to supply its key reference;
    /// checks for the registry before boxing a value-type key.
    /// </summary>
    private void DiscardRefreshForKey(K key)
    {
        Volatile.Read(ref _refreshes)?.Remove(key);
    }

    // ===== public ICache<K,V> surface =====

    V? ICache<K, V>.GetIfPresent(K key) => GetIfPresent(key, recordStats: true);

    V? ICache<K, V>.Get(K key, Func<K, V?> mappingFunction) => ComputeIfAbsent(key, mappingFunction, recordStats: true);

    IReadOnlyDictionary<K, V> ICache<K, V>.GetAllPresent(IEnumerable<K> keys) => GetAllPresent(keys);

    void ICache<K, V>.Put(K key, V value) => Put(key, value);

    void ICache<K, V>.PutAll(IReadOnlyDictionary<K, V> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        foreach (KeyValuePair<K, V> entry in map)
        {
            Put(entry.Key, entry.Value);
        }
    }

    void ICache<K, V>.Invalidate(K key) => Remove(key);

    void ICache<K, V>.InvalidateAll(IEnumerable<K> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        foreach (K key in keys)
        {
            Remove(key);
        }
    }

    void ICache<K, V>.InvalidateAll() => Clear();

    long ICache<K, V>.EstimatedSize() => EstimatedSize;

    CacheStats ICache<K, V>.Stats() => StatsSnapshot();

    void ICache<K, V>.CleanUp() => CleanUp();

    // ===== public ILoadingCache<K,V> surface =====

    V? ILoadingCache<K, V>.Get(K key)
    {
        RequireLoader();
        return ComputeIfAbsent(key, _load!, recordStats: true);
    }

    IReadOnlyDictionary<K, V> ILoadingCache<K, V>.GetAll(IEnumerable<K> keys)
    {
        RequireLoader();
        return LocalLoadingCache.GetAll(this, _loader!, _hasLoadAll, _statsCounter, _statsTicker, keys);
    }

    Task<V?> ILoadingCache<K, V>.Refresh(K key)
    {
        ThrowIfKeyNull(key);
        RequireLoader();
        return LocalLoadingCache.Refresh(this, _loader!, _executor, _statsCounter, _statsTicker, key);
    }

    // ===== manual refresh (IRefreshHost) =====

    ConcurrentHashMap<object, object> IRefreshHost<K, V>.Refreshes()
    {
        ConcurrentHashMap<object, object>? refreshes = Volatile.Read(ref _refreshes);
        if (refreshes == null)
        {
            Interlocked.CompareExchange(ref _refreshes, new ConcurrentHashMap<object, object>(), null);
            refreshes = Volatile.Read(ref _refreshes)!;
        }
        return refreshes;
    }

    bool IRefreshHost<K, V>.IsPendingEviction(K key)
    {
        Node<K, V>? node = _data.GetOrDefault(key);
        if (node == null)
        {
            return false;
        }
        bool expired = HasExpired(node, _ticker.Read());
        V? value = node.Value;
        return (value == null) || (expired && !IsComputingAsync(value));
    }

    void IRefreshHost<K, V>.EvictIfPendingEviction(K key)
    {
        Node<K, V>? removed = null;
        V? oldValue = null;
        int oldWeight = 0;
        RemovalCause cause = RemovalCause.Expired;
        _data.ComputeIfPresent(key, (_, n) =>
        {
            lock (n)
            {
                V? value = n.Value;
                if (value == null)
                {
                    cause = RemovalCause.Collected;
                }
                else if (!HasExpired(n, _ticker.Read()) || IsComputingAsync(value))
                {
                    return n; // live: nothing to reap
                }
                // The key's refresh registration is kept: it belongs to the refresh loading the key anew.
                oldValue = value;
                oldWeight = n.Weight;
                removed = n;
                n.Retire();
                return null;
            }
        });
        if (removed != null)
        {
            AfterWrite(new RemovalTask(this, removed));
            _statsCounter.RecordEviction(oldWeight, cause);
            NotifyRemoval(key, oldValue, cause);
        }
    }

    /// <summary>
    /// Commits a manual refresh as Caffeine's <c>RefreshOperation.commit</c> does, through a compute on
    /// the key: an expired entry is first evicted (reported as <see cref="RemovalCause.Expired"/>) and
    /// read as absent; then the reload is installed (a null reload removes the entry) if the refresh
    /// still owns its registration and the entry still holds the value the refresh read. Otherwise the
    /// entry is left as it is, without touching its timestamps, and the reload is reported as
    /// discarded. User callbacks run before the entry is mutated; if one throws for a live entry it is
    /// left unchanged, while an evicted entry is still removed, and the failure is rethrown.
    /// </summary>
    void IRefreshHost<K, V>.CommitManualRefresh(
        K key, object keyReference, RefreshRegistration<V> registration, V? oldValue, V? newValue)
    {
        ConcurrentHashMap<object, object> refreshes = Volatile.Read(ref _refreshes)!;
        Node<K, V>? added = null;
        Node<K, V>? updated = null;
        Node<K, V>? removed = null;
        V? previous = null;
        int oldWeight = 0;
        int newWeight = 0;
        long now = 0L;
        RemovalCause? cause = null;
        bool discard = false;
        bool exceedsTolerance = false;
        ExceptionDispatchInfo? failure = null;

        Node<K, V>? node = _data.Compute(key, (k, n) =>
        {
            // Read under the bin lock, which every write to the key holds when it discards the refresh.
            bool owned = ReferenceEquals(refreshes.GetOrDefault(keyReference), registration);
            if (n == null)
            {
                if (owned && (oldValue == null) && (newValue != null))
                {
                    now = _ticker.Read();
                    newWeight = WeighEntry(key, newValue);
                    Node<K, V> created = NodeFactory.Create(_nodeFeatures, k, newValue, newWeight, now);
                    SetVariableTime(created, ExpireAfterCreate(key, newValue, now));
                    refreshes.Remove(keyReference, registration);
                    added = created;
                    return created;
                }
                discard = !owned || (oldValue != null);
                if (owned)
                {
                    refreshes.Remove(keyReference, registration);
                }
                return null;
            }

            lock (n)
            {
                previous = n.Value;
                oldWeight = n.Weight;
                now = _ticker.Read();
                if (previous == null)
                {
                    cause = RemovalCause.Collected;
                }
                else if (HasExpired(n, now) && !IsComputingAsync(previous))
                {
                    cause = RemovalCause.Expired;
                }
                V? currentValue = (cause == null) ? previous : null;

                if (!owned || !ReferenceEquals(currentValue, oldValue))
                {
                    // Superseded: keep the entry (an evicted one is removed) and drop the reload.
                    discard = !ReferenceEquals(currentValue, newValue);
                    if (owned)
                    {
                        refreshes.Remove(keyReference, registration);
                    }
                    if (cause == null)
                    {
                        return n;
                    }
                    removed = n;
                    n.Retire();
                    return null;
                }

                if (newValue == null)
                {
                    cause ??= RemovalCause.Explicit;
                    refreshes.Remove(keyReference, registration);
                    removed = n;
                    n.Retire();
                    return null;
                }

                try
                {
                    // Evaluate the user callbacks before mutating, so a throw leaves the node untouched.
                    newWeight = WeighEntry(key, newValue);
                    long varTime = (cause == null)
                        ? ExpireAfterUpdate(n, key, newValue, now)
                        : ExpireAfterCreate(key, newValue, now);
                    refreshes.Remove(keyReference, registration);

                    exceedsTolerance = ExceedsWriteTimeTolerance(n, now)
                        || (_expiresVariable && Math.Abs(varTime - n.VariableTime) > ExpireTolerance);
                    n.Value = newValue;
                    n.Weight = newWeight;
                    if ((cause != null) || exceedsTolerance)
                    {
                        if (_expiresAfterWrite || _refreshAfterWrite) n.WriteTime = now;
                    }
                    if (_expiresAfterAccess) n.AccessTime = now;
                    SetVariableTime(n, varTime);
                    if ((cause == null) && !ReferenceEquals(previous, newValue))
                    {
                        cause = RemovalCause.Replaced;
                    }
                    updated = n;
                    return n;
                }
                catch (Exception e)
                {
                    if (cause == null)
                    {
                        throw;
                    }
                    // The evicted entry is removed even though its replacement could not be installed.
                    failure = ExceptionDispatchInfo.Capture(e);
                    refreshes.Remove(keyReference, registration);
                    removed = n;
                    n.Retire();
                    return null;
                }
            }
        });

        if (cause == RemovalCause.Replaced)
        {
            NotifyRemoval(key, previous, RemovalCause.Replaced);
        }
        else if (cause != null)
        {
            if (cause != RemovalCause.Explicit)
            {
                _statsCounter.RecordEviction(oldWeight, cause.Value);
            }
            NotifyRemoval(key, previous, cause.Value);
        }

        if (removed != null)
        {
            AfterWrite(new RemovalTask(this, removed));
        }
        else if (added != null)
        {
            AfterWrite(new AddTask(this, added, newWeight));
        }
        else if (updated != null)
        {
            int weightDifference = newWeight - oldWeight;
            bool reload = (cause == RemovalCause.Expired) || (cause == RemovalCause.Collected);
            if (exceedsTolerance || (weightDifference != 0) || (_evicts && reload))
            {
                AfterWrite(new UpdateTask(this, updated, weightDifference, reload ? Access.Reload : Access.Hit));
            }
            else
            {
                AfterRead(updated, now);
            }
        }

        if (discard && (newValue != null))
        {
            NotifyRemoval(key, newValue, (node == null) ? RemovalCause.Explicit : RemovalCause.Replaced);
        }
        failure?.Throw();
    }

    private void RequireLoader()
    {
        if (_loader == null)
        {
            throw new InvalidOperationException("this cache was built without a loader");
        }
    }
}

/// <summary>
/// Work that starts once a computation's value is published (see <c>BoundedLocalCache.ComputeIfAbsent</c>).
/// </summary>
internal interface IInsertionCallback<V>
{
    /// <summary>The value to install: an in-flight future (read under the map's lock).</summary>
    V Placeholder { get; }

    /// <summary>Runs outside the map's lock, before the insertion's policy work; must not throw.</summary>
    void OnInserted();

    /// <summary>
    /// Runs after <see cref="OnInserted"/> if the inserted async future completed with a value by then,
    /// so the insertion finalized its weight and expiration itself (or found the entry changed, removed
    /// or expired) and its completion must not finalize the entry again. <paramref name="succeeded"/> is
    /// false if a user callback threw, so the completion removes the entry and records a load failure
    /// instead; must not throw.
    /// </summary>
    void OnFinalized(bool succeeded);
}

/// <summary>What an access records beyond the reorder.</summary>
internal enum Access
{
    /// <summary>The sketch observes the key and the climber's sample earns a hit.</summary>
    Hit,

    /// <summary>
    /// The sketch observes the key and the climber's sample takes the miss an insertion would have
    /// recorded (an expired entry reloaded in place).
    /// </summary>
    Reload,

    /// <summary>Neither the sketch nor the climber observes the access; only the reorder applies.</summary>
    Quiet,
}

internal static class AccessExtensions
{
    /// <summary>Returns whether the admission filter observes the key.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool RecordsUsage(this Access access) => access != Access.Quiet;

    /// <summary>Returns whether the climber's sample earns a hit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool RecordsHit(this Access access) => access == Access.Hit;

    /// <summary>Returns whether the climber's sample takes the miss an insertion would have recorded.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool RecordsMiss(this Access access) => access == Access.Reload;
}
