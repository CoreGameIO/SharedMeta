; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
SHMETA_OPT_GLOBAL | SharedMeta | Error | GlobalScopeModeValidator
SHMETA_DSC_MODE | SharedMeta | Error | DeepStateCheckModeValidator
SHMETA_IDEMPOTENT_MODE | SharedMeta | Error | IdempotentModeValidator
SHMETA_OFFLINE_REPLAY_SCOPE | SharedMeta | Error | OfflineReplayScopeValidator
SHMETA_ID_RANGE | SharedMeta | Error | MethodIdRangeValidator
SHMETA_ID_OVERFLOW | SharedMeta | Error | MethodIdRangeValidator
SHMETA_SERVICE_NS | SharedMeta | Error | MethodIdRangeValidator
SMPATCH001 | SharedMeta.Patch | Warning | StatePatchGenerator
SMPATCH002 | SharedMeta.Patch | Warning | PatchFallbackAnalyzer
SMPATCH003 | SharedMeta.Patch | Warning | StatePatchGenerator
SMHASH001 | SharedMeta.Desync | Warning | CanonicalHashGenerator
SMORDER001 | SharedMeta.Determinism | Warning | IterationOrderAnalyzer
SMORDER002 | SharedMeta.Determinism | Warning | IterationOrderAnalyzer
SMORDER003 | SharedMeta.Determinism | Warning | IterationOrderAnalyzer
SMCFG001 | SharedMeta.Config | Error | ConfigVersionRuleAnalyzer
SMCFG002 | SharedMeta.Config | Error | ConfigVersionRuleAnalyzer
