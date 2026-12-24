using System;
using System.Threading.Tasks;

namespace SharedMeta.Client.Network
{
    public partial class SignalRConnection
    {
        /// <param name="serverUrl">SignalR hub URL.</param>
        /// <param name="accessToken">Optional JWT access token for authentication.</param>
        /// <param name="clientVersion">Optional client version in "major.minor.patch" format for server-side compatibility checking.</param>
        public SignalRConnection(string serverUrl, string? accessToken = null, string? clientVersion = null)
            : this(serverUrl, Always(accessToken), clientVersion, configureBuilder: null)
        {
        }

        /// <summary>
        /// Construct with a token <paramref name="accessTokenProvider"/> instead of a fixed string. SignalR
        /// invokes it on every (re)connect, so a token refreshed between connects is picked up automatically
        /// — pair with <see cref="SharedMeta.Client.MetaTokenManager.GetTokenAsync()"/>.
        /// </summary>
        public SignalRConnection(string serverUrl, Func<Task<string?>> accessTokenProvider, string? clientVersion = null)
            : this(serverUrl, accessTokenProvider ?? throw new ArgumentNullException(nameof(accessTokenProvider)), clientVersion, configureBuilder: null)
        {
        }
    }
}
