using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Shared real filesystem adapter for tests that exercise a store against a
/// temporary directory. Collaboration tests that assert port calls construct a
/// <see cref="RecordingFileSystem"/> around this instead.
/// </summary>
internal static class TestFiles
{
    public static IFleetFileSystem FileSystem => new SystemFleetFileSystem();
}
