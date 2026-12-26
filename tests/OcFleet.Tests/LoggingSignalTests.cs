using OcFleet.Diagnostics;

namespace OcFleet.Tests;

/// <summary>
/// Behavior and concurrency tests for the coalescing pump wakeup. The signal is
/// deliberately lock-free: a pulse must never wait behind a stalled consumer.
/// </summary>
public sealed class LoggingSignalTests
{
    // Test kind: state-based unit test.
    [Fact]
    public async Task PulseCompletesAWaitingConsumer()
    {
        // Arrange
        var signal = new CoalescedSignal();
        Task wait = signal.WaitAsync(CancellationToken.None);

        // Act
        signal.Pulse();

        // Assert
        await wait.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(wait.IsCompletedSuccessfully);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void WaitConsumesAPulseThatArrivedFirst()
    {
        // Arrange
        var signal = new CoalescedSignal();
        signal.Pulse();

        // Act
        Task wait = signal.WaitAsync(CancellationToken.None);

        // Assert
        Assert.True(wait.IsCompletedSuccessfully);
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task ConsumedPulseDoesNotCompleteALaterWait()
    {
        // Arrange
        var signal = new CoalescedSignal();
        signal.Pulse();
        await signal.WaitAsync(CancellationToken.None);
        using var cancellation = new CancellationTokenSource();

        // Act
        Task wait = signal.WaitAsync(cancellation.Token);
        await cancellation.CancelAsync();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task OnePulseCompletesEveryJoinedWaiter()
    {
        // Arrange
        var signal = new CoalescedSignal();
        Task[] waits = Enumerable.Range(0, 8)
            .Select(_ => signal.WaitAsync(CancellationToken.None))
            .ToArray();

        // Act
        signal.Pulse();

        // Assert
        await Task.WhenAll(waits).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.All(waits, pending => Assert.True(pending.IsCompletedSuccessfully));
    }

    // Test kind: state-based unit test.
    [Fact]
    public async Task CanceledWaitThrowsAndDoesNotPoisonTheNextWait()
    {
        // Arrange
        var signal = new CoalescedSignal();
        using var cancellation = new CancellationTokenSource();
        Task canceled = signal.WaitAsync(cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);

        // Act
        Task wait = signal.WaitAsync(CancellationToken.None);
        signal.Pulse();

        // Assert
        await wait.WaitAsync(TimeSpan.FromSeconds(2));
    }

    // Test kind: collaboration concurrency test.
    [Fact]
    public async Task WaitWithAnAlreadyCanceledTokenThrows()
    {
        // Arrange
        var signal = new CoalescedSignal();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        // Act
        Task wait = signal.WaitAsync(cancellation.Token);

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }

    // Test kind: collaboration concurrency test. Each iteration races the wait
    // against a pulse; a lost wakeup would time out instead of completing.
    [Fact]
    public async Task PulsesRacingWaitsDoNotLoseWakeups()
    {
        // Arrange
        var signal = new CoalescedSignal();
        var completed = 0;

        // Act
        for (var index = 0; index < 500; index++)
        {
            Task wait = signal.WaitAsync(CancellationToken.None);
            await Task.Run(signal.Pulse);
            await wait.WaitAsync(TimeSpan.FromSeconds(2));
            completed++;
        }

        // Assert
        Assert.Equal(500, completed);
    }

    // Test kind: collaboration contention test. A pulse is two interlocked
    // exchanges; it must complete promptly while a consumer is waiting.
    [Fact]
    public async Task PulseDoesNotBlockWhileAConsumerIsWaiting()
    {
        // Arrange
        var signal = new CoalescedSignal();
        Task wait = signal.WaitAsync(CancellationToken.None);
        var start = System.Diagnostics.Stopwatch.GetTimestamp();

        // Act
        signal.Pulse();
        var elapsed = TimeSpan.FromSeconds(
            (double)(System.Diagnostics.Stopwatch.GetTimestamp() - start) / System.Diagnostics.Stopwatch.Frequency);

        // Assert
        Assert.True(elapsed < TimeSpan.FromMilliseconds(100), $"pulse took {elapsed}");
        await wait.WaitAsync(TimeSpan.FromSeconds(2));
    }
}
