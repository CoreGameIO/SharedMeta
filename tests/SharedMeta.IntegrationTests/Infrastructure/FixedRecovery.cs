using SharedMeta.Client;

namespace SharedMeta.IntegrationTests.Infrastructure;

/// <summary>Answers a lost session with the same action every time.</summary>
internal sealed class FixedRecovery(SessionRecoveryAction action) : IMetaSessionRecoveryHandler
{
    /// <summary>Awaited before the answer, like a dialog of the game.</summary>
    public Func<Task>? BeforeAnswer;

    public async Task<SessionRecoveryAction> OnSessionLostAsync(SessionLostInfo info)
    {
        if (BeforeAnswer is { } before) await before();
        return action;
    }
}
