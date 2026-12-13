using Shouldly;
using Xunit;

namespace MultiLock.Tests;

/// <summary>
/// Tests for <see cref="OperationTracker"/>, which lets dispose wait for running operations without polling.
/// </summary>
public class OperationTrackerTests
{
    [Fact]
    public async Task CloseAndWaitAsync_WithNoOperation_CompletesAtOnce()
    {
        var tracker = new OperationTracker();

        Task drained = tracker.CloseAndWaitAsync();

        drained.IsCompleted.ShouldBeTrue();
        await drained;
    }

    [Fact]
    public async Task CloseAndWaitAsync_WithOperationInProgress_CompletesWhenTheLastOperationExits()
    {
        // Arrange
        var tracker = new OperationTracker();
        tracker.TryEnter().ShouldBeTrue();
        tracker.TryEnter().ShouldBeTrue();

        // Act
        Task drained = tracker.CloseAndWaitAsync();

        // Assert: dispose waits until both operations have exited.
        drained.IsCompleted.ShouldBeFalse();
        tracker.Exit();
        drained.IsCompleted.ShouldBeFalse();
        tracker.Exit();
        drained.IsCompleted.ShouldBeTrue();
        await drained;
        tracker.Active.ShouldBe(0);
    }

    [Fact]
    public async Task TryEnter_AfterClose_ReturnsFalseAndDoesNotCount()
    {
        // Arrange
        var tracker = new OperationTracker();
        tracker.TryEnter().ShouldBeTrue();
        Task drained = tracker.CloseAndWaitAsync();

        // Act and assert: a new operation is refused, and it does not hold up the wait.
        tracker.TryEnter().ShouldBeFalse();
        tracker.Active.ShouldBe(1);
        drained.IsCompleted.ShouldBeFalse();

        tracker.Exit();
        await drained;
        tracker.Active.ShouldBe(0);
    }

    [Fact]
    public void Exit_BeforeClose_DoesNotCompleteTheWait()
    {
        // Arrange
        var tracker = new OperationTracker();
        tracker.TryEnter().ShouldBeTrue();

        // Act: the count reaches zero while the tracker is still open.
        tracker.Exit();
        tracker.TryEnter().ShouldBeTrue();

        // Assert: closing now waits for the operation that entered after it.
        Task drained = tracker.CloseAndWaitAsync();
        drained.IsCompleted.ShouldBeFalse();
        tracker.Exit();
        drained.IsCompleted.ShouldBeTrue();
    }
}
