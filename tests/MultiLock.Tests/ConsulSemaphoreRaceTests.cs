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
        consul.Requests.ShouldContain($"GET /v1/kv/{Prefix} consistent");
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
        await using var consul = new FakeConsul([Other("holder-a", createIndex: 10)], ownCreateIndex: null);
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
        // Arrange: at the listing, our key is locked by another session.
        await using var consul = new FakeConsul([], ownCreateIndex: 10, ownSessionInListing: "session-other");
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();

        // Act
        SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync(
            Semaphore, "holder-1", 3, NoMetadata, TimeSpan.FromMinutes(1));

        // Assert
        result.ShouldBe(SemaphoreAcquireResult.NotAcquired);
        consul.Requests.ShouldContain("PUT /v1/session/destroy/session-1");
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
        consul.OwnKeySession = "session-other";

        // Act
        bool heartbeat = await provider.UpdateHeartbeatAsync(Semaphore, "holder-1", NoMetadata);

        // Assert: the key of another session is not our slot, and it is not changed.
        heartbeat.ShouldBeFalse();
        consul.Requests.ShouldNotContain(request => request.StartsWith($"PUT /v1/kv/{OwnKey}", StringComparison.Ordinal)
            && !request.Contains("acquire=", StringComparison.Ordinal));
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
    /// entries and our key, until session-1 is destroyed, which deletes our key.
    /// </summary>
    private sealed class FakeConsul : IAsyncDisposable
    {
        private readonly HttpListener listener = new();
        private readonly string[] otherEntries;
        private readonly long? ownCreateIndex;
        private readonly long ownModifyIndex;
        private readonly string ownSessionInListing;
        private readonly bool blockRankingListing;
        private readonly TaskCompletionSource rankingListingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource releaseBlockedListing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentBag<Task> responses = [];
        private readonly Task serveTask;
        private int sessionsCreated;
        private int listings;
        private volatile bool ownKeyAcquired;
        private volatile bool ownSessionDestroyed;

        public FakeConsul(
            string[] otherEntries,
            long? ownCreateIndex,
            long? ownModifyIndex = null,
            string ownSessionInListing = "session-1",
            bool blockRankingListing = false)
        {
            this.otherEntries = otherEntries;
            this.ownCreateIndex = ownCreateIndex;
            this.ownModifyIndex = ownModifyIndex ?? ownCreateIndex ?? 0;
            this.ownSessionInListing = ownSessionInListing;
            this.blockRankingListing = blockRankingListing;
            Port = GetFreePort();
            listener.Prefixes.Add($"http://localhost:{Port}/");
            listener.Start();
            serveTask = Task.Run(ServeAsync);
        }

        public int Port { get; }

        public ConcurrentQueue<string> Requests { get; } = new();

        public ConcurrentQueue<string> SessionBodies { get; } = new();

        /// <summary>The session that locks our key when the key is read on its own.</summary>
        public string OwnKeySession { get; set; } = "session-1";

        public Task RankingListingStarted => rankingListingStarted.Task;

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

        private string OwnEntry(string session) =>
            Entry(OwnKey, session, ownCreateIndex ?? 0, ownModifyIndex);

        private bool OwnKeyExists => ownKeyAcquired && !ownSessionDestroyed && ownCreateIndex != null;

        private async Task RespondAsync(HttpListenerContext context)
        {
            HttpListenerRequest request = context.Request;
            string path = request.Url!.AbsolutePath;
            string? acquire = request.QueryString["acquire"];
            string? cas = request.QueryString["cas"];
            bool consistent = request.Url.Query.TrimStart('?').Split('&').Any(part => part == "consistent" || part.StartsWith("consistent=", StringComparison.Ordinal));
            Requests.Enqueue(acquire != null ? $"{request.HttpMethod} {path}?acquire={acquire}"
                : cas != null ? $"{request.HttpMethod} {path}?cas={cas}"
                : consistent ? $"{request.HttpMethod} {path} consistent"
                : $"{request.HttpMethod} {path}");

            int status = 200;
            string body;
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
                if (path == "/v1/session/destroy/session-1")
                    ownSessionDestroyed = true;
                body = "true";
            }
            else if (path == $"/v1/kv/{OwnKey}" && acquire != null)
            {
                bool acquired = acquire == "session-1";
                ownKeyAcquired |= acquired;
                body = acquired ? "true" : "false";
            }
            else if (path == $"/v1/kv/{OwnKey}" && cas != null)
            {
                body = "true";
            }
            else if (path == $"/v1/kv/{OwnKey}" && request.HttpMethod == "GET" && OwnKeyExists)
            {
                body = $"[{OwnEntry(OwnKeySession)}]";
            }
            else if (path == $"/v1/kv/{Prefix}" && request.HttpMethod == "GET" && Interlocked.Increment(ref listings) > 1)
            {
                if (blockRankingListing && listings == 2)
                {
                    rankingListingStarted.TrySetResult();
                    await releaseBlockedListing.Task;
                }

                IEnumerable<string> entries = OwnKeyExists ? otherEntries.Append(OwnEntry(ownSessionInListing)) : otherEntries;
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
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException)
            {
                // The client stopped waiting (a canceled request), or the fake was stopped.
            }
        }
    }
}
