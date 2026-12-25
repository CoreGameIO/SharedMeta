using System.Threading.Tasks;
using SharedMeta.Core;
using SharedMeta.Server.Core.Config;
using SharedMeta.Server.Core.Config.Admin;

namespace SharedMeta.Orleans.Config.Admin
{
    internal static class ConfigAuditExtensions
    {
        /// <summary>
        /// Records who published the bytes. A publish that wrote nothing keeps the row it has: the row
        /// says who published these bytes first. It is missing when that publish failed before it.
        /// </summary>
        public static async Task RecordOutcomeAsync(
            this IConfigMetadataGrain audit, ConfigPublishOutcome outcome, MetaConfigVersion version,
            int sizeBytes, string origin, string publishedBy, string? notes)
        {
            var key = version.ToString();
            if (outcome == ConfigPublishOutcome.Unchanged && await audit.GetAsync(key) != null) return;
            await audit.RecordPublishAsync(key, sizeBytes, origin, publishedBy, notes);
        }
    }
}
