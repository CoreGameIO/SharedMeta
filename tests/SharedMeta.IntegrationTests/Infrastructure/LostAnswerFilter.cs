using System.Collections.Concurrent;
using Orleans;
using Orleans.Runtime;

namespace SharedMeta.IntegrationTests.Infrastructure;

/// <summary>
/// Fails chosen grain calls the way a dying silo does. <see cref="LoseAnswers"/>: the call runs and its
/// answer is lost. <see cref="RefuseCalls"/>: the call never reaches the grain's code. The caller gets
/// the same <see cref="TimeoutException"/> in both cases.
/// </summary>
public sealed class LostAnswerFilter : IIncomingGrainCallFilter
{
    private static readonly ConcurrentDictionary<(GrainId, string), int> LostAnswers = new();
    private static readonly ConcurrentDictionary<(GrainId, string), int> RefusedCalls = new();

    private static readonly ConcurrentDictionary<(GrainId, string), Func<IIncomingGrainCallContext, Task>> Hooks = new();

    public static void LoseAnswers(GrainId grainId, string methodName, int times = 1) => LostAnswers[(grainId, methodName)] = times;

    public static void RefuseCalls(GrainId grainId, string methodName, int times = int.MaxValue) => RefusedCalls[(grainId, methodName)] = times;

    public static void StopRefusingCalls(GrainId grainId, string methodName) => RefusedCalls.TryRemove((grainId, methodName), out _);

    public static void StopLosingAnswers(GrainId grainId, string methodName) => LostAnswers.TryRemove((grainId, methodName), out _);

    /// <summary>Runs <paramref name="hook"/> before every such call, until disposed.</summary>
    public static IDisposable Before(GrainId grainId, string methodName, Func<IIncomingGrainCallContext, Task> hook)
    {
        Hooks[(grainId, methodName)] = hook;
        return new HookScope((grainId, methodName));
    }

    private sealed class HookScope((GrainId, string) key) : IDisposable
    {
        public void Dispose() => Hooks.TryRemove(key, out _);
    }

    public async Task Invoke(IIncomingGrainCallContext context)
    {
        if (!Hooks.IsEmpty && Hooks.TryGetValue((context.TargetId, context.MethodName), out var hook))
            await hook(context);
        if (Take(RefusedCalls, context))
            throw new TimeoutException($"Injected: {context.MethodName} did not reach the grain");
        await context.Invoke();
        if (Take(LostAnswers, context))
            throw new TimeoutException($"Injected: the answer of {context.MethodName} was lost");
    }

    private static bool Take(ConcurrentDictionary<(GrainId, string), int> armed, IIncomingGrainCallContext context)
    {
        if (armed.IsEmpty) return false;
        var key = (context.TargetId, context.MethodName);
        while (armed.TryGetValue(key, out var left))
        {
            // Not written back blindly: disarmed meanwhile, it would stay armed forever.
            if (left <= 1 ? armed.TryRemove(new(key, left)) : left == int.MaxValue || armed.TryUpdate(key, left - 1, left)) return true;
        }
        return false;
    }
}
