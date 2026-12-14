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

    [Fact]
    public async Task TryAcquire_WhenMoreThanMaxCountKeysExistButOursIsAmongTheFirst_ShouldKeepTheSlot()
    {
        // Arrange: two older keys, our key, and one newer key, for a maxCount of 3.
        await using var consul = new FakeConsul(
            Other("holder-a", createIndex: 10),
            Other("holder-b", createIndex: 11),
            Own(createIndex: 12),
            Other("holder-c", createIndex: 13));
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();

        // Act
        SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync(
            Semaphore, "holder-1", 3, new Dictionary<string, string>(), TimeSpan.FromMinutes(1));

        // Assert: the newer key must roll back, not ours. The token is the index of our acquire.
        result.ShouldBe(SemaphoreAcquireResult.Success(12));
        consul.Requests.ShouldNotContain("PUT /v1/session/destroy/session-1");
    }

    [Fact]
    public async Task TryAcquire_WhenMaxCountOlderKeysExist_ShouldRollBack()
    {
        // Arrange: three older keys for a maxCount of 3.
        await using var consul = new FakeConsul(
            Other("holder-a", createIndex: 10),
            Other("holder-b", createIndex: 11),
            Other("holder-c", createIndex: 12),
            Own(createIndex: 13));
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();

        // Act
        SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync(
            Semaphore, "holder-1", 3, new Dictionary<string, string>(), TimeSpan.FromMinutes(1));

        // Assert: no slot and no token, and the session (with the key) is destroyed.
        result.ShouldBe(SemaphoreAcquireResult.NotAcquired);
        consul.Requests.ShouldContain("PUT /v1/session/destroy/session-1");
        (await provider.IsHoldingAsync(Semaphore, "holder-1")).ShouldBeFalse();
    }

    [Fact]
    public async Task TryAcquire_WhenAnOlderHolderRenewedAfterOurAcquire_ShouldStillRankItFirst()
    {
        // Arrange: the older holder sent a heartbeat after our acquire, so its ModifyIndex is larger
        // than ours. Its CreateIndex is still smaller, so with maxCount 1 the slot is its slot.
        await using var consul = new FakeConsul(
            Other("holder-a", createIndex: 10, modifyIndex: 50),
            Own(createIndex: 20));
        await using ConsulSemaphoreProvider provider = consul.CreateProvider();

        // Act
        SemaphoreAcquireResult result = await provider.TryAcquireWithFencingTokenAsync(
            Semaphore, "holder-1", 1, new Dictionary<string, string>(), TimeSpan.FromMinutes(1));

        // Assert
        result.ShouldBe(SemaphoreAcquireResult.NotAcquired);
        consul.Requests.ShouldContain("PUT /v1/session/destroy/session-1");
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

    private static string Own(long createIndex) => Entry(OwnKey, "session-1", createIndex, createIndex);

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
    /// A fake of the parts of the Consul HTTP API that the acquire uses. The semaphore is empty at the count check;
    /// the listing after the acquire returns the given entries. After session-1 is destroyed, our key is gone.
    /// </summary>
    private sealed class FakeConsul : IAsyncDisposable
    {
        private readonly HttpListener listener = new();
        private readonly string[] entriesAfterAcquire;
        private readonly Task serveTask;
        private int sessionsCreated;
        private int listings;
        private volatile bool ownSessionDestroyed;

        public FakeConsul(params string[] entriesAfterAcquire)
        {
            this.entriesAfterAcquire = entriesAfterAcquire;
            Port = GetFreePort();
            listener.Prefixes.Add($"http://localhost:{Port}/");
            listener.Start();
            serveTask = Task.Run(ServeAsync);
        }

        public int Port { get; }

        public ConcurrentQueue<string> Requests { get; } = new();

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
            listener.Stop();
            listener.Close();
            await serveTask;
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

                Respond(context);
            }
        }

        private void Respond(HttpListenerContext context)
        {
            HttpListenerRequest request = context.Request;
            string path = request.Url!.AbsolutePath;
            string? acquire = request.QueryString["acquire"];
            Requests.Enqueue(acquire == null ? $"{request.HttpMethod} {path}" : $"{request.HttpMethod} {path}?acquire={acquire}");

            int status = 200;
            string body;
            if (path == "/v1/session/create")
            {
                body = $"{{\"ID\":\"session-{Interlocked.Increment(ref sessionsCreated)}\"}}";
            }
            else if (path.StartsWith("/v1/session/destroy/", StringComparison.Ordinal))
            {
                if (path == "/v1/session/destroy/session-1")
                    ownSessionDestroyed = true;
                body = "true";
            }
            else if (path == $"/v1/kv/{OwnKey}" && acquire != null)
            {
                body = "true";
            }
            else if (path == $"/v1/kv/{OwnKey}" && request.HttpMethod == "GET" && !ownSessionDestroyed)
            {
                body = $"[{Own(1)}]";
            }
            else if (path == $"/v1/kv/{Prefix}" && request.HttpMethod == "GET" && Interlocked.Increment(ref listings) > 1)
            {
                body = $"[{string.Join(',', entriesAfterAcquire)}]";
            }
            else
            {
                // Consul answers a read of a key or prefix that does not exist with 404.
                status = 404;
                body = string.Empty;
            }

            byte[] bytes = Encoding.UTF8.GetBytes(body);
            context.Response.StatusCode = status;
            context.Response.ContentType = status == 200 ? "application/json" : "text/plain";
            context.Response.Headers["X-Consul-Index"] = "5";
            context.Response.Headers["X-Consul-LastContact"] = "0";
            context.Response.Headers["X-Consul-KnownLeader"] = "true";
            context.Response.ContentLength64 = bytes.Length;
            context.Response.OutputStream.Write(bytes);
            context.Response.Close();
        }
    }
}
