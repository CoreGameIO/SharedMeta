using System;
using SharedMeta.Core;

namespace Expedition.Shared
{

    [MetaServiceImpl(typeof(IEnergyService), typeof(ProfileState))]
    public partial class EnergyService : IEnergyService
    {
        public bool SpendEnergy(int amount)
        {
            UpdateEnergy();

            if (State.Energy < amount)
                return false;

            State.Energy -= amount;
            return true;
        }

        public int SpendEnergyUpTo(int maxAmount)
        {
            UpdateEnergy();

            int spent = Math.Min(State.Energy, maxAmount);
            if (spent > 0)
                State.Energy -= spent;
            return spent;
        }

        public int AddPurchasedEnergy()
        {
            State.Energy += Config.BuyEnergyAmount;
            return State.Energy;
        }

        public int UpdateEnergy()
        {
            if (State.LastEnergyUpdateTicks == 0)
            {
                State.LastEnergyUpdateTicks = Context.ServerTimeTicks;
                return State.Energy;
            }

            // A move made offline runs at its own time, which can be before the last update made on
            // another device. Going back would give the energy of that time twice.
            var now = Context.ServerTimeTicks;
            if (now <= State.LastEnergyUpdateTicks)
                return State.Energy;

            if (State.Energy >= Config.MaxEnergy)
            {
                State.LastEnergyUpdateTicks = now;
                return State.Energy;
            }

            var secondsElapsed = (now - State.LastEnergyUpdateTicks) / TimeSpan.TicksPerSecond;
            var regenAmount = (int)(secondsElapsed / Config.EnergyRegenSeconds);
            if (regenAmount > 0)
            {
                State.Energy = Math.Min(State.Energy + regenAmount, Config.MaxEnergy);
                State.LastEnergyUpdateTicks += regenAmount * Config.EnergyRegenSeconds * TimeSpan.TicksPerSecond;
            }

            return State.Energy;
        }
    }

}