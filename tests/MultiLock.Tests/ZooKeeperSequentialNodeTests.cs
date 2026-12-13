using MultiLock.ZooKeeper;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

public class ZooKeeperSequentialNodeTests
{
    [Theory]
    [InlineData("holder1-0000000000", 0)]
    [InlineData("holder1-0000000042", 42)]
    [InlineData("zzz-0000000001", 1)]
    [InlineData("my-holder.01-0000000005", 5)]
    public void GetSequenceNumber_WithSequentialNodeName_ReturnsSequenceSuffix(string nodeName, long expected)
    {
        ZooKeeperSequentialNode.GetSequenceNumber(nodeName).ShouldBe(expected);
    }

    [Theory]
    [InlineData("no-sequence-suffix")]
    [InlineData("trailing-hyphen-")]
    [InlineData("nohyphen")]
    [InlineData("")]
    [InlineData("holder-+42")]
    [InlineData("holder- 42")]
    [InlineData("holder-42 ")]
    public void GetSequenceNumber_WithUnparsableName_SortsLast(string nodeName)
    {
        ZooKeeperSequentialNode.GetSequenceNumber(nodeName).ShouldBe(long.MaxValue);
    }

    [Fact]
    public void OrderingBySequence_ReflectsCreationOrder_NotHolderIdSort()
    {
        // "zzz" acquired first (sequence 1), "aaa" second (sequence 2). A lexicographic sort of
        // the full node names would put "aaa" first and let a later creator rank itself within
        // maxCount ahead of an established holder; sequence order must win.
        var children = new List<string> { "aaa-0000000002", "zzz-0000000001" };

        List<string> sorted = ZooKeeperSequentialNode.OrderByCreation(children);

        sorted.ShouldBe(new[] { "zzz-0000000001", "aaa-0000000002" });
    }

    [Fact]
    public void OrderingBySequence_WithHyphenatedHolderIds_UsesLastHyphenSuffix()
    {
        var children = new List<string>
        {
            "web-worker-2-0000000003",
            "api-node-1-0000000001",
            "web-worker-1-0000000002"
        };

        List<string> sorted = ZooKeeperSequentialNode.OrderByCreation(children);

        sorted.ShouldBe(new[] { "api-node-1-0000000001", "web-worker-1-0000000002", "web-worker-2-0000000003" });
    }

    [Fact]
    public void OrderByCreation_ElectionNodes_PutsFirstCreatorFirst_NotLowestParticipantId()
    {
        // Issue #219: "p-5" created its election node first, then "p-0". A sort by name puts
        // "p-0" first, so both participants believed they were the leader.
        var children = new List<string> { "p-0-0000000001", "p-5-0000000000" };

        List<string> sorted = ZooKeeperSequentialNode.OrderByCreation(children);

        sorted[0].ShouldBe("p-5-0000000000");
    }

    [Fact]
    public void OrderByCreation_WithUnparsableNames_PutsThemLastInStableOrder()
    {
        var children = new List<string> { "foreign-b", "holder-0000000007", "foreign-a" };

        List<string> sorted = ZooKeeperSequentialNode.OrderByCreation(children);

        sorted.ShouldBe(new[] { "holder-0000000007", "foreign-a", "foreign-b" });
    }
}
