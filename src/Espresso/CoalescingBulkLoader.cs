using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Espresso;

/// <summary>
/// An <see cref="IAsyncCacheLoader{K,V}"/> that coalesces independent single-key loads into bulk
/// loads: the misses of many concurrent <see cref="IAsyncLoadingCache{K,V}.Get(K)"/> calls that arrive
/// within a short window are served by one call to a bulk function, turning N remote lookups into one.
/// It is a loader decorator; the cache itself is unchanged.
/// <para>
/// <b>Batching.</b> <see cref="AsyncLoad"/> and <see cref="AsyncReload"/> add the key to the current
/// pending batch and return a task for its value. A batch is flushed when it holds
/// <c>maxBatchSize</c> distinct keys (on the thread pool, never synchronously inside
/// <see cref="AsyncLoad"/>) or <c>maxDelay</c> after its first key arrived, whichever comes first.
/// A <c>maxDelay</c> of <see cref="TimeSpan.Zero"/> flushes on the next thread-pool turn, which still
/// groups a concurrent burst but only opportunistically (an idle pool may flush after a few keys); a
/// small positive delay batches more reliably. Keys are de-duplicated within a batch with the
/// loader's comparer, and every caller waiting on a key observes the same outcome. Refresh-after-write
/// reloads go through the same batches, so stale entries are reloaded in bulk as well.
/// </para>
/// <para>
/// <b>Outcomes.</b> Each key completes with the value the bulk function returned for it, or with
/// <c>null</c> if the result has no entry for it (the cache then removes the entry and records a load
/// failure). Keys in the result that were not requested are ignored. If the bulk function throws,
/// returns a <c>null</c> task or a <c>null</c> dictionary, or its task faults or is canceled, every key of
/// that batch fails the same way; later batches are unaffected.
/// </para>
/// <para>
/// <b>Bulk loads.</b> <see cref="AsyncLoadAll"/> (which the cache uses for
/// <see cref="IAsyncLoadingCache{K,V}.GetAll"/>) does not wait for a batch: it de-duplicates the keys
/// and calls the bulk function at once, in chunks of at most <c>maxBatchSize</c> keys, and returns the
/// merged results unfiltered (so the cache also stores any extra entries, as for any loader).
/// </para>
/// <para>
/// <b>Concurrency.</b> At most <c>maxConcurrentBatches</c> bulk calls (batches and
/// <see cref="AsyncLoadAll"/> chunks together) are in flight at once; further ones wait in FIFO order
/// for a slot. A flushed batch's bulk function runs on a thread-pool thread without the callers'
/// <see cref="ExecutionContext"/> (it serves many callers), so it does not see their
/// <see cref="AsyncLocal{T}"/> values; the pending timers do not capture it either.
/// </para>
/// <para>
/// <b>Caveats.</b> A load waits up to <c>maxDelay</c> longer than it otherwise would, and timers are
/// only as precise as the system timer (about 1 ms on Linux and macOS, about 15 ms on Windows). One
/// failing bulk call fails every key of its batch. The comparer must agree with the cache's key
/// equality (the cache uses <see cref="EqualityComparer{T}.Default"/>), or keys the cache considers
/// distinct may be merged, and vice versa.
/// </para>
/// <para>
/// <b>Lifetime.</b> The cache does not own its loader. Disposing the loader flushes the pending batch at
/// once; <see cref="DisposeAsync"/> also waits until every outstanding bulk call has completed and all
/// of its callers have been completed. Loads requested after disposal throw
/// <see cref="ObjectDisposedException"/>.
/// </para>
/// </summary>
/// <example>
/// <code>
/// var loader = new CoalescingBulkLoader&lt;int, User&gt;(
///     async (ids, ct) =&gt; await db.GetUsersAsync(ids, ct),
///     maxBatchSize: 100,
///     maxDelay: TimeSpan.FromMilliseconds(2));
/// IAsyncLoadingCache&lt;int, User&gt; users = Cache.NewBuilder&lt;int, User&gt;()
///     .MaximumSize(10_000)
///     .BuildAsync(loader);
/// </code>
/// </example>
/// <typeparam name="K">the key type</typeparam>
/// <typeparam name="V">the value type (reference types only)</typeparam>
public sealed class CoalescingBulkLoader<K, V> : IAsyncCacheLoader<K, V>, IDisposable, IAsyncDisposable
    where K : notnull
    where V : class
{
    private readonly Func<IReadOnlyCollection<K>, CancellationToken, Task<IReadOnlyDictionary<K, V>>> _bulkLoad;
    private readonly int _maxBatchSize;
    private readonly TimeSpan _maxDelay;
    private readonly int _maxConcurrentBatches;
    private readonly IEqualityComparer<K> _comparer;
    private readonly IScheduler _scheduler;

    // Guards every field below and each batch's key table until the batch is flushed. It is only held for
    // a few dictionary and queue operations, never while user code (bulk function, scheduler) runs.
    private readonly object _lock = new();
    private Batch? _pending;
    private readonly Queue<Job> _queued = new();
    private int _running;
    private int _outstanding;
    private volatile bool _disposed;
    private TaskCompletionSource? _drained;

    /// <summary>Creates a loader that coalesces single-key loads into calls to <paramref name="bulkLoad"/>.</summary>
    /// <param name="bulkLoad">
    /// loads the values of a read-only collection of distinct keys (never empty, at most
    /// <paramref name="maxBatchSize"/> keys); a key absent from the result has no value. It may run
    /// concurrently with itself (up to <paramref name="maxConcurrentBatches"/> calls). Coalesced batches
    /// pass <see cref="CancellationToken.None"/>; <see cref="AsyncLoadAll"/> passes its caller's token.
    /// </param>
    /// <param name="maxBatchSize">the most distinct keys per bulk call; a full batch is flushed at once.</param>
    /// <param name="maxDelay">
    /// how long the first key of a batch waits for others before the batch is flushed;
    /// <see cref="TimeSpan.Zero"/> flushes on the next thread-pool turn.
    /// </param>
    /// <param name="maxConcurrentBatches">the most bulk calls in flight at once; further ones wait.</param>
    /// <param name="comparer">
    /// the key equality used to de-duplicate a batch (default <see cref="EqualityComparer{T}.Default"/>);
    /// it should match the cache's.
    /// </param>
    /// <param name="scheduler">
    /// schedules the <paramref name="maxDelay"/> flushes (default <see cref="Schedulers.System"/>);
    /// <see cref="Schedulers.Disabled"/> is not allowed.
    /// </param>
    public CoalescingBulkLoader(
        Func<IReadOnlyCollection<K>, CancellationToken, Task<IReadOnlyDictionary<K, V>>> bulkLoad,
        int maxBatchSize,
        TimeSpan maxDelay,
        int maxConcurrentBatches = int.MaxValue,
        IEqualityComparer<K>? comparer = null,
        IScheduler? scheduler = null)
    {
        ArgumentNullException.ThrowIfNull(bulkLoad);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBatchSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDelay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrentBatches);
        if (scheduler is DisabledScheduler)
        {
            throw new ArgumentException("A disabled scheduler would never flush a batch by delay", nameof(scheduler));
        }
        _bulkLoad = bulkLoad;
        _maxBatchSize = maxBatchSize;
        _maxDelay = maxDelay;
        _maxConcurrentBatches = maxConcurrentBatches;
        _comparer = comparer ?? EqualityComparer<K>.Default;
        _scheduler = scheduler ?? Schedulers.System;
    }

    /// <summary>
    /// Creates a loader that coalesces single-key loads into calls to <paramref name="bulkLoad"/>; see
    /// the primary constructor for the parameters.
    /// </summary>
    public CoalescingBulkLoader(
        Func<IReadOnlyCollection<K>, Task<IReadOnlyDictionary<K, V>>> bulkLoad,
        int maxBatchSize,
        TimeSpan maxDelay,
        int maxConcurrentBatches = int.MaxValue,
        IEqualityComparer<K>? comparer = null,
        IScheduler? scheduler = null)
        : this(Adapt(bulkLoad), maxBatchSize, maxDelay, maxConcurrentBatches, comparer, scheduler)
    {
    }

    /// <summary>
    /// Creates a loader that coalesces single-key loads into calls to
    /// <paramref name="loader"/>'s <see cref="IAsyncCacheLoader{K,V}.AsyncLoadAll"/> (which should be a
    /// true bulk implementation); see the primary constructor for the other parameters.
    /// </summary>
    public CoalescingBulkLoader(
        IAsyncCacheLoader<K, V> loader,
        int maxBatchSize,
        TimeSpan maxDelay,
        int maxConcurrentBatches = int.MaxValue,
        IEqualityComparer<K>? comparer = null,
        IScheduler? scheduler = null)
        : this(Adapt(loader), maxBatchSize, maxDelay, maxConcurrentBatches, comparer, scheduler)
    {
    }

    private static Func<IReadOnlyCollection<K>, CancellationToken, Task<IReadOnlyDictionary<K, V>>> Adapt(
        Func<IReadOnlyCollection<K>, Task<IReadOnlyDictionary<K, V>>> bulkLoad)
    {
        ArgumentNullException.ThrowIfNull(bulkLoad);
        return (keys, _) => bulkLoad(keys);
    }

    private static Func<IReadOnlyCollection<K>, CancellationToken, Task<IReadOnlyDictionary<K, V>>> Adapt(
        IAsyncCacheLoader<K, V> loader)
    {
        ArgumentNullException.ThrowIfNull(loader);
        return loader.AsyncLoadAll;
    }

    /// <summary>
    /// Adds <paramref name="key"/> to the pending batch and returns a task for its value: the value the
    /// bulk load returns for it, <c>null</c> if it returns none, or the bulk load's failure. Canceling
    /// <paramref name="cancellationToken"/> cancels only this task, and drops the key from its batch if
    /// the batch has not been flushed yet and no other caller waits on the key.
    /// </summary>
    /// <exception cref="ObjectDisposedException">the loader has been disposed.</exception>
    public Task<V?> AsyncLoad(K key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<V?>(cancellationToken);
        }
        ObjectDisposedException.ThrowIf(_disposed, this);

        var waiter = new Waiter(this, key);
        if (cancellationToken.CanBeCanceled)
        {
            // Registered before the waiter is published, so the completion can read it without a race.
            waiter.Registration = cancellationToken.UnsafeRegister(
                static (state, token) => ((Waiter)state!).Cancel(token), waiter);
        }

        Batch? created = null;
        Batch? full = null;
        bool start = false;
        bool disposed = false;
        try
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    disposed = true;
                }
                else if (!waiter.Task.IsCompleted) // not canceled while registering
                {
                    Batch? batch = _pending;
                    if (batch == null)
                    {
                        // Published only once it holds the key, so a throwing comparer cannot leave an
                        // unarmed batch behind.
                        batch = new Batch(this);
                        batch.Add(waiter);
                        _pending = created = batch;
                    }
                    else
                    {
                        batch.Add(waiter);
                    }
                    if (batch.Count >= _maxBatchSize)
                    {
                        _pending = null;
                        batch.Closed = true;
                        full = batch;
                        start = TryAcquireLocked(batch);
                    }
                }
            }
        }
        catch
        {
            waiter.Registration.Unregister();
            throw;
        }

        if (disposed)
        {
            waiter.Registration.Unregister();
            throw new ObjectDisposedException(GetType().FullName);
        }
        if (full != null)
        {
            full.CancelTimer();
            if (start)
            {
                Dispatch(full);
            }
        }
        else if (created != null)
        {
            Arm(created);
        }
        return waiter.Task;
    }

    /// <summary>Reloads <paramref name="key"/> through the same batches as <see cref="AsyncLoad"/>.</summary>
    public Task<V?> AsyncReload(K key, V oldValue, CancellationToken cancellationToken)
        => AsyncLoad(key, cancellationToken);

    /// <summary>
    /// Loads <paramref name="keys"/> without waiting for a batch: the distinct keys are passed to the bulk
    /// function at once, in chunks of at most <c>maxBatchSize</c> keys (each chunk subject to
    /// <c>maxConcurrentBatches</c>), and the chunks' results are merged unfiltered. Fails if any chunk
    /// fails. An empty key collection completes with an empty result without calling the bulk function.
    /// </summary>
    /// <exception cref="ObjectDisposedException">the loader has been disposed.</exception>
    public Task<IReadOnlyDictionary<K, V>> AsyncLoadAll(
        IReadOnlyCollection<K> keys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyDictionary<K, V>>(cancellationToken);
        }
        ObjectDisposedException.ThrowIf(_disposed, this);

        var chunks = new List<ChunkJob>();
        var seen = new HashSet<K>(keys.Count, _comparer);
        List<K>? chunk = null;
        foreach (K key in keys)
        {
            if (key is null)
            {
                throw new ArgumentNullException(nameof(keys), "A requested key is null");
            }
            if (seen.Add(key))
            {
                chunk ??= new List<K>(Math.Min(_maxBatchSize, keys.Count));
                chunk.Add(key);
                if (chunk.Count == _maxBatchSize)
                {
                    chunks.Add(new ChunkJob(this, chunk, cancellationToken));
                    chunk = null;
                }
            }
        }
        if (chunk != null)
        {
            chunks.Add(new ChunkJob(this, chunk, cancellationToken));
        }
        if (chunks.Count == 0)
        {
            return Task.FromResult<IReadOnlyDictionary<K, V>>(new Dictionary<K, V>(_comparer));
        }

        // Admitted atomically: either every chunk is submitted, or none (the loader was disposed). The call
        // itself also counts as outstanding until its result task completes.
        bool[] start = new bool[chunks.Count];
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _outstanding++;
            for (int i = 0; i < chunks.Count; i++)
            {
                start[i] = TryAcquireLocked(chunks[i]);
            }
        }

        // Cancels the results at once, even of chunks still queued for a slot; a queued chunk releases its
        // slot when it runs.
        CancellationTokenRegistration registration = cancellationToken.UnsafeRegister(static (state, token) =>
        {
            foreach (ChunkJob job in (List<ChunkJob>)state!)
            {
                job.Cancel(token);
            }
        }, chunks);
        for (int i = 0; i < chunks.Count; i++)
        {
            if (start[i])
            {
                chunks[i].Run(); // a direct bulk call, as the caller asked for these keys now
            }
        }

        Task<IReadOnlyDictionary<K, V>> result = (chunks.Count == 1) ? chunks[0].ResultTask : Merge(chunks, _comparer);
        result.ContinueWith(t =>
        {
            _ = t.Exception; // observed: a caller that dropped its task must not raise UnobservedTaskException
            registration.Unregister();
            Untrack();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return result;
    }

    private static async Task<IReadOnlyDictionary<K, V>> Merge(List<ChunkJob> chunks, IEqualityComparer<K> comparer)
    {
        var tasks = new Task<IReadOnlyDictionary<K, V>>[chunks.Count];
        for (int i = 0; i < tasks.Length; i++)
        {
            tasks[i] = chunks[i].ResultTask;
        }
        IReadOnlyDictionary<K, V>[] results = await Task.WhenAll(tasks).ConfigureAwait(false);
        int count = 0;
        foreach (IReadOnlyDictionary<K, V> result in results)
        {
            count += result.Count;
        }
        var merged = new Dictionary<K, V>(count, comparer);
        foreach (IReadOnlyDictionary<K, V> result in results)
        {
            foreach (KeyValuePair<K, V> entry in result)
            {
                merged[entry.Key] = entry.Value;
            }
        }
        return merged;
    }

    /// <summary>
    /// Flushes the pending batch at once and rejects further loads. Outstanding bulk calls keep running
    /// and complete their callers; use <see cref="DisposeAsync"/> to wait for them.
    /// </summary>
    public void Dispose()
    {
        Batch? pending;
        bool start = false;
        TaskCompletionSource? drained = null;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pending = _pending;
            _pending = null;
            if (pending != null)
            {
                pending.Closed = true;
                start = TryAcquireLocked(pending);
            }
            if (_outstanding == 0)
            {
                drained = _drained;
            }
        }
        if (pending != null)
        {
            pending.CancelTimer();
            if (start)
            {
                Dispatch(pending);
            }
        }
        drained?.TrySetResult();
    }

    /// <summary>
    /// Flushes the pending batch at once, rejects further loads, and completes when every outstanding
    /// bulk call has completed and its callers have been completed.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        lock (_lock)
        {
            return new ValueTask(_drained!.Task);
        }
    }

    /// <summary>Starts the flush timer of a new batch.</summary>
    private void Arm(Batch batch)
    {
        if (_maxDelay == TimeSpan.Zero)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static b => b.OnTimer(), batch, preferLocal: false);
            return;
        }
        IScheduledFuture future;
        try
        {
            if (ExecutionContext.IsFlowSuppressed())
            {
                future = _scheduler.Schedule(ThreadPoolExecutor.Instance, batch.OnTimer, _maxDelay);
            }
            else
            {
                // The timer would otherwise capture the first caller's context and keep it alive.
                using (ExecutionContext.SuppressFlow())
                {
                    future = _scheduler.Schedule(ThreadPoolExecutor.Instance, batch.OnTimer, _maxDelay);
                }
            }
        }
        catch
        {
            // Without a timer the batch could wait forever: flush it now instead.
            ThreadPool.UnsafeQueueUserWorkItem(static b => b.OnTimer(), batch, preferLocal: false);
            return;
        }
        batch.SetTimer(future);
    }

    /// <summary>Takes a bulk-call slot for <paramref name="job"/>, or queues it; under <see cref="_lock"/>.</summary>
    private bool TryAcquireLocked(Job job)
    {
        _outstanding++;
        if (_running < _maxConcurrentBatches)
        {
            _running++;
            return true;
        }
        _queued.Enqueue(job);
        return false;
    }

    /// <summary>Releases a finished job's slot to the next queued job, if any.</summary>
    private void Release()
    {
        Job? next;
        lock (_lock)
        {
            if (!_queued.TryDequeue(out next))
            {
                _running--;
            }
        }
        if (next != null)
        {
            Dispatch(next);
        }
        Untrack();
    }

    /// <summary>Ends an outstanding job or <see cref="AsyncLoadAll"/> call, completing a pending drain.</summary>
    private void Untrack()
    {
        TaskCompletionSource? drained = null;
        lock (_lock)
        {
            _outstanding--;
            if (_disposed && (_outstanding == 0))
            {
                drained = _drained;
            }
        }
        drained?.TrySetResult();
    }

    private static void Dispatch(Job job)
        => ThreadPool.UnsafeQueueUserWorkItem(static j => j.Run(), job, preferLocal: false);

    private static Exception NullTaskError()
        => new InvalidOperationException("The bulk load function returned a null task");

    private static Exception NullResultError()
        => new InvalidOperationException("The bulk load function returned a null dictionary");

    /// <summary>A bulk call that holds one of the <c>maxConcurrentBatches</c> slots while it runs.</summary>
    private abstract class Job
    {
        public abstract void Run();
    }

    /// <summary>
    /// A batch of coalesced single-key loads. Each distinct key maps to the chain of waiters for it.
    /// Until flushed, the table is guarded by the loader's lock; afterwards it is immutable.
    /// </summary>
    private sealed class Batch : Job
    {
        private readonly CoalescingBulkLoader<K, V> _owner;
        private readonly Dictionary<K, Waiter> _keys;
        private IScheduledFuture? _timer;

        public Batch(CoalescingBulkLoader<K, V> owner)
        {
            _owner = owner;
            _keys = new Dictionary<K, Waiter>(Math.Min(owner._maxBatchSize, 16), owner._comparer);
        }

        /// <summary>No longer accepts keys (it is full, timed out, or the loader was disposed).</summary>
        public volatile bool Closed;

        /// <summary>The bulk call has taken its keys; written under the loader's lock.</summary>
        public bool Flushed;

        public int Count => _keys.Count;

        /// <summary>Adds a waiter for its key; under the loader's lock.</summary>
        public void Add(Waiter waiter)
        {
            ref Waiter? head = ref CollectionsMarshal.GetValueRefOrAddDefault(_keys, waiter.Key, out bool exists);
            if (exists)
            {
                waiter.Next = head!.Next;
                head.Next = waiter;
            }
            else
            {
                head = waiter;
            }
            waiter.Batch = this;
        }

        /// <summary>Removes a canceled waiter, and its key if no one else waits on it; under the lock.</summary>
        public void Remove(Waiter waiter)
        {
            ref Waiter head = ref CollectionsMarshal.GetValueRefOrNullRef(_keys, waiter.Key);
            if (Unsafe.IsNullRef(ref head))
            {
                return;
            }
            if (ReferenceEquals(head, waiter))
            {
                if (waiter.Next == null)
                {
                    _keys.Remove(waiter.Key);
                }
                else
                {
                    head = waiter.Next;
                }
            }
            else
            {
                for (Waiter w = head; w.Next != null; w = w.Next)
                {
                    if (ReferenceEquals(w.Next, waiter))
                    {
                        w.Next = waiter.Next;
                        break;
                    }
                }
            }
            waiter.Batch = null;
        }

        public void SetTimer(IScheduledFuture timer)
        {
            Volatile.Write(ref _timer, timer);
            if (Closed)
            {
                timer.Cancel(); // closed while arming; firing would be a no-op anyway
            }
        }

        public void CancelTimer() => Volatile.Read(ref _timer)?.Cancel();

        /// <summary>The delay elapsed: closes the batch and runs it here if a slot is free.</summary>
        public void OnTimer()
        {
            bool start;
            lock (_owner._lock)
            {
                if (Closed)
                {
                    return;
                }
                Closed = true;
                if (ReferenceEquals(_owner._pending, this))
                {
                    _owner._pending = null;
                }
                start = _owner.TryAcquireLocked(this);
            }
            if (start)
            {
                Run();
            }
        }

        public override void Run()
        {
            lock (_owner._lock)
            {
                Flushed = true;
            }
            if (_keys.Count == 0)
            {
                _owner.Release(); // every waiter was canceled before the flush
                return;
            }

            Task<IReadOnlyDictionary<K, V>>? task;
            try
            {
                task = _owner._bulkLoad(_keys.Keys, CancellationToken.None);
            }
            catch (OperationCanceledException e)
            {
                Cancel(e.CancellationToken);
                _owner.Release();
                return;
            }
            catch (Exception e)
            {
                Fail(new[] { e });
                _owner.Release();
                return;
            }
            if (task == null)
            {
                Fail(new[] { NullTaskError() });
                _owner.Release();
                return;
            }
            if (task.IsCompleted)
            {
                Complete(task);
            }
            else
            {
                task.ContinueWith(static (t, state) => ((Batch)state!).Complete(t), this,
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        private void Complete(Task<IReadOnlyDictionary<K, V>> task)
        {
            try
            {
                if (task.IsFaulted)
                {
                    Fail(task.Exception!.InnerExceptions);
                }
                else if (task.IsCanceled)
                {
                    CancellationToken token = default;
                    try
                    {
                        task.GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException e)
                    {
                        token = e.CancellationToken;
                    }
                    Cancel(token);
                }
                else if (task.Result is not { } result)
                {
                    Fail(new[] { NullResultError() });
                }
                else
                {
                    foreach (KeyValuePair<K, Waiter> entry in _keys)
                    {
                        V? value;
                        try
                        {
                            value = result.TryGetValue(entry.Key, out V? found) ? found : null;
                        }
                        catch (Exception e)
                        {
                            for (Waiter? w = entry.Value; w != null; w = w.Next)
                            {
                                w.CompleteFaulted(new[] { e });
                            }
                            continue;
                        }
                        for (Waiter? w = entry.Value; w != null; w = w.Next)
                        {
                            w.Complete(value);
                        }
                    }
                }
            }
            finally
            {
                _owner.Release();
            }
        }

        private void Cancel(CancellationToken token)
        {
            foreach (Waiter head in _keys.Values)
            {
                for (Waiter? w = head; w != null; w = w.Next)
                {
                    w.CompleteCanceled(token);
                }
            }
        }

        private void Fail(IReadOnlyCollection<Exception> errors)
        {
            foreach (Waiter head in _keys.Values)
            {
                for (Waiter? w = head; w != null; w = w.Next)
                {
                    w.CompleteFaulted(errors);
                }
            }
        }
    }

    /// <summary>One caller's pending load of a key.</summary>
    private sealed class Waiter : TaskCompletionSource<V?>
    {
        private readonly CoalescingBulkLoader<K, V> _owner;

        public Waiter(CoalescingBulkLoader<K, V> owner, K key)
            : base(TaskCreationOptions.RunContinuationsAsynchronously)
        {
            _owner = owner;
            Key = key;
        }

        public K Key { get; }

        /// <summary>The next waiter for the same key in the batch.</summary>
        public Waiter? Next;

        /// <summary>The batch the waiter is queued in; guarded by the loader's lock.</summary>
        public Batch? Batch;

        public CancellationTokenRegistration Registration;

        public void Cancel(CancellationToken token)
        {
            // Completed under the lock, so AsyncLoad cannot enqueue a waiter whose cancellation is under
            // way; its continuations run asynchronously.
            lock (_owner._lock)
            {
                if (Batch is { Flushed: false } batch)
                {
                    batch.Remove(this);
                }
                TrySetCanceled(token);
            }
        }

        public void Complete(V? value)
        {
            if (TrySetResult(value))
            {
                Registration.Unregister();
            }
        }

        public void CompleteCanceled(CancellationToken token)
        {
            if (TrySetCanceled(token))
            {
                Registration.Unregister();
            }
        }

        public void CompleteFaulted(IEnumerable<Exception> errors)
        {
            if (TrySetException(errors))
            {
                _ = Task.Exception; // observed: a caller that dropped its task must not raise UnobservedTaskException
                Registration.Unregister();
            }
        }
    }

    /// <summary>A direct chunk of an <see cref="AsyncLoadAll"/> call.</summary>
    private sealed class ChunkJob : Job
    {
        private readonly CoalescingBulkLoader<K, V> _owner;
        private readonly List<K> _keys;
        private readonly CancellationToken _cancellationToken;
        private readonly TaskCompletionSource<IReadOnlyDictionary<K, V>> _result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ChunkJob(CoalescingBulkLoader<K, V> owner, List<K> keys, CancellationToken cancellationToken)
        {
            _owner = owner;
            _keys = keys;
            _cancellationToken = cancellationToken;
        }

        public Task<IReadOnlyDictionary<K, V>> ResultTask => _result.Task;

        /// <summary>Cancels the chunk's result; its slot is released only once the job runs or completes.</summary>
        public void Cancel(CancellationToken token) => _result.TrySetCanceled(token);

        public override void Run()
        {
            if (_cancellationToken.IsCancellationRequested)
            {
                _result.TrySetCanceled(_cancellationToken);
                _owner.Release();
                return;
            }
            Task<IReadOnlyDictionary<K, V>>? task;
            try
            {
                task = _owner._bulkLoad(_keys, _cancellationToken) ?? throw NullTaskError();
            }
            catch (OperationCanceledException e)
            {
                _result.TrySetCanceled(e.CancellationToken);
                _owner.Release();
                return;
            }
            catch (Exception e)
            {
                _result.TrySetException(e);
                _owner.Release();
                return;
            }
            task.ContinueWith(static (t, state) =>
            {
                var job = (ChunkJob)state!;
                try
                {
                    if (t.IsFaulted)
                    {
                        job._result.TrySetException(t.Exception!.InnerExceptions);
                    }
                    else if (t.IsCanceled)
                    {
                        try
                        {
                            t.GetAwaiter().GetResult();
                        }
                        catch (OperationCanceledException e)
                        {
                            job._result.TrySetCanceled(e.CancellationToken);
                        }
                    }
                    else if (t.Result is { } result)
                    {
                        job._result.TrySetResult(result);
                    }
                    else
                    {
                        job._result.TrySetException(NullResultError());
                    }
                }
                finally
                {
                    job._owner.Release();
                }
            }, this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
