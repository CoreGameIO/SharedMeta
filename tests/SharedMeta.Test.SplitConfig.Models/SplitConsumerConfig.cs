using MemoryPack;
using SharedMeta.Core;

namespace SharedMeta.Test.SplitConfig.Models
{
    /// <summary>
    /// Config declared in a separate assembly from the service that uses it — the typical
    /// Models / Services project split. The consuming service references it with
    /// <c>[ServiceConfig(typeof(SplitConsumerConfig), ...)]</c>.
    /// </summary>
    [MetaConfig]
    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class SplitConsumerConfig
    {
        [MemoryPackOrder(0)] public int Threshold { get; set; } = 42;
    }
}
