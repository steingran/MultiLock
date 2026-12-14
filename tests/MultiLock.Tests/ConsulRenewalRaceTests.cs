using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MultiLock.Consul;
using MultiLock.Exceptions;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests for a session that becomes invalid between the read and the write of a renewal. The window is too short
/// to hit against a real Consul, so these tests run the provider against a fake Consul HTTP API that answers the
/// write of the renewal the way Consul 1.17 answers a KV acquire with an invalid session.
/// </summary>
public sealed class ConsulRenewalRaceTests
{
    private const string Group = "race-group";
    private const string Key = "test-leader-election/race-group";

    [Fact]
    public async Task TryAcquireLeadership_WhenTheSessionBecomesInvalidDuringRenewal_ShouldAcquireWithANewSession()
    {
        // Arrange
        await using var consul = new FakeConsul("raft apply failed: invalid session \"session-1\"");
        await using ConsulLeaderElectionProvider provider = consul.CreateProvider();
        var metadata = new Dictionary<string, string>();

        (await provider.TryAcquireLeadershipAsync(Group, "participant-1", metadata, TimeSpan.FromMinutes(1))).ShouldBeTrue();

        // Act
        bool acquired = await provider.TryAcquireLeadershipAsync(Group, "participant-1", metadata, TimeSpan.FromMinutes(1));

        // Assert: the provider acquired with a new session and registered it, so the release destroys it.
        acquired.ShouldBeTrue();
        consul.Requests.ShouldContain($"PUT /v1/kv/{Key}?acquire=session-2");
        await provider.ReleaseLeadershipAsync(Group, "participant-1");
        consul.Requests.ShouldContain("PUT /v1/session/destroy/session-2");
        consul.Requests.ShouldNotContain("PUT /v1/session/destroy/session-1");
    }

    [Fact]
    public async Task TryAcquireLeadership_WhenTheRenewalFailsWithAnotherServerError_ShouldThrow()
    {
        // Arrange
        await using var consul = new FakeConsul("rpc error: No cluster leader");
        await using ConsulLeaderElectionProvider provider = consul.CreateProvider();
        var metadata = new Dictionary<string, string>();

        (await provider.TryAcquireLeadershipAsync(Group, "participant-1", metadata, TimeSpan.FromMinutes(1))).ShouldBeTrue();

        // Act & Assert: only an invalid session means that the session is lost; other errors are reported.
        await Should.ThrowAsync<LeaderElectionProviderException>(
            () => provider.TryAcquireLeadershipAsync(Group, "participant-1", metadata, TimeSpan.FromMinutes(1)));
        consul.Requests.ShouldNotContain($"PUT /v1/kv/{Key}?acquire=session-2");
    }

    /// <summary>
    /// A fake of the parts of the Consul HTTP API that the provider uses. The first KV acquire with session-1
    /// succeeds; the second one (the renewal) fails with HTTP 500 and the given message. The key stays locked by
    /// session-1 when it is read.
    /// </summary>
    private sealed class FakeConsul : IAsyncDisposable
    {
        private readonly HttpListener listener = new();
        private readonly string renewalError;
        private readonly Task serveTask;
        private int sessionsCreated;
        private int acquiresWithFirstSession;

        public FakeConsul(string renewalError)
        {
            this.renewalError = renewalError;
            Port = GetFreePort();
            listener.Prefixes.Add($"http://localhost:{Port}/");
            listener.Start();
            serveTask = Task.Run(ServeAsync);
        }

        public int Port { get; }

        public ConcurrentQueue<string> Requests { get; } = new();

        public ConsulLeaderElectionProvider CreateProvider() =>
            new(Options.Create(new ConsulLeaderElectionOptions
                {
                    Address = $"http://localhost:{Port}",
                    KeyPrefix = "test-leader-election",
                    SessionTtl = TimeSpan.FromSeconds(60),
                    SessionLockDelay = TimeSpan.Zero
                }),
                NullLogger<ConsulLeaderElectionProvider>.Instance);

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
            else if (path.StartsWith("/v1/session/renew/", StringComparison.Ordinal))
            {
                body = $"[{{\"ID\":\"{path["/v1/session/renew/".Length..]}\"}}]";
            }
            else if (path.StartsWith("/v1/session/destroy/", StringComparison.Ordinal))
            {
                body = "true";
            }
            else if (path == $"/v1/kv/{Key}" && request.HttpMethod == "GET")
            {
                string value = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"LeaderId\":\"participant-1\"}"));
                body = $"[{{\"Key\":\"{Key}\",\"Session\":\"session-1\",\"Value\":\"{value}\",\"LockIndex\":1,\"Flags\":0,\"CreateIndex\":1,\"ModifyIndex\":5}}]";
            }
            else if (path == $"/v1/kv/{Key}" && acquire == "session-1" && Interlocked.Increment(ref acquiresWithFirstSession) > 1)
            {
                status = 500;
                body = renewalError;
            }
            else if (path == $"/v1/kv/{Key}" && acquire != null)
            {
                body = "true";
            }
            else
            {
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
