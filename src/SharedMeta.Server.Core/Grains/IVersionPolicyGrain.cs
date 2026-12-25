using System.Threading.Tasks;
using Orleans;

namespace SharedMeta.Server.Core.Grains
{
    /// <summary>
    /// Cluster-wide version policy grain. Single activation (key "global") shared across all silos.
    /// Used to enforce a minimum client version across the cluster without restarting servers.
    ///
    /// Typical admin workflow:
    ///   1. Deploy new server version.
    ///   2. Give players a migration window to update their clients.
    ///   3. Call SetMinClientVersionAsync to block old clients cluster-wide.
    /// </summary>
    public interface IVersionPolicyGrain : IGrainWithStringKey
    {
        /// <summary>
        /// Returns the admin-set minimum client version, or null if no override is active.
        /// Null means "use the local MetaTransportOptions.MinClientVersion".
        /// </summary>
        Task<string?> GetMinClientVersionAsync();

        /// <summary>
        /// Sets the minimum client version enforced cluster-wide.
        /// Pass null or an empty text to clear the override and fall back to static server config. Anything but
        /// "Major.Minor" or "Major.Minor.Patch" is refused with <see cref="System.ArgumentException"/>.
        /// </summary>
        Task SetMinClientVersionAsync(string? version);

        /// <summary>
        /// Returns the admin-set maximum client version, or null if no override is active.
        /// Null means "use the local MetaTransportOptions.MaxClientVersion".
        /// Pattern: "Major.Minor.*" allows any patch of that minor (e.g. "2.3.*"), "Major.*" any
        /// version of that major.
        /// </summary>
        Task<string?> GetMaxClientVersionAsync();

        /// <summary>
        /// Sets the maximum client version enforced cluster-wide.
        /// Pass null or an empty text to clear the override and fall back to static server config. A text that is not
        /// a version or a pattern is refused with <see cref="System.ArgumentException"/>.
        /// </summary>
        Task SetMaxClientVersionAsync(string? version);
    }
}
