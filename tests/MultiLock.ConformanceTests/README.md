# MultiLock conformance tests

One shared set of rules that every provider must obey, run against the real backend of each
provider. The rules live once, in `Rules/`. Each provider joins the suite with a few lines in
`Providers/<Name>/` that say how to create the provider and how fast its leases expire.

Use the suite when you:

- **add a provider**: it is done when it passes the suite;
- **fix a bug or add a feature across providers**: the suite shows that every provider still
  behaves the same way.

## Running

The suite needs Docker. [Testcontainers](https://dotnet.testcontainers.org/) starts one container per
backend (SQL Server, PostgreSQL, Redis, Consul, ZooKeeper, Azurite) on random ports and removes it
afterwards, so you do not need `docker compose`, and the suite does not use the containers of
`tests/docker-compose.yml`.

```bash
# All rules against all providers (about 3 minutes per target framework)
dotnet test tests/MultiLock.ConformanceTests

# One provider
dotnet test tests/MultiLock.ConformanceTests --filter "FullyQualifiedName~.Redis."

# One rule against all providers
dotnet test tests/MultiLock.ConformanceTests --filter "Rule=LE-05"

# Logs of the providers, to find out why a rule fails
MULTILOCK_CONFORMANCE_LOG_LEVEL=Debug dotnet test tests/MultiLock.ConformanceTests --filter "Rule=LE-05"
```

The containers of different backends start and run in parallel. The tests of one backend run one
after the other and share its container; each test uses its own election group or semaphore names.

Each container must start in time, including the image pull. If it does not, the tests of that
backend fail with a `TimeoutException` that names the image. The limit is 150 seconds in CI (when the
environment variable `CI` is set), which keeps it below the `--blame-hang-timeout` of the conformance
job (180 seconds). Elsewhere the limit is 10 minutes. To use another limit, set
`MULTILOCK_CONFORMANCE_START_TIMEOUT_SECONDS`. In CI, the step "Pull conformance images" of
`.github/workflows/build-and-test.yml` pulls the images before the tests, so the limit there only has to
cover the start of the containers.

## How the suite models processes

Each provider instance stands for one process. A rule that needs "another process" creates another
instance against the same backend. A rule that needs "a process that crashed" calls `AbandonAsync`,
which disposes the instance without releasing anything. The In-Memory provider keeps its state in the
instance, so its "processes" are handles to one shared instance, and a crashed handle simply stops
sending heartbeats.

## Lease timing

Providers measure a lease in different ways. SQL Server, PostgreSQL, File System and In-Memory expire
it after the timeout that the caller passes; Redis and Azure Blob Storage after a duration in their
options; Consul after its session TTL (Consul may take up to twice the TTL); ZooKeeper when the session
of the client ends. Each provider class sets `Timing`:

- `Timeout`: the lock or slot timeout that the rules pass to the provider;
- `ExpiryWindow`: the longest time a lease may stay held after its holder stopped.

The rules about expiry wait `ExpiryWindow` plus 5 seconds of grace.

## Rules

### Leader election (`ILeaderElectionProvider`)

| ID | Rule |
|----|------|
| LE-01 | `HealthCheckAsync` returns true when the backend is reachable. |
| LE-02 | A group that nobody joined has no leader: `GetCurrentLeaderAsync` returns null and `IsLeaderAsync` returns false. |
| LE-03 | Acquiring a free group succeeds, and every instance sees the new leader. |
| LE-04 | Acquiring a group that another participant leads returns false and does not change the leader. |
| LE-05 | Acquiring again while leading returns true (a renewal). `LeaderElectionService.TryAcquireLeadershipAsync` makes this call when the instance already leads. |
| LE-06 | Acquiring again while leading sets `LeadershipAcquiredAt` to the time of the renewal. A heartbeat does not change it (LE-07). |
| LE-07 | A heartbeat by the leader returns true, moves `LastHeartbeat` forward and keeps `LeadershipAcquiredAt`. |
| LE-08 | A heartbeat by a participant that does not lead returns false and does not affect the leader. |
| LE-09 | Releasing frees the group at once: the leader is no longer reported, and another participant can acquire without waiting for the lease to expire. |
| LE-10 | Releasing by a participant that does not lead does nothing. |
| LE-11 | Releasing twice does not throw. |
| LE-12 | Metadata given on acquire is visible to other instances, unchanged (including spaces, quotes and non-ASCII text). |
| LE-13 | Metadata given on a heartbeat replaces the metadata. |
| LE-14 | Election groups are independent. |
| LE-15 | When many instances try to acquire a free group at the same moment, exactly one wins. |
| LE-16 | Under continuous contention, two participants are never leader at the same time. |
| LE-17 | When the leader stops without releasing, another participant can acquire within the expiry window. |
| LE-18 | A leader that keeps sending heartbeats keeps leadership past the expiry window. |
| LE-19 | A call with a canceled token throws `OperationCanceledException` (not a provider exception) and has no effect. |
| LE-20 | Disposing twice does not throw. |

### Semaphore (`ISemaphoreProvider`)

| ID | Rule |
|----|------|
| SEM-01 | `HealthCheckAsync` returns true when the backend is reachable. |
| SEM-02 | A semaphore that nobody used has count 0, no holders, and `IsHoldingAsync` returns false. |
| SEM-03 | Up to `maxCount` holders can acquire; the next one is refused. Every instance sees the holders. |
| SEM-04 | Acquiring again while holding is a renewal: it uses no extra slot, and it succeeds when the semaphore is full. |
| SEM-05 | Releasing frees the slot at once. |
| SEM-06 | Releasing by a holder that holds no slot does nothing. |
| SEM-07 | Releasing twice does not throw. |
| SEM-08 | A heartbeat returns true only for a current holder, and a failed heartbeat takes no slot. |
| SEM-09 | `GetHoldersAsync` reports the ID and metadata of each holder, and `LastHeartbeat` is not before `AcquiredAt`. |
| SEM-10 | A heartbeat replaces the metadata, moves `LastHeartbeat` forward and keeps `AcquiredAt`. |
| SEM-11 | Semaphores are independent. |
| SEM-12 | When many instances try to acquire a free semaphore at the same moment, at least one and at most `maxCount` win, and the count matches. |
| SEM-13 | Under continuous contention, no more than `maxCount` holders hold a slot at the same time. |
| SEM-14 | When a holder stops without releasing, its slot frees within the expiry window. |
| SEM-15 | A holder that keeps sending heartbeats keeps its slot past the expiry window. |
| SEM-16 | A call with a canceled token throws `OperationCanceledException` and has no effect. |
| SEM-17 | Disposing twice does not throw. |

### Fencing tokens (`IFencingTokenSemaphoreProvider`)

These rules check the contract in the documentation of `IFencingTokenSemaphoreProvider`. A provider
that implements only `ISemaphoreProvider` derives from `SemaphoreConformanceTests`, which does not include them.

| ID | Rule |
|----|------|
| FT-01 | Each acquisition gets a token larger than every earlier token of the semaphore, across instances, for returning holders, and after the semaphore was empty. |
| FT-02 | A renewal, a heartbeat and a renewal through `TryAcquireAsync` keep the token. |
| FT-03 | A refused acquisition has no token and does not use one up. |
| FT-04 | Slots acquired at the same moment get distinct tokens. |
| FT-05 | A holder that takes over an expired slot gets a larger token than the holder whose slot expired. |
| FT-06 | A slot acquired through `TryAcquireAsync` also has a token, which a later renewal returns. |
| FT-07 | `GetHoldersAsync` reports the token of each slot, or null if the provider cannot (Consul); never a wrong token. |

## Known deviations

A provider that breaks a rule lists it in `KnownDeviations`, with the reason:

```csharp
protected override IReadOnlyDictionary<string, KnownDeviation> KnownDeviations { get; } = new Dictionary<string, KnownDeviation>
{
    ["LE-05"] = new("A second TryAcquireLeadershipAsync by the leader returns false, because the store refuses to lock a key that is already locked."),
};
```

While the provider breaks the rule, its test is reported as **skipped** with the reason, so the suite
stays green and the gap stays visible in the test report. When the provider is fixed, the test
**fails** and asks you to remove the entry, so the list cannot go stale. Set `Strict: false` only for a
rule about a race that a broken provider can win by chance.

A known deviation is a bug or a gap to fix, not a permanent exception. If a rule is wrong for good
reasons, change the rule for every provider instead.

## Adding a provider

1. Create `Providers/<Name>/<Name>ConformanceTests.cs`.
2. If the provider needs a backend, write a fixture that starts it with Testcontainers, and a
   collection definition, as in `Providers/Redis/RedisConformanceTests.cs`. Use a Testcontainers
   module if one exists, or a generic `ContainerBuilder` (see ZooKeeper). Start the container with
   `StartWithTimeoutAsync()`, not `StartAsync()`: if the container does not start in time, the
   fixture fails with a message that names the image, instead of hanging the test run. Add the image
   to the step "Pull conformance images" of `.github/workflows/build-and-test.yml`.
3. Add two sealed classes: one that derives from `LeaderElectionConformanceTests` and one that derives
   from `FencingTokenSemaphoreConformanceTests` (or `SemaphoreConformanceTests`). Implement
   `CreateProvider` and `Timing`, and pass the logger from `TestLogging.For<T>()`.
4. Run the suite for the provider and fix it until it passes.

## Adding a rule

Add a test to the base class in `Rules/` with `[SkippableFact]`, a `[Rule("…")]` attribute with the next
free ID, and its body in `RunRuleAsync(async () => { … })`. Add the rule to the tables above. Each rule
runs against every provider, so use unique names (`Names.Unique`) and leave the backend as you found it.
