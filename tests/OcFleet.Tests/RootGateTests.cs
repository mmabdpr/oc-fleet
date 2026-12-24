using System.Collections.Concurrent;
using OcFleet.Core;
using OcFleet.Engine;

#pragma warning disable CA1707 // Test names use underscores as readable separators

namespace OcFleet.Tests;

/// <summary>
/// State-based unit tests for the engine's admission gate: which requests run
/// together, which wait, and what a rejected request is told. Gates are
/// task completion sources, so no test depends on a sleep.
/// </summary>
public sealed class RootGateTests
{
    private static readonly TimeSpan Patient = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Impatient = TimeSpan.FromMilliseconds(100);

    private static RootGate Gate(TimeSpan wait) => new(StringComparer.Ordinal, wait);

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Runs a command that holds its lock until <paramref name="release"/> completes.</summary>
    private static (Task Running, TaskCompletionSource Started) HoldCommand(
        RootGate gate,
        string root,
        string method,
        TaskCompletionSource release)
    {
        var started = NewSignal();
        var running = Task.Run(() => gate.RunCommandAsync(
            root,
            method,
            () =>
            {
                started.SetResult();
                release.Task.Wait(Patient);
                return 0;
            }));
        return (running, started);
    }

    private static (Task Running, TaskCompletionSource Started) HoldQuery(
        RootGate gate,
        string root,
        TaskCompletionSource release)
    {
        var started = NewSignal();
        var running = Task.Run(() => gate.RunQueryAsync(
            root,
            "status",
            () => { },
            () =>
            {
                started.SetResult();
                release.Task.Wait(Patient);
                return 0;
            }));
        return (running, started);
    }

    [Fact]
    public async Task RunCommandAsync_WhileAnotherCommandRunsOnTheRoot_FailsBusyNamingTheRunningMethod()
    {
        // Arrange
        using var gate = Gate(Impatient);
        var release = NewSignal();
        var (running, started) = HoldCommand(gate, "/r", "tick", release);
        await started.Task.WaitAsync(Patient);

        // Act
        var error = await Assert.ThrowsAsync<FleetException>(
            () => gate.RunCommandAsync("/r", "add", () => 0));
        release.SetResult();
        await running;

        // Assert
        Assert.Equal("busy", error.Code);
        Assert.Equal("engine busy running tick", error.Message);
    }

    [Fact]
    public async Task RunCommandAsync_WhileTheLockIsHeld_RunsAfterItIsReleased()
    {
        // Arrange
        using var gate = Gate(Patient);
        var release = NewSignal();
        var order = new ConcurrentQueue<string>();
        var (first, started) = HoldCommand(gate, "/r", "tick", release);
        await started.Task.WaitAsync(Patient);
        var second = gate.RunCommandAsync("/r", "add", () =>
        {
            order.Enqueue("second");
            return 0;
        });

        // Act
        order.Enqueue("release");
        release.SetResult();
        await Task.WhenAll(first, second);

        // Assert
        Assert.Equal(["release", "second"], order);
    }

    [Fact]
    public async Task RunCommandAsync_OnDifferentRoots_RunsTogether()
    {
        // Arrange
        using var gate = Gate(Impatient);
        var release = NewSignal();
        var (running, started) = HoldCommand(gate, "/one", "tick", release);
        await started.Task.WaitAsync(Patient);

        // Act
        var other = await gate.RunCommandAsync("/two", "add", () => 7);
        release.SetResult();
        await running;

        // Assert
        Assert.Equal(7, other);
    }

    [Fact]
    public async Task RunQueryAsync_WhileACommandRunsOnTheRoot_NeverWaitsForIt()
    {
        // Arrange
        using var gate = Gate(Impatient);
        await gate.RunQueryAsync("/r", "status", () => { }, () => 0);
        var release = NewSignal();
        var (running, started) = HoldCommand(gate, "/r", "tick", release);
        await started.Task.WaitAsync(Patient);

        // Act
        var result = await gate.RunQueryAsync("/r", "status", () => { }, () => 42);
        release.SetResult();
        await running;

        // Assert
        Assert.Equal(42, result);
    }

    [Fact]
    public async Task RunQueryAsync_OnAFreshRoot_PreparesItOnceThroughTheRootLock()
    {
        // Arrange
        using var gate = Gate(Patient);
        var prepared = 0;
        var release = NewSignal();
        var (running, started) = HoldCommand(gate, "/r", "tick", release);
        await started.Task.WaitAsync(Patient);
        var queries = Enumerable.Range(0, 3)
            .Select(_ => gate.RunQueryAsync("/r", "status", () => Interlocked.Increment(ref prepared), () => 0))
            .ToArray();

        // Act
        release.SetResult();
        await Task.WhenAll(queries);
        await running;

        // Assert
        Assert.Equal(1, prepared);
    }

    [Fact]
    public async Task RunQueryAsync_WhenPreparingFails_RetriesOnTheNextQuery()
    {
        // Arrange
        using var gate = Gate(Patient);
        var attempts = 0;
        void Prepare()
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new FleetException("not ready", "not_initialized");
            }
        }

        await Assert.ThrowsAsync<FleetException>(
            () => gate.RunQueryAsync("/r", "status", Prepare, () => 0));

        // Act
        var result = await gate.RunQueryAsync("/r", "status", Prepare, () => 5);

        // Assert
        Assert.Equal((5, 2), (result, attempts));
    }

    [Fact]
    public async Task RunQueryAsync_WhilePreparingIsBlockedByACommand_FailsBusyNamingIt()
    {
        // Arrange
        using var gate = Gate(Impatient);
        var release = NewSignal();
        var (running, started) = HoldCommand(gate, "/r", "tick", release);
        await started.Task.WaitAsync(Patient);

        // Act
        var error = await Assert.ThrowsAsync<FleetException>(
            () => gate.RunQueryAsync("/r", "status", () => { }, () => 0));
        release.SetResult();
        await running;

        // Assert
        Assert.Equal("engine busy running tick", error.Message);
    }

    [Fact]
    public async Task RunExclusiveAsync_WhileAQueryRuns_WaitsForItToFinish()
    {
        // Arrange
        using var gate = Gate(Patient);
        var release = NewSignal();
        var order = new ConcurrentQueue<string>();
        var (query, started) = HoldQuery(gate, "/r", release);
        await started.Task.WaitAsync(Patient);
        var exclusive = gate.RunExclusiveAsync("/r", "restore", () =>
        {
            order.Enqueue("exclusive");
            return 0;
        });

        // Act
        order.Enqueue("release");
        release.SetResult();
        await Task.WhenAll(query, exclusive);

        // Assert
        Assert.Equal(["release", "exclusive"], order);
    }

    [Fact]
    public async Task RunQueryAsync_WhileExclusiveWaitsOrRuns_StartsOnlyAfterIt()
    {
        // Arrange
        using var gate = Gate(Patient);
        var releaseFirst = NewSignal();
        var order = new ConcurrentQueue<string>();
        var (first, started) = HoldQuery(gate, "/r", releaseFirst);
        await started.Task.WaitAsync(Patient);
        var exclusive = gate.RunExclusiveAsync("/r", "import", () =>
        {
            order.Enqueue("exclusive");
            return 0;
        });
        var late = gate.RunQueryAsync("/r", "status", () => { }, () =>
        {
            order.Enqueue("late query");
            return 0;
        });

        // Act
        releaseFirst.SetResult();
        await Task.WhenAll(first, exclusive, late);

        // Assert
        Assert.Equal(["exclusive", "late query"], order);
    }

    [Fact]
    public async Task RunCommandAsync_WhileExclusiveRuns_FailsBusyNamingTheExclusiveMethod()
    {
        // Arrange
        using var gate = Gate(Impatient);
        var release = NewSignal();
        var started = NewSignal();
        var exclusive = Task.Run(() => gate.RunExclusiveAsync("/r", "restore", () =>
        {
            started.SetResult();
            release.Task.Wait(Patient);
            return 0;
        }));
        await started.Task.WaitAsync(Patient);

        // Act
        var error = await Assert.ThrowsAsync<FleetException>(
            () => gate.RunCommandAsync("/r", "add", () => 0));
        release.SetResult();
        await exclusive;

        // Assert
        Assert.Equal("engine busy running restore", error.Message);
    }

    [Fact]
    public async Task RunExclusiveAsync_WhileAnotherExclusiveRuns_FailsBusyNamingIt()
    {
        // Arrange
        using var gate = Gate(Impatient);
        var release = NewSignal();
        var started = NewSignal();
        var first = Task.Run(() => gate.RunExclusiveAsync("/r", "restore", () =>
        {
            started.SetResult();
            release.Task.Wait(Patient);
            return 0;
        }));
        await started.Task.WaitAsync(Patient);

        // Act
        var error = await Assert.ThrowsAsync<FleetException>(
            () => gate.RunExclusiveAsync("/r", "import", () => 0));
        release.SetResult();
        await first;

        // Assert
        Assert.Equal("engine busy running restore", error.Message);
    }

    [Fact]
    public async Task RunExclusiveAsync_WhenAQueryOutlastsTheWait_FailsBusyNamingTheQuery()
    {
        // Arrange
        using var gate = Gate(Impatient);
        var release = NewSignal();
        var (query, started) = HoldQuery(gate, "/r", release);
        await started.Task.WaitAsync(Patient);

        // Act
        var error = await Assert.ThrowsAsync<FleetException>(
            () => gate.RunExclusiveAsync("/r", "restore", () => 0));
        release.SetResult();
        await query;

        // Assert
        Assert.Equal("engine busy running status", error.Message);
    }

    [Fact]
    public async Task RunExclusiveAsync_AfterAnAdmissionFailure_RunsOnceTheQueryFinishes()
    {
        // Arrange
        using var gate = Gate(Impatient);
        var release = NewSignal();
        var (query, started) = HoldQuery(gate, "/r", release);
        await started.Task.WaitAsync(Patient);
        await Assert.ThrowsAsync<FleetException>(() => gate.RunExclusiveAsync("/r", "restore", () => 0));
        release.SetResult();
        await query;

        // Act
        var afterwards = await gate.RunExclusiveAsync("/r", "restore", () => 3);

        // Assert
        Assert.Equal(3, afterwards);
    }

    [Fact]
    public async Task RunExclusiveAsync_WhenTheDeadlineFiresAfterTheTurnAndPermitsWereTaken_FailsBusy()
    {
        // Arrange
        var time = new ManualTimeProvider();
        using var gate = new RootGate(StringComparer.Ordinal, Patient, time);
        var release = NewSignal();
        var (query, started) = HoldQuery(gate, "/r", release);
        await started.Task.WaitAsync(Patient);
        var exclusive = gate.RunExclusiveAsync("/r", "restore", () => 0);

        // Act
        time.FireAll();
        var error = await Assert.ThrowsAsync<FleetException>(() => exclusive);
        release.SetResult();
        await query;

        // Assert
        Assert.Equal(("engine busy running status", 1), (error.Message, time.TimersCreated));
    }

    [Fact]
    public async Task RunQueryAsync_WhenEveryPermitIsInUse_FailsBusy()
    {
        // Arrange
        using var gate = Gate(Impatient);
        var release = NewSignal();
        var held = Enumerable.Range(0, RootGate.SharedPermits)
            .Select(_ => HoldQuery(gate, "/r", release))
            .ToArray();
        await Task.WhenAll(held.Select(item => item.Started.Task.WaitAsync(Patient)));

        // Act
        var error = await Assert.ThrowsAsync<FleetException>(
            () => gate.RunQueryAsync("/r", "status", () => { }, () => 0));
        release.SetResult();
        await Task.WhenAll(held.Select(item => item.Running));

        // Assert
        Assert.Equal("busy", error.Code);
    }

    [Fact]
    public async Task ActiveMethods_WhileRequestsRun_ListsThemAndForgetsThemAfterwards()
    {
        // Arrange
        using var gate = Gate(Patient);
        var release = NewSignal();
        var (query, started) = HoldQuery(gate, "/r", release);
        await started.Task.WaitAsync(Patient);

        // Act
        var during = gate.ActiveMethods.ToArray();
        release.SetResult();
        await query;

        // Assert
        Assert.Equal(("status", 0), (Assert.Single(during), gate.ActiveMethods.Count));
    }

    [Fact]
    public async Task RunQueryAsync_OnADifferentRootThanTheOneBeingPrepared_PreparesItIndependently()
    {
        // Arrange
        using var gate = Gate(Patient);
        var roots = new ConcurrentQueue<string>();
        await gate.RunQueryAsync("/one", "status", () => roots.Enqueue("/one"), () => 0);

        // Act
        await gate.RunQueryAsync("/two", "status", () => roots.Enqueue("/two"), () => 0);

        // Assert
        Assert.Equal(["/one", "/two"], roots);
    }

    [Fact]
    public async Task RunQueryAsync_AfterAnExclusiveRequest_PreparesTheRootAgain()
    {
        // Arrange
        using var gate = Gate(Patient);
        var prepared = 0;
        await gate.RunQueryAsync("/r", "status", () => prepared++, () => 0);
        await gate.RunExclusiveAsync("/r", "restore", () => 0);

        // Act
        await gate.RunQueryAsync("/r", "status", () => prepared++, () => 0);

        // Assert
        Assert.Equal(2, prepared);
    }

    /// <summary>A time provider whose timers fire only when the test says so.</summary>
    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly List<TimerCallback> callbacks = [];
        private readonly List<object?> states = [];

        public int TimersCreated => callbacks.Count;

        public void FireAll()
        {
            for (var index = 0; index < callbacks.Count; index++)
            {
                callbacks[index](states[index]);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            callbacks.Add(callback);
            states.Add(state);
            return new NoopTimer();
        }

        private sealed class NoopTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
