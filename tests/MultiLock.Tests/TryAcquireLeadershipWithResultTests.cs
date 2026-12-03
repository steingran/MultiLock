using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests for <see cref="LeaderElectionService.TryAcquireLeadershipWithResultAsync"/>, which tells apart
/// "another participant is the leader" from "the provider failed" (issue #163).
/// </summary>
public class TryAcquireLeadershipWithResultTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TryAcquireLeadershipWithResultAsync_WhenProviderGrantsLeadership_ShouldReturnAcquired()
    {
        Mock<ILeaderElectionProvider> provider = CreateProvider();
        SetupTryAcquire(provider).ReturnsAsync(true);
        await using LeaderElectionService service = CreateService(provider);

        LeadershipAcquisitionResult result = await service.TryAcquireLeadershipWithResultAsync();

        result.Status.ShouldBe(LeadershipAcquisitionStatus.Acquired);
        result.IsAcquired.ShouldBeTrue();
        result.Error.ShouldBeNull();
        result.CurrentLeader.ShouldNotBeNull();
        result.CurrentLeader.LeaderId.ShouldBe(service.ParticipantId);
        service.IsLeader.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireLeadershipWithResultAsync_WhenAcquired_ShouldPublishLeadershipAcquiredEvent()
    {
        Mock<ILeaderElectionProvider> provider = CreateProvider();
        SetupTryAcquire(provider).ReturnsAsync(true);
        await using LeaderElectionService service = CreateService(provider);

        using var cts = new CancellationTokenSource(TestTimeout);
        var subscriberRegistered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<LeadershipChangedEventArgs> firstEvent = ReadFirstEventAsync(service, subscriberRegistered, cts.Token);
        await subscriberRegistered.Task.WaitAsync(TestTimeout);

        await service.TryAcquireLeadershipWithResultAsync();

        LeadershipChangedEventArgs change = await firstEvent.WaitAsync(TestTimeout);
        change.BecameLeader.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireLeadershipWithResultAsync_WhenAlreadyLeader_ShouldReturnAcquired()
    {
        Mock<ILeaderElectionProvider> provider = CreateProvider();
        SetupTryAcquire(provider).ReturnsAsync(true);
        await using LeaderElectionService service = CreateService(provider);
        (await service.TryAcquireLeadershipAsync()).ShouldBeTrue();

        LeadershipAcquisitionResult result = await service.TryAcquireLeadershipWithResultAsync();

        result.Status.ShouldBe(LeadershipAcquisitionStatus.Acquired);
        service.IsLeader.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireLeadershipWithResultAsync_WhenAnotherParticipantIsLeader_ShouldReturnHeldByOther()
    {
        var otherLeader = new LeaderInfo("other-participant", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        Mock<ILeaderElectionProvider> provider = CreateProvider();
        SetupTryAcquire(provider).ReturnsAsync(false);
        provider
            .Setup(p => p.GetCurrentLeaderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(otherLeader);
        await using LeaderElectionService service = CreateService(provider);

        LeadershipAcquisitionResult result = await service.TryAcquireLeadershipWithResultAsync();

        result.Status.ShouldBe(LeadershipAcquisitionStatus.HeldByOther);
        result.IsAcquired.ShouldBeFalse();
        result.Error.ShouldBeNull();
        result.CurrentLeader.ShouldBeSameAs(otherLeader);
        service.IsLeader.ShouldBeFalse();
        service.CurrentStatus.CurrentLeader.ShouldBeSameAs(otherLeader);
    }

    [Fact]
    public async Task TryAcquireLeadershipWithResultAsync_WhenProviderThrows_ShouldReturnFailedWithException()
    {
        var providerError = new InvalidOperationException("Database is unreachable.");
        Mock<ILeaderElectionProvider> provider = CreateProvider();
        SetupTryAcquire(provider).ThrowsAsync(providerError);
        await using LeaderElectionService service = CreateService(provider);

        LeadershipAcquisitionResult result = await service.TryAcquireLeadershipWithResultAsync();

        result.Status.ShouldBe(LeadershipAcquisitionStatus.Failed);
        result.IsAcquired.ShouldBeFalse();
        result.Error.ShouldBeSameAs(providerError);
        result.CurrentLeader.ShouldBeNull();
        service.IsLeader.ShouldBeFalse();
    }

    [Fact]
    public async Task TryAcquireLeadershipWithResultAsync_WhenReadingCurrentLeaderThrows_ShouldReturnFailed()
    {
        var providerError = new InvalidOperationException("Query timed out.");
        Mock<ILeaderElectionProvider> provider = CreateProvider();
        SetupTryAcquire(provider).ReturnsAsync(false);
        provider
            .Setup(p => p.GetCurrentLeaderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(providerError);
        await using LeaderElectionService service = CreateService(provider);

        LeadershipAcquisitionResult result = await service.TryAcquireLeadershipWithResultAsync();

        result.Status.ShouldBe(LeadershipAcquisitionStatus.Failed);
        result.Error.ShouldBeSameAs(providerError);
    }

    [Fact]
    public async Task TryAcquireLeadershipWithResultAsync_WhenProviderCancelsWithoutCallerCancellation_ShouldReturnFailed()
    {
        // For example a driver timeout that surfaces as TaskCanceledException.
        var providerError = new TaskCanceledException("Command timed out.");
        Mock<ILeaderElectionProvider> provider = CreateProvider();
        SetupTryAcquire(provider).ThrowsAsync(providerError);
        await using LeaderElectionService service = CreateService(provider);

        LeadershipAcquisitionResult result = await service.TryAcquireLeadershipWithResultAsync(CancellationToken.None);

        result.Status.ShouldBe(LeadershipAcquisitionStatus.Failed);
        result.Error.ShouldBeSameAs(providerError);
    }

    [Fact]
    public async Task TryAcquireLeadershipWithResultAsync_WhenCallerCancels_ShouldThrowOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        Mock<ILeaderElectionProvider> provider = CreateProvider();
        SetupTryAcquire(provider).Returns(async () =>
        {
            await cts.CancelAsync();
            throw new OperationCanceledException(cts.Token);
        });
        await using LeaderElectionService service = CreateService(provider);

        await Should.ThrowAsync<OperationCanceledException>(
            () => service.TryAcquireLeadershipWithResultAsync(cts.Token));
        service.IsLeader.ShouldBeFalse();
    }

    [Fact]
    public async Task TryAcquireLeadershipWithResultAsync_AfterDispose_ShouldThrowObjectDisposedException()
    {
        Mock<ILeaderElectionProvider> provider = CreateProvider();
        LeaderElectionService service = CreateService(provider);
        await service.DisposeAsync();

        await Should.ThrowAsync<ObjectDisposedException>(() => service.TryAcquireLeadershipWithResultAsync());
    }

    [Fact]
    public async Task TryAcquireLeadershipAsync_WhenProviderThrows_ShouldStillReturnFalse()
    {
        Mock<ILeaderElectionProvider> provider = CreateProvider();
        SetupTryAcquire(provider).ThrowsAsync(new InvalidOperationException("Database is unreachable."));
        await using LeaderElectionService service = CreateService(provider);

        bool acquired = await service.TryAcquireLeadershipAsync();

        acquired.ShouldBeFalse();
        service.IsLeader.ShouldBeFalse();
    }

    [Fact]
    public void Failed_WithNullException_ShouldThrow()
    {
        Should.Throw<ArgumentNullException>(() => LeadershipAcquisitionResult.Failed(null!));
    }

    [Fact]
    public void Acquired_WithNullLeaderInfo_ShouldThrow()
    {
        Should.Throw<ArgumentNullException>(() => LeadershipAcquisitionResult.Acquired(null!));
    }

    private static async Task<LeadershipChangedEventArgs> ReadFirstEventAsync(
        LeaderElectionService service,
        TaskCompletionSource subscriberRegistered,
        CancellationToken cancellationToken)
    {
        await foreach (LeadershipChangedEventArgs change in service.GetLeadershipChangesAsyncCore(cancellationToken, subscriberRegistered))
        {
            return change;
        }

        throw new InvalidOperationException("The event stream ended without an event.");
    }

    private static Mock<ILeaderElectionProvider> CreateProvider()
    {
        var provider = new Mock<ILeaderElectionProvider>();
        provider
            .Setup(p => p.UpdateHeartbeatAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return provider;
    }

    private static Moq.Language.Flow.ISetup<ILeaderElectionProvider, Task<bool>> SetupTryAcquire(Mock<ILeaderElectionProvider> provider)
    {
        return provider.Setup(p => p.TryAcquireLeadershipAsync(
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<IReadOnlyDictionary<string, string>>(),
            It.IsAny<TimeSpan>(),
            It.IsAny<CancellationToken>()));
    }

    private static LeaderElectionService CreateService(Mock<ILeaderElectionProvider> provider)
    {
        // Long intervals, so timer callbacks do not run during the test.
        var options = new LeaderElectionOptions
        {
            ElectionGroup = "acquire-result-tests",
            HeartbeatInterval = TimeSpan.FromMinutes(5),
            HeartbeatTimeout = TimeSpan.FromMinutes(15),
            ElectionInterval = TimeSpan.FromMinutes(5),
            AutoStart = false
        };

        return new LeaderElectionService(
            provider.Object,
            Options.Create(options),
            NullLogger<LeaderElectionService>.Instance);
    }
}
