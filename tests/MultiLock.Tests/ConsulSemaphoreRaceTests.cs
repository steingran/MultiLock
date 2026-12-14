using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Consul;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MultiLock.Consul;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests for contenders that pass the count check of the Consul semaphore at the same time and all write their
/// holder key. Only the first <c>maxCount</c> keys by <c>CreateIndex</c> keep a slot. The race is too short to set
/// up against a real Consul, so the provider runs against a fake Consul HTTP API that reports the other keys.
/// </summary>
public sealed class ConsulSemaphoreRaceTests
{
    private const string Semaphore = "race-semaphore";
    private const string Prefix = "test-semaphore/race-semaphore/";
    private const string OwnKey = Prefix + "holder-1";
    private static readonly Dictionary<string, string> NoMetadata = new();

    [Fact]
    public async Task TryAcquire_WhenMoreThanMaxCountKeysExistButOursIsAmongTheFirst_ShouldKeepTheSlot()
    {
        // Arrange: two older keys, our key, and one newer key, for a maxCount of 3.
        await using var consul = new FakeConsul(
            [Other("holder-a", createIndex: 10), Other("holder-b", createIndex: 11), Other("holder-c", createIndex: 13)],
            ownCreateIndex: 12);
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();

        // Act
        SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync(
            Semaphore, "holder-1", 3, NoMetadata, TimeSpan.FromMinutes(1));

        // Assert: the newer key must roll back, not ours. The token is the index of our acquire. The ranking
        // reads with strong consistency, and the session deletes the key when it ends.
        result.ShouldBe(SemaphoreAcquireResult.Success(12));
        consul.Requests.ShouldNotContain("PUT /v1/session/destroy/session-1");
        consul.Requests.Count(request => request == $"GET /v1/kv/{Prefix} consistent").ShouldBe(2, "the count check and the ranking");
        consul.SessionBodies.ShouldHaveSingleItem().ShouldContain("\"Behavior\":\"delete\"", Case.Insensitive);
    }

    [Fact]
    public async Task TryAcquire_WhenMaxCountOlderKeysExist_ShouldRollBack()
    {
        // Arrange: three older keys for a maxCount of 3.
        await using var consul = new FakeConsul(
            [Other("holder-a", createIndex: 10), Other("holder-b", createIndex: 11), Other("holder-c", createIndex: 12)],
            ownCreateIndex: 13);
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();

        // Act
        SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync(
            Semaphore, "holder-1", 3, NoMetadata, TimeSpan.FromMinutes(1));

        // Assert: no slot and no token, and the session (with the key) is destroyed, so the count is back to 3.
        result.ShouldBe(SemaphoreAcquireResult.NotAcquired);
        consul.Requests.ShouldContain("PUT /v1/session/destroy/session-1");
        (await provider.IsHoldingAsync(Semaphore, "holder-1")).ShouldBeFalse();
        (await provider.GetCurrentCountAsync(Semaphore, TimeSpan.FromMinutes(1))).ShouldBe(3);
    }

    [Fact]
    public async Task TryAcquire_WhenAnOlderHolderRenewedAfterOurAcquire_ShouldStillRankItFirst()
    {
        // Arrange: the older holder sent a heartbeat after our acquire, so its ModifyIndex is larger
        // than ours. Its CreateIndex is still smaller, so with maxCount 1 the slot is its slot.
        await using var consul = new FakeConsul(
            [Other("holder-a", createIndex: 10, modifyIndex: 50)],
            ownCreateIndex: 20);
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();

        // Act
        SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync(
            Semaphore, "holder-1", 1, NoMetadata, TimeSpan.FromMinutes(1));

        // Assert
        result.ShouldBe(SemaphoreAcquireResult.NotAcquired);
        consul.Requests.ShouldContain("PUT /v1/session/destroy/session-1");
    }

    [Fact]
    public async Task TryAcquire_WhenOurKeyExistedBeforeTheAcquire_ShouldUseTheIndexOfTheAcquireAsToken()
    {
        // Arrange: our key was created at index 10 and our acquire wrote it at index 50.
        await using var consul = new FakeConsul(
            [Other("holder-a", createIndex: 30)],
            ownCreateIndex: 10,
            ownModifyIndex: 50);
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();

        // Act
        SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync(
            Semaphore, "holder-1", 1, NoMetadata, TimeSpan.FromMinutes(1));

        // Assert: the key ranks by its CreateIndex, the token is the ModifyIndex of the acquire.
        result.ShouldBe(SemaphoreAcquireResult.Success(50));
    }

    [Fact]
    public async Task TryAcquire_WhenOurKeyIsGoneBeforeTheListing_ShouldRollBack()
    {
        // Arrange: the acquire succeeds, but the listing after it does not have our key.
        await using var consul = new FakeConsul([Other("holder-a", createIndex: 10)], ownCreateIndex: 20, ownerAfterAcquire: null);
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();

        // Act
        SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync(
            Semaphore, "holder-1", 3, NoMetadata, TimeSpan.FromMinutes(1));

        // Assert
        result.ShouldBe(SemaphoreAcquireResult.NotAcquired);
        consul.Requests.ShouldContain("PUT /v1/session/destroy/session-1");
    }

    [Fact]
    public async Task TryAcquire_WhenAnotherSessionHoldsOurKeyAtTheListing_ShouldRollBack()
    {
        // Arrange: at the listing, our key was deleted and written again by another session.
        await using var consul = new FakeConsul([], ownCreateIndex: 10, ownerAfterAcquire: "session-other");
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();

        // Act
        SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync(
            Semaphore, "holder-1", 3, NoMetadata, TimeSpan.FromMinutes(1));

        // Assert: the rollback destroys only our session; the key of the other session stays.
        result.ShouldBe(SemaphoreAcquireResult.NotAcquired);
        consul.Requests.ShouldContain("PUT /v1/session/destroy/session-1");
        (await provider.GetCurrentCountAsync(Semaphore, TimeSpan.FromMinutes(1))).ShouldBe(1);
    }

    [Fact]
    public async Task TryAcquire_WhenCanceledDuringTheListingAfterTheWrite_ShouldThrowAndDestroyTheSession()
    {
        // Arrange: the listing after the acquire does not answer until the test ends.
        await using var consul = new FakeConsul([], ownCreateIndex: 10, blockRankingListing: true);
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();
        using var cancellation = new CancellationTokenSource();

        Task<SemaphoreAcquireResult> acquire = provider.TryAcquireWithFencingTokenAsync(
            Semaphore, "holder-1", 3, NoMetadata, TimeSpan.FromMinutes(1), cancellation.Token);
        await consul.RankingListingStarted.WaitAsync(TimeSpan.FromSeconds(30));

        // Act
        await cancellation.CancelAsync();

        // Assert: the cancellation passes through, and the written key does not stay behind.
        await Should.ThrowAsync<OperationCanceledException>(() => acquire);
        consul.Requests.ShouldContain("PUT /v1/session/destroy/session-1");
    }

    [Fact]
    public async Task UpdateHeartbeat_WhenAnotherSessionHoldsTheKey_ShouldReportTheSlotAsLost()
    {
        // Arrange: we hold a slot, then our key is deleted and written again by another session.
        await using var consul = new FakeConsul([], ownCreateIndex: 10);
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();
        (await provider.TryAcquireAsync(Semaphore, "holder-1", 1, NoMetadata, TimeSpan.FromMinutes(1))).ShouldBeTrue();
        consul.ReplaceOwnKey("session-other");

        // Act
        bool heartbeat = await provider.UpdateHeartbeatAsync(Semaphore, "holder-1", NoMetadata);

        // Assert: the key of another session is not our slot, and it is not changed.
        heartbeat.ShouldBeFalse();
        consul.Requests.ShouldNotContain(request => request.StartsWith($"PUT /v1/kv/{OwnKey}", StringComparison.Ordinal)
            && !request.Contains("acquire=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UpdateHeartbeat_WhenAnotherSessionReplacesTheKeyBeforeTheWrite_ShouldReportTheSlotAsLost()
    {
        // Arrange: we hold a slot. Between the read and the write of the heartbeat, our key is deleted and
        // written again by another session, so the write (a check-and-set) is rejected.
        await using var consul = new FakeConsul([], ownCreateIndex: 10);
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();
        (await provider.TryAcquireAsync(Semaphore, "holder-1", 1, NoMetadata, TimeSpan.FromMinutes(1))).ShouldBeTrue();
        consul.OnNextCas = () => consul.ReplaceOwnKey("session-other");

        // Act
        bool heartbeat = await provider.UpdateHeartbeatAsync(Semaphore, "holder-1", NoMetadata);

        // Assert: the rejected write is followed by a strongly consistent read of the key.
        heartbeat.ShouldBeFalse();
        consul.Requests.ShouldContain($"GET /v1/kv/{OwnKey} consistent");
    }

    [Fact]
    public async Task UpdateHeartbeat_WhenTheKeyIsDeletedBeforeTheWrite_ShouldReportTheSlotAsLost()
    {
        // Arrange: we hold a slot. Between the read and the write of the heartbeat, our key is deleted.
        await using var consul = new FakeConsul([], ownCreateIndex: 10);
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();
        (await provider.TryAcquireAsync(Semaphore, "holder-1", 1, NoMetadata, TimeSpan.FromMinutes(1))).ShouldBeTrue();
        consul.OnNextCas = consul.DeleteOwnKey;

        // Act
        bool heartbeat = await provider.UpdateHeartbeatAsync(Semaphore, "holder-1", NoMetadata);

        // Assert
        heartbeat.ShouldBeFalse();
        consul.Requests.ShouldContain($"GET /v1/kv/{OwnKey} consistent");
    }

    [Fact]
    public async Task UpdateHeartbeat_WhenCanceledDuringTheReadAfterARejectedWrite_ShouldThrow()
    {
        // Arrange: we hold a slot. The write of the heartbeat is rejected, and the read after it does not answer.
        await using var consul = new FakeConsul([], ownCreateIndex: 10);
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();
        (await provider.TryAcquireAsync(Semaphore, "holder-1", 1, NoMetadata, TimeSpan.FromMinutes(1))).ShouldBeTrue();
        consul.OnNextCas = () =>
        {
            consul.ReplaceOwnKey("session-1");
            consul.BlockNextOwnKeyGet();
        };
        using var cancellation = new CancellationTokenSource();
        Task<bool> heartbeat = provider.UpdateHeartbeatAsync(Semaphore, "holder-1", NoMetadata, cancellation.Token);
        await consul.OwnKeyGetBlocked.WaitAsync(TimeSpan.FromSeconds(30));

        // Act
        await cancellation.CancelAsync();

        // Assert
        await Should.ThrowAsync<OperationCanceledException>(() => heartbeat);
    }

    [Fact]
    public async Task UpdateHeartbeat_ThatFindsANewerSessionOfTheHolder_ShouldNotForgetIt()
    {
        // Arrange: we hold a slot with session-1, and our key is deleted out of band. A heartbeat starts and its
        // read of the key waits.
        await using var consul = new FakeConsul([], ownCreateIndex: 10);
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();
        (await provider.TryAcquireAsync(Semaphore, "holder-1", 1, NoMetadata, TimeSpan.FromMinutes(1))).ShouldBeTrue();
        consul.DeleteOwnKey();
        consul.BlockNextOwnKeyGet();
        Task<bool> lateHeartbeat = provider.UpdateHeartbeatAsync(Semaphore, "holder-1", NoMetadata);
        await consul.OwnKeyGetBlocked.WaitAsync(TimeSpan.FromSeconds(30));

        // Meanwhile an acquire finds the slot lost, drops session-1 and acquires again with session-2.
        SemaphoreAcquireResult reacquired = await provider.TryAcquireWithFencingTokenAsync(
            Semaphore, "holder-1", 1, NoMetadata, TimeSpan.FromMinutes(1));
        reacquired.Acquired.ShouldBeTrue();
        consul.Requests.ShouldContain($"PUT /v1/kv/{OwnKey}?acquire=session-2");

        // Act: the late heartbeat reads the key of session-2.
        consul.ReleaseOwnKeyGet();
        bool late = await lateHeartbeat;

        // Assert: the late heartbeat reports session-1 lost, but the provider still tracks session-2 and its token.
        late.ShouldBeFalse();
        (await provider.UpdateHeartbeatAsync(Semaphore, "holder-1", NoMetadata)).ShouldBeTrue();
        (await provider.TryAcquireWithFencingTokenAsync(Semaphore, "holder-1", 1, NoMetadata, TimeSpan.FromMinutes(1)))
            .ShouldBe(reacquired);
        await provider.ReleaseAsync(Semaphore, "holder-1");
        consul.Requests.ShouldContain("PUT /v1/session/destroy/session-2");
    }

    [Fact]
    public async Task TryAcquire_WhenTwoAcquiresOfTheSameHolderOverlap_ShouldRunThemOneAfterTheOther()
    {
        // Arrange: the first acquire waits in its listing after the write.
        await using var consul = new FakeConsul([], ownCreateIndex: 10, blockRankingListing: true);
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();
        Task<SemaphoreAcquireResult> first = provider.TryAcquireWithFencingTokenAsync(
            Semaphore, "holder-1", 1, NoMetadata, TimeSpan.FromMinutes(1));
        await consul.RankingListingStarted.WaitAsync(TimeSpan.FromSeconds(30));

        // Act: a second acquire of the same holder starts while the first one waits.
        Task<SemaphoreAcquireResult> second = provider.TryAcquireWithFencingTokenAsync(
            Semaphore, "holder-1", 1, NoMetadata, TimeSpan.FromMinutes(1));
        consul.ReleaseRankingListing();
        SemaphoreAcquireResult firstResult = await first.WaitAsync(TimeSpan.FromSeconds(30));
        SemaphoreAcquireResult secondResult = await second.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert: the second acquire waited for the first, then renewed its slot with the same session and token.
        // It made no count check and no listing of its own.
        firstResult.Acquired.ShouldBeTrue();
        secondResult.ShouldBe(firstResult);
        consul.Requests.Count(request => request == $"GET /v1/kv/{Prefix} consistent").ShouldBe(2);
        consul.Requests.Count(request => request == "PUT /v1/session/create").ShouldBe(1);
        consul.Requests.Count(request => request == "PUT /v1/session/renew/session-1").ShouldBe(1);
        provider.HolderGateCount.ShouldBe(0);
    }

    [Fact]
    public async Task Release_WhileAnAcquireRenewsTheSlot_ShouldWaitForTheAcquire()
    {
        // Arrange: we hold a slot. A second acquire renews it, and its read of the key waits.
        await using var consul = new FakeConsul([], ownCreateIndex: 10);
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();
        SemaphoreAcquireResult acquired = await provider.TryAcquireWithFencingTokenAsync(
            Semaphore, "holder-1", 1, NoMetadata, TimeSpan.FromMinutes(1));
        acquired.Acquired.ShouldBeTrue();
        consul.BlockNextOwnKeyGet();
        Task<SemaphoreAcquireResult> renewal = provider.TryAcquireWithFencingTokenAsync(
            Semaphore, "holder-1", 1, NoMetadata, TimeSpan.FromMinutes(1));
        await consul.OwnKeyGetBlocked.WaitAsync(TimeSpan.FromSeconds(30));

        // Act: a release starts during the renewal. Without the gate it would destroy the session now; give it the
        // chance to do so before the renewal continues.
        Task release = provider.ReleaseAsync(Semaphore, "holder-1");
        await Task.WhenAny(release, Task.Delay(TimeSpan.FromMilliseconds(200)));
        consul.ReleaseOwnKeyGet();
        SemaphoreAcquireResult renewed = await renewal.WaitAsync(TimeSpan.FromSeconds(30));
        await release.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert: the renewal kept the token of the slot, and the session was destroyed only after the renewal.
        renewed.ShouldBe(acquired);
        string[] requests = consul.Requests.ToArray();
        int renewalWrite = Array.FindLastIndex(requests, request => request.StartsWith($"PUT /v1/kv/{OwnKey}?cas=", StringComparison.Ordinal));
        int destroy = Array.IndexOf(requests, "PUT /v1/session/destroy/session-1");
        renewalWrite.ShouldBeGreaterThanOrEqualTo(0);
        destroy.ShouldBeGreaterThan(renewalWrite);
        provider.HolderGateCount.ShouldBe(0);
    }

    [Fact]
    public async Task HolderGates_ShouldBeRemovedAfterUse()
    {
        // Arrange
        await using var consul = new FakeConsul([], ownCreateIndex: 10);
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();

        // An acquire and a release.
        (await provider.TryAcquireAsync(Semaphore, "holder-1", 1, NoMetadata, TimeSpan.FromMinutes(1))).ShouldBeTrue();
        provider.HolderGateCount.ShouldBe(0);
        await provider.ReleaseAsync(Semaphore, "holder-1");
        provider.HolderGateCount.ShouldBe(0);

        // A release of a holder that has no slot.
        await provider.ReleaseAsync(Semaphore, "holder-2");
        provider.HolderGateCount.ShouldBe(0);
    }

    [Fact]
    public async Task HolderGates_ShouldBeRemovedAfterAFailedAcquire()
    {
        // Arrange: an older key takes the only slot, so the acquire rolls back.
        await using var consul = new FakeConsul([Other("holder-a", createIndex: 5)], ownCreateIndex: 10);
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();

        // Act
        bool acquired = await provider.TryAcquireAsync(Semaphore, "holder-1", 1, NoMetadata, TimeSpan.FromMinutes(1));

        // Assert
        acquired.ShouldBeFalse();
        provider.HolderGateCount.ShouldBe(0);
    }

    [Fact]
    public async Task HolderGates_ShouldBeRemovedAfterACanceledWaitAndACanceledAcquire()
    {
        // Arrange: the first acquire holds the gate and waits in its listing; a second acquire waits for the gate.
        await using var consul = new FakeConsul([], ownCreateIndex: 10, blockRankingListing: true);
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();
        using var firstCancellation = new CancellationTokenSource();
        using var secondCancellation = new CancellationTokenSource();
        Task<bool> first = provider.TryAcquireAsync(
            Semaphore, "holder-1", 1, NoMetadata, TimeSpan.FromMinutes(1), firstCancellation.Token);
        await consul.RankingListingStarted.WaitAsync(TimeSpan.FromSeconds(30));
        Task<bool> second = provider.TryAcquireAsync(
            Semaphore, "holder-1", 1, NoMetadata, TimeSpan.FromMinutes(1), secondCancellation.Token);

        // Act & Assert: the canceled wait gives its reference back; the gate stays for the first acquire.
        await secondCancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => second.WaitAsync(TimeSpan.FromSeconds(30)));
        provider.HolderGateCount.ShouldBe(1);

        // The first acquire is canceled in its listing; then no gate is left.
        await firstCancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(30)));
        provider.HolderGateCount.ShouldBe(0);
    }

    [Fact]
    public async Task TryAddSession_AfterDisposal_ShouldRefuseTheSession()
    {
        // An acquire that completes after disposal started must not register a session that disposal never
        // destroys; it destroys the session itself.
        await using var consul = new FakeConsul([], ownCreateIndex: 10);
        ConsulSemaphoreProvider provider = consul.CreateProvider();
        await provider.DisposeAsync();

        provider.TryAddSession(Semaphore, "holder-1", "session-1", 10).ShouldBeFalse();
    }

    [Fact]
    public async Task UpdateHeartbeat_WhenAConcurrentHeartbeatOfOurSessionWinsTheWrite_ShouldSucceed()
    {
        // Arrange: we hold a slot. Between the read and the write, another heartbeat of our session changes the key.
        await using var consul = new FakeConsul([], ownCreateIndex: 10);
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();
        (await provider.TryAcquireAsync(Semaphore, "holder-1", 1, NoMetadata, TimeSpan.FromMinutes(1))).ShouldBeTrue();
        consul.OnNextCas = () => consul.ReplaceOwnKey("session-1");

        // Act
        bool heartbeat = await provider.UpdateHeartbeatAsync(Semaphore, "holder-1", NoMetadata);

        // Assert: the key is still ours.
        heartbeat.ShouldBeTrue();
    }

    [Fact]
    public async Task UpdateHeartbeat_WhenOurSessionHoldsTheKey_ShouldSucceed()
    {
        // Arrange
        await using var consul = new FakeConsul([], ownCreateIndex: 10);
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();
        (await provider.TryAcquireAsync(Semaphore, "holder-1", 1, NoMetadata, TimeSpan.FromMinutes(1))).ShouldBeTrue();

        // Act & Assert
        (await provider.UpdateHeartbeatAsync(Semaphore, "holder-1", NoMetadata)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public void IsAmongFirstKeys_ShouldCountOnlyTheKeysCreatedBeforeOurs(int maxCount, bool expected)
    {
        // One key was created before ours. The newer key and a heartbeat (a larger ModifyIndex) do not count.
        // Each caller decides with its own maxCount.
        var own = new KVPair("s/b") { CreateIndex = 20, ModifyIndex = 20 };
        KVPair[] keys =
        [
            new("s/c") { CreateIndex = 30, ModifyIndex = 30 },
            own,
            new("s/a") { CreateIndex = 10, ModifyIndex = 90 },
        ];

        ConsulSemaphoreProvider.IsAmongFirstKeys(keys, own, maxCount).ShouldBe(expected);
    }

    [Fact]
    public void IsAmongFirstKeys_WhenCreateIndexesAreEqual_ShouldOrderByKey()
    {
        // Consul gives each key its own index, but the order must be total even if two were equal.
        var first = new KVPair("s/a") { CreateIndex = 10 };
        var second = new KVPair("s/b") { CreateIndex = 10 };
        KVPair[] keys = [second, first];

        ConsulSemaphoreProvider.IsAmongFirstKeys(keys, first, 1).ShouldBeTrue();
        ConsulSemaphoreProvider.IsAmongFirstKeys(keys, second, 1).ShouldBeFalse();
    }

    [Fact]
    public void IsAmongFirstKeys_ShouldCountAnOlderKeyWithoutASession()
    {
        // A key with no session still takes its place: if it were left out, an acquire of that key later would
        // put it before holders that already have a slot.
        var own = new KVPair("s/b") { CreateIndex = 20, Session = "session-1" };
        KVPair[] keys = [new("s/a") { CreateIndex = 10 }, own];

        ConsulSemaphoreProvider.IsAmongFirstKeys(keys, own, 1).ShouldBeFalse();
    }

    private static string Other(string holderId, long createIndex, long? modifyIndex = null) =>
        Entry(Prefix + holderId, $"other-{holderId}", createIndex, modifyIndex ?? createIndex);

    private static string Entry(string key, string session, long createIndex, long modifyIndex)
    {
        string holderId = key[Prefix.Length..];
        string value = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{{\"HolderId\":\"{holderId}\",\"SessionId\":\"{session}\"}}"));
        return $"{{\"Key\":\"{key}\",\"Session\":\"{session}\",\"Value\":\"{value}\",\"LockIndex\":1,\"Flags\":0," +
            $"\"CreateIndex\":{createIndex},\"ModifyIndex\":{modifyIndex}}}";
    }

    /// <summary>
    /// A fake of the parts of the Consul HTTP API that the semaphore uses. The semaphore is empty at the count check
    /// (the first listing). An acquire of our key with session-1 succeeds; after it, the listings return the other
    /// entries and our key. Our key has one owner at a time; destroying the owner's session deletes the key.
    /// </summary>
    private sealed class FakeConsul : IAsyncDisposable
    {
        private readonly HttpListener listener = new();
        private readonly string[] otherEntries;
        private readonly long ownCreateIndex;
        private readonly string? ownerAfterAcquire;
        private readonly bool blockRankingListing;
        private readonly TaskCompletionSource rankingListingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource releaseBlockedListing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource ownKeyGetBlocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource releaseOwnKeyGet = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentBag<Task> responses = [];
        private int blockNextOwnKeyGet;
        private readonly object keyLock = new();
        private readonly Task serveTask;
        private int sessionsCreated;
        private int listings;
        private long ownModifyIndex;
        // The session that locks our key, or null if the key does not exist. Guarded by keyLock.
        private string? ownKeyOwner;

        public FakeConsul(
            string[] otherEntries,
            long ownCreateIndex,
            long? ownModifyIndex = null,
            string? ownerAfterAcquire = "session-1",
            bool blockRankingListing = false)
        {
            this.otherEntries = otherEntries;
            this.ownCreateIndex = ownCreateIndex;
            this.ownModifyIndex = ownModifyIndex ?? ownCreateIndex;
            this.ownerAfterAcquire = ownerAfterAcquire;
            this.blockRankingListing = blockRankingListing;
            Port = GetFreePort();
            listener.Prefixes.Add($"http://localhost:{Port}/");
            listener.Start();
            serveTask = Task.Run(ServeAsync);
        }

        public int Port { get; }

        public ConcurrentQueue<string> Requests { get; } = new();

        public ConcurrentQueue<string> SessionBodies { get; } = new();

        /// <summary>Runs before the next check-and-set write of our key is applied.</summary>
        public Action? OnNextCas { get; set; }

        public Task RankingListingStarted => rankingListingStarted.Task;

        /// <summary>Completes when a blocked read of our key has arrived; see <see cref="BlockNextOwnKeyGet"/>.</summary>
        public Task OwnKeyGetBlocked => ownKeyGetBlocked.Task;

        /// <summary>The next read of our key waits until <see cref="ReleaseOwnKeyGet"/> or the end of the test.</summary>
        public void BlockNextOwnKeyGet() => Interlocked.Exchange(ref blockNextOwnKeyGet, 1);

        public void ReleaseOwnKeyGet() => releaseOwnKeyGet.TrySetResult();

        public void ReleaseRankingListing() => releaseBlockedListing.TrySetResult();

        /// <summary>Deletes our key, as if it was deleted out of band.</summary>
        public void DeleteOwnKey()
        {
            lock (keyLock)
                ownKeyOwner = null;
        }


        /// <summary>Writes our key again, locked by the given session, which changes its ModifyIndex.</summary>
        public void ReplaceOwnKey(string session)
        {
            lock (keyLock)
            {
                ownKeyOwner = session;
                ownModifyIndex += 100;
            }
        }

        public ConsulSemaphoreProvider CreateProvider() =>
            new(Options.Create(new ConsulSemaphoreOptions
                {
                    Address = $"http://localhost:{Port}",
                    KeyPrefix = "test-semaphore",
                    SessionTtl = TimeSpan.FromSeconds(60),
                    SessionLockDelay = TimeSpan.Zero
                }),
                NullLogger<ConsulSemaphoreProvider>.Instance);

        public async ValueTask DisposeAsync()
        {
            releaseBlockedListing.TrySetResult();
            releaseOwnKeyGet.TrySetResult();
            listener.Stop();
            listener.Close();
            await serveTask;
            await Task.WhenAll(responses);
        }

        private static int GetFreePort()
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        private async Task ServeAsync()
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception) when (!listener.IsListening)
                {
                    return;
                }
                catch (HttpListenerException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                // Answer each request on its own task, so a blocked listing does not hold up other requests.
                responses.Add(Task.Run(() => RespondAsync(context)));
            }
        }

        private string? OwnEntry()
        {
            lock (keyLock)
                return ownKeyOwner == null ? null : Entry(OwnKey, ownKeyOwner, ownCreateIndex, ownModifyIndex);
        }

        private async Task RespondAsync(HttpListenerContext context)
        {
            HttpListenerRequest request = context.Request;
            string path = request.Url!.AbsolutePath;
            string? acquire = request.QueryString["acquire"];
            string? cas = request.QueryString["cas"];
            bool consistent = request.Url.Query.TrimStart('?').Split('&')
                .Any(part => part == "consistent" || part.StartsWith("consistent=", StringComparison.Ordinal));
            Requests.Enqueue(acquire != null ? $"{request.HttpMethod} {path}?acquire={acquire}"
                : cas != null ? $"{request.HttpMethod} {path}?cas={cas}"
                : consistent ? $"{request.HttpMethod} {path} consistent"
                : $"{request.HttpMethod} {path}");

            if (path == $"/v1/kv/{OwnKey}" && request.HttpMethod == "GET" && Interlocked.Exchange(ref blockNextOwnKeyGet, 0) == 1)
            {
                ownKeyGetBlocked.TrySetResult();
                await releaseOwnKeyGet.Task;
            }

            int status = 200;
            string body;
            string? ownEntry;
            if (path == "/v1/session/create")
            {
                using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
                    SessionBodies.Enqueue(await reader.ReadToEndAsync());
                body = $"{{\"ID\":\"session-{Interlocked.Increment(ref sessionsCreated)}\"}}";
            }
            else if (path.StartsWith("/v1/session/renew/", StringComparison.Ordinal))
            {
                body = $"[{{\"ID\":\"{path["/v1/session/renew/".Length..]}\"}}]";
            }
            else if (path.StartsWith("/v1/session/destroy/", StringComparison.Ordinal))
            {
                string session = path["/v1/session/destroy/".Length..];
                lock (keyLock)
                {
                    if (ownKeyOwner == session)
                        ownKeyOwner = null;
                }

                body = "true";
            }
            else if (path == $"/v1/kv/{OwnKey}" && acquire != null)
            {
                lock (keyLock)
                {
                    bool acquired = ownKeyOwner == null || ownKeyOwner == acquire;
                    if (acquired)
                    {
                        // A later session writes the key again, at a new index.
                        if (acquire != "session-1")
                            ownModifyIndex += 100;
                        ownKeyOwner = acquire == "session-1" ? ownerAfterAcquire : acquire;
                    }
                    body = acquired ? "true" : "false";
                }
            }
            else if (path == $"/v1/kv/{OwnKey}" && cas != null)
            {
                Action? beforeCas = OnNextCas;
                OnNextCas = null;
                beforeCas?.Invoke();
                lock (keyLock)
                {
                    bool written = ownKeyOwner != null && cas == ownModifyIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (written)
                        ownModifyIndex++;
                    body = written ? "true" : "false";
                }
            }
            else if (path == $"/v1/kv/{OwnKey}" && request.HttpMethod == "GET" && (ownEntry = OwnEntry()) != null)
            {
                body = $"[{ownEntry}]";
            }
            else if (path == $"/v1/kv/{Prefix}" && request.HttpMethod == "GET" && Interlocked.Increment(ref listings) > 1)
            {
                if (blockRankingListing && listings == 2)
                {
                    rankingListingStarted.TrySetResult();
                    await releaseBlockedListing.Task;
                }

                ownEntry = OwnEntry();
                IEnumerable<string> entries = ownEntry != null ? otherEntries.Append(ownEntry) : otherEntries;
                body = $"[{string.Join(',', entries)}]";
            }
            else
            {
                // Consul answers a read of a key or prefix that does not exist with 404.
                status = 404;
                body = string.Empty;
            }

            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(body);
                context.Response.StatusCode = status;
                context.Response.ContentType = status == 200 ? "application/json" : "text/plain";
                context.Response.Headers["X-Consul-Index"] = "5";
                context.Response.Headers["X-Consul-LastContact"] = "0";
                context.Response.Headers["X-Consul-KnownLeader"] = "true";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException or InvalidOperationException)
            {
                // The client stopped waiting (a canceled request), or the fake was stopped. When the fake
                // is stopped while a canceled request waits, the listener can close the response first,
                // and on Linux a write to it then throws InvalidOperationException.
            }
        }
    }
}
