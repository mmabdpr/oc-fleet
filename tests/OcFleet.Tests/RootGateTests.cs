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
        TaskCompletionSource started = NewSignal();
        Task<int> running = Task.Factory.StartNew(
            () => gate.RunCommandAsync(
                root,
                method,
                () =>
                {
                    started.SetResult();
                    release.Task.Wait(Patient);
                    return 0;
                }),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
        return (running, started);
    }

    private static (Task Running, TaskCompletionSource Started) HoldQuery(
        RootGate gate,
        string root,
        TaskCompletionSource release)
    {
        TaskCompletionSource started = NewSignal();
        Task<int> running = Task.Factory.StartNew(
            () => gate.RunQueryAsync(
                root,
                "status",
                () => { },
                () =>
                {
                    started.SetResult();
                    release.Task.Wait(Patient);
                    return 0;
                }),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
        return (running, started);
    }

    [Fact]
    public async Task RunCommandAsync_WhileAnotherCommandRunsOnTheRoot_FailsBusyNamingTheRunningMethod()
    {
        // Arrange
        using RootGate gate = Gate(Impatient);
        TaskCompletionSource release = NewSignal();
        (Task? running, TaskCompletionSource? started) = HoldCommand(gate, "/r", "tick", release);
        await started.Task.WaitAsync(Patient);

        // Act
        FleetException error = await Assert.ThrowsAsync<FleetException>(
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
        using RootGate gate = Gate(Patient);
        TaskCompletionSource release = NewSignal();
        var order = new ConcurrentQueue<string>();
        (Task? first, TaskCompletionSource? started) = HoldCommand(gate, "/r", "tick", release);
        await started.Task.WaitAsync(Patient);
        Task<int> second = gate.RunCommandAsync("/r", "add", () =>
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
        using RootGate gate = Gate(Impatient);
        TaskCompletionSource release = NewSignal();
        (Task? running, TaskCompletionSource? started) = HoldCommand(gate, "/one", "tick", release);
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
        using RootGate gate = Gate(Impatient);
        await gate.RunQueryAsync("/r", "status", () => { }, () => 0);
        TaskCompletionSource release = NewSignal();
        (Task? running, TaskCompletionSource? started) = HoldCommand(gate, "/r", "tick", release);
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
        using RootGate gate = Gate(Patient);
        var prepared = 0;
        TaskCompletionSource release = NewSignal();
        (Task? running, TaskCompletionSource? started) = HoldCommand(gate, "/r", "tick", release);
        await started.Task.WaitAsync(Patient);
        Task<int>[] queries = Enumerable.Range(0, 3)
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
        using RootGate gate = Gate(Patient);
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
        using RootGate gate = Gate(Impatient);
        TaskCompletionSource release = NewSignal();
        (Task? running, TaskCompletionSource? started) = HoldCommand(gate, "/r", "tick", release);
        await started.Task.WaitAsync(Patient);

        // Act
        FleetException error = await Assert.ThrowsAsync<FleetException>(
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
        using RootGate gate = Gate(Patient);
        TaskCompletionSource release = NewSignal();
        var order = new ConcurrentQueue<string>();
        (Task? query, TaskCompletionSource? started) = HoldQuery(gate, "/r", release);
        await started.Task.WaitAsync(Patient);
        Task<int> exclusive = gate.RunExclusiveAsync("/r", "restore", () =>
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
        using RootGate gate = Gate(Patient);
        TaskCompletionSource releaseFirst = NewSignal();
        var order = new ConcurrentQueue<string>();
        (Task? first, TaskCompletionSource? started) = HoldQuery(gate, "/r", releaseFirst);
        await started.Task.WaitAsync(Patient);
        Task<int> exclusive = gate.RunExclusiveAsync("/r", "import", () =>
        {
            order.Enqueue("exclusive");
            return 0;
        });
        Task<int> late = gate.RunQueryAsync("/r", "status", () => { }, () =>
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
        using RootGate gate = Gate(Impatient);
        TaskCompletionSource release = NewSignal();
        TaskCompletionSource started = NewSignal();
        Task<int> exclusive = Task.Run(() => gate.RunExclusiveAsync("/r", "restore", () =>
        {
            started.SetResult();
            release.Task.Wait(Patient);
            return 0;
        }));
        await started.Task.WaitAsync(Patient);

        // Act
        FleetException error = await Assert.ThrowsAsync<FleetException>(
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
        using RootGate gate = Gate(Impatient);
        TaskCompletionSource release = NewSignal();
        TaskCompletionSource started = NewSignal();
        Task<int> first = Task.Run(() => gate.RunExclusiveAsync("/r", "restore", () =>
        {
            started.SetResult();
            release.Task.Wait(Patient);
            return 0;
        }));
        await started.Task.WaitAsync(Patient);

        // Act
        FleetException error = await Assert.ThrowsAsync<FleetException>(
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
        using RootGate gate = Gate(Impatient);
        TaskCompletionSource release = NewSignal();
        (Task? query, TaskCompletionSource? started) = HoldQuery(gate, "/r", release);
        await started.Task.WaitAsync(Patient);

        // Act
        FleetException error = await Assert.ThrowsAsync<FleetException>(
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
        using RootGate gate = Gate(Impatient);
        TaskCompletionSource release = NewSignal();
        (Task? query, TaskCompletionSource? started) = HoldQuery(gate, "/r", release);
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
        TaskCompletionSource release = NewSignal();
        (Task? query, TaskCompletionSource? started) = HoldQuery(gate, "/r", release);
        await started.Task.WaitAsync(Patient);
        Task<int> exclusive = gate.RunExclusiveAsync("/r", "restore", () => 0);

        // Act
        time.FireAll();
        FleetException error = await Assert.ThrowsAsync<FleetException>(() => exclusive);
        release.SetResult();
        await query;

        // Assert
        Assert.Equal("engine busy running status", error.Message);
    }

    [Fact]
    public async Task RunQueryAsync_WhenEveryPermitIsInUse_FailsBusy()
    {
        // Arrange
        var time = new ManualTimeProvider();
        using var gate = new RootGate(StringComparer.Ordinal, Patient, time);
        TaskCompletionSource release = NewSignal();
        (Task Running, TaskCompletionSource Started)[] held = Enumerable.Range(0, RootGate.SharedPermits)
            .Select(_ => HoldQuery(gate, "/r", release))
            .ToArray();
        await Task.WhenAll(held.Select(item => item.Started.Task.WaitAsync(Patient)));

        // Act
        FleetException error = await Assert.ThrowsAsync<FleetException>(async () =>
        {
            Task<int> probe = gate.RunQueryAsync("/r", "status", () => { }, () => 0);
            time.FireAll();
            await probe;
        });
        release.SetResult();
        await Task.WhenAll(held.Select(item => item.Running));

        // Assert
        var running = string.Join(", ", Enumerable.Repeat("status", RootGate.SharedPermits));
        Assert.Equal(("busy", $"engine busy running {running}"), (error.Code, error.Message));
    }

    [Fact]
    public async Task RunCommandAsync_WhenTheRootLockOutlastsTheDeadline_FailsBusyNamingTheRunningMethod()
    {
        // Arrange
        var time = new ManualTimeProvider();
        using var gate = new RootGate(StringComparer.Ordinal, Patient, time);
        TaskCompletionSource release = NewSignal();
        (Task? running, TaskCompletionSource? started) = HoldCommand(gate, "/r", "tick", release);
        await started.Task.WaitAsync(Patient);

        // Act
        FleetException error = await Assert.ThrowsAsync<FleetException>(async () =>
        {
            Task<int> blocked = gate.RunCommandAsync("/r", "add", () => 0);
            time.FireAll();
            await blocked;
        });
        release.SetResult();
        await running;

        // Assert
        Assert.Equal(("busy", "engine busy running tick"), (error.Code, error.Message));
    }

    [Fact]
    public async Task RunQueryAsync_WhenAnExclusiveRequestHoldsTheTurnPastTheDeadline_FailsBusy()
    {
        // Arrange
        var time = new ManualTimeProvider();
        using var gate = new RootGate(StringComparer.Ordinal, Patient, time);
        TaskCompletionSource release = NewSignal();
        (Task? query, TaskCompletionSource? started) = HoldQuery(gate, "/r", release);
        await started.Task.WaitAsync(Patient);
        Task<int> exclusive = gate.RunExclusiveAsync("/r", "restore", () => 0);
        time.Mark();
        Task<int> late = gate.RunQueryAsync("/r", "status", () => { }, () => 0);

        // Act
        // Only the late query's deadline fires, so the exclusive request keeps
        // the turn and the late query can only fail busy.
        var fired = time.FireSinceMark();
        Exception error = await Record.ExceptionAsync(() => late);
        release.SetResult();
        await query;
        var exclusiveResult = await exclusive;

        // Assert
        FleetException busy = Assert.IsType<FleetException>(error);
        Assert.Equal(
            (true, "busy", true, 0),
            (fired >= 1, busy.Code, busy.Message.StartsWith("engine busy running status", StringComparison.Ordinal), exclusiveResult));
    }

    [Fact]
    public async Task RunExclusiveAsync_WhenTheDeadlineFiresAfterALateQueryWasRejected_FailsBusy()
    {
        // Arrange
        var time = new ManualTimeProvider();
        using var gate = new RootGate(StringComparer.Ordinal, Patient, time);
        TaskCompletionSource release = NewSignal();
        (Task? query, TaskCompletionSource? started) = HoldQuery(gate, "/r", release);
        await started.Task.WaitAsync(Patient);
        Task<int> exclusive = gate.RunExclusiveAsync("/r", "restore", () => 0);
        time.Mark();
        Task<int> late = gate.RunQueryAsync("/r", "status", () => { }, () => 0);
        time.FireSinceMark();
        await Record.ExceptionAsync(() => late);

        // Act
        time.FireAll();
        Exception error = await Record.ExceptionAsync(() => exclusive);
        release.SetResult();
        await query;

        // Assert
        FleetException busy = Assert.IsType<FleetException>(error);
        Assert.Equal(("busy", "engine busy running status"), (busy.Code, busy.Message));
    }

    [Fact]
    public async Task RunExclusiveAsync_AfterAQueryWasRejectedBusy_StillTakesTheTurn()
    {
        // Arrange
        var time = new ManualTimeProvider();
        using var gate = new RootGate(StringComparer.Ordinal, Patient, time);
        TaskCompletionSource release = NewSignal();
        (Task Running, TaskCompletionSource Started)[] held = Enumerable.Range(0, RootGate.SharedPermits)
            .Select(_ => HoldQuery(gate, "/r", release))
            .ToArray();
        await Task.WhenAll(held.Select(item => item.Started.Task.WaitAsync(Patient)));
        await Assert.ThrowsAsync<FleetException>(async () =>
        {
            Task<int> probe = gate.RunQueryAsync("/r", "status", () => { }, () => 0);
            time.FireAll();
            await probe;
        });
        release.SetResult();
        await Task.WhenAll(held.Select(item => item.Running));

        // Act
        var result = await gate.RunExclusiveAsync("/r", "restore", () => 9);

        // Assert
        Assert.Equal(9, result);
    }

    [Fact]
    public async Task ActiveMethods_WhileRequestsRun_ListsThemAndForgetsThemAfterwards()
    {
        // Arrange
        using RootGate gate = Gate(Patient);
        TaskCompletionSource release = NewSignal();
        (Task? query, TaskCompletionSource? started) = HoldQuery(gate, "/r", release);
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
        using RootGate gate = Gate(Patient);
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
        using RootGate gate = Gate(Patient);
        var prepared = 0;
        await gate.RunQueryAsync("/r", "status", () => prepared++, () => 0);
        await gate.RunExclusiveAsync("/r", "restore", () => 0);

        // Act
        await gate.RunQueryAsync("/r", "status", () => prepared++, () => 0);

        // Assert
        Assert.Equal(2, prepared);
    }

    /// <summary>
    /// A thread-safe time provider whose timers fire only when the test says
    /// so. A disposed timer (its deadline source was disposed) never fires.
    /// </summary>
    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object sync = new();
        private readonly List<NoopTimer> timers = [];

        private int mark;

        /// <summary>Remembers the timers created so far.</summary>
        public void Mark()
        {
            lock (sync)
            {
                mark = timers.Count;
            }
        }

        /// <summary>Fires only live timers created after <see cref="Mark"/>; returns how many.</summary>
        public int FireSinceMark()
        {
            NoopTimer[] live;
            lock (sync)
            {
                live = timers.Skip(mark).Where(timer => !timer.Disposed).ToArray();
            }

            foreach (NoopTimer timer in live)
            {
                timer.Fire();
            }

            return live.Length;
        }

        public void FireAll()
        {
            NoopTimer[] live;
            lock (sync)
            {
                live = timers.Where(timer => !timer.Disposed).ToArray();
            }

            foreach (NoopTimer timer in live)
            {
                timer.Fire();
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new NoopTimer(sync, callback, state);
            lock (sync)
            {
                timers.Add(timer);
            }

            return timer;
        }

        private sealed class NoopTimer(object sync, TimerCallback callback, object? state) : ITimer
        {
            private bool disposed;

            public bool Disposed
            {
                get
                {
                    lock (sync)
                    {
                        return disposed;
                    }
                }
            }

            public void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
                lock (sync)
                {
                    disposed = true;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
