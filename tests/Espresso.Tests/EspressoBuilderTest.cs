using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Espresso.Internal;
using Xunit;

namespace Espresso.Tests;

public sealed class EspressoBuilderTest
{
    [Fact]
    public void Build_Default_ReturnsUsableCache()
    {
        var cache = Cache.NewBuilder<string, string>().Build();

        cache.Put("a", "1");

        Assert.Equal("1", cache.GetIfPresent("a"));
    }

    [Fact]
    public void InitialCapacity_Negative_Throws()
    {
        Action act = () => Cache.NewBuilder<string, string>().InitialCapacity(-1);

        Assert.Throws<ArgumentOutOfRangeException>(act);
    }

    [Fact]
    public void InitialCapacity_SetTwice_Throws()
    {
        var builder = Cache.NewBuilder<string, string>().InitialCapacity(10);

        Action act = () => builder.InitialCapacity(20);

        Assert.Throws<InvalidOperationException>(act);
    }

    [Fact]
    public void MaximumWeight_AfterMaximumSize_Throws()
    {
        var builder = Cache.NewBuilder<string, string>().MaximumSize(100);

        Action act = () => builder.MaximumWeight(100);

        Assert.Throws<InvalidOperationException>(act);
    }

    [Fact]
    public void ExpireAfterWrite_NegativeDuration_Throws()
    {
        Action act = () => Cache.NewBuilder<string, string>().ExpireAfterWrite(TimeSpan.FromSeconds(-1));

        Assert.Throws<ArgumentOutOfRangeException>(act);
    }

    [Theory]
    [InlineData(0L, 0L)]
    [InlineData(1L, 100L)]
    [InlineData(long.MaxValue / 100L, long.MaxValue / 100L * 100L)]
    [InlineData(long.MaxValue / 100L + 1L, long.MaxValue)]
    [InlineData(long.MaxValue, long.MaxValue)]
    public void TimingDurations_ConvertToSaturatedNanoseconds(long ticks, long expected)
    {
        TimeSpan duration = TimeSpan.FromTicks(ticks);
        Assert.Equal(expected, Cache.NewBuilder<int, string>()
            .ExpireAfterWrite(duration).ToConfiguration().ExpiresAfterWriteNanos);
        Assert.Equal(expected, Cache.NewBuilder<int, string>()
            .ExpireAfterAccess(duration).ToConfiguration().ExpiresAfterAccessNanos);
        if (ticks > 0)
        {
            Assert.Equal(expected, Cache.NewBuilder<int, string>()
                .RefreshAfterWrite(duration).ToConfiguration().RefreshAfterWriteNanos);
        }
    }

    [Fact]
    public void MaximumSize_Build_Succeeds()
    {
        Assert.NotNull(Cache.NewBuilder<string, string>().MaximumSize(100).Build());
    }

    [Fact]
    public void MaximumWeight_WithWeigher_Build_Succeeds()
    {
        Assert.NotNull(Cache.NewBuilder<string, string>()
            .MaximumWeight(100)
            .Weigher(new FuncWeigher<string, string>((_, v) => v.Length))
            .Build());
    }

    [Fact]
    public void RecordStats_Enabled_CountsMisses()
    {
        var withStats = Cache.NewBuilder<string, string>().RecordStats().Build();

        withStats.GetIfPresent("absent");

        Assert.Equal(1, withStats.Stats().MissCount);
    }

    [Fact]
    public void RecordStats_Disabled_DoesNotCountMisses()
    {
        var withoutStats = Cache.NewBuilder<string, string>().Build();

        withoutStats.GetIfPresent("absent");

        Assert.Equal(0, withoutStats.Stats().MissCount);
    }

    [Fact]
    public void Get_WithLoader_ComputesValueAndRecordsMiss()
    {
        var cache = Cache.NewBuilder<string, string>().RecordStats().Build();

        Assert.Equal("v", cache.Get("k", _ => "v"));
        Assert.Equal(1, cache.Stats().MissCount);
    }

    // weigher without maximumWeight is rejected at build time
    [Fact]
    public void Weigher_WithoutMaximumWeight_ThrowsOnBuild()
    {
        Action act = () => Cache.NewBuilder<string, string>()
            .Weigher(new FuncWeigher<string, string>((_, v) => v.Length))
            .Build();

        Assert.Throws<InvalidOperationException>(act);
    }

    [Fact]
    public void MaximumWeight_WithoutWeigher_ThrowsOnBuild()
    {
        Action act = () => Cache.NewBuilder<string, string>().MaximumWeight(100).Build();

        Assert.Throws<InvalidOperationException>(act);
    }

    // refreshAfterWrite requires a loading cache: a non-loading Build() is rejected.
    [Fact]
    public void RefreshAfterWrite_WithoutLoader_ThrowsOnBuild()
    {
        Action act = () => Cache.NewBuilder<string, string>()
            .RefreshAfterWrite(TimeSpan.FromMinutes(1))
            .Build();

        Assert.Throws<InvalidOperationException>(act);
    }

    [Fact]
    public void RefreshAfterWrite_WithLoader_Build_Succeeds()
    {
        Assert.NotNull(Cache.NewBuilder<string, string>()
            .RefreshAfterWrite(TimeSpan.FromMinutes(1))
            .Build(new FuncCacheLoader<string, string>(k => k)));
    }

    [Fact]
    public void Put_NegativeWeigherResult_Throws()
    {
        var cache = Cache.NewBuilder<string, string>()
            .MaximumWeight(100)
            .Weigher(new FuncWeigher<string, string>((_, _) => -1))
            .Build();

        Action act = () => cache.Put("k", "v");

        Assert.Throws<ArgumentException>(act);
    }

    [Fact]
    public void GetIfPresent_NullKey_Throws()
    {
        var cache = Cache.NewBuilder<string, string>().MaximumSize(10).Build();

        Action act = () => cache.GetIfPresent(null!);

        Assert.Throws<ArgumentNullException>(act);
    }

    [Fact]
    public void Put_NullKey_Throws()
    {
        var cache = Cache.NewBuilder<string, string>().MaximumSize(10).Build();

        Action act = () => cache.Put(null!, "v");

        Assert.Throws<ArgumentNullException>(act);
    }

    [Fact]
    public void Invalidate_NullKey_Throws()
    {
        var cache = Cache.NewBuilder<string, string>().MaximumSize(10).Build();

        Action act = () => cache.Invalidate(null!);

        Assert.Throws<ArgumentNullException>(act);
    }

    // --- delegate overloads & Func adapters ---

    private const long NanosPerTick = 100L;

    [Fact]
    public void Build_LoadingLambda_ResolvesFuncOverload()
    {
        var loading = Cache.NewBuilder<int, string>().Build(k => "v" + k);

        Assert.Equal("v1", loading.Get(1));
    }

    [Fact]
    public void Build_WeigherLambda_ResolvesFuncOverload()
    {
        var weighted = Cache.NewBuilder<int, string>()
            .MaximumWeight(100).Weigher((k, v) => v.Length).Build();

        Assert.Null(Record.Exception(() => weighted.Put(1, "abc")));
    }

    [Fact]
    public void Build_RemovalListenerLambda_ObservesExplicitCause()
    {
        RemovalCause? seen = null;
        var watched = Cache.NewBuilder<int, string>()
            .Executor(DirectExecutor.Instance)
            .RemovalListener((k, v, c) => seen = c).Build();

        watched.Put(1, "a");
        watched.Invalidate(1);

        Assert.Equal(RemovalCause.Explicit, seen);
    }

    [Fact]
    public void Build_ExpireAfterTickerExecutorLambdas_ResolveOverloads()
    {
        var expiring = Cache.NewBuilder<int, string>()
            .ExpireAfter((k, v) => TimeSpan.FromMinutes(5))
            .Ticker(() => 0L)
            .Executor(a => a())
            .Build();

        expiring.Put(1, "a");

        Assert.Equal("a", expiring.GetIfPresent(1));
    }

    [Fact]
    public async Task BuildAsync_WithCancellationTokenLambda_ResolvesOverload()
    {
        var asyncCache = Cache.NewBuilder<int, string>()
            .BuildAsync((k, ct) => Task.FromResult<string?>("v"));

        Assert.Equal("v", await asyncCache.Get(1));
    }

    [Fact]
    public async Task BuildAsync_WithKeyOnlyLambda_ResolvesOverload()
    {
        var asyncCache = Cache.NewBuilder<int, string>()
            .BuildAsync(k => Task.FromResult<string?>("w"));

        Assert.Equal("w", await asyncCache.Get(1));
    }

    [Fact]
    public void FuncExpiry_SingleFunction_UsedForCreateUpdateAndRead()
    {
        var expiry = new FuncExpiry<int, string>((_, v) => TimeSpan.FromTicks(v.Length));

        Assert.Equal(5 * NanosPerTick, expiry.ExpireAfterCreate(1, "hello", 0));
        Assert.Equal(999, expiry.ExpireAfterUpdate(1, "hello", 0, 999));
        Assert.Equal(999, expiry.ExpireAfterRead(1, "hello", 0, 999));
    }

    [Fact]
    public void FuncExpiry_IndependentFunctions_EachEventUsesItsOwn()
    {
        var expiry = new FuncExpiry<int, string>(
            afterCreate: (_, _) => TimeSpan.FromTicks(1),
            afterUpdate: (_, _) => TimeSpan.FromTicks(2),
            afterRead: (_, _) => TimeSpan.FromTicks(3));

        Assert.Equal(1 * NanosPerTick, expiry.ExpireAfterCreate(1, "a", 0));
        Assert.Equal(2 * NanosPerTick, expiry.ExpireAfterUpdate(1, "a", 0, 999));
        Assert.Equal(3 * NanosPerTick, expiry.ExpireAfterRead(1, "a", 0, 999));
    }

    [Fact]
    public void FuncExpiry_NullUpdateOrRead_KeepsCurrentDuration()
    {
        var expiry = new FuncExpiry<int, string>(
            afterCreate: (_, _) => TimeSpan.FromTicks(1),
            afterUpdate: null,
            afterRead: null);

        Assert.Equal(42, expiry.ExpireAfterUpdate(1, "a", 0, 42));
        Assert.Equal(7, expiry.ExpireAfterRead(1, "a", 0, 7));
    }

    [Fact]
    public void FuncExpiry_NullCreateFunction_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new FuncExpiry<int, string>(null!));
    }

    [Fact]
    public void FuncWeigher_ReturnsFunctionResult()
    {
        var weigher = new FuncWeigher<int, string>((_, v) => v.Length);

        Assert.Equal(4, weigher.Weigh(1, "abcd"));
    }

    [Fact]
    public void FuncCacheLoader_Load_InvokesFunction()
    {
        var loader = new FuncCacheLoader<int, string>(k => "v" + k);

        Assert.Equal("v7", loader.Load(7));
    }

    [Fact]
    public void FuncRemovalListener_ForwardsKeyValueAndCause()
    {
        (int? Key, string? Value, RemovalCause Cause)? captured = null;
        var listener = new FuncRemovalListener<int, string>((k, v, c) => captured = (k, v, c));

        listener.OnRemoval(3, "x", RemovalCause.Size);

        Assert.Equal((3, "x", RemovalCause.Size), captured);
    }

    [Fact]
    public void FuncExecutor_RunsTheCommand()
    {
        int runs = 0;
        var executor = new FuncExecutor(action => action());

        executor.Execute(() => runs++);

        Assert.Equal(1, runs);
    }

    [Fact]
    public void Builder_DelegateOverloads_UseFuncAdapters_EndToEnd()
    {
        var evicted = new List<int>();
        var cache = Cache.NewBuilder<int, string>()
            .MaximumWeight(100)
            .Weigher((_, v) => v.Length)
            .RemovalListener((k, _, _) => { if (k is int i) evicted.Add(i); })
            .Executor(DirectExecutor.Instance)
            .Build();

        for (int i = 0; i < 50; i++)
        {
            cache.Put(i, new string('x', 10));
        }
        cache.CleanUp();

        Assert.True(cache.EstimatedSize() <= (100 / 10) + 1);
        Assert.NotEmpty(evicted);
    }
}
