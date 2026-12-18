using System.Runtime.CompilerServices;

namespace LinkEts2Nav.Tests;

internal static class Check
{
    internal static T Present<T>(T? value, [CallerArgumentExpression(nameof(value))] string? expression = null)
        where T : class => value ?? throw new InvalidOperationException($"Expected a value for {expression}.");

    internal static void Equal<T>(T expected, T actual, [CallerArgumentExpression(nameof(actual))] string? expression = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected {expected}, got {actual} for {expression}.");
    }

    internal static void Same<T>(T expected, T actual, [CallerArgumentExpression(nameof(actual))] string? expression = null)
        where T : class?
    {
        if (!ReferenceEquals(expected, actual))
            throw new InvalidOperationException($"Expected the same reference for {expression}.");
    }

    internal static void Distinct<T>(T first, T second, [CallerArgumentExpression(nameof(second))] string? expression = null)
        where T : class?
    {
        if (ReferenceEquals(first, second))
            throw new InvalidOperationException($"Expected separate storage for {expression}.");
    }

    internal static void Sequence<T>(IEnumerable<T> expected, IEnumerable<T> actual, Func<T, T, bool>? compare = null)
    {
        if (compare is null && expected.SequenceEqual(actual))
            return;
        if (compare is not null &&
            expected.Count() == actual.Count() && expected.Zip(actual, compare).All(matches => matches))
            return;
        throw new InvalidOperationException($"Sequences differ ({expected.Count()} and {actual.Count()} items).");
    }

    internal static void Reject<T>(Action operation) where T : Exception
    {
        try { operation(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    internal static void Wait(ManualResetEventSlim signal, [CallerArgumentExpression(nameof(signal))] string? name = null)
    {
        if (!signal.Wait(GamePipeSession.Timeout))
            throw new TimeoutException($"Timed out waiting for {name}.");
    }

    internal static void Wait(Task task) => task.WaitAsync(GamePipeSession.Timeout).GetAwaiter().GetResult();
}
