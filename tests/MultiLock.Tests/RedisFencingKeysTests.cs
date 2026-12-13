using MultiLock.Redis;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

public class RedisFencingKeysTests
{
    [Theory]
    [InlineData("foo", 12182)]
    [InlineData("bar", 5061)]
    [InlineData("123456789", 12739)]
    [InlineData("semaphore:order", 7680)]
    public void Slot_MatchesRedisClusterKeyslot(string tag, int expected)
    {
        RedisFencingKeys.Slot(tag).ShouldBe(expected);
    }

    [Theory]
    [InlineData("semaphore", "order", "8591")]
    [InlineData("test", "order", "1428")]
    [InlineData("migration", "185", "29038")]
    [InlineData("migration", "3160", "29038")]
    public void Counter_UsesStableTagInSameSlot(string prefix, string name, string tag)
    {
        RedisFencingKeys.Counter(prefix, name).ShouldBe($"{{{tag}}}:{prefix}:fencing");
        RedisFencingKeys.Slot(tag).ShouldBe(RedisFencingKeys.Slot($"{prefix}:{name}"));
    }
}
