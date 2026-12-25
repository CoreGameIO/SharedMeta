using Microsoft.Extensions.Logging;
using SharedMeta.Core;
using SharedMeta.Core.Transport;

namespace SharedMeta.Server.Core.Transport
{
    /// <summary>
    /// Answers the config requests of a client, the same way on every transport. They involve no entity
    /// and no session, so there is no grain to ask.
    /// </summary>
    public static class ConfigRequests
    {
        /// <param name="resolver">Null when the server has none: the answer then has no URL.</param>
        public static ConfigDownloadUrlResponse Answer(this IConfigDownloadUrlResolver? resolver, ConfigDownloadUrlRequest request, ILogger? logger = null)
        {
            try
            {
                var version = new MetaConfigVersion(request.ConfigMajorVersion, request.ConfigMinorVersion, request.ConfigPatchVersion);
                return new ConfigDownloadUrlResponse { Success = true, DownloadUrl = resolver?.GetDownloadUrl(request.ConfigTypeName, version) };
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "The download URL of config {Config} could not be resolved", request.ConfigTypeName);
                return new ConfigDownloadUrlResponse { Success = false, Error = ex.Message };
            }
        }

        /// <param name="source">Null when the server has none: the answer is then that nothing was found.</param>
        public static ResolveStatelessConfigVersionResponse Answer(this IConfigVersionResolutionSource? source, ResolveStatelessConfigVersionRequest request, ILogger? logger = null)
        {
            try
            {
                if (source?.ResolveVersion(request.ConfigTypeName, request.ClientAppVersion) is not { } version)
                    return new ResolveStatelessConfigVersionResponse { Success = true, Found = false };
                return new ResolveStatelessConfigVersionResponse
                {
                    Success = true,
                    Found = true,
                    Major = version.Major,
                    Minor = version.Minor,
                    Patch = version.Patch,
                };
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "The version of config {Config} for client {ClientVersion} could not be resolved", request.ConfigTypeName, request.ClientAppVersion);
                return new ResolveStatelessConfigVersionResponse { Success = false, Error = ex.Message };
            }
        }
    }
}
