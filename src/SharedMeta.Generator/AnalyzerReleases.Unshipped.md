; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
SHMETA_OPT_GLOBAL | SharedMeta | Error | GlobalScopeModeValidator
SHMETA_DSC_MODE | SharedMeta | Error | DeepStateCheckModeValidator
SHMETA_IDEMPOTENT_MODE | SharedMeta | Error | IdempotentModeValidator
SHMETA_NOTIFICATION_OPTION | SharedMeta | Error | MethodOptionValidator
SHMETA_STATE_ORDINALS | SharedMeta | Error | StateOrdinalValidator
SHMETA_MIGRATION_CONFLICT | SharedMeta | Error | MethodOptionValidator
SHMETA_ID_RANGE | SharedMeta | Error | MethodIdRangeValidator
SHMETA_ID_OVERFLOW | SharedMeta | Error | MethodIdRangeValidator
SHMETA_SERVICE_NS | SharedMeta | Error | MethodIdRangeValidator
SHMETA_IMPL_IN_SERVER | SharedMeta | Warning | SharedMetaGenerator
SMPATCH001 | SharedMeta.Patch | Warning | StatePatchGenerator
SMPATCH002 | SharedMeta.Patch | Warning | PatchFallbackAnalyzer
SMPATCH003 | SharedMeta.Patch | Warning | StatePatchGenerator
SMHASH001 | SharedMeta.Desync | Warning | CanonicalHashGenerator
SMORDER001 | SharedMeta.Determinism | Warning | IterationOrderAnalyzer
SMORDER002 | SharedMeta.Determinism | Warning | IterationOrderAnalyzer
SMORDER003 | SharedMeta.Determinism | Warning | IterationOrderAnalyzer
SMCFG001 | SharedMeta.Config | Error | ConfigVersionRuleAnalyzer
SMCFG002 | SharedMeta.Config | Error | ConfigVersionRuleAnalyzer
