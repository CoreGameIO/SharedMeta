using System.Linq;
using Microsoft.CodeAnalysis;

namespace SharedMeta.Generator.Generators
{
    /// <summary>
    /// <c>SHMETA_STATE_ORDINALS</c>: a state that is sent as patches has members, and none of them
    /// has a number. Patches address members by it, so subscribers would silently keep the old state.
    /// </summary>
    public static class StateOrdinalValidator
    {
        public static readonly DiagnosticDescriptor NoOrdinals = new DiagnosticDescriptor(
            id: "SHMETA_STATE_ORDINALS",
            title: "State without numbered members",
            messageFormat: "No member of '{0}', the state of '{1}', has [MemoryPackOrder(n)], [Key(n)] or [Id(n)]. Patches address members by that number, so subscribers would not get the changes; number the members that belong to the state.",
            category: "SharedMeta",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static Diagnostic? Validate(INamedTypeSymbol serviceInterface, AttributeData metaService, Compilation compilation)
        {
            if (metaService.NamedArguments.FirstOrDefault(a => a.Key == "StateType").Value.Value is not INamedTypeSymbol state) return null;
            if (!StatePatchGenerator.LacksOrdinals(state) || StatePatchGenerator.HasPatchedMembers(state, compilation)) return null;
            if (!PatchTrackingPolicy.PatchTrackingAvailable(serviceInterface) && !PatchTrackingPolicy.StateNeedsPatchCopy(state)) return null;
            var location = metaService.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? Location.None;
            return Diagnostic.Create(NoOrdinals, location, state.ToDisplayString(), serviceInterface.Name);
        }
    }
}
