using SharedMeta.Core.Transport;

namespace SharedMeta.Server.Core.Grains;

/// <summary>
/// The subscribers of one entity whose code differs from the server's in some methods. They take the
/// result of such a method as a patch, because running it themselves would give another one.
/// </summary>
/// <remarks>
/// A client that is too old for a method names the method; one whose config lies across a structural
/// boundary needs whole services. The counts over all subscribers answer, before a call runs, whether
/// a patch has to be produced at all.
/// </remarks>
internal sealed class ForcePatchSubscribers
{
    private readonly record struct Needs(ushort[] Methods, string[] Services);

    private readonly Dictionary<string, Needs> _byPlayer = new();
    private readonly Dictionary<string, int> _serviceCounts = new();
    // By method id, for a single read on every call. Null until somebody needs it.
    private int[]? _methodCounts;
    private readonly int _methodIdCapacity;

    public ForcePatchSubscribers(int methodIdCapacity) => _methodIdCapacity = methodIdCapacity;

    /// <summary>
    /// The methods a client's signature asks patches for. By server id, and so also those the client
    /// may not call but hears of by broadcast.
    /// </summary>
    public static ushort[] MethodsOf(ClientSignatureAnnotated? signature)
    {
        if (signature == null) return Array.Empty<ushort>();
        var methods = new List<ushort>();
        for (int serverId = 0; serverId < signature.ServerToClient.Length; serverId++)
        {
            var clientId = signature.ServerToClient[serverId];
            if (clientId != ClientSignatureAnnotated.UnknownClientMethodId && clientId < signature.Statuses.Length
                && signature.Statuses[clientId] == MethodStatus.ForceServerPatch)
                methods.Add((ushort)serverId);
        }
        return methods.ToArray();
    }

    /// <summary>Replaces what was known of the player.</summary>
    public void Set(string playerId, ushort[] methods, string[] services)
    {
        Remove(playerId);
        if (methods.Length == 0 && services.Length == 0) return;
        var needs = new Needs(methods, services);
        _byPlayer[playerId] = needs;
        Count(needs, 1);
    }

    public void Remove(string playerId)
    {
        if (_byPlayer.Remove(playerId, out var needs)) Count(needs, -1);
    }

    private void Count(Needs needs, int change)
    {
        if (needs.Methods.Length > 0) _methodCounts ??= new int[_methodIdCapacity];
        foreach (var methodId in needs.Methods) _methodCounts![methodId] += change;
        foreach (var service in needs.Services)
        {
            var count = _serviceCounts.GetValueOrDefault(service) + change;
            if (count > 0) _serviceCounts[service] = count;
            else _serviceCounts.Remove(service);
        }
    }

    public bool AnyoneNeedsMethod(ushort methodId)
        => _methodCounts != null && methodId < _methodCounts.Length && _methodCounts[methodId] > 0;

    public bool AnyoneNeedsService(string serviceName) => _serviceCounts.ContainsKey(serviceName);

    /// <param name="patchedTriggers">Triggers of the call that carry a patch of their own.</param>
    public bool NeedsPatch(string playerId, string serviceName, ushort methodId, IReadOnlyList<ushort>? patchedTriggers)
    {
        if (!_byPlayer.TryGetValue(playerId, out var needs)) return false;
        if (Array.IndexOf(needs.Services, serviceName) >= 0 || Array.IndexOf(needs.Methods, methodId) >= 0) return true;
        for (int i = 0; patchedTriggers != null && i < patchedTriggers.Count; i++)
            if (Array.IndexOf(needs.Methods, patchedTriggers[i]) >= 0) return true;
        return false;
    }
}
