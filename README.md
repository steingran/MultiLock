# MultiLock

[![codecov](https://codecov.io/gh/steingran/MultiLock/branch/main/graph/badge.svg)](https://codecov.io/gh/steingran/MultiLock)

[![NuGet - Azure Blob Storage](https://img.shields.io/nuget/v/MultiLock.AzureBlobStorage.svg?label=AzureBlobStorage)](https://www.nuget.org/packages/MultiLock.AzureBlobStorage/)
[![NuGet - SQL Server](https://img.shields.io/nuget/v/MultiLock.SqlServer.svg?label=SqlServer)](https://www.nuget.org/packages/MultiLock.SqlServer/)
[![NuGet - PostgreSQL](https://img.shields.io/nuget/v/MultiLock.PostgreSQL.svg?label=PostgreSQL)](https://www.nuget.org/packages/MultiLock.PostgreSQL/)
[![NuGet - Redis](https://img.shields.io/nuget/v/MultiLock.Redis.svg?label=Redis)](https://www.nuget.org/packages/MultiLock.Redis/)
[![NuGet - File System](https://img.shields.io/nuget/v/MultiLock.FileSystem.svg?label=FileSystem)](https://www.nuget.org/packages/MultiLock.FileSystem/)
[![NuGet - In-Memory](https://img.shields.io/nuget/v/MultiLock.InMemory.svg?label=InMemory)](https://www.nuget.org/packages/MultiLock.InMemory/)
[![NuGet - Consul](https://img.shields.io/nuget/v/MultiLock.Consul.svg?label=Consul)](https://www.nuget.org/packages/MultiLock.Consul/)
[![NuGet - ZooKeeper](https://img.shields.io/nuget/v/MultiLock.ZooKeeper.svg?label=ZooKeeper)](https://www.nuget.org/packages/MultiLock.ZooKeeper/)

A comprehensive .NET framework for implementing **Leader Election** and **Distributed Semaphores** patterns with support for multiple providers including Azure Blob Storage, SQL Server, PostgreSQL, Redis, File System, In-Memory, Consul, and ZooKeeper.

## Requirements

- **.NET 10.0** or later (tested on .NET 10 and .NET 11)
- Supported platforms: Windows, Linux, macOS

## Breaking Changes

### v3.0.0

- **.NET 8 is no longer supported.** The packages now target `net10.0` only. .NET 8 reached end of support on November 10, 2026. Applications on .NET 10 or .NET 11 use the `net10.0` build.

  **Migration:** upgrade your application to .NET 10 or later. If you must stay on .NET 8, stay on MultiLock 2.x.

### v2.0.0

- **Distributed Semaphores** are introduced as a new coordination primitive alongside Leader Election. This is an additive feature and does not change existing leader-election APIs. See [Distributed Semaphores](#distributed-semaphores).
- **Consul: `SessionLockDelay` validation tightened.** The permitted maximum for `ConsulLeaderElectionOptions.SessionLockDelay` changed from **60 minutes** to **60 seconds**, matching Consul's own upper bound for session lock-delay. A value greater than 60 seconds now throws an `ArgumentException` at startup instead of being accepted.

  ```csharp
  builder.Services.AddConsulLeaderElection(options =>
  {
      // ❌ Throws ArgumentException at startup (when the provider is constructed) —
      //    the maximum is now 60 seconds, was previously 60 minutes:
      // options.SessionLockDelay = TimeSpan.FromMinutes(5);

      // ✅ Valid — must be between 0 and 60 seconds (default is 15 seconds):
      options.SessionLockDelay = TimeSpan.FromSeconds(15);
  });
  ```

  **Migration:** if you set `SessionLockDelay` above 60 seconds, lower it to 60 seconds or less. Configurations using the default (15 seconds) are unaffected.

## Architecture Overview

```
┌────────────────────────────────────────────────────────────────────────────┐
│                              APPLICATIONS                                  │
│                                                                            │
│    ┌──────────────┐    ┌──────────────────┐    ┌──────────────────┐        │
│    │  Sample App  │    │ Multi-Provider   │    │ Your Application │        │
│    │              │    │      Demo        │    │                  │        │
│    └──────┬───────┘    └────────┬─────────┘    └────────┬─────────┘        │
│           │                     │                       │                  │
│           └─────────────────────┼───────────────────────┘                  │
│                                 │                                          │
└─────────────────────────────────┼──────────────────────────────────────────┘
                                  │
                                  ▼
┌────────────────────────────────────────────────────────────────────────────┐
│                           CORE FRAMEWORK                                   │
│                                                                            │
│  ┌─────────────────────────────────┐  ┌─────────────────────────────────┐  │
│  │  ILeaderElectionService         │  │  ISemaphoreService              │  │
│  │  • StartAsync() / StopAsync()   │  │  • AcquireScopeAsync()          │  │
│  │  • IsLeader                     │  │  • TryAcquireAsync()            │  │
│  │  • GetLeadershipChangesAsync()  │  │  • GetStatusChangesAsync()      │  │
│  └───────────────┬─────────────────┘  └───────────────┬─────────────────┘  │
│                  │                                    │                    │
│                  ▼                                    ▼                    │
│  ┌─────────────────────────────────┐  ┌─────────────────────────────────┐  │
│  │  ILeaderElectionProvider        │  │  ISemaphoreProvider             │  │
│  │  • TryAcquireLeadershipAsync()  │  │  • TryAcquireAsync()            │  │
│  │  • ReleaseLeadershipAsync()     │  │  • ReleaseAsync()               │  │
│  │  • UpdateHeartbeatAsync()       │  │  • UpdateHeartbeatAsync()       │  │
│  └───────────────┬─────────────────┘  └───────────────┬─────────────────┘  │
│                  │                                    │                    │
└──────────────────┼────────────────────────────────────┼────────────────────┘
                   │                                    │
                   └────────────────┬───────────────────┘
                                    ▼
┌────────────────────────────────────────────────────────────────────────────┐
│                            PROVIDERS                                       │
│                                                                            │
│  ┌──────────────┐  ┌──────────────┐  ┌──────────────┐  ┌──────────────┐    │
│  │   InMemory   │  │  FileSystem  │  │  SQL Server  │  │  PostgreSQL  │    │
│  │              │  │              │  │              │  │              │    │
│  └──────────────┘  └──────────────┘  └──────────────┘  └──────────────┘    │
│                                                                            │
│  ┌──────────────┐  ┌──────────────┐  ┌──────────────┐  ┌──────────────┐    │
│  │ Azure Blob   │  │    Redis     │  │    Consul    │  │  ZooKeeper   │    │
│  │   Storage    │  │              │  │              │  │              │    │
│  └──────────────┘  └──────────────┘  └──────────────┘  └──────────────┘    │
│                                                                            │
└────────────────────────────────────────────────────────────────────────────┘
```

## Features

- **Multiple Providers**: Support for various storage backends
- **Leader Election**: First-to-acquire becomes leader strategy with automatic failover
- **Distributed Semaphores**: Control concurrent access with configurable slot limits
- **Distributed Lock**: A semaphore with one slot lets only one instance do the work at a time
- **Locks on Runtime Keys**: A lock or semaphore for each order, tenant or file, with keys that are known only at run time
- **Heartbeat Monitoring**: Automatic health monitoring and failover
- **Resilient Design**: Handles transient and persistent failures gracefully
- **Thread-Safe**: All operations are thread-safe
- **Configurable**: Extensive configuration options for timeouts, retry policies, etc.
- **Dependency Injection**: Full support for .NET dependency injection
- **Comprehensive Logging**: Built-in logging and telemetry support

## Supported Providers

| Provider | Package | Description |
|----------|---------|-------------|
| Azure Blob Storage | `MultiLock.AzureBlobStorage` | Uses Azure Blob Storage for coordination |
| SQL Server | `MultiLock.SqlServer` | Uses SQL Server database for coordination |
| PostgreSQL | `MultiLock.PostgreSQL` | Uses PostgreSQL database for coordination |
| Redis | `MultiLock.Redis` | Uses Redis for coordination |
| File System | `MultiLock.FileSystem` | Uses local file system (single machine) |
| In-Memory | `MultiLock.InMemory` | In-memory provider for testing |
| Consul | `MultiLock.Consul` | Uses HashiCorp Consul for coordination |
| ZooKeeper | `MultiLock.ZooKeeper` | Uses Apache ZooKeeper for coordination |

## Quick Start

### 1. Install a Provider Package

```bash
# For SQL Server
dotnet add package MultiLock.SqlServer

# For Redis
dotnet add package MultiLock.Redis

# For PostgreSQL
dotnet add package MultiLock.PostgreSQL

# For In-Memory (testing)
dotnet add package MultiLock.InMemory
```

### 2. Configure Services

```csharp
using MultiLock;
using MultiLock.InMemory;

var builder = WebApplication.CreateBuilder(args);

// Add leader election with In-Memory provider
builder.Services.AddLeaderElection<InMemoryLeaderElectionProvider>(options =>
{
    options.ElectionGroup = "my-service";
    options.HeartbeatInterval = TimeSpan.FromSeconds(10);
    options.LockTimeout = TimeSpan.FromSeconds(30);
});

var app = builder.Build();
```

### 3. Use in Your Service

```csharp
public class MyBackgroundService : BackgroundService
{
    private readonly ILeaderElectionService _leaderElection;
    private readonly ILogger<MyBackgroundService> _logger;

    public MyBackgroundService(
        ILeaderElectionService leaderElection,
        ILogger<MyBackgroundService> logger)
    {
        _leaderElection = leaderElection;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Start listening to leadership changes using AsyncEnumerable
        var leadershipTask = Task.Run(async () =>
        {
            await foreach (var change in _leaderElection.GetLeadershipChangesAsync(stoppingToken))
            {
                if (change.BecameLeader)
                {
                    _logger.LogInformation("🎉 Leadership acquired!");
                }
                else if (change.LostLeadership)
                {
                    _logger.LogWarning("😞 Leadership lost!");
                }
            }
        }, stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            if (_leaderElection.IsLeader)
            {
                // Perform leader-only work
                _logger.LogInformation("🏆 Performing leader work...");
                await DoLeaderWork(stoppingToken);
            }
            else
            {
                // Perform follower work or wait
                _logger.LogInformation("👥 Waiting as follower...");
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
        }

        // Wait for leadership monitoring to complete
        try
        {
            await leadershipTask;
        }
        catch (OperationCanceledException)
        {
            // Expected when stopping
        }
    }

    private async Task DoLeaderWork(CancellationToken cancellationToken)
    {
        // Your leader-specific logic here
        await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
    }
}
```

## Distributed Lock

MultiLock gives you a distributed lock: a [distributed semaphore](#distributed-semaphores) with `MaxCount = 1`, which is the default. Only one instance of your application can hold the lock at a time. All instances that use the same backend and the same `SemaphoreName` compete for the same lock.

### 1. Register the Lock

```csharp
using MultiLock;
using MultiLock.PostgreSQL;

builder.Services.AddPostgreSqlSemaphore(
    connectionString,
    options =>
    {
        options.SemaphoreName = "nightly-report"; // The name of the lock
        options.MaxCount = 1;                     // One holder (the default)
        options.AutoStart = false;                // Acquire only when your code asks for the lock
    });
```

Set `AutoStart = false`. Then the service acquires the lock only when your code asks for it, and does not acquire it again after you release it. With the default (`AutoStart = true`), the service holds the lock for as long as it runs. Every provider has an `Add...Semaphore` method; see [Provider-Specific Configuration](#provider-specific-configuration-1).

### 2. Acquire the Lock, Do the Work, Release the Lock

`AcquireScopeAsync()` makes one attempt. It returns a scope when the caller gets the lock, and `null` when another instance, or another caller in this instance, holds it. The lock is released when the scope is disposed.

```csharp
public class NightlyReportJob
{
    private readonly ISemaphoreService _lock;

    public NightlyReportJob(ISemaphoreService semaphore)
    {
        _lock = semaphore;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await using SemaphoreAcquisition? scope = await _lock.AcquireScopeAsync(cancellationToken);

        if (scope is null)
            return; // Another instance holds the lock and does the work

        await CreateReportAsync(cancellationToken);
    } // The lock is released here
}
```

To wait for the lock, use `WaitForSlotAsync()` with a timeout and release the lock with `ReleaseAsync()`:

```csharp
if (!await _lock.WaitForSlotAsync(TimeSpan.FromSeconds(30), cancellationToken))
    return; // This instance did not get the lock in 30 seconds

try
{
    await CreateReportAsync(cancellationToken);
}
finally
{
    // Do not pass the caller's token: the lock must also be released after a cancellation
    await _lock.ReleaseAsync(CancellationToken.None);
}
```

`TryAcquireAsync()` with `ReleaseAsync()` in a `finally` block works the same way as `AcquireScopeAsync()`. `WaitForSlotAsync()` tries again every `AcquisitionInterval` (default 5 seconds).

### Protect Writes with the Fencing Token

Each time the lock is acquired, it gets a fencing token: a number that is larger than the token of each earlier holder of the same lock. Read the token after you acquired the lock and send it with each write. The resource stores the highest token it has seen and refuses a lower one:

```csharp
await using SemaphoreAcquisition? scope = await _lock.AcquireScopeAsync(cancellationToken);

if (scope is null)
    return; // Another instance holds the lock and does the work

long token = scope.FencingToken
    ?? throw new InvalidOperationException("This provider gives no fencing token.");

// The database does the check and the write in one statement. If a newer holder
// has written, its token is higher and this UPDATE changes no row.
int rows = await connection.ExecuteAsync(
    @"UPDATE reports
      SET content = @content, last_token = @token
      WHERE id = @id AND last_token <= @token",
    new { id, content, token });

if (rows == 0)
    throw new InvalidOperationException("The lock was lost: a newer holder has written.");
```

After `WaitForSlotAsync()` or `TryAcquireAsync()`, read the token from `_lock.FencingToken`. Read it one time, immediately after you acquired the lock, and keep the value. [Fencing Tokens](#fencing-tokens) explains the check, the token source of each provider and the cases in which the token is `null`.

### Results

| Result | Meaning |
|--------|---------|
| `AcquireScopeAsync()` returns a scope, `TryAcquireAsync()` or `WaitForSlotAsync(timeout)` returns `true` | This instance holds the lock. |
| `AcquireScopeAsync()` returns `null`, `TryAcquireAsync()` returns `false` | Another instance holds the lock, or another caller in this instance holds it. |
| `WaitForSlotAsync(timeout)` returns `false` | This caller did not get the lock before the timeout. Another instance or another caller in this instance holds the lock, or the backend cannot be reached. `WaitForSlotAsync()` does not throw when the backend cannot be reached: the service writes a warning to the log and tries again. |
| `AcquireScopeAsync()` or `TryAcquireAsync()` throws an exception (not `OperationCanceledException`) | The backend cannot be reached. The service first retries `MaxRetryAttempts` times, then throws the exception of the provider. Your code must decide to skip the work or to do it without the lock. |

While this instance holds the lock, the service sends a heartbeat every `HeartbeatInterval` (default 10 seconds). If the instance stops without a release, the lock becomes free after `HeartbeatTimeout` (default 30 seconds).

### More Than One Lock

To use more than one lock in an application, register each lock with a unique name. Use the `AddKeyed...Semaphore` method of the provider. The name is also the `SemaphoreName` of the lock:

```csharp
builder.Services.AddKeyedPostgreSqlSemaphore("nightly-report", connectionString, options =>
{
    options.MaxCount = 1;      // One holder (the default)
    options.AutoStart = false; // Acquire only when your code asks for the lock
});
builder.Services.AddKeyedPostgreSqlSemaphore("data-migration", connectionString, options =>
{
    options.MaxCount = 1;
    options.AutoStart = false;
});
```

Inject each lock with `[FromKeyedServices(name)]`, then use it as shown in step 2:

```csharp
public class NightlyReportJob
{
    private readonly ISemaphoreService _lock;

    public NightlyReportJob([FromKeyedServices("nightly-report")] ISemaphoreService semaphore)
    {
        _lock = semaphore;
    }
}
```

The locks are independent: to acquire or release one lock does not change the others. See [Multiple Semaphores](#multiple-semaphores) for the details.

### Locks on Runtime Keys

Use a semaphore factory when the name of the lock is known only at run time, for example one lock for each order (`order:123`), each tenant or each file. Register one factory for each kind of lock. The factory gives each key its own semaphore:

```csharp
builder.Services.AddPostgreSqlSemaphoreFactory("orders", connectionString, options =>
{
    options.MaxCount = 1; // One holder for each key (the default): a lock on each key
});
```

Inject the factory with `[FromKeyedServices(name)]`. Each successful acquisition returns a `SemaphoreLease`. Dispose the lease to release the key:

```csharp
public class OrderProcessor
{
    private readonly ISemaphoreFactory _locks;

    public OrderProcessor([FromKeyedServices("orders")] ISemaphoreFactory locks)
    {
        _locks = locks;
    }

    public async Task ProcessAsync(int orderId, CancellationToken cancellationToken)
    {
        await using SemaphoreLease? lease = await _locks.TryAcquireAsync(
            $"order:{orderId}", TimeSpan.FromSeconds(10), cancellationToken);

        if (lease is null)
            return; // Another caller holds the lock on this order

        // Stop the work if the lease is lost
        using var work = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.LostToken);

        await SaveOrderAsync(orderId, lease.FencingToken, work.Token);
    } // The lock on this order is released here
}
```

| Method | Result |
|--------|--------|
| `TryAcquireAsync(key)` | Makes one attempt. Returns a lease, or `null` when all slots of the key are held. |
| `TryAcquireAsync(key, timeout)` | Waits at most `timeout`. Returns a lease, or `null` when the timeout expired. `TimeSpan.Zero` makes one attempt. |
| `AcquireAsync(key)` | Waits until it gets a lease or the token is cancelled. |
| `GetSemaphoreInfoAsync(key)` | Returns the current holders of the key. |
| `GetSemaphoreName(key)` | Returns the name of the key in the store. |

The acquire methods throw the exception of the provider when the store cannot be reached after `MaxRetryAttempts` retries. Thus `null` always means that the key is busy.

How the factory works:

- **One lease for each acquisition.** A lease belongs to the caller that got it, not to the service instance. Callers in the same process do not share a lease. A lease is not re-entrant: a caller that holds a key and asks for the same key again waits like any other caller.
- **The lease renews itself.** While the lease exists, it sends a heartbeat every `HeartbeatInterval`. If the store reports that the slot is gone, or no heartbeat succeeded for `HeartbeatTimeout`, the lease cancels `LostToken` and sets `IsLost`. As with every lock, that can be later than the first write of a new holder: use `FencingToken` to protect writes. See [Protect Writes with the Fencing Token](#protect-writes-with-the-fencing-token).
- **Waiting in the process.** Callers in one process that want the same key wait in the process, not in the store. When a lease is released, the next caller in the process continues at once. While another process holds the key, one caller tries again every `AcquisitionInterval` (default 500 ms, with a random part of up to 20 percent).
- **No state for unused keys.** The factory keeps state only for keys that a caller holds or waits for. It is a singleton and is not a hosted service. You can inject it into scoped and transient services. When the application stops, the factory releases the leases that are not disposed.
- **Always dispose the lease.** A lease that is not disposed keeps its key until the application stops.

#### Keys and Names in the Store

The factory turns each key into a semaphore name: `{factory name}.{key}`. Lowercase letters, digits, `_` and `-` stay as they are. Each other character, capital letters included, becomes `.` and its UTF-8 bytes in lowercase hex. So `order:123` in the factory `orders` is `orders.order.3a123`, and `Order-A` is `orders..4frder-.41`. Two different keys never get the same name. A key whose name would be longer than 200 characters gets a name with a SHA-256 hash. Use `GetSemaphoreName(key)` to find a key in the store.

- **Keys are case-sensitive in every store.** `Order-A` and `order-a` are two locks. The names in the store contain no capital letters, so this is also true in stores that compare names without case: SQL Server with a case-insensitive collation, and the File System provider on Windows and macOS. Keys in lowercase give the shortest and most readable names.
- The factory name may contain only lowercase letters (`a-z`), digits, `_` and `-`. It may not be a device name that Windows reserves (`con`, `prn`, `aux`, `nul`, `com0`-`com9`, `lpt0`-`lpt9`): Windows does not allow `con.123` as a directory name. Two factories never share a name in the store.
- Do not give a named semaphore (`AddKeyed...Semaphore`) a `SemaphoreName` that starts with the name of a factory and a period: it would share a semaphore with a key of the factory.
- All instances of the application must use the same factory name and the same `MaxCount` for a kind of lock.

#### What Stays in the Store

A key that is released leaves no holder in the store, and no provider keeps a counter, a directory or a node for each name that was ever used. The providers that need a fencing token counter share a fixed number of counters among all names, so the store does not grow with the number of different keys (for example one for each order):

| Provider | What stays for each key that was used |
|----------|---------------------------------------|
| PostgreSQL, SQL Server | Nothing. The token comes from one identity column for all names. |
| Consul | Nothing. The token is the Raft index of the write. |
| Redis | Nothing per name after release. Up to 16,384 counters per prefix are shared across names. |
| Azure Blob Storage | Nothing. The last release deletes the holders blob. The token comes from 256 counter blobs that all names share. |
| File System | Nothing for the key. The provider removes the directory of a name when the last holder releases it, and a cleanup that an acquisition starts, at most once in five minutes, removes the directories of names whose holders all expired. All names share 256 stripes in the `~stripes` directory, each with a lock file and a counter file, so the directory never has more than 512 such files. |
| ZooKeeper | Nothing after the last release. A connected provider checks for empty parents once a minute, including those left by expired sessions and older versions. Reserve `RootPath` for semaphores. |
| In-Memory | Nothing. The token comes from one counter for all names. A key whose holders expired without a release keeps one entry in memory until it is acquired again. |

Earlier versions of the Redis, Azure Blob Storage and File System providers kept a counter for each name. The first acquisition of a name after the upgrade moves that counter into the shared counters, so tokens never go back. Old counters of names that are not acquired again stay; delete them only if you do not need the tokens of those names to continue. Stop all instances of the earlier version before the new version uses the same store: an earlier version does not know the shared counters and can give a smaller token.

#### Semaphore Factory Options

| Option | Description | Default |
|--------|-------------|---------|
| `Name` | The namespace of the keys in the store | The name of the registration |
| `MaxCount` | Maximum concurrent holders of each key | 1 |
| `HolderId` | The first part of the holder ID of each lease. Each lease adds a unique suffix. | Machine name and a random value |
| `HeartbeatInterval` | How often a lease renews its slot | 10 seconds |
| `HeartbeatTimeout` | Time before a slot that is not renewed expires | 30 seconds |
| `AcquisitionInterval` | How often a waiting caller tries again while another process holds the key | 500 ms |
| `MaxRetryAttempts` | Retry attempts for transient failures | 3 |
| `RetryBaseDelay` | Base delay between retries | 100ms |
| `RetryMaxDelay` | Maximum delay between retries | 5 seconds |
| `Metadata` | Metadata to store with each lease | Empty |
| `EnableDetailedLogging` | Log each acquisition and release at debug level | false |

Every provider has an `Add...SemaphoreFactory` method (`AddInMemorySemaphoreFactory`, `AddRedisSemaphoreFactory`, `AddSqlServerSemaphoreFactory` and so on). Each factory has its own provider instance and its own provider options. To use your own provider, call `AddSemaphoreFactory<TProvider>(name)` or `AddSemaphoreFactory(name, serviceProvider => ...)`.

### Limits

- **The lock is not re-entrant, and `ReleaseAsync()` does not know the caller.** The lock keeps out other instances and also other callers in the same instance: while one caller holds the lock, `AcquireScopeAsync()` returns `null` and `TryAcquireAsync()` returns `false` for each other call, and `WaitForSlotAsync()` waits. The service cannot identify callers, so a second acquire call by the caller that holds the lock also fails. `ReleaseAsync()` releases the lock of the instance, also when a different caller acquired it: call it only from the code that acquired the lock, or use `AcquireScopeAsync()`, where the scope releases only the lock that it acquired. This applies with `AutoStart = false`, the setting for a lock. `IsHolding` is the state of the instance and does not tell which caller holds the lock.
- **The lock can be lost while your code works.** If an instance holds the lock and is paused or loses its connection for longer than `HeartbeatTimeout`, another instance can acquire the lock while the first instance continues its work. The lock alone cannot prevent this. The fencing token is the protection: send `FencingToken` with each write, and let the resource refuse a token that is lower than the highest token it has seen. See [Protect Writes with the Fencing Token](#protect-writes-with-the-fencing-token). `IsHolding` and `GetStatusChangesAsync()` tell you when the service finds that the lock is lost, but that can be later than the first write of the new holder. These limits stay:
  - The resource must do the check. If it cannot compare and store a number in the same operation as the write, the token does not protect it. Then do not use the lock as the only protection for data that two instances must never write at the same time.
  - The token can be `null`: with your own provider that does not implement `IFencingTokenSemaphoreProvider`, with a SQL Server or PostgreSQL table to which the provider could not add the token column, and for a lock that an earlier version of MultiLock acquired. The In-Memory provider gives tokens in one process only. See the table and the notes in [Fencing Tokens](#fencing-tokens).
  - Leader election has no fencing tokens yet ([#200](https://github.com/steingran/MultiLock/issues/200)). If you use a [named election](#multiple-elections) as a lock, the old leader can still write after it lost the leadership.

### When to Use Leader Election Instead

Leader election can do the same "acquire, do the work, release" pattern with `TryAcquireLeadershipAsync()` and `StepDownAsync()`. See [Releasing Leadership and Stepping Down](#releasing-leadership-and-stepping-down). Use it when:

- you want a result that separates "another instance holds the lock" from "the backend cannot be reached" without an exception: see `TryAcquireLeadershipWithResultAsync()` in [Acquiring Leadership on Demand](#acquiring-leadership-on-demand),
- one instance must do the work for a long time, and another instance must take over when it fails.

## Multiple Elections

An application can take part in more than one election, for example one for a scheduler and one for a cleanup job, each with its own leader. Register each election with a unique name by using the `AddKeyed...LeaderElection` methods, and inject it with `[FromKeyedServices(name)]`:

```csharp
builder.Services.AddKeyedPostgreSqlLeaderElection("scheduler", connectionString);
builder.Services.AddKeyedPostgreSqlLeaderElection("cleanup", connectionString, options =>
{
    options.HeartbeatInterval = TimeSpan.FromSeconds(10);
    options.LockTimeout = TimeSpan.FromSeconds(30);
});

public class CleanupJob : BackgroundService
{
    private readonly ILeaderElectionService _election;

    public CleanupJob([FromKeyedServices("cleanup")] ILeaderElectionService election)
    {
        _election = election;
    }

    // ...
}
```

Each named election:

- has its own `ILeaderElectionService`, provider instance, provider options and `LeaderElectionOptions` (a named options instance, so `IOptionsMonitor<LeaderElectionOptions>.Get(name)` returns them),
- runs as its own hosted service,
- uses its name as the `ElectionGroup`, unless you set `ElectionGroup` in the options,
- is controlled on its own: `AutoStart = false`, `StepDownAsync` and `TryAcquireLeadershipWithResultAsync` affect only that election.

Every provider has `AddKeyed...LeaderElection` methods (`AddKeyedInMemoryLeaderElection`, `AddKeyedRedisLeaderElection`, `AddKeyedSqlServerLeaderElection` and so on). To use your own provider, call `AddKeyedLeaderElection<TProvider>(name)` or `AddKeyedLeaderElection(name, serviceProvider => ...)`.

You can use one unkeyed election (`AddXxxLeaderElection`, injected as plain `ILeaderElectionService`) together with any number of named elections. Options for the unkeyed election do not apply to the named elections.

> **Note:** Only one unkeyed election can be registered. A second `AddLeaderElection` or `AddXxxLeaderElection` call throws an `InvalidOperationException`. A second named election with the same name also throws.

## AsyncEnumerable API

The leader election service provides a modern AsyncEnumerable API for consuming leadership change events:

### Basic Usage

```csharp
// Subscribe to all leadership changes
await foreach (var change in leaderElection.GetLeadershipChangesAsync(cancellationToken))
{
    if (change.BecameLeader)
    {
        Console.WriteLine("I am now the leader!");
    }
    else if (change.LostLeadership)
    {
        Console.WriteLine("I lost leadership!");
    }
}
```

### Filtering Events

```csharp
// Only receive leadership acquired events
await foreach (var change in leaderElection.GetLeadershipChangesAsync(
    LeadershipEventType.Acquired, cancellationToken))
{
    Console.WriteLine("Leadership acquired!");
}

// Receive both acquired and lost events
await foreach (var change in leaderElection.GetLeadershipChangesAsync(
    LeadershipEventType.Acquired | LeadershipEventType.Lost, cancellationToken))
{
    // Handle events
}
```

### Extension Methods

The framework provides powerful LINQ-style extension methods:

```csharp
// Take only the first leadership acquisition
await foreach (var change in leaderElection.GetLeadershipChangesAsync(cancellationToken)
    .TakeUntilLeader(cancellationToken))
{
    Console.WriteLine("Waiting for leadership...");
}

// Process events while we are the leader
await foreach (var change in leaderElection.GetLeadershipChangesAsync(cancellationToken)
    .WhileLeader(cancellationToken))
{
    Console.WriteLine("Still the leader!");
}

// Execute callbacks on leadership transitions
await leaderElection.GetLeadershipChangesAsync(cancellationToken)
    .OnLeadershipTransition(
        onAcquired: e => Console.WriteLine("Acquired!"),
        onLost: e => Console.WriteLine("Lost!"),
        cancellationToken);

// Combine multiple extension methods
await foreach (var change in leaderElection.GetLeadershipChangesAsync(cancellationToken)
    .Where(e => e.BecameLeader || e.LostLeadership, cancellationToken)
    .DistinctUntilChanged(cancellationToken)
    .Take(5, cancellationToken))
{
    // Process filtered events
}
```

## Concurrency and Thread-Safety

### Thread-Safety Guarantees

The MultiLock framework is designed to be fully thread-safe and handle concurrent operations gracefully:

#### Core Service Thread-Safety

- **All public methods are thread-safe**: You can safely call `StartAsync()`, `StopAsync()`, `GetCurrentLeaderAsync()`, and other methods from multiple threads concurrently.
- **Internal state protection**: All internal state modifications are protected by appropriate synchronization mechanisms (locks, atomic operations, etc.).
- **Safe disposal**: The service implements both `IDisposable` and `IAsyncDisposable` with proper coordination to prevent race conditions during shutdown.
- **Callback coordination**: Timer callbacks (heartbeat and election timers) are coordinated with disposal to prevent `ObjectDisposedException` and ensure clean shutdown.

#### Provider Thread-Safety

All provider implementations are thread-safe and support concurrent operations:

- **Concurrent leadership acquisition**: Multiple participants can safely attempt to acquire leadership simultaneously - only one will succeed.
- **Concurrent heartbeat updates**: Multiple threads can safely update heartbeats for the same participant.
- **Concurrent metadata updates**: Metadata can be safely updated from multiple threads.
- **Concurrent queries**: Methods like `GetCurrentLeaderAsync()` and `IsLeaderAsync()` can be called concurrently without issues.

### Concurrency Scenarios

The framework has been extensively tested for various concurrent scenarios:

#### Multiple Participants Competing

When multiple participants attempt to acquire leadership simultaneously:

```csharp
// Safe to run from multiple instances/threads
var tasks = Enumerable.Range(0, 10).Select(async i =>
{
    var service = serviceProvider.GetRequiredService<ILeaderElectionService>();
    await service.StartAsync();
    // Only one will become leader
}).ToArray();

await Task.WhenAll(tasks);
```

Exactly one participant will become the leader. All others will fail gracefully and continue monitoring for leadership opportunities.

#### Rapid Acquire/Release Cycles

The framework handles rapid leadership transitions without race conditions:

```csharp
// Safe to rapidly acquire and release leadership
for (int i = 0; i < 100; i++)
{
    await service.StartAsync();
    await Task.Delay(10);
    await service.StopAsync();
}
```

Each cycle completes cleanly without resource leaks or state corruption.

#### Concurrent Heartbeat Updates

Multiple threads can safely update heartbeats:

```csharp
// Safe concurrent heartbeat updates
var tasks = Enumerable.Range(0, 50).Select(async i =>
{
    await provider.UpdateHeartbeatAsync("election-group", "participant-id");
}).ToArray();

await Task.WhenAll(tasks);
```

All heartbeat updates are processed atomically. The last update wins.

#### Leader Failover Race Conditions

When a leader fails and multiple participants compete to take over:

```csharp
// Current leader releases leadership
await currentLeader.StopAsync();

// Multiple waiting participants compete
// Only one will successfully acquire leadership
```

Clean failover without split-brain scenarios. Exactly one new leader is elected.

### Best Practices for Concurrent Usage

1. **Use dependency injection**: Register the service with `AddLeaderElection<TProvider>` or a provider method such as `AddRedisLeaderElection`. These methods register `ILeaderElectionService` as a singleton, so the application has a single instance.

```csharp
services.AddLeaderElection<InMemoryLeaderElectionProvider>(options =>
{
    options.ElectionGroup = "my-service";
});
```

2. **Avoid manual synchronization**: The framework handles all necessary synchronization internally. Don't wrap calls in your own locks.

3. **Use async disposal**: When shutting down, prefer `DisposeAsync()` over `Dispose()` for providers that support it (Consul, ZooKeeper).

```csharp
await using var provider = new ConsulLeaderElectionProvider(options, logger);
// Provider will be properly disposed asynchronously
```

4. **Handle cancellation properly**: Always pass `CancellationToken` to async methods and handle `OperationCanceledException`.

```csharp
try
{
    await service.StartAsync(cancellationToken);
}
catch (OperationCanceledException)
{
    // Clean shutdown requested
}
```

5. **Monitor leadership changes**: Use the `GetLeadershipChangesAsync()` API to react to leadership transitions rather than polling.

```csharp
await foreach (var change in service.GetLeadershipChangesAsync(cancellationToken))
{
    if (change.BecameLeader)
    {
        // Start leader-only work
    }
    else if (change.LostLeadership)
    {
        // Stop leader-only work
    }
}
```

### Provider-Specific Concurrency Considerations

#### Database Providers (PostgreSQL, SQL Server)

- Use atomic database operations (INSERT ... ON CONFLICT, MERGE) to prevent race conditions
- Connection pooling is handled automatically by the database client libraries
- No risk of deadlocks - all operations use optimistic concurrency control

#### Redis Provider

- Uses atomic Redis operations: the leader key has an expiry, and Lua scripts acquire, renew and release it
- Connection multiplexing is handled by StackExchange.Redis
- No connection pool exhaustion under high concurrency

#### File System Provider

- Uses file locking for mutual exclusion
- **Note**: Only suitable for single-machine scenarios
- File locks are automatically released on process termination
- Semaphores: a name has a directory only while it has holders. The lock files and fencing token counters are in the `~stripes` directory (256 stripes; a name is put in a stripe by a hash of the name). Do not delete the `~stripes` directory: without the counters, tokens start again at 1. Use the directory only for semaphores of this provider: the cleanup removes subdirectories that have no holder files
- Semaphores, upgrade from an earlier version: the provider moves the old counter file `.fencing-token` of a name into its stripe counter, so tokens continue to increase. Stop all instances with the earlier version before you start the new version on the same directory: the two versions use different lock files and do not exclude each other

#### Consul Provider

- Uses Consul sessions for distributed locking
- Session TTL ensures automatic cleanup on failure
- Supports high concurrency across distributed systems

#### ZooKeeper Provider

- Uses ZooKeeper ephemeral sequential nodes
- Automatic cleanup when client disconnects
- Handles network partitions gracefully

## Provider-Specific Configuration

### SQL Server Provider

```csharp
builder.Services.AddSqlServerLeaderElection(
    connectionString: "Server=localhost;Database=MyApp;Trusted_Connection=true;",
    options =>
    {
        options.ElectionGroup = "my-service";
        options.HeartbeatInterval = TimeSpan.FromSeconds(10);
        options.LockTimeout = TimeSpan.FromSeconds(30);
    });
```

### PostgreSQL Provider

```csharp
builder.Services.AddPostgreSqlLeaderElection(
    connectionString: "Host=localhost;Database=MyApp;Username=user;Password=password;",
    options =>
    {
        options.ElectionGroup = "my-service";
        options.HeartbeatInterval = TimeSpan.FromSeconds(10);
        options.LockTimeout = TimeSpan.FromSeconds(30);
    });
```

### Redis Provider

Basic registration using the connection-string overload:

```csharp
builder.Services.AddRedisLeaderElection(
    connectionString: "localhost:6379",
    options =>
    {
        options.ElectionGroup = "my-service";
        options.HeartbeatInterval = TimeSpan.FromSeconds(10);
    });
```

To set Redis-specific options such as `LeaseDuration`, use the `Action<RedisLeaderElectionOptions>` overload:

```csharp
builder.Services.AddRedisLeaderElection(
    redisOptions =>
    {
        redisOptions.ConnectionString = "localhost:6379";
        redisOptions.LeaseDuration = TimeSpan.FromMinutes(2);
    },
    options =>
    {
        options.ElectionGroup = "my-service";
        options.HeartbeatInterval = TimeSpan.FromSeconds(10);
    });
```

`LeaseDuration` is the TTL applied to the Redis leader key on both initial acquire and each heartbeat renewal. It should be at least 2× `HeartbeatInterval` (ideally 3× or more) to tolerate missed renewals. The default is 2 minutes.

The Redis provider uses `LeaseDuration` in place of `LeaderElectionOptions.LockTimeout`; `LockTimeout` has no effect on this provider.

#### Redis semaphore storage and upgrades

The semaphore provider keeps one counter per prefix and Redis Cluster slot, even on standalone Redis. The key is `{tag}:prefix:fencing`, where `tag` is the smallest non-negative decimal integer without leading zeros whose UTF-8 bytes hash to the same slot as `prefix:name` (CRC16/XMODEM modulo 16,384). This keeps all keys in the acquire script in one slot. Names in the same slot can see gaps in their tokens. Never delete or expire these counters.

Stop all old writers before upgrading. The first new acquisition for each name advances past both the shared counter and the old `{prefix:name}:fencing` counter, then deletes the old key atomically. Old keys for names never acquired again remain. Mixed versions and downgrades are unsafe because an old writer can recreate a deleted counter at 1.

Redis removes the holders sorted set and data hash when the last holder is removed. An acquisition cleans up expired holders. If a holder crashes and nobody tries to acquire that name again, its entries remain until cleanup runs.

### Azure Blob Storage Provider

```csharp
builder.Services.AddAzureBlobStorageLeaderElection(
    connectionString: "DefaultEndpointsProtocol=https;AccountName=...",
    options =>
    {
        options.ElectionGroup = "my-service";
        options.HeartbeatInterval = TimeSpan.FromSeconds(10);
    });
```

**Leader blobs.** The leader of a group holds a lease on the blob `{group}.json` and writes its data into the blob. The provider reports a leader only while the lease is held (lease state `Leased`, or `Breaking` until the break period ends). After a release, or when the lease expires or is broken, `GetCurrentLeaderAsync` returns `null` and `IsLeaderAsync` returns `false`. A held lease whose blob names no leader (for example while a new leader has not yet written its data) is also reported as no leader. A release also tries to clear the leader data in the blob, but this is best effort: the provider does not rely on it. Because the data of the previous leader can stay in the blob (after a lease expired, or when the clear failed), a participant that has just acquired the lease but has not yet written its data can be shown with the data of the previous leader for a moment.

**Semaphore blobs.** The semaphore provider keeps the holders of a semaphore in the blob `{name}.json`. When the last holder is released, the provider deletes the blob (a conditional delete on its ETag, so that a concurrent acquisition is not lost). Fencing tokens come from 256 counter blobs, `fencing-token-buckets/000` to `fencing-token-buckets/255`. The first four bytes of the SHA-256 hash of the name select the counter of a name, so the number of blobs does not grow with the number of names (for example with one lock for each order). Several names share a counter; their tokens still increase for each name. The number of counters and the hash are fixed: do not delete or change the counter blobs.

- **A holder that stops without a release** (a crash) leaves its holders blob until the name is acquired and released again: only an acquisition removes expired holders.
- **Upgrade from an earlier version.** Earlier versions kept a counter blob `{name}.fencing-token` for each name. The first acquisition of a name after the upgrade sets the counter of the name to at least the value of that blob, issues the token, and then deletes the old blob (only if it did not change in the meantime). If the process stops between the two steps, the old blob stays and the next acquisition does the same again, so tokens never go back. The old blobs of names that are not acquired again stay in the container; you can delete them only if you do not need the tokens of those names to continue.
- **Rolling upgrade.** Do not run earlier and later versions at the same time if you rely on fencing tokens: stop all instances with the earlier version first. The locks themselves stay correct when both versions run, but an earlier version increments only `{name}.fencing-token`, so its tokens can be lower than tokens that a later version issued for the same name (it starts at 1 again after the later version deleted that blob). An earlier version can also report a failed operation when the later version deletes a holders blob while it reads it; the service tries again.

### Consul Provider

```csharp
builder.Services.AddConsulLeaderElection(
    address: "http://localhost:8500",
    options =>
    {
        options.ElectionGroup = "my-service";
        options.HeartbeatInterval = TimeSpan.FromSeconds(10);
    });
```

### ZooKeeper Provider

```csharp
builder.Services.AddZooKeeperLeaderElection(
    connectionString: "localhost:2181",
    options =>
    {
        options.ElectionGroup = "my-service";
        options.HeartbeatInterval = TimeSpan.FromSeconds(10);
    });
```

#### Advanced Configuration Examples

**PostgreSQL with Custom Schema and Table:**
```csharp
builder.Services.AddPostgreSqlLeaderElection(options =>
{
    options.ConnectionString = "Host=localhost;Database=myapp;Username=user;Password=pass";
    options.TableName = "custom_leader_election";
    options.SchemaName = "leader_election";
    options.AutoCreateTable = true;
    options.CommandTimeoutSeconds = 60;
}, leaderElectionOptions =>
{
    leaderElectionOptions.ElectionGroup = "my-service";
    leaderElectionOptions.ParticipantId = Environment.MachineName;
    leaderElectionOptions.HeartbeatInterval = TimeSpan.FromSeconds(15);
    leaderElectionOptions.LockTimeout = TimeSpan.FromSeconds(45);
    leaderElectionOptions.EnableDetailedLogging = true;
});
```

**ZooKeeper with Custom Session Settings:**
```csharp
builder.Services.AddZooKeeperLeaderElection(options =>
{
    options.ConnectionString = "zk1:2181,zk2:2181,zk3:2181";
    options.RootPath = "/my-app/leader-election";
    options.SessionTimeout = TimeSpan.FromSeconds(30);
    options.ConnectionTimeout = TimeSpan.FromSeconds(10);
    options.MaxRetries = 5;
    options.RetryDelay = TimeSpan.FromSeconds(2);
    options.AutoCreateRootPath = true;
}, leaderElectionOptions =>
{
    leaderElectionOptions.ElectionGroup = "my-service";
    leaderElectionOptions.ParticipantId = $"{Environment.MachineName}-{Environment.ProcessId}";
    leaderElectionOptions.HeartbeatInterval = TimeSpan.FromSeconds(10);
});
```

## Key Concepts

### Leader Election Process

1. **Election**: Multiple instances compete to become the leader
2. **Leadership**: One instance becomes the leader and performs exclusive work
3. **Heartbeat**: The leader sends periodic heartbeats to maintain leadership
4. **Failover**: If the leader fails, a new election occurs automatically

### Releasing Leadership and Stepping Down

- `ReleaseLeadershipAsync()` releases leadership, and the instance stays in the election. With `AutoStart = true` the instance can take leadership again on the next election attempt.
- `StepDownAsync()` releases leadership and the instance leaves the election. It stays idle until you call `TryAcquireLeadershipAsync()` (one attempt) or `StartAsync()` with `AutoStart = true`.

To run a job on exactly one instance ("take the lock, do the work, release"):

```csharp
if (await leaderElection.TryAcquireLeadershipAsync(cancellationToken))
{
    try
    {
        await DoWorkAsync(cancellationToken);
    }
    finally
    {
        await leaderElection.StepDownAsync(cancellationToken);
    }
}
```

### Leadership Change Events

The service provides an AsyncEnumerable API for observing leadership changes:

- **Acquired**: Emitted when the current instance becomes the leader
- **Lost**: Emitted when the current instance loses leadership
- **Changed**: Emitted on any leadership status change (including when another participant becomes leader)

Use `GetLeadershipChangesAsync()` to subscribe to these events and optionally filter by event type using `LeadershipEventType` flags.

### Acquiring Leadership on Demand

`TryAcquireLeadershipAsync()` returns `false` both when another instance is the leader and when the provider fails (it logs the error). To tell these cases apart, use `TryAcquireLeadershipWithResultAsync()`. It returns a `LeadershipAcquisitionResult` whose `Status` is `Acquired`, `HeldByOther` or `Failed`. When the status is `Failed`, `Error` holds the provider exception. Cancellation still throws `OperationCanceledException`.

```csharp
LeadershipAcquisitionResult result = await _leaderElection.TryAcquireLeadershipWithResultAsync(cancellationToken);

switch (result.Status)
{
    case LeadershipAcquisitionStatus.Acquired:
        await DoLeaderWork(cancellationToken);
        break;
    case LeadershipAcquisitionStatus.HeldByOther:
        _logger.LogInformation("Leader is {LeaderId}", result.CurrentLeader?.LeaderId);
        break;
    case LeadershipAcquisitionStatus.Failed:
        // The lock backend is unavailable. Here we choose to fail open and run the work anyway.
        _logger.LogWarning(result.Error, "Could not reach the lock backend; running the work anyway");
        await DoLeaderWork(cancellationToken);
        break;
}
```

### Configuration Options

| Option | Description | Default |
|--------|-------------|---------|
| `ElectionGroup` | Logical group name for the election (multiple services can have different groups) | `"default"` |
| `ParticipantId` | Unique identifier for this instance | Auto-generated |
| `HeartbeatInterval` | How often the leader sends heartbeats | 10 seconds |
| `LockTimeout` | Lease expiry: how long after the last heartbeat the leader is considered expired, so another participant can take over. It is not a time to wait for a lock. | 30 seconds |
| `ElectionInterval` | How often followers attempt to become leader | 10 seconds |
| `AutoStart` | Whether to automatically start the election process when the service starts. When `false`, the service does not try to acquire leadership by itself. Call `TryAcquireLeadershipAsync()` to take leadership; the service keeps it with heartbeats, but does not try again by itself after leadership is lost or released. | `true` |
| `HeartbeatTimeout` | **Obsolete.** Has no effect. Use `LockTimeout`. | 90 seconds |

**Rule: the expiry must be at least 2× the heartbeat interval.** The service throws an `ArgumentException` at startup when `LockTimeout` is less than or equal to `HeartbeatInterval`, because then another participant can take over from a healthy leader before its next heartbeat. It logs a warning when `LockTimeout` is less than 2× `HeartbeatInterval`. The defaults (10 seconds and 30 seconds) give 3 heartbeats before the leader expires.

`LockTimeout` is used as the expiry by the In-Memory, File System, SQL Server and PostgreSQL providers. The other providers ignore it and use their own setting, which is renewed on each heartbeat and should also be at least 2× `HeartbeatInterval`:

| Provider | Setting used instead of `LockTimeout` | Default |
|----------|---------------------------------------|---------|
| Redis | `RedisLeaderElectionOptions.LeaseDuration` | 2 minutes |
| Azure Blob Storage | `AzureBlobStorageLeaderElectionOptions.LeaseDuration` | 60 seconds |
| Consul | `ConsulLeaderElectionOptions.SessionTtl` | 60 seconds |
| ZooKeeper | `ZooKeeperLeaderElectionOptions.SessionTimeout` (session liveness) | 30 seconds |

## Distributed Semaphores

Distributed semaphores allow you to control concurrent access to a shared resource across multiple instances. Unlike leader election (which allows only one holder), semaphores allow a configurable number of concurrent holders.

### Use Cases

- **Rate Limiting**: Limit concurrent API calls to an external service
- **Resource Pooling**: Control access to a limited pool of resources (database connections, licenses, etc.)
- **Throttling**: Limit concurrent processing of expensive operations
- **Capacity Management**: Ensure only N instances process work simultaneously

### Quick Start

```csharp
using MultiLock;
using MultiLock.InMemory;

var builder = WebApplication.CreateBuilder(args);

// Add semaphore with In-Memory provider (max 5 concurrent holders)
builder.Services.AddSemaphore<InMemorySemaphoreProvider>(options =>
{
    options.SemaphoreName = "api-rate-limiter";
    options.MaxCount = 5;

    // The code below takes a slot for each call and releases it afterwards.
    options.AutoStart = false;
});

var app = builder.Build();
```

### AutoStart: Hold a Slot or Acquire on Demand

`AutoStart` selects one of two patterns:

- `AutoStart = true` (default): the service acquires a slot when it starts and holds it while it runs. It acquires a slot again after the slot is released or lost. Use this when a limited number of instances may do a type of work.
- `AutoStart = false`: the service acquires a slot only when you call `TryAcquireAsync()`, `AcquireScopeAsync()` or `WaitForSlotAsync()`. It keeps the slot with heartbeats until you release it. After the slot is released or lost, the service does not acquire it again by itself. Use this for "acquire, do the work, release".

One service instance holds at most one slot. With `AutoStart = false` the slot belongs to one caller at a time: while one caller holds it, `TryAcquireAsync()` and `AcquireScopeAsync()` from other callers in the same process return `false` and `null`, and `WaitForSlotAsync()` waits until the slot is released. Thus callers in one process run one at a time, also when `MaxCount` is larger than 1. With `AutoStart = true` the slot belongs to the service, and these methods do not exclude concurrent callers in the same process.

The examples below use `AutoStart = false`.

### Using the Semaphore Service

```csharp
public class RateLimitedApiClient
{
    private readonly ISemaphoreService _semaphore;
    private readonly HttpClient _httpClient;

    public RateLimitedApiClient(ISemaphoreService semaphore, HttpClient httpClient)
    {
        _semaphore = semaphore;
        _httpClient = httpClient;
    }

    public async Task<string> CallExternalApiAsync(CancellationToken cancellationToken)
    {
        // Block until a slot is available (or cancellationToken is triggered)
        await _semaphore.WaitForSlotAsync(cancellationToken);

        try
        {
            // We now hold a slot - make the API call
            return await _httpClient.GetStringAsync("/api/data", cancellationToken);
        }
        finally
        {
            // Always release the slot, even if the call throws
            await _semaphore.ReleaseAsync(cancellationToken);
        }
    }

    public async Task<string?> TryCallExternalApiAsync(CancellationToken cancellationToken)
    {
        // Try to acquire without blocking; returns false if all slots are taken
        bool acquired = await _semaphore.TryAcquireAsync(cancellationToken);

        if (!acquired)
            return null;

        try
        {
            return await _httpClient.GetStringAsync("/api/data", cancellationToken);
        }
        finally
        {
            await _semaphore.ReleaseAsync(cancellationToken);
        }
    }

    public async Task<string?> CallWithScopeAsync(CancellationToken cancellationToken)
    {
        // AcquireScopeAsync returns a disposable scope when a slot is acquired (null if full),
        // so the slot is released automatically at the end of the using block - no try/finally.
        await using SemaphoreAcquisition? scope = await _semaphore.AcquireScopeAsync(cancellationToken);

        if (scope is null)
            return null;

        return await _httpClient.GetStringAsync("/api/data", cancellationToken);
    }
}
```

### Monitoring Semaphore Status

```csharp
// Check current status synchronously via the property
SemaphoreStatus status = semaphore.CurrentStatus;
Console.WriteLine($"Holding: {status.IsHolding}");
Console.WriteLine($"Available: {status.AvailableSlots}/{status.MaxCount}");

// Or fetch the latest state including all holders asynchronously
SemaphoreInfo? info = await semaphore.GetSemaphoreInfoAsync(cancellationToken);
if (info != null)
    Console.WriteLine($"[Async] Active holders: {info.CurrentCount}/{info.MaxCount}");

// Subscribe to status changes
await foreach (var change in semaphore.GetStatusChangesAsync(cancellationToken))
{
    if (change.AcquiredSlot)
    {
        Console.WriteLine("Acquired a semaphore slot!");
    }
    else if (change.LostSlot)
    {
        Console.WriteLine("Lost semaphore slot!");
    }
}
```

### Fencing Tokens

A slot is a lease that heartbeats keep alive. If a holder is paused or cut off for longer than `HeartbeatTimeout` (a long garbage collection, a frozen container, a slow network call), another instance can acquire the slot while the first holder continues to work. The first holder cannot know this before its next heartbeat. Thus a lock (`MaxCount = 1`) prevents duplicate work in the normal case, but it is not a guarantee by itself that only one holder writes.

A fencing token closes this gap. Each acquisition of a slot gets a number (`long`) that is larger than the number of each earlier acquisition of the same semaphore, in all instances. The number stays the same while heartbeats renew the slot. A new acquisition after a release or after a lost slot gets a new, larger number. Send the token with each write, and let the resource that you protect refuse a write whose token is smaller than the largest token it has stored:

```csharp
await using SemaphoreAcquisition? slot = await semaphore.AcquireScopeAsync(cancellationToken);
if (slot == null)
    return; // another instance holds the lock

long token = slot.FencingToken
    ?? throw new InvalidOperationException("This provider gives no fencing token.");

// The database does the check and the write in one statement. A holder that lost
// the lock has a smaller token than the new holder, so its UPDATE changes no row.
int rows = await connection.ExecuteAsync(
    @"UPDATE accounts
      SET balance = @balance, last_token = @token
      WHERE id = @id AND last_token <= @token",
    new { id, balance, token });

if (rows == 0)
    throw new InvalidOperationException("The lock was lost: a newer holder has written.");
```

Use `last_token <= @token` if one holder makes more than one write, and `last_token < @token` if each acquisition writes one time. The check must be in the resource (a `WHERE` clause, a conditional write, a compare-and-set): a check in your own process has the same problem as the lock.

Where to read the token:

- `SemaphoreAcquisition.FencingToken`, on the scope from `AcquireScopeAsync()`. The scope keeps the token of its own acquisition.
- `ISemaphoreService.FencingToken` (the same value as `CurrentStatus.FencingToken`), after `TryAcquireAsync()` returned `true` or `WaitForSlotAsync()` completed. Read it one time, immediately after you acquired the slot, and keep the value. It is `null` while the service holds no slot, and after a lost slot is acquired again it is the token of the new acquisition.
- `SemaphoreHolder.FencingToken`, for each holder in `GetSemaphoreInfoAsync()` (not with Consul).

The token is `long?`. It is `null` when the provider cannot give a correct token; the library does not use a timestamp or another number in its place.

| Provider | Token | Source |
|----------|-------|--------|
| SQL Server | Yes | Identity column `FencingToken` of the holders table |
| PostgreSQL | Yes | Identity column `fencing_token` of the semaphore table |
| Redis | Yes | [One counter per prefix and cluster slot](#redis-semaphore-storage-and-upgrades), incremented with `INCR` in the acquire script |
| Azure Blob Storage | Yes | One of 256 shared counter blobs `fencing-token-buckets/000`-`255` (selected by a hash of the name), incremented with a conditional write (ETag) |
| File System | Yes | Counter file `~stripes/NNN.fencing-token`, shared by the names of one of 256 stripes |
| Consul | Yes | Raft index of the write that acquired the holder key |
| ZooKeeper | Yes | `czxid` (transaction ID of the create operation) of the holder node |
| In-Memory | Yes, in one process | One counter for all names in the provider instance; it starts again when the process restarts |
| Your own `ISemaphoreProvider` | Only if it also implements `IFencingTokenSemaphoreProvider` | |

Notes:

- Tokens increase, but they are not consecutive. Only compare them; do not expect `n + 1`.
- Tokens of different semaphore names are not related. Keep one `last_token` for each resource that one semaphore protects.
- A fencing token is for a lock (`MaxCount = 1`). With a larger `MaxCount` more than one holder writes at the same time, and a token cannot put those writes in order. With Consul and ZooKeeper, two acquisitions that overlap in time can then also complete in the opposite order of their tokens.
- **Existing SQL Server and PostgreSQL tables:** with `AutoCreateTable = true` the provider adds the column the first time it runs. If `AutoCreateTable` is `false`, or the account is not permitted to change the table, the provider works as before and the token is `null`. To add the column yourself, run `ALTER TABLE [dbo].[SemaphoreHolders] ADD FencingToken BIGINT IDENTITY(1,1) NOT NULL` (SQL Server) or `ALTER TABLE public.semaphore_holders ADD COLUMN fencing_token BIGINT GENERATED BY DEFAULT AS IDENTITY` (PostgreSQL), with your schema and table names.
- **Slots that an earlier version acquired** have no token (SQL tables excepted: the new column gives them one). The token is `null` until the slot is released and acquired again. Update all instances before you rely on tokens: an instance with an earlier version acquires slots without a token.
- **A token belongs to an acquisition by one holder ID.** Each instance must have its own `HolderId` (the default is unique for each service instance). Two instances with the same `HolderId` are one holder for the store: they share the slot and the token, and the lock does not separate them. For the same reason, if the service reports a lost slot while its record in the store was not expired (for example after repeated write conflicts in Azure Blob Storage), the next acquisition renews that record and has the same token. This is safe with `MaxCount = 1`: no other holder acquired the lock in between.
- **Do not set a counter back.** Do not delete the Redis counter keys, the counter blobs or the counter files, and do not truncate the SQL table or restart its identity. In Redis the counter is only as durable as your Redis: after a data loss, a restore of an old snapshot, or a failover to a replica that did not receive the last increment, tokens can repeat. A Consul datacenter or ZooKeeper ensemble that is built again from empty also starts its index again.
- If a counter blob or counter file does not contain a number, the provider logs an error, continues to work, and gives `null` as the token until you repair it.

### Provider-Specific Configuration

All providers support semaphores with the same API:

```csharp
// PostgreSQL
builder.Services.AddPostgreSqlSemaphore(
    connectionString: "Host=localhost;Database=MyApp;...",
    options => { options.SemaphoreName = "my-semaphore"; options.MaxCount = 10; });

// Redis
builder.Services.AddRedisSemaphore(
    connectionString: "localhost:6379",
    options => { options.SemaphoreName = "my-semaphore"; options.MaxCount = 10; });

// SQL Server
builder.Services.AddSqlServerSemaphore(
    connectionString: "Server=localhost;Database=MyApp;...",
    options => { options.SemaphoreName = "my-semaphore"; options.MaxCount = 10; });

// Azure Blob Storage
builder.Services.AddAzureBlobStorageSemaphore(
    connectionString: "DefaultEndpointsProtocol=https;...",
    options => { options.SemaphoreName = "my-semaphore"; options.MaxCount = 10; });

// Consul
builder.Services.AddConsulSemaphore(
    address: "http://localhost:8500",
    options => { options.SemaphoreName = "my-semaphore"; options.MaxCount = 10; });

// ZooKeeper
builder.Services.AddZooKeeperSemaphore(
    connectionString: "localhost:2181",
    options => { options.SemaphoreName = "my-semaphore"; options.MaxCount = 10; });

// File System
builder.Services.AddFileSystemSemaphore(
    directoryPath: "/var/locks",
    options => { options.SemaphoreName = "my-semaphore"; options.MaxCount = 10; });
```

### Semaphore Configuration Options

| Option | Description | Default |
|--------|-------------|---------|
| `SemaphoreName` | Unique name for the semaphore | Required |
| `MaxCount` | Maximum concurrent holders | Required |
| `HolderId` | Unique identifier for this holder | Auto-generated |
| `HeartbeatInterval` | How often to send heartbeats | 10 seconds |
| `HeartbeatTimeout` | Time before a holder is considered dead | 30 seconds |
| `AcquisitionInterval` | How often to retry acquiring a slot | 5 seconds |
| `MaxRetryAttempts` | Retry attempts for transient failures | 3 |
| `RetryBaseDelay` | Base delay between retries | 100ms |
| `RetryMaxDelay` | Maximum delay between retries | 5 seconds |
| `AutoStart` | When `true`, the service acquires a slot when it starts, holds it, and acquires it again after a release or loss. When `false`, the service acquires a slot only on `TryAcquireAsync()`, `AcquireScopeAsync()` or `WaitForSlotAsync()`. See [AutoStart](#autostart-hold-a-slot-or-acquire-on-demand). | true |
| `EnableDetailedLogging` | Enable verbose logging | false |

### Multiple Semaphores

An application can use more than one semaphore, for example one lock for a nightly report and one for a data migration, or a lock and a rate limiter. Register each semaphore with a unique name by using the `AddKeyed...Semaphore` methods, and inject it with `[FromKeyedServices(name)]`:

```csharp
builder.Services.AddKeyedPostgreSqlSemaphore("nightly-report", connectionString, options =>
{
    options.AutoStart = false; // MaxCount is 1 by default: a distributed lock
});
builder.Services.AddKeyedPostgreSqlSemaphore("data-migration", connectionString, options =>
{
    options.AutoStart = false;
});

public class MigrationJob
{
    private readonly ISemaphoreService _lock;

    public MigrationJob([FromKeyedServices("data-migration")] ISemaphoreService @lock)
    {
        _lock = @lock;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await using SemaphoreAcquisition? scope = await _lock.AcquireScopeAsync(cancellationToken);
        if (scope == null)
            return; // Another instance runs the migration.

        // ...
    }
}
```

Each named semaphore:

- has its own `ISemaphoreService`, provider instance, provider options and `SemaphoreOptions` (a named options instance, so `IOptionsMonitor<SemaphoreOptions>.Get(name)` returns them),
- runs as its own hosted service,
- uses its name as the `SemaphoreName`, unless you set `SemaphoreName` in the options,
- has its own `HolderId` and its own slot: to hold or release one semaphore does not affect the others.

Every provider has `AddKeyed...Semaphore` methods (`AddKeyedInMemorySemaphore`, `AddKeyedRedisSemaphore`, `AddKeyedSqlServerSemaphore` and so on). To use your own provider, call `AddKeyedSemaphore<TProvider>(name)` or `AddKeyedSemaphore(name, serviceProvider => ...)`.

You can use one unkeyed semaphore (`AddXxxSemaphore`, injected as plain `ISemaphoreService`) together with any number of named semaphores. Options for the unkeyed semaphore do not apply to the named semaphores.

> **Note:** A second named semaphore with the same name throws an `InvalidOperationException`. The names must be known at startup. For a lock on a key that is known only at run time (for example `order:123`), use a semaphore factory: see [Locks on Runtime Keys](#locks-on-runtime-keys).

### Semaphore vs Leader Election

| Feature | Leader Election | Semaphore |
|---------|-----------------|-----------|
| Concurrent holders | 1 (exclusive) | N (configurable) |
| Use case | Single leader tasks | Rate limiting, pooling |
| Failover | Automatic re-election | Slot becomes available |
| API | `IsLeader` property | `IsHolding` property |
| Distributed lock | `TryAcquireLeadershipAsync()` with `StepDownAsync()` | `MaxCount = 1` with `AutoStart = false`. See [Distributed Lock](#distributed-lock). |

## Samples

Check out the sample applications:

- **Basic Sample**: `samples/MultiLock.Sample/` - Single provider demonstration
- **Multi-Provider Demo**: `samples/MultiLock.MultiProvider/` - Multiple instances competing
- **Semaphore Sample**: `samples/MultiLock.SemaphoreSample/` - Rate-limited workers coordinated by a distributed semaphore

```bash
# Run the basic sample with different providers
cd samples/MultiLock.Sample
dotnet run inmemory
dotnet run filesystem
dotnet run sqlserver "Server=localhost;Database=Test;Trusted_Connection=true;"
dotnet run postgresql "Host=localhost;Database=leaderelection;Username=user;Password=pass"
dotnet run redis "localhost:6379"
dotnet run consul "http://localhost:8500"
dotnet run zookeeper "localhost:2181"

# Run the multi-provider demo
cd samples/MultiLock.MultiProvider
dotnet run

# Run the semaphore sample: dotnet run [provider] [maxConcurrent]
cd samples/MultiLock.SemaphoreSample
dotnet run inmemory 3
```

## Testing

The project includes comprehensive unit tests and integration tests. Integration tests use Docker containers to test against real services.

```bash
# Run unit tests
dotnet test tests/MultiLock.Tests/

# Run integration tests (requires Docker)
docker-compose up -d
dotnet test tests/MultiLock.IntegrationTests/
docker-compose down
```

### Testing with Docker Compose

The included `docker-compose.yml` file provides all the necessary services for testing:

- **PostgreSQL** (port 5432) - For PostgreSQL provider testing
- **ZooKeeper** (port 2181) - For ZooKeeper provider testing
- **Redis** (port 6379) - For Redis provider testing
- **Consul** (port 8500) - For Consul provider testing
- **Azurite** (ports 10000-10002) - For Azure Blob Storage provider testing
- **SQL Server** (port 1433) - For SQL Server provider testing

```bash
# Start all services
docker-compose up -d

# Check service health
docker-compose ps

# View logs for a specific service
docker-compose logs postgres
docker-compose logs zookeeper

# Stop all services
docker-compose down

# Stop and remove volumes (clean slate)
docker-compose down -v
```

## Docker Support

The framework works seamlessly in containerized environments. See `docker-compose.yml` for examples of running with various backing services.

## Contributing

Contributions are welcome! Please see our contributing guidelines and code of conduct.

## License

This project is licensed under the MIT License - see the LICENSE file for details.
```
