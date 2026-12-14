using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ScreenTimeTracker.Tests;

/// <summary>
/// Deterministic seeded PRNG (SplitMix64) with edge-case-biased generators for property tests.
/// </summary>
public sealed class PropertyRandom(ulong seed)
{
    private ulong _state = seed;

    public ulong Seed { get; } = seed;

    public ulong NextUInt64()
    {
        ulong z = _state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    public double NextDouble() => (NextUInt64() >> 11) * (1.0 / (1UL << 53));

    public bool NextBool(double trueProbability = 0.5) => NextDouble() < trueProbability;

    public int NextInt(int minInclusive, int maxInclusive)
    {
        if (minInclusive > maxInclusive)
            throw new ArgumentOutOfRangeException(nameof(minInclusive));
        if (minInclusive == maxInclusive)
            return minInclusive;

        ulong range = (ulong)((long)maxInclusive - minInclusive + 1);
        return (int)(minInclusive + (long)NextBelow(range));
    }

    public long NextLong(long minInclusive, long maxInclusive)
    {
        if (minInclusive > maxInclusive)
            throw new ArgumentOutOfRangeException(nameof(minInclusive));
        if (minInclusive == maxInclusive)
            return minInclusive;

        ulong range = (ulong)(maxInclusive - minInclusive) + 1UL;
        if (range == 0)
            return unchecked((long)NextUInt64());

        return minInclusive + (long)NextBelow(range);
    }

    public int EdgeOrRange(int minInclusive, int maxInclusive, ReadOnlySpan<int> edges, double edgeProbability = 0.25)
    {
        if (edges.Length > 0 && NextBool(edgeProbability))
            return edges[NextInt(0, edges.Length - 1)];

        return NextInt(minInclusive, maxInclusive);
    }

    public long EdgeOrRange(long minInclusive, long maxInclusive, ReadOnlySpan<long> edges, double edgeProbability = 0.25)
    {
        if (edges.Length > 0 && NextBool(edgeProbability))
            return edges[NextInt(0, edges.Length - 1)];

        return NextLong(minInclusive, maxInclusive);
    }

    public T Pick<T>(ReadOnlySpan<T> items)
    {
        if (items.Length == 0)
            throw new ArgumentException("Cannot pick from an empty span.", nameof(items));
        return items[NextInt(0, items.Length - 1)];
    }

    public T Pick<T>(IReadOnlyList<T> items)
    {
        if (items.Count == 0)
            throw new ArgumentException("Cannot pick from an empty list.", nameof(items));
        return items[NextInt(0, items.Count - 1)];
    }

    public void Shuffle<T>(IList<T> items)
    {
        for (int i = items.Count - 1; i > 0; i--)
        {
            int j = NextInt(0, i);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    private ulong NextBelow(ulong bound)
    {
        ulong threshold = unchecked(0UL - bound) % bound;
        while (true)
        {
            ulong r = NextUInt64();
            if (r >= threshold)
                return r % bound;
        }
    }
}

public static class PropertyShrink
{
    public static IEnumerable<int> Int(int value, int target = 0)
    {
        if (value == target) yield break;
        yield return target;

        long diff = (long)value - target;
        while (Math.Abs(diff) > 1)
        {
            diff /= 2;
            yield return (int)(value - diff);
        }

        int step = value > target ? value - 1 : value + 1;
        if (step != target) yield return step;
    }

    public static IEnumerable<T[]> Array<T>(
        T[] items,
        Func<T, IEnumerable<T>>? shrinkItem = null,
        int minLength = 0)
    {
        if (items.Length > minLength)
        {
            if (items.Length - minLength >= 2)
            {
                int half = Math.Max(minLength, items.Length / 2);
                yield return items[..half];
                yield return items[(items.Length - half)..];
            }

            for (int i = items.Length - 1; i >= 0; i--)
            {
                var reduced = new T[items.Length - 1];
                if (i > 0) System.Array.Copy(items, 0, reduced, 0, i);
                if (i < items.Length - 1) System.Array.Copy(items, i + 1, reduced, i, items.Length - i - 1);
                yield return reduced;
            }
        }

        if (shrinkItem == null) yield break;

        for (int i = 0; i < items.Length; i++)
        {
            foreach (var smaller in shrinkItem(items[i]))
            {
                var copy = (T[])items.Clone();
                copy[i] = smaller;
                yield return copy;
            }
        }
    }
}

public static class PropertyCheck
{
    public const int DefaultMaxShrinkEvaluations = 250;

    public static void ForAll<T>(
        Func<PropertyRandom, T> generate,
        Action<T> property,
        Func<T, IEnumerable<T>>? shrink = null,
        Func<T, string>? format = null,
        int trials = 200,
        ulong? seed = null,
        int maxShrinkEvaluations = DefaultMaxShrinkEvaluations,
        [CallerMemberName] string propertyName = "")
    {
        ulong resolvedSeed = seed ?? StableSeed(propertyName);
        var rng = new PropertyRandom(resolvedSeed);

        for (int trial = 1; trial <= trials; trial++)
        {
            T input = generate(rng);
            try
            {
                property(input);
            }
            catch (Exception failure)
            {
                var (minimal, minimalFailure, shrinkSteps) = Shrink(input, failure, property, shrink, maxShrinkEvaluations);
                ThrowFailure(propertyName, resolvedSeed, trial, trials, shrinkSteps, input, minimal, minimalFailure, format);
            }
        }
    }

    public static async Task ForAllAsync<T>(
        Func<PropertyRandom, T> generate,
        Func<T, Task> property,
        Func<T, IEnumerable<T>>? shrink = null,
        Func<T, string>? format = null,
        int trials = 100,
        ulong? seed = null,
        int maxShrinkEvaluations = DefaultMaxShrinkEvaluations,
        [CallerMemberName] string propertyName = "")
    {
        ulong resolvedSeed = seed ?? StableSeed(propertyName);
        var rng = new PropertyRandom(resolvedSeed);

        for (int trial = 1; trial <= trials; trial++)
        {
            T input = generate(rng);
            try
            {
                await property(input).ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                var (minimal, minimalFailure, shrinkSteps) = await ShrinkAsync(input, failure, property, shrink, maxShrinkEvaluations).ConfigureAwait(false);
                ThrowFailure(propertyName, resolvedSeed, trial, trials, shrinkSteps, input, minimal, minimalFailure, format);
            }
        }
    }

    private static (T Minimal, Exception Failure, int Steps) Shrink<T>(
        T initial,
        Exception initialFailure,
        Action<T> property,
        Func<T, IEnumerable<T>>? shrink,
        int maxEvaluations)
    {
        if (shrink == null) return (initial, initialFailure, 0);

        T best = initial;
        Exception bestFailure = initialFailure;
        int steps = 0;
        int evaluations = 0;

        while (evaluations < maxEvaluations)
        {
            bool improved = false;
            foreach (T candidate in shrink(best))
            {
                if (++evaluations > maxEvaluations) break;
                try
                {
                    property(candidate);
                }
                catch (Exception ex)
                {
                    best = candidate;
                    bestFailure = ex;
                    steps++;
                    improved = true;
                    break;
                }
            }

            if (!improved) break;
        }

        return (best, bestFailure, steps);
    }

    private static async Task<(T Minimal, Exception Failure, int Steps)> ShrinkAsync<T>(
        T initial,
        Exception initialFailure,
        Func<T, Task> property,
        Func<T, IEnumerable<T>>? shrink,
        int maxEvaluations)
    {
        if (shrink == null) return (initial, initialFailure, 0);

        T best = initial;
        Exception bestFailure = initialFailure;
        int steps = 0;
        int evaluations = 0;

        while (evaluations < maxEvaluations)
        {
            bool improved = false;
            foreach (T candidate in shrink(best))
            {
                if (++evaluations > maxEvaluations) break;
                try
                {
                    await property(candidate).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    best = candidate;
                    bestFailure = ex;
                    steps++;
                    improved = true;
                    break;
                }
            }

            if (!improved) break;
        }

        return (best, bestFailure, steps);
    }

    private static void ThrowFailure<T>(
        string propertyName,
        ulong seed,
        int trial,
        int trials,
        int shrinkSteps,
        T original,
        T minimal,
        Exception failure,
        Func<T, string>? format)
    {
        string FormatValue(T value)
        {
            if (format != null) return format(value);
            if (value is null) return "<null>";
            if (value is not string && value is System.Collections.IEnumerable items)
                return "[" + string.Join("; ", items.Cast<object?>().Select(x => x?.ToString() ?? "<null>")) + "]";
            return value.ToString() ?? "<null>";
        }

        var message = new StringBuilder();
        message.AppendLine($"Property '{propertyName}' failed on trial {trial}/{trials} (seed=0x{seed:X16}, shrinks={shrinkSteps}).");
        message.AppendLine($"Minimal counterexample: {FormatValue(minimal)}");
        if (shrinkSteps > 0)
            message.AppendLine($"Original counterexample: {FormatValue(original)}");
        message.Append($"Failure ({failure.GetType().Name}): {failure.Message}");

        throw new AssertFailedException(message.ToString(), failure);
    }

    private static ulong StableSeed(string name)
    {
        ulong hash = 14695981039346656037UL;
        foreach (char c in name)
        {
            hash ^= c;
            hash *= 1099511628211UL;
        }
        return hash;
    }
}
