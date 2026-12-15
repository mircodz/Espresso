using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Espresso.Internal;
using Xunit;

namespace Espresso.Tests;

public sealed class ConcurrentHashMapTest
{
    private static ConcurrentHashMap<int, string> NewMap(int cap = 16) => new(cap);

    // concurrent inserts of DISTINCT keys starting from a tiny table force many resizes.
    // A writer following a ForwardingNode must not lose its write into the half-built new table.
    // After joining, every key must be present and Count must equal the exact insert total.
    [Fact]
    public void ConcurrentInsertsDuringManyResizes_NoLostEntries()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            var map = new ConcurrentHashMap<int, string>(2); // start tiny -> many resizes
            const int threads = 8;
            const int perThread = 20_000;

            Parallel.For(0, threads, t =>
            {
                int baseKey = t * perThread;
                for (int i = 0; i < perThread; i++)
                {
                    map.Put(baseKey + i, "v");
                }
            });

            int total = threads * perThread;
            Assert.Equal(total, map.Count);
            // Independent recount via enumeration must agree (no dropped/duplicated entries).
            long enumerated = map.AsEnumerable().LongCount();
            Assert.Equal(total, enumerated);
            // Spot-check that specific keys across the range survived.
            for (int t = 0; t < threads; t++)
            {
                Assert.Equal("v", map.GetOrDefault(t * perThread));               // first
                Assert.Equal("v", map.GetOrDefault(t * perThread + perThread - 1)); // last
            }
        }
    }

    [Fact]
    public void Put_Get_Remove()
    {
        var map = NewMap();
        Assert.Null(map.Put(1, "a"));
        Assert.Equal("a", map.GetOrDefault(1));
        Assert.Equal("a", map.Put(1, "b"));
        Assert.Equal("b", map.GetOrDefault(1));
        Assert.Equal(1, map.Count);
        Assert.Equal("b", map.Remove(1));
        Assert.Null(map.GetOrDefault(1));
        Assert.Equal(0, map.Count);
    }

    [Fact]
    public void PutIfAbsent()
    {
        var map = NewMap();
        Assert.Null(map.PutIfAbsent(1, "a"));
        Assert.Equal("a", map.PutIfAbsent(1, "b"));
        Assert.Equal("a", map.GetOrDefault(1));
    }

    [Fact]
    public void ConditionalRemoveAndReplace()
    {
        var map = NewMap();
        map.Put(1, "a");
        Assert.False(map.Remove(1, "x"));
        Assert.True(map.Remove(1, "a"));
        Assert.Equal(0, map.Count);

        map.Put(2, "a");
        Assert.False(map.Replace(2, "x", "y"));
        Assert.True(map.Replace(2, "a", "y"));
        Assert.Equal("y", map.GetOrDefault(2));
        Assert.Equal("y", map.Replace(2, "z"));
        Assert.Null(map.Replace(3, "z"));
    }

    [Fact]
    public void ComputeIfAbsent_RunsAtMostOnce_AndNotWhenPresent()
    {
        var map = NewMap();
        int calls = 0;
        string? v = map.ComputeIfAbsent(1, _ => { calls++; return "a"; });
        Assert.Equal("a", v);
        Assert.Equal(1, calls);

        v = map.ComputeIfAbsent(1, _ => { calls++; return "b"; });
        Assert.Equal("a", v);
        Assert.Equal(1, calls); // not called for present key
    }

    [Fact]
    public void ComputeIfAbsent_NullResult_DoesNotInsert()
    {
        var map = NewMap();
        Assert.Null(map.ComputeIfAbsent(1, _ => null));
        Assert.Equal(0, map.Count);
        Assert.False(map.ContainsKey(1));
    }

    [Fact]
    public void ComputeIfPresent()
    {
        var map = NewMap();
        Assert.Null(map.ComputeIfPresent(1, (_, _) => "a")); // absent -> no-op
        map.Put(1, "a");
        Assert.Equal("ab", map.ComputeIfPresent(1, (_, v) => v + "b"));
        Assert.Null(map.ComputeIfPresent(1, (_, _) => null)); // remove
        Assert.Equal(0, map.Count);
    }

    [Fact]
    public void Compute_InsertReplaceRemove()
    {
        var map = NewMap();
        Assert.Equal("a", map.Compute(1, (_, v) => v == null ? "a" : v + "x"));
        Assert.Equal("ax", map.Compute(1, (_, v) => v + "x"));
        Assert.Null(map.Compute(1, (_, _) => null));
        Assert.Equal(0, map.Count);
    }

    [Fact]
    public void Merge()
    {
        var map = NewMap();
        Assert.Equal("a", map.Merge(1, "a", (o, n) => o + n));
        Assert.Equal("ab", map.Merge(1, "b", (o, n) => o + n));
    }

    [Fact]
    public void Resize_PreservesAllEntries()
    {
        var map = new ConcurrentHashMap<int, string>(16);
        const int count = 10_000;
        for (int i = 0; i < count; i++)
        {
            map.Put(i, "v" + i);
        }
        Assert.Equal(count, map.Count);
        for (int i = 0; i < count; i++)
        {
            Assert.Equal("v" + i, map.GetOrDefault(i));
        }
    }

    [Fact]
    public void Enumerate_ReturnsAllLiveEntries()
    {
        var map = NewMap();
        for (int i = 0; i < 100; i++)
        {
            map.Put(i, "v" + i);
        }
        var seen = map.AsEnumerable().ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.Equal(100, seen.Count);
        Assert.Equal("v50", seen[50]);
    }

    // Enumerating across a concurrent resize must not yield an entry twice. The traverser captures the
    // table at iteration start; when a bin has been migrated (ForwardingNode) it descends into the new
    // table rather than restarting from bin 0.
    [Fact]
    public async Task Enumerate_AcrossConcurrentResize_NoDuplicateKeys()
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            var map = new ConcurrentHashMap<int, string>(2); // tiny -> resizes early and often
            for (int i = 0; i < 64; i++)
            {
                map.Put(i, "v" + i);
            }

            using var start = new Barrier(2);
            // Background: keep inserting distinct keys to drive repeated resizes while we iterate.
            var grower = Task.Run(() =>
            {
                start.SignalAndWait();
                for (int i = 64; i < 4_000; i++)
                {
                    map.Put(i, "v" + i);
                }
            });

            start.SignalAndWait();
            var counts = new Dictionary<int, int>();
            foreach (var kv in map.AsEnumerable())
            {
                counts.TryGetValue(kv.Key, out int c);
                counts[kv.Key] = c + 1;
            }
            await grower;

            foreach (var pair in counts)
            {
                Assert.True(pair.Value == 1,
                    $"attempt {attempt}: key {pair.Key} yielded {pair.Value} times during resize");
            }
        }
    }

    // Deterministic companion: force a resize to complete *before* iteration continues, so the
    // captured old table is entirely ForwardingNodes. Every live entry must still appear exactly once.
    [Fact]
    public void Enumerate_WhenTableFullyForwarded_VisitsEachEntryOnce()
    {
        var map = new ConcurrentHashMap<int, string>(4);
        for (int i = 0; i < 8; i++)
        {
            map.Put(i, "v" + i);
        }

        var e = map.AsEnumerable().GetEnumerator();
        Assert.True(e.MoveNext()); // capture the small table, mid-iteration

        // Grow far past the load factor so the captured table gets fully migrated (ForwardingNodes).
        for (int i = 8; i < 2_000; i++)
        {
            map.Put(i, "v" + i);
        }

        var seen = new HashSet<int> { e.Current.Key };
        while (e.MoveNext())
        {
            Assert.True(seen.Add(e.Current.Key),
                $"key {e.Current.Key} was yielded twice after a full table migration");
        }
    }

    [Fact]
    public void ComputeIfAbsent_IsAtomic_UnderContention()
    {
        var map = new ConcurrentHashMap<int, string>(16);
        int factoryCalls = 0;
        const int threads = 16;
        using var start = new Barrier(threads);

        Parallel.For(0, threads, _ =>
        {
            start.SignalAndWait();
            for (int i = 0; i < 1000; i++)
            {
                map.ComputeIfAbsent(i, k =>
                {
                    Interlocked.Increment(ref factoryCalls);
                    return "v" + k;
                });
            }
        });

        // Exactly one factory call per distinct key — proves compute-under-lock atomicity.
        Assert.Equal(1000, factoryCalls);
        Assert.Equal(1000, map.Count);
    }

    [Fact]
    public void ConcurrentPutGetRemove_Stress()
    {
        var map = new ConcurrentHashMap<int, string>(16);
        const int threads = 8;
        const int perThread = 20_000;
        Parallel.For(0, threads, t =>
        {
            var rng = new Random(t);
            for (int i = 0; i < perThread; i++)
            {
                int key = rng.Next(2000);
                switch (rng.Next(3))
                {
                    case 0: map.Put(key, "v" + key); break;
                    case 1: map.GetOrDefault(key); break;
                    default: map.Remove(key); break;
                }
            }
        });

        // Count must match an independent recount of live entries.
        long enumerated = map.AsEnumerable().LongCount();
        Assert.Equal(enumerated, map.Count);
    }

    // A lookup that returns a value must observe every write the updating thread made before the
    // update, including writes the value does not reference. Writers replace, remove and re-append
    // freshly built payloads in one short collision chain, so values are published through a node's
    // Value or a predecessor's Next while the bin head stays the same. Before each put a writer stamps
    // the payload's generation into an array the payload does not reference. Readers check the
    // payload's fields and the stamp right after each lookup without synchronizing themselves, so only
    // the lookup's own loads order those reads.
    [Fact]
    public async Task ChainPublication_LookupSeesWritesMadeBeforeThePut()
    {
        const int keys = 4;      // one bin, below the treeify threshold
        const int writers = 2;   // each owns every second key, so a key's stamp only grows
        const int readers = 2;
        const int generations = 200_000;
        const int stride = 16;   // one stamp per cache line
        var map = new ConcurrentHashMap<int, Payload>(64, 1, new CollidingComparer());
        var stamps = new long[keys * stride];
        for (int k = 0; k < keys; k++)
        {
            map.Put(k, new Payload(0));
        }

        int writing = writers;
        long observed = 0;
        string? failure = null;
        using var start = new Barrier(writers + readers);
        var tasks = new List<Task>();
        for (int w = 0; w < writers; w++)
        {
            int first = w;
            tasks.Add(DedicatedThread.Run(() =>
            {
                start.SignalAndWait();
                for (long g = 1; g <= generations; g++)
                {
                    for (int k = first; k < keys; k += writers)
                    {
                        stamps[k * stride] = g;
                        if ((g & 7) == 0)
                        {
                            map.Remove(k); // the next put appends the key at the chain's tail
                        }
                        map.Put(k, new Payload(g));
                    }
                }
                Interlocked.Decrement(ref writing);
            }));
        }
        for (int r = 0; r < readers; r++)
        {
            tasks.Add(DedicatedThread.Run(() =>
            {
                start.SignalAndWait();
                long seen = 0;
                while (Volatile.Read(ref writing) > 0 && Volatile.Read(ref failure) == null)
                {
                    for (int k = 0; k < keys; k++)
                    {
                        Payload? p = map.GetOrDefault(k);
                        if (p == null)
                        {
                            continue;
                        }
                        long stamp = stamps[k * stride];
                        if (p.Check != Payload.Mix(p.Generation) || stamp < p.Generation)
                        {
                            Interlocked.CompareExchange(ref failure,
                                $"key {k}: generation {p.Generation}, check {p.Check:X}, stamp {stamp}", null);
                        }
                        seen++;
                    }
                }
                Interlocked.Add(ref observed, seen);
            }));
        }
        await Task.WhenAll(tasks);

        Assert.Null(failure);
        Assert.True(observed > 0);
    }

    [Fact]
    public void ConcurrentInsertDistinctKeys_CountExact()
    {
        var map = new ConcurrentHashMap<int, string>(16);
        const int threads = 8;
        const int perThread = 10_000;
        Parallel.For(0, threads, t =>
        {
            int baseKey = t * perThread;
            for (int i = 0; i < perThread; i++)
            {
                map.Put(baseKey + i, "v");
            }
        });
        Assert.Equal(threads * perThread, map.Count);
    }

    // High-churn put/remove from a tiny table stresses the striped size counter under contention:
    // the exact live count must survive probe collisions, rehashing, and resizes.
    [Fact]
    public void ConcurrentChurn_CountMatchesLiveEntries()
    {
        var map = new ConcurrentHashMap<int, string>(2);
        const int threads = 16;
        const int perThread = 40_000;

        // Each thread owns a disjoint key range and ends with exactly the even keys still present.
        Parallel.For(0, threads, t =>
        {
            int baseKey = t * perThread;
            for (int i = 0; i < perThread; i++)
            {
                map.Put(baseKey + i, "v");
            }
            for (int i = 0; i < perThread; i += 2)
            {
                map.Remove(baseKey + i + 1);
            }
        });

        long expected = (long)threads * (perThread / 2);
        Assert.Equal(expected, map.Count);
        Assert.Equal(expected, map.AsEnumerable().LongCount());
    }

    // Deterministic proof that treeify/untreeify actually happen. Uses reflection on the internal
    // table to assert a bin becomes a TreeBin past the threshold and reverts to a plain Node list once
    // it shrinks below UNTREEIFY_THRESHOLD. Capacity 64 clears MIN_TREEIFY_CAPACITY so treeify (not a
    // resize) fires; the single-bucket comparer forces every key into one bin.
    [Fact]
    public void Treeify_And_Untreeify_SingleBucket_Deterministic()
    {
        var map = new ConcurrentHashMap<int, string>(64, 1, new CollidingComparer());

        // Insert 20 colliding keys — well past TREEIFY_THRESHOLD (8).
        for (int k = 0; k < 20; k++)
        {
            map.Put(k, "v" + k);
        }

        int bin = BinIndexOf(map, 0);
        Assert.Equal("TreeBin", HeadTypeName(map, bin));
        for (int k = 0; k < 20; k++)
        {
            Assert.Equal("v" + k, map.GetOrDefault(k));
        }
        Assert.Equal(20, map.Count);

        // Remove down to 5 nodes (< UNTREEIFY_THRESHOLD 6): the bin must revert to a plain Node list.
        for (int k = 0; k < 15; k++)
        {
            Assert.Equal("v" + k, map.Remove(k));
        }

        string head = HeadTypeName(map, bin);
        Assert.Equal("Node", head); // reverted, not a TreeBin
        Assert.Equal(5, map.Count);
        for (int k = 15; k < 20; k++)
        {
            Assert.Equal("v" + k, map.GetOrDefault(k));
        }
        for (int k = 0; k < 15; k++)
        {
            Assert.Null(map.GetOrDefault(k));
        }
    }

    // The JDK sizes the table to 1 + initialCapacity / 0.75 bins, so the map holds initialCapacity
    // entries before its first resize (the builder documents InitialCapacity as the minimum total size).
    [Theory]
    [InlineData(12)]
    [InlineData(100)]
    [InlineData(1000)]
    [InlineData(1_000_000)]
    public void InitialCapacity_HoldsThatManyEntriesWithoutResizing(int capacity)
    {
        var map = new ConcurrentHashMap<int, string>(capacity);
        int before = GetTable(map).Length;
        for (int k = 0; k < capacity; k++)
        {
            map.Put(k, "v");
        }
        Assert.Equal(before, GetTable(map).Length);
        Assert.Equal(capacity, map.Count);
    }

    [Theory]
    [InlineData(0, 16)]
    [InlineData(11, 16)]
    [InlineData(12, 32)]
    [InlineData(16, 32)]
    [InlineData(1000, 2048)]
    public void InitialCapacity_SizesTableLikeTheJdk(int capacity, int expectedBins)
    {
        Assert.Equal(expectedBins, GetTable(new ConcurrentHashMap<int, string>(capacity)).Length);
        Assert.Equal(16, GetTable(new ConcurrentHashMap<int, string>()).Length);
    }

    // Once counter cells exist, AddCount checks the resize threshold only when the caller reports a bin
    // longer than one node. Compute and Merge must report their bin length (the JDK passes binCount);
    // keys k * 64 all share bin 0 until the table reaches 128 bins, so every insert after the second
    // lands in a non-empty bin.
    [Theory]
    [InlineData("Compute")]
    [InlineData("Merge")]
    [InlineData("PutIfAbsent")]
    public void InsertIntoNonEmptyBin_WithCounterCells_GrowsTable(string operation)
    {
        var map = new ConcurrentHashMap<int, string>();
        ForceCounterCells(map);
        const int n = 1024;
        for (int k = 0; k < n; k++)
        {
            int key = k * 64;
            switch (operation)
            {
                case "Compute": map.Compute(key, (_, _) => "v"); break;
                case "Merge": map.Merge(key, "v", (a, _) => a); break;
                default: map.PutIfAbsent(key, "v"); break;
            }
        }
        Assert.Equal(n, map.Count);
        Assert.True(GetTable(map).Length >= 2048, $"{operation}: table stuck at {GetTable(map).Length} bins");
    }

    [Fact]
    public void CacheLoads_IntoNonEmptyBins_WithCounterCells_GrowTable()
    {
        using var cache = Cache.NewBuilder<int, string>().MaximumSize(1_000_000).Build();
        object data = cache.GetType().GetField("_data", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cache)!;
        data.GetType().GetMethod("FullAddCount", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(data, [0L]);
        for (int k = 0; k < 1024; k++)
        {
            Assert.Equal("loaded", cache.Get(k * 64, _ => "loaded"));
        }
        var table = (Array)data.GetType().GetField("_table", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(data)!;
        Assert.True(table.Length >= 2048, $"table stuck at {table.Length} bins");
    }

    // Creates the striped size counter cells, as contention on the base count does in a busy process.
    private static void ForceCounterCells<TKey, TValue>(ConcurrentHashMap<TKey, TValue> map)
        where TKey : notnull where TValue : class
    {
        typeof(ConcurrentHashMap<TKey, TValue>).GetMethod("FullAddCount", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(map, [0L]);
        Assert.NotNull(typeof(ConcurrentHashMap<TKey, TValue>)
            .GetField("_counterCells", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(map));
    }

    // The JDK orders colliding keys by compareTo only when both have the same runtime class; other
    // pairs fall back to the class-name / identity tie break, and lookups search both subtrees. Ordering
    // a comparable key against keys of other runtime types mixes the two orders, so the tree is no
    // longer consistent: present keys become unreachable and a re-put inserts a duplicate.
    [Fact]
    public void TreeBin_MixedRuntimeKeyTypes_AllKeysRemainReachable()
    {
        for (int seed = 0; seed < 2000; seed++)
        {
            var random = new Random(seed);
            var map = new ConcurrentHashMap<MixedKey, string>(64);
            var keys = Enumerable.Range(0, 1000).OrderBy(_ => random.Next()).Take(30)
                .Select(id => random.Next(2) == 0 ? (MixedKey)new ComparableKey(id) : new PlainKey(id))
                .ToList();
            foreach (var key in keys)
            {
                map.Put(key, key.ToString());
            }

            Assert.Equal("TreeBin", HeadTypeName(map, MixedKey.Hash & 63));
            foreach (var key in keys)
            {
                Assert.True(map.GetOrDefault(key) == key.ToString(), $"seed {seed}: {key} unreachable");
            }
            foreach (var key in keys)
            {
                map.Put(key, "updated");
            }
            Assert.Equal(keys.Count, map.Count);
        }
    }

    // Same as above, but the comparable and the plain key types share a simple name, so a tie break
    // on Type.Name (instead of the JDK's fully qualified class name) cannot separate them.
    [Fact]
    public void TreeBin_MixedKeyTypesWithTheSameName_AllKeysRemainReachable()
    {
        for (int seed = 0; seed < 2000; seed++)
        {
            var random = new Random(seed);
            var map = new ConcurrentHashMap<MixedKey, string>(64);
            var keys = Enumerable.Range(0, 1000).OrderBy(_ => random.Next()).Take(30)
                .Select(id => random.Next(2) == 0 ? (MixedKey)new ComparableKeys.Key(id) : new PlainKeys.Key(id))
                .ToList();
            foreach (var key in keys)
            {
                map.Put(key, key.ToString());
            }

            foreach (var key in keys)
            {
                Assert.True(map.GetOrDefault(key) == key.ToString(), $"seed {seed}: {key} unreachable");
            }
            foreach (var key in keys)
            {
                map.Put(key, "updated");
            }
            Assert.Equal(keys.Count, map.Count);
        }
    }

    private abstract class MixedKey
    {
        public const int Hash = 42; // every key collides into one tree bin
        public readonly int Id;
        protected MixedKey(int id) => Id = id;
        public override int GetHashCode() => Hash;
        public override bool Equals(object? obj) => obj is MixedKey other && other.GetType() == GetType() && other.Id == Id;
        public override string ToString() => GetType().FullName + Id;
    }

    // Orders all MixedKey instances by id: a valid total order, but only over its own type for the JDK.
    private sealed class ComparableKey : MixedKey, IComparable<MixedKey>
    {
        public ComparableKey(int id) : base(id) { }
        public int CompareTo(MixedKey? other) => Id.CompareTo(other!.Id);
    }

    private sealed class PlainKey : MixedKey
    {
        public PlainKey(int id) : base(id) { }
    }

    private static class ComparableKeys
    {
        public sealed class Key : MixedKey, IComparable<MixedKey>
        {
            public Key(int id) : base(id) { }
            public int CompareTo(MixedKey? other) => Id.CompareTo(other!.Id);
        }
    }

    private static class PlainKeys
    {
        public sealed class Key : MixedKey
        {
            public Key(int id) : base(id) { }
        }
    }

    private static Array GetTable<TKey, TValue>(ConcurrentHashMap<TKey, TValue> map)
        where TKey : notnull where TValue : class
    {
        var field = typeof(ConcurrentHashMap<TKey, TValue>).GetField(
            "_table", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (Array)field.GetValue(map)!;
    }

    private static int BinIndexOf<TKey, TValue>(ConcurrentHashMap<TKey, TValue> map, TKey key)
        where TKey : notnull where TValue : class
    {
        // Spread(hash) & (len-1); CollidingComparer hashes everything to 0 so the bin is index 0.
        _ = key;
        return 0;
    }

    private static string HeadTypeName<TKey, TValue>(ConcurrentHashMap<TKey, TValue> map, int bin)
        where TKey : notnull where TValue : class
    {
        Array tab = GetTable(map);
        object? head = tab.GetValue(bin);
        return head?.GetType().Name ?? "null";
    }

    // Forces every key into a single bin so collision-chain handling is exercised.
    private sealed class CollidingComparer : IEqualityComparer<int>
    {
        public bool Equals(int a, int b) => a == b;
        public int GetHashCode(int _) => 0;
    }

    // A freshly built value whose second field is derived from the first, so a reader can tell whether
    // it saw the fields initialized.
    private sealed class Payload
    {
        public readonly long Generation;
        public readonly long Check;

        public Payload(long generation)
        {
            Generation = generation;
            Check = Mix(generation);
        }

        public static long Mix(long g) => unchecked(g * (long)0x9E3779B97F4A7C15UL ^ 0x5DEECE66DL);
    }

    // Buckets keys into a few hash slots so bins grow long enough to treeify (and shrink to untreeify),
    // while still spanning multiple bins so a resize must split tree bins into lo/hi.
    private sealed class FewBucketComparer : IEqualityComparer<int>
    {
        public bool Equals(int a, int b) => a == b;
        public int GetHashCode(int k) => k & 3; // 4 hash buckets
    }

    // Treeification gate: adversarial hashing drives bins well past the treeify threshold, under
    // concurrent put/get/remove and repeated resizes (so tree bins must split). Every key inserted and
    // not removed must be findable, the count exact, and enumeration duplicate-free. This test passes
    // trivially on a list-only map and becomes a real red-black-tree stress once TreeBin lands.
    [Fact]
    public void Treeification_DeepBins_ConcurrentMutationAndResize()
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            var map = new ConcurrentHashMap<int, string>(4, 1, new FewBucketComparer());
            const int threads = 8;
            const int perThread = 3_000;
            string? failure = null;

            Parallel.For(0, threads, t =>
            {
                int baseKey = t * perThread;
                for (int i = 0; i < perThread; i++)
                {
                    int key = baseKey + i;
                    map.Put(key, "v");
                    if (map.GetOrDefault(key) is null)
                    {
                        Interlocked.CompareExchange(ref failure, $"attempt {attempt}: key {key} missing after put", null);
                    }
                    if ((i & 1) == 0)
                    {
                        map.Remove(key); // even keys removed -> bins grow then shrink (treeify/untreeify)
                    }
                }
            });

            Assert.Null(failure);
            long expected = (long)threads * (perThread / 2); // odd keys survive
            Assert.Equal(expected, map.Count);
            Assert.Equal(expected, map.AsEnumerable().LongCount());
            // Every surviving (odd) key must be present with its value.
            for (int t = 0; t < threads; t++)
            {
                Assert.Equal("v", map.GetOrDefault(t * perThread + 1));
            }
        }
    }

    // Put-then-remove from a tiny table forces many resizes concurrent with removals. Repeated many
    // times because a lost-entry resize race is probabilistic per trial. A previous cooperative-resize
    // attempt failed here (~1 trial in 8): Remove returned null for a key the same thread had inserted,
    // and Count inflated. This is the permanent gate any resize rewrite must pass.
    [Fact]
    public void ConcurrentRemoveDuringResize_CountExact()
    {
        const int threads = 8;
        const int perThread = 8_000;
        for (int attempt = 0; attempt < 40; attempt++)
        {
            var map = new ConcurrentHashMap<int, string>(2);
            string? failure = null;

            Parallel.For(0, threads, t =>
            {
                int baseKey = t * perThread;
                for (int i = 0; i < perThread; i++)
                {
                    map.Put(baseKey + i, "v");
                }
                for (int i = 1; i < perThread; i += 2)
                {
                    if (map.Remove(baseKey + i) is null)
                    {
                        Interlocked.CompareExchange(ref failure, $"attempt {attempt}: Remove({baseKey + i}) returned null", null);
                    }
                }
            });

            Assert.Null(failure);
            long expected = (long)threads * ((perThread + 1) / 2);
            Assert.Equal(expected, map.Count);
            Assert.Equal(expected, map.AsEnumerable().LongCount());
            for (int t = 0; t < threads; t++)
            {
                Assert.Equal("v", map.GetOrDefault(t * perThread));       // even -> present
                Assert.Null(map.GetOrDefault(t * perThread + 1));         // odd  -> removed
            }
        }
    }

    // All keys collide into one bin; concurrent put/remove/compute walk and splice the same chain.
    [Fact]
    public void DeepCollisionChain_ConcurrentMutation()
    {
        var map = new ConcurrentHashMap<int, string>(16, 1, new CollidingComparer());
        const int threads = 8;
        const int perThread = 4_000;

        Parallel.For(0, threads, t =>
        {
            int baseKey = t * perThread;
            for (int i = 0; i < perThread; i++)
            {
                int key = baseKey + i;
                map.Put(key, "v");
                map.ComputeIfAbsent(key, _ => "w");
                if ((i & 1) == 0)
                {
                    map.Remove(key);
                }
            }
        });

        long expected = (long)threads * (perThread / 2);
        Assert.Equal(expected, map.Count);
        Assert.Equal(expected, map.AsEnumerable().LongCount());
    }

    // Colliding keys route every ComputeIfAbsent through the same bin, exercising the locked
    // null-placeholder handshake (which the distinct-key atomicity test never hits).
    [Fact]
    public void ComputeIfAbsent_SingleInvocation_UnderCollision()
    {
        var map = new ConcurrentHashMap<int, string>(16, 1, new CollidingComparer());
        int factoryCalls = 0;
        const int threads = 16;
        const int keys = 500;
        using var start = new Barrier(threads);

        Parallel.For(0, threads, _ =>
        {
            start.SignalAndWait();
            for (int k = 0; k < keys; k++)
            {
                map.ComputeIfAbsent(k, key =>
                {
                    Interlocked.Increment(ref factoryCalls);
                    return "v" + key;
                });
            }
        });

        Assert.Equal(keys, factoryCalls);
        Assert.Equal(keys, map.Count);
    }

    // Many threads race Replace(key, old, new) on one key; exactly one wins each generation, so the
    // final value is well-defined and no update is lost.
    [Fact]
    public void ConditionalReplace_ExactlyOneWinnerPerGeneration()
    {
        var map = new ConcurrentHashMap<int, string>(16);
        map.Put(0, "gen0");
        const int gens = 2_000;

        for (int g = 0; g < gens; g++)
        {
            string from = "gen" + g;
            string to = "gen" + (g + 1);
            int winners = 0;
            Parallel.For(0, 8, _ =>
            {
                if (map.Replace(0, from, to))
                {
                    Interlocked.Increment(ref winners);
                }
            });
            Assert.Equal(1, winners);
            Assert.Equal(to, map.GetOrDefault(0));
        }
    }

    // Remove(key, value) and Replace(key, old, new) compare by equality, not reference identity.
    [Fact]
    public void ConditionalOps_UseValueEquality_NotIdentity()
    {
        var map = new ConcurrentHashMap<int, string>(16);
        map.Put(1, new string("abc".ToCharArray())); // distinct instance, equal value

        Assert.True(map.Replace(1, "abc", "xyz"));    // matched by equality
        Assert.Equal("xyz", map.GetOrDefault(1));
        Assert.True(map.Remove(1, new string("xyz".ToCharArray())));
        Assert.Null(map.GetOrDefault(1));
    }

    // Clear() interleaved with concurrent writers and resizes must leave a consistent, non-negative
    // count that agrees with enumeration.
    [Fact]
    public async Task Clear_ConcurrentWithPutsAndResize()
    {
        var map = new ConcurrentHashMap<int, string>(2);
        const int writers = 8;
        const int perThread = 20_000;
        using var start = new Barrier(writers + 1);

        var writerTasks = Enumerable.Range(0, writers).Select(t => Task.Run(() =>
        {
            start.SignalAndWait();
            int baseKey = t * perThread;
            for (int i = 0; i < perThread; i++)
            {
                map.Put(baseKey + i, "v");
            }
        })).ToArray();

        var clearer = Task.Run(() =>
        {
            start.SignalAndWait();
            for (int i = 0; i < 50; i++)
            {
                map.Clear();
            }
        });

        await Task.WhenAll(writerTasks.Append(clearer));

        // Whatever remains, the counter must be non-negative and match a fresh enumeration.
        long count = map.Count;
        Assert.True(count >= 0);
        Assert.Equal(map.AsEnumerable().LongCount(), count);
    }

    [Fact]
    public void ComputeIfAbsent_ReentrantSameKey_ThrowsRecursiveUpdate()
    {
        var map = new ConcurrentHashMap<int, string>(16);
        var error = Assert.Throws<InvalidOperationException>(() => map.ComputeIfAbsent(1, k =>
        {
            map.ComputeIfAbsent(1, _ => "inner");
            return "outer";
        }));
        Assert.Equal("Recursive update", error.Message);
        Assert.Null(map.GetOrDefault(1));
        Assert.Equal(0, map.Count);
    }

    // --- dictionary API & tree-bin compute/replace paths ---

    private static ConcurrentHashMap<int, string> Treeified()
    {
        var map = new ConcurrentHashMap<int, string>(64, 1, new CollidingComparer());
        for (int i = 0; i < 20; i++)
        {
            map.Put(i, "v" + i);
        }
        return map;
    }

    [Fact]
    public void TryGetValue_Present_ReturnsTrueAndValue()
    {
        var map = NewMap();
        map.Put(1, "a");

        bool found = map.TryGetValue(1, out string value);

        Assert.True(found);
        Assert.Equal("a", value);
    }

    [Fact]
    public void TryGetValue_Absent_ReturnsFalse()
    {
        var map = NewMap();

        bool found = map.TryGetValue(99, out string value);

        Assert.False(found);
        Assert.Null(value);
    }

    [Fact]
    public void Merge_AbsentKey_InsertsValue()
    {
        var map = NewMap();

        string? result = map.Merge(1, "a", (_, _) => "unused");

        Assert.Equal("a", result);
        Assert.Equal("a", map.GetOrDefault(1));
    }

    [Fact]
    public void Merge_PresentKey_CombinesValues()
    {
        var map = NewMap();
        map.Put(1, "a");

        string? result = map.Merge(1, "b", (old, add) => old + add);

        Assert.Equal("ab", result);
        Assert.Equal("ab", map.GetOrDefault(1));
    }

    [Fact]
    public void Merge_RemappingToNull_RemovesEntry()
    {
        var map = NewMap();
        map.Put(1, "a");

        string? result = map.Merge(1, "b", (_, _) => null);

        Assert.Null(result);
        Assert.Null(map.GetOrDefault(1));
    }

    [Fact]
    public void TreeBin_GetAndContains_Work()
    {
        var map = Treeified();

        Assert.Equal("v7", map.GetOrDefault(7));
        Assert.True(map.ContainsKey(19));
        Assert.Null(map.GetOrDefault(100));
    }

    [Fact]
    public void TreeBin_Compute_ReplacesExistingValue()
    {
        var map = Treeified();

        string? result = map.Compute(7, (_, old) => old + "!");

        Assert.Equal("v7!", result);
        Assert.Equal("v7!", map.GetOrDefault(7));
    }

    [Fact]
    public void TreeBin_Compute_RemovesWhenNull()
    {
        var map = Treeified();

        string? result = map.Compute(7, (_, _) => null);

        Assert.Null(result);
        Assert.Null(map.GetOrDefault(7));
        Assert.Equal("v8", map.GetOrDefault(8));
    }

    [Fact]
    public void TreeBin_ComputeIfAbsent_InsertsIntoTree()
    {
        var map = Treeified();

        string? result = map.ComputeIfAbsent(999, k => "new" + k);

        Assert.Equal("new999", result);
        Assert.Equal("new999", map.GetOrDefault(999));
    }

    [Fact]
    public void TreeBin_ComputeIfAbsent_PresentKey_DoesNotRecompute()
    {
        var map = Treeified();
        int calls = 0;

        string? result = map.ComputeIfAbsent(7, _ => { calls++; return "other"; });

        Assert.Equal("v7", result);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void TreeBin_ComputeIfPresent_UpdatesExisting()
    {
        var map = Treeified();

        string? result = map.ComputeIfPresent(7, (_, old) => old + "*");

        Assert.Equal("v7*", result);
        Assert.Equal("v7*", map.GetOrDefault(7));
    }

    [Fact]
    public void TreeBin_ComputeIfPresent_AbsentKey_NoOp()
    {
        var map = Treeified();

        string? result = map.ComputeIfPresent(999, (_, old) => old + "*");

        Assert.Null(result);
        Assert.Null(map.GetOrDefault(999));
    }

    [Fact]
    public void TreeBin_Remove_UnlinksFromTree()
    {
        var map = Treeified();

        string? removed = map.Remove(7);

        Assert.Equal("v7", removed);
        Assert.Null(map.GetOrDefault(7));
        Assert.Equal("v6", map.GetOrDefault(6));
    }

    [Fact]
    public void TreeBin_ConditionalReplace_OnlyWhenValueMatches()
    {
        var map = Treeified();

        Assert.False(map.Remove(7, "wrong"));
        Assert.Equal("v7", map.GetOrDefault(7));

        Assert.True(map.Remove(7, "v7"));
        Assert.Null(map.GetOrDefault(7));
    }

    // --- culture-independent string tree ordering ---

    [Theory]
    [InlineData("en-US", "sv-SE")]
    [InlineData("sv-SE", "en-US")]
    public async Task StringTree_UsesOrdinalOrderingAcrossCultures(string writerCulture, string readerCulture)
    {
        (string first, string second) = FindHashCollision();
        int bin = Spread(first.GetHashCode()) & 63;
        var keys = new List<string> { first, second };
        for (int i = 0; keys.Count < 30; i++)
        {
            string key = "filler" + i.ToString(CultureInfo.InvariantCulture);
            if ((Spread(key.GetHashCode()) & 63) == bin)
            {
                keys.Add(key);
            }
        }

        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(writerCulture);
            var map = new ConcurrentHashMap<string, string>(32);
            foreach (string key in keys)
            {
                map.Put(key, key);
            }

            var table = (Array)typeof(ConcurrentHashMap<string, string>)
                .GetField("_table", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(map)!;
            Assert.Equal(64, table.Length);
            Assert.Equal("TreeBin", table.GetValue(bin)!.GetType().Name);
            Assert.Equal(first, map.GetOrDefault(first));
            Assert.Equal(second, map.GetOrDefault(second));

            await Task.Run(() =>
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(readerCulture);
                foreach (string key in keys)
                {
                    Assert.Equal(key, map.GetOrDefault(key));
                }

                Assert.Equal(first, map.Put(first, "updated-first"));
                Assert.Equal(second, map.Put(second, "updated-second"));
                Assert.Equal(30, map.Count);
            });

            Assert.Equal("updated-first", map.GetOrDefault(first));
            Assert.Equal("updated-second", map.GetOrDefault(second));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    private static (string First, string Second) FindHashCollision()
    {
        var hashes = new Dictionary<int, string>(500_000);
        for (int i = 0; i < 500_000; i++)
        {
            string key = "ä" + i.ToString("D6", CultureInfo.InvariantCulture);
            hashes.TryAdd(key.GetHashCode(), key);
        }
        for (int i = 0; i < 500_000; i++)
        {
            string key = "z" + i.ToString("D6", CultureInfo.InvariantCulture);
            if (hashes.TryGetValue(key.GetHashCode(), out string? first))
            {
                return (first, key);
            }
        }
        throw new InvalidOperationException("No string hash collision found in the test key ranges.");
    }

    private static int Spread(int hash) => (hash ^ (hash >>> 16)) & int.MaxValue;

    // --- struct remapper ---

    private struct RecordingRemapper : ConcurrentHashMap<int, string>.IRemapper
    {
        public string? Result;
        public string? Seen;
        public int Calls;

        public string? Remap(int key, string? current)
        {
            Calls++;
            Seen = current;
            return Result;
        }
    }

    private struct RecursiveRemapper(ConcurrentHashMap<int, string> map) : ConcurrentHashMap<int, string>.IRemapper
    {
        public string? Remap(int key, string? current)
        {
            var inner = new RecordingRemapper { Result = "inner" };
            return map.Compute(key, ref inner);
        }
    }

    [Fact]
    public void Compute_WithAStructRemapper_InsertsUpdatesAndRemoves_AndReturnsItsState()
    {
        var map = new ConcurrentHashMap<int, string>();

        var insert = new RecordingRemapper { Result = "a" };
        Assert.Equal("a", map.Compute(1, ref insert));
        Assert.Equal(1, insert.Calls);
        Assert.Null(insert.Seen);

        var update = new RecordingRemapper { Result = "b" };
        Assert.Equal("b", map.Compute(1, ref update));
        Assert.Equal("a", update.Seen);
        Assert.Equal("b", map.GetOrDefault(1));

        var remove = new RecordingRemapper { Result = null };
        Assert.Null(map.Compute(1, ref remove));
        Assert.Equal("b", remove.Seen);
        Assert.Equal(0, map.Count);

        var absent = new RecordingRemapper { Result = null };
        Assert.Null(map.Compute(2, ref absent));
        Assert.Equal(1, absent.Calls);
        Assert.Equal(0, map.Count);
    }

    [Fact]
    public void Compute_WithAStructRemapper_RejectsARecursiveUpdate()
    {
        var map = new ConcurrentHashMap<int, string>();
        var recursive = new RecursiveRemapper(map);

        var error = Assert.Throws<InvalidOperationException>(() => map.Compute(1, ref recursive));

        Assert.Equal("Recursive update", error.Message);
        Assert.Equal(0, map.Count);
    }

    [Fact]
    public void SyncGet_OnAMiss_DoesNotAllocateAClosureForTheComputation()
    {
        string[] values = new string[64];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = "v" + i;
        }
        var cache = Cache.NewBuilder<int, string>().MaximumSize(1_000).Executor(DirectExecutor.Instance).Build();
        Func<int, string?> load = k => values[k & 63];
        int next = 0;
        const int Iterations = 20_000;
        for (int i = 0; i < Iterations; i++)
        {
            cache.Get(next++, load);
        }

        long fewest = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Iterations; i++)
            {
                cache.Get(next++, load);
            }
            fewest = Math.Min(fewest, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.InRange((double)fewest / Iterations, 0, 320);
    }
}

internal static class ChmEnumerableExtensions
{
    public static IEnumerable<KeyValuePair<TKey, TValue>> AsEnumerable<TKey, TValue>(this ConcurrentHashMap<TKey, TValue> map)
        where TKey : notnull
        where TValue : class
    {
        var e = map.GetEnumerator();
        while (e.MoveNext())
        {
            yield return e.Current;
        }
    }
}
