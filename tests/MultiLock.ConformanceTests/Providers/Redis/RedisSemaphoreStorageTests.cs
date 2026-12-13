using Microsoft.Extensions.Options;
using MultiLock.ConformanceTests.Infrastructure;
using MultiLock.Redis;
using Shouldly;
using StackExchange.Redis;
using Xunit;

namespace MultiLock.ConformanceTests.Providers.Redis;

[Collection(RedisBackend.Collection)]
public class RedisSemaphoreStorageTests(RedisBackend backend)
{
    private RedisSemaphoreProvider CreateProvider(string prefix) =>
        new(Options.Create(new RedisSemaphoreOptions { ConnectionString = backend.ConnectionString, KeyPrefix = prefix }),
            TestLogging.For<RedisSemaphoreProvider>());

    private static Task<SemaphoreAcquireResult> AcquireAsync(RedisSemaphoreProvider provider, string name, string holder = "holder") =>
        provider.TryAcquireWithFencingTokenAsync(name, holder, 1, new Dictionary<string, string>(), TimeSpan.FromMinutes(1));

    [Theory]
    [InlineData(0)]
    [InlineData(10000)]
    public async Task LastRelease_LeavesOnlyPersistentSlotCounter(int expiredCount)
    {
        string prefix = $"cleanup-{Guid.NewGuid():N}";
        await using var provider = CreateProvider(prefix);
        using var connection = await ConnectionMultiplexer.ConnectAsync(backend.ConnectionString);
        IDatabase db = connection.GetDatabase();
        string tag = $"{{{prefix}:order}}";
        if (expiredCount > 0)
        {
            await db.ScriptEvaluateAsync(@"
                for i = 1, tonumber(ARGV[1]) do
                    redis.call('ZADD', KEYS[1], 0, i)
                    redis.call('HSET', KEYS[2], i, '{}')
                end", [$"{tag}:holders", $"{tag}:data"], [expiredCount]);
        }

        (await AcquireAsync(provider, "order")).ShouldBe(SemaphoreAcquireResult.Success(1));
        (await db.SortedSetLengthAsync($"{tag}:holders")).ShouldBe(1);
        (await db.HashLengthAsync($"{tag}:data")).ShouldBe(1);
        await provider.ReleaseAsync("order", "holder");

        IServer server = connection.GetServer(connection.GetEndPoints().Single());
        RedisKey counter = server.Keys(pattern: $"*{prefix}*").Single();
        counter.ToString().ShouldEndWith($":{prefix}:fencing");
        connection.HashSlot(counter).ShouldBe(connection.HashSlot((RedisKey)$"{tag}:holders"));
        (await db.KeyTimeToLiveAsync(counter)).ShouldBeNull();
        (await AcquireAsync(provider, "order")).ShouldBe(SemaphoreAcquireResult.Success(2));
        await provider.ReleaseAsync("order", "holder");
    }

    [Fact]
    public async Task LegacyCounters_InSameSlot_AdvancePastBothCounters()
    {
        // Both names use slot 13771. The old script rounded 2^53 + 3 up to 2^53 + 4.
        const string counter = "{29038}:migration:fencing";
        const string first = "{migration:185}:fencing";
        const string second = "{migration:3160}:fencing";
        const long legacy = 9007199254740995;
        await using var provider = CreateProvider("migration");
        using var connection = await ConnectionMultiplexer.ConnectAsync(backend.ConnectionString);
        IDatabase db = connection.GetDatabase();
        await db.StringSetAsync(first, legacy);
        await db.StringSetAsync(second, 12);

        (await AcquireAsync(provider, "185")).ShouldBe(SemaphoreAcquireResult.Success(legacy + 2));
        (await db.KeyExistsAsync(first)).ShouldBeFalse();
        (await AcquireAsync(provider, "185")).ShouldBe(SemaphoreAcquireResult.Success(legacy + 2));
        (await AcquireAsync(provider, "185", "other")).ShouldBe(SemaphoreAcquireResult.NotAcquired);
        (await AcquireAsync(provider, "3160")).ShouldBe(SemaphoreAcquireResult.Success(legacy + 3));
        (await db.KeyExistsAsync(second)).ShouldBeFalse();
        ((long)await db.StringGetAsync(counter)).ShouldBe(legacy + 3);
        await provider.ReleaseAsync("185", "holder");
        await provider.ReleaseAsync("3160", "holder");
    }
}
