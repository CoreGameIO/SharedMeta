using System;
using SharedMeta.Core;

namespace SharedMeta.Orleans.Config.Admin
{
    internal static class ConfigReadability
    {
        /// <summary>
        /// Why the bytes cannot be read as the config, or null when they can. A published version is what
        /// entities resolve to, so bytes that are not the config would break every one of them.
        /// </summary>
        public static string? FindProblem<TConfig>(this IMetaSerializer serializer, byte[] bytes) where TConfig : class
        {
            if (bytes.Length == 0) return "the file is empty";
            try
            {
                return serializer.Unpack<TConfig>(bytes) == null ? "they hold no config" : null;
            }
            catch (Exception ex)
            {
                // Only the text: serializer exceptions are not known to every caller of a grain.
                return ex.Message;
            }
        }
    }
}
