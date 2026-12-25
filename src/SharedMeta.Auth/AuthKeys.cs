using System;
using System.Collections.Generic;

namespace SharedMeta.Auth
{
    /// <summary>
    /// The key space of <see cref="IAuthGrain"/>: a bare device id, or "platform:platformUserId".
    /// </summary>
    internal static class AuthKeys
    {
        // Reserved even while their validators are not registered: a server that drops a platform still
        // holds its players' keys.
        private static readonly string[] BuiltInPlatforms = { "google", "apple", "steam" };

        public static string ForPlatform(string platform, string platformUserId)
            => $"{platform.ToLowerInvariant()}:{platformUserId}";

        /// <summary>
        /// The platform whose key this is, or null for a device id. A device id may contain a colon of
        /// its own, so only the names of known platforms count.
        /// </summary>
        public static string? PlatformOf(string authKey, IEnumerable<IExternalAuthValidator> validators)
        {
            foreach (var platform in BuiltInPlatforms)
                if (HasPrefix(authKey, platform)) return platform;
            foreach (var validator in validators)
                if (HasPrefix(authKey, validator.Platform)) return validator.Platform.ToLowerInvariant();
            return null;
        }

        private static bool HasPrefix(string authKey, string platform)
            => authKey.Length > platform.Length
               && authKey[platform.Length] == ':'
               && authKey.StartsWith(platform, StringComparison.OrdinalIgnoreCase);
    }
}
