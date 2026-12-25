using System;
using System.Threading.Tasks;
using Orleans;
using Orleans.Runtime;

namespace SharedMeta.Server.Core.Grains
{
    internal static class PersistentStateExtensions
    {
        /// <summary>
        /// Writes the state, or takes the change back and throws. The activation outlives a failed
        /// write: with the change left in memory it would answer from a state that is not stored, and
        /// a retry would find nothing left to write. A write that failed may still have been stored
        /// (a timeout), so the next call gets a new activation, which reads what is there.
        /// </summary>
        public static async Task WriteOrUndoAsync<T>(this IPersistentState<T> state, IGrainBase grain, Action undo)
        {
            try
            {
                await state.WriteStateAsync();
            }
            catch
            {
                undo();
                grain.DeactivateOnIdle();
                throw;
            }
        }
    }
}
