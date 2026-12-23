namespace SharedMeta.Server.Core.Grains
{
    /// <summary>
    /// Whether entities took sequence numbers inside a call that its answer does not carry. The higher
    /// value covers the lower one.
    /// </summary>
    public enum MissingSequences : byte
    {
        None = 0,

        /// <summary>An entity answered with a failure of its own, such as a failed state write, after it had applied the call.</summary>
        EntityFailed = 1,

        /// <summary>An entity gave no answer: its silo was lost, or the call timed out.</summary>
        AnswerLost = 2,
    }
}
