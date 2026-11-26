# Espresso

An in-memory caching library for .NET — a faithful port of
[Caffeine](https://github.com/ben-manes/caffeine).

## Install

```sh
dotnet add package Espresso.Caching
```

## Quick start

```csharp
using Espresso;

ICache<string, string> cache = Espresso.NewBuilder<string, string>()
    .MaximumSize(10_000)
    .ExpireAfterWrite(TimeSpan.FromMinutes(5))
    .RecordStats()
    .Build();

cache.Put("hello", "world");
string? value = cache.GetIfPresent("hello");

// Compute-on-miss: the factory runs at most once per key, atomically.
string computed = cache.Get("key", k => Load(k))!;
```

## Coalescing bulk loads

`CoalescingBulkLoader<K, V>` is an `IAsyncCacheLoader<K, V>` that turns many independent single-key
misses into one bulk call (the DataLoader pattern): the keys requested by concurrent `Get`s within a
short window are collected into a batch, and the batch is loaded with one call to your bulk function.

```csharp
using Espresso;

var loader = new CoalescingBulkLoader<int, User>(
    async (ids, ct) => await db.GetUsersAsync(ids, ct), // IReadOnlyCollection<int> -> IReadOnlyDictionary<int, User>
    maxBatchSize: 100,                                  // flush as soon as 100 distinct keys are waiting
    maxDelay: TimeSpan.FromMilliseconds(2));            // ...or 2 ms after the batch's first key

IAsyncLoadingCache<int, User> users = Cache.NewBuilder<int, User>()
    .MaximumSize(10_000)
    .BuildAsync(loader);

// Up to 100 concurrent misses issued within 2 ms share one call to db.GetUsersAsync.
User?[] team = await Task.WhenAll(teamIds.Select(id => users.Get(id)));
```

- A key missing from the bulk result completes with `null` (the cache removes it and records a load
  failure); keys that were not requested are ignored. Duplicate keys within a batch are loaded once.
- If the bulk call throws, faults or is canceled, every key of that batch fails with that error; later
  batches are unaffected.
- `GetAll` calls the bulk function directly (in chunks of `maxBatchSize`), without waiting.
- Refresh-after-write reloads are batched too.
- `maxConcurrentBatches` (default unlimited) caps the bulk calls in flight; further batches wait.
- `maxDelay: TimeSpan.Zero` flushes on the next thread-pool turn: it groups a concurrent burst, but only
  opportunistically, so a small positive delay batches more reliably.
- Caveats: each load may wait up to `maxDelay` longer; timers are only as precise as the system timer
  (about 1 ms on Linux and macOS, about 15 ms on Windows); the key `comparer` (default
  `EqualityComparer<K>.Default`) must match the cache's key equality; the bulk function runs without
  the callers' `ExecutionContext` (it serves many callers, so it does not see their `AsyncLocal`s).
- The cache does not dispose its loader. `Dispose` flushes the pending batch at once; `DisposeAsync` also
  waits for outstanding bulk calls.

## Acknowledgements

Espresso is a port of [Caffeine](https://github.com/ben-manes/caffeine) by Ben Manes. The eviction
policy, timer wheel, and frequency sketch follow its design closely.

## License

[MIT](LICENSE)
