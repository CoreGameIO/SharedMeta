namespace SharedMeta.Server.Core.Grains;

/// <summary>
/// Sends a call whose target recognises a repeat again when the grain hop itself failed: a lost silo
/// or a timeout does not tell whether the call ran, and for such a call it does not matter.
/// </summary>
internal static class IdempotentGrainCall
{
    private const int MinAttempts = 2;

    // The last one repeats.
    private static readonly TimeSpan[] Pauses = { TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) };

    /// <summary>The hop failed without an answer from the target's code.</summary>
    public static bool IsTransient(Exception ex)
        => ex is TimeoutException
        || ex is global::Orleans.Runtime.SiloUnavailableException
        || ex is global::Orleans.Runtime.OrleansMessageRejectionException
        || ex is global::Orleans.Runtime.GatewayTooBusyException
        || ex is global::Orleans.Runtime.LimitExceededException
        || ex is global::Orleans.Runtime.OrleansLifecycleCanceledException;

    /// <summary>
    /// The call has no answer and may or may not have run. Besides a lost hop this is a failed state
    /// write, which Orleans reports as its own exception; what game code throws comes back as an
    /// answer.
    /// </summary>
    public static bool IsUnanswered(Exception ex)
        => ex is TimeoutException or OperationCanceledException or global::Orleans.Runtime.OrleansException;

    /// <summary>
    /// What a failed hop means for the sequence numbers the target took. Orleans reports a failed state
    /// write as a storage conflict or as a plain <see cref="global::Orleans.Runtime.OrleansException"/>;
    /// the target is there then, as it is when its own code failed.
    /// </summary>
    public static MissingSequences MissingAfter(Exception ex)
        => IsUnanswered(ex) && ex is not global::Orleans.Storage.InconsistentStateException
           && ex.GetType() != typeof(global::Orleans.Runtime.OrleansException)
            ? MissingSequences.AnswerLost
            : MissingSequences.EntityFailed;

    /// <summary>
    /// Runs <paramref name="call"/>, repeating it for <paramref name="window"/> while it gets no answer,
    /// and at least twice: a single timeout can be longer than that. A window of zero means no repeats.
    /// The last failure is thrown.
    /// </summary>
    public static async Task<T> RunAsync<T>(Func<ValueTask<T>> call, TimeSpan window, Action<Exception> onRetry)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int attempt = 0; ; attempt++)
        {
            // Spread: a lost silo fails the calls of many grains at the same moment.
            var pause = Pauses[Math.Min(attempt, Pauses.Length - 1)] * (0.5 + Random.Shared.NextDouble());
            try
            {
                return await call();
            }
            catch (Exception ex) when (IsUnanswered(ex) && window > TimeSpan.Zero
                && (attempt + 1 < MinAttempts || System.Diagnostics.Stopwatch.GetElapsedTime(started) + pause < window))
            {
                onRetry(ex);
            }
            // No ConfigureAwait(false): the caller is a grain and must resume on its scheduler.
            await Task.Delay(pause);
        }
    }
}
