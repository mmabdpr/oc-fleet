#if IDE0161
namespace AnalyzerGate.StyleSeed
{
    public static class BlockScopedNamespaceSeed
    {
        public static int Value(int value) => value + 1;
    }
}
#else
namespace AnalyzerGate;

public static class CleanControl
{
    public static int Value(int value) => value + 1;
}

#if CA1502
public static class ComplexitySeed
{
    public static int Score(int value)
    {
        var result = 0;
        if (value > 0)
        {
            result++;
        }

        if (value > 1)
        {
            result++;
        }

        if (value > 2)
        {
            result++;
        }

        if (value > 3)
        {
            result++;
        }

        if (value > 4)
        {
            result++;
        }

        if (value > 5)
        {
            result++;
        }

        if (value > 6)
        {
            result++;
        }

        if (value > 7)
        {
            result++;
        }

        if (value > 8)
        {
            result++;
        }

        if (value > 9)
        {
            result++;
        }

        if (value > 10)
        {
            result++;
        }

        if (value > 11)
        {
            result++;
        }

        if (value > 12)
        {
            result++;
        }

        if (value > 13)
        {
            result++;
        }

        if (value > 14)
        {
            result++;
        }

        if (value > 15)
        {
            result++;
        }

        return result;
    }
}
#endif

#if S134
public static class NestingSeed
{
    public static int Depth(int value)
    {
        var result = 0;
        if (value > 0)
        {
            if (value > 1)
            {
                if (value > 2)
                {
                    if (value > 3)
                    {
                        result = 1;
                    }
                }
            }
        }

        return result;
    }
}
#endif

#if CA2013
public static class ReferenceEqualsSeed
{
    public static bool Same(int left, int right) => ReferenceEquals(left, right);
}
#endif

#if CA5350
public static class WeakCryptoSeed
{
    public static byte[] Hash(byte[] data) => System.Security.Cryptography.SHA1.HashData(data);
}
#endif

#if CA1827
public static class CountInsteadOfAnySeed
{
    public static bool HasItems(IEnumerable<int> values) => values.Count() > 0;
}
#endif

#if CA2016
public static class CancellationTokenSeed
{
    public static Task DelayAsync(CancellationToken cancellationToken) => Task.Delay(1);
}
#endif

#if CA1051
public sealed class VisibleFieldSeed
{
    public int Value;
}
#endif

#if CA2200
public static class RethrowSeed
{
    public static void Rethrow()
    {
        try
        {
            throw new InvalidOperationException("seed");
        }
        catch (InvalidOperationException error)
        {
            throw error;
        }
    }
}
#endif

#if S1144
public static class UnusedPrivateMemberSeed
{
    public static int Used() => 1;

    private static int Unused() => 2;
}
#endif

#if RCS1075
public static class EmptyCatchSeed
{
    public static void Swallow()
    {
        try
        {
            throw new InvalidOperationException("seed");
        }
        catch (Exception)
        {
        }
    }
}
#endif
#endif
