using SharedMeta.Core;

namespace SharedMeta.Test.Meta1
{
    [MetaServiceImpl(typeof(IAltConfigService), typeof(CounterState))]
    public partial class AltConfigService : IAltConfigService
    {
        public void WriteAltMaxToSum()
        {
            // Config is looked up by type in Context.Configs, which holds every [ServiceConfig] of
            // CounterState — so a sibling call sees CounterAltConfig whatever the outer service
            // binds (CounterConfig). The test asserts state.Sum == CounterAltConfig.MaxValue
            // (7777, distinct from CounterConfig.MaxValue=1000).
            Context.State.Sum = Config.MaxValue;
        }
    }
}
