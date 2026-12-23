using SharedMeta.Core.Diagnostics;

namespace SharedMeta.IntegrationTests.Infrastructure;

/// <summary>Collects every divergence the client noticed.</summary>
internal sealed class RecordingDesyncDiagnostics : IDesyncDiagnostics
{
    private readonly List<string> _issues;
    public RecordingDesyncDiagnostics(List<string> issues) => _issues = issues;
    public void OnResultMismatch<T>(string serviceName, string methodName, T serverResult, T localResult)
        => _issues.Add($"ResultMismatch:{serviceName}.{methodName}");
    public void OnCrossEntityResult(string entityId, ushort methodId, byte[]? resultBytes) { }
    public void OnCrossEntityResultMismatch(string serviceName, string methodName, string targetEntityId,
        ushort serverMethodId, byte[] serverResultBytes, byte[] localResultBytes)
        => _issues.Add($"CrossMismatch:{targetEntityId}.{serviceName}.{methodName}");
    public void OnRandomDesync(string serviceName, string methodName, long serverDelta, long localDelta)
        => _issues.Add($"RandomDesync:{serviceName}.{methodName}");
    public void OnPatchDesync(string serviceName, string methodName, uint serverCrc, uint localCrc)
        => _issues.Add($"PatchDesync:{serviceName}.{methodName}");
    public Task<StateComparisonResult> CompareFullStateAsync(string entityId)
        => Task.FromResult(new StateComparisonResult { IsMatch = true });
}
