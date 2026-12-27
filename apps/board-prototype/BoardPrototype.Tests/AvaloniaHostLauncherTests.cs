using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using BoardPrototype.Core;
using BoardPrototype.Desktop;

namespace BoardPrototype.Tests;

/// <summary>
/// Collaboration and launch-wiring tests for the native desktop launcher. A
/// recording desktop starter observes the composed builder, arguments, and
/// callback and returns a chosen exit code, so the launch composition is
/// verified without entering the Avalonia native message loop.
/// </summary>
public sealed class AvaloniaHostLauncherTests
{
    // Test kind: collaboration test.
    [Fact]
    public void LaunchPassesTheComposedBuilderArgsAndNullCallbackToTheStarter()
    {
        // Arrange
        string[] args = ["--refresh-ms", "50"];
        var startup = new BoardHostStartup(
            BoardHostOptions.Parse(args),
            new BoardClient(new EmptySnapshotPort(), new UnusedDetailPort()),
            MinimalView());
        var recorder = new RecordingDesktopStarter(42);
        var launcher = new AvaloniaHostLauncher(recorder.Start);

        // Act
        var exitCode = launcher.Launch(args, startup);

        // Assert
        Assert.Equal(42, exitCode);
        Assert.Equal(1, recorder.Calls);
        Assert.Same(args, recorder.Args);
        Assert.Null(recorder.Callback);
        Assert.NotNull(recorder.Builder);
        Assert.Equal(typeof(BoardApplication), recorder.Builder.ApplicationType);
        Assert.NotNull(recorder.Builder.WindowingSubsystemInitializer);
        Assert.NotNull(recorder.Builder.RenderingSubsystemInitializer);
    }

    // Test kind: collaboration test (launch-wiring contract).
    [Fact]
    public void DefaultConstructorWiresTheAvaloniaClassicDesktopStarterMethodGroup()
    {
        // Arrange
        var launcher = new AvaloniaHostLauncher();

        // Act
        AvaloniaBoardHost.DesktopStarter start = launcher.Start;

        // Assert
        Assert.Null(start.Target);
        Assert.Equal(
            "Avalonia.ClassicDesktopStyleApplicationLifetimeExtensions",
            start.Method.DeclaringType?.FullName);
        Assert.Equal("StartWithClassicDesktopLifetime", start.Method.Name);
        Assert.Equal(
            [typeof(AppBuilder), typeof(string[]), typeof(Action<IClassicDesktopStyleApplicationLifetime>)],
            start.Method.GetParameters().Select(parameter => parameter.ParameterType).ToArray());
    }

    private static BoardView MinimalView() => new(
        "Fleet board — demo",
        "demo",
        "summary",
        "Read-only board snapshot · 0 cards in 0 columns",
        "Sort: Default order",
        "Link sorts: on",
        true,
        string.Empty,
        false,
        null,
        [],
        null);

    private sealed class RecordingDesktopStarter(int exitCode)
    {
        public int Calls { get; private set; }

        public AppBuilder? Builder { get; private set; }

        public string[]? Args { get; private set; }

        public Action<IClassicDesktopStyleApplicationLifetime>? Callback { get; private set; }

        public int Start(
            AppBuilder builder,
            string[] args,
            Action<IClassicDesktopStyleApplicationLifetime>? configure)
        {
            Calls++;
            Builder = builder;
            Args = args;
            Callback = configure;
            return exitCode;
        }
    }

    private sealed class EmptySnapshotPort : IBoardSnapshotReadPort
    {
        public BoardSnapshot Read() => new("unused", "demo", "summary", []);
    }

    private sealed class UnusedDetailPort : IBoardTaskDetailReadPort
    {
        public BoardTaskDetailSnapshot Read(string taskId) =>
            throw new InvalidOperationException("the launcher test does not read task details");
    }
}
