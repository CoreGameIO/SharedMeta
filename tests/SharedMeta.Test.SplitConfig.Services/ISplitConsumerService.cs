using SharedMeta.Core;
using SharedMeta.Test.SplitConfig.Models;

namespace SharedMeta.Test.SplitConfig.Services
{
    /// <summary>
    /// Uses a config that lives in a referenced assembly (<see cref="SplitConsumerConfig"/>).
    /// </summary>
    [MetaService(StateType = typeof(SplitConsumerState))]
    [ServiceConfig(typeof(SplitConsumerConfig), "Config")]
    public interface ISplitConsumerService : IMetaService
    {
        [MetaMethod(Alias = "Bump", Mode = ExecutionMode.Server)]
        int Bump();
    }
}
