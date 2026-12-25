using System;

namespace SharedMeta.Client
{
    /// <summary>
    /// What tells one build of the app from another. Methods are numbered and states laid out anew by
    /// each build, so saved calls and checkpoints are of use only to the build that made them.
    /// </summary>
    internal readonly struct ClientBuild
    {
        public ClientBuild(ulong signatureHash, string? appVersion)
        {
            SignatureHash = signatureHash;
            AppVersion = appVersion;
        }

        public ulong SignatureHash { get; }
        public string? AppVersion { get; }

        public bool Made(OfflineWalHeader header) => IsThis(header.ClientSignatureHash, header.ClientAppVersion);

        public bool Made(OfflineEntityCheckpoint checkpoint) => IsThis(checkpoint.ClientSignatureHash, checkpoint.ClientAppVersion);

        private bool IsThis(ulong signatureHash, string? appVersion)
            => signatureHash == SignatureHash && string.Equals(appVersion ?? "", AppVersion ?? "", StringComparison.Ordinal);

        public override string ToString() => $"version='{AppVersion}', hash=0x{SignatureHash:X16}";
    }
}
