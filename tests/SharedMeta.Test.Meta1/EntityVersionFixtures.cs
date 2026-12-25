using System.Collections.Generic;
using System.Threading.Tasks;
using MemoryPack;
using SharedMeta.Core;

namespace SharedMeta.Test.Meta1
{
    /// <summary>Echoes the client's branch. Schema 2 of both states below needs its 2.0 and is Breaking.</summary>
    [MetaConfigVersion(Client = "1.x.*", Config = "1.x.*")]
    [MetaConfigVersion(Client = "2.x.*", Config = "2.x.*")]
    public class SeasonConfig
    {
        public int Major { get; set; }
        public int Minor { get; set; }
    }

    // ── The land of a player, open to friends and rivals ────────────────────────

    /// <summary>Private to one player, but its id is not the player's: the service names the owner.</summary>
    [SharedState]
    [MetaStateVersion(1, "1.0", typeof(SeasonConfig))]
    [MetaStateVersion(2, "2.0", typeof(SeasonConfig), Breaking = true)]
    [MemoryPackable]
    public partial class HomesteadState : ISharedState
    {
        [MemoryPackOrder(0)] public int Schema { get; set; }
        [MemoryPackOrder(1)] public string OwnerId { get; set; } = "";
        [MemoryPackOrder(2)] public int Harvest { get; set; }
    }

    [MetaService(StateType = typeof(HomesteadState))]
    [ServiceConfig(typeof(SeasonConfig), "Season")]
    public interface IHomesteadService : IMetaService
    {
        [MetaMethod(Mode = ExecutionMode.Server)]
        Task Claim(string ownerId);

        /// <summary>A visitor helps with the harvest. Returns the config branch the call ran under.</summary>
        [MetaMethod(Mode = ExecutionMode.Server)]
        Task<string> HelpHarvest();

        [MetaMethod(Mode = ExecutionMode.Query)]
        int GetSchema();

        /// <summary>The player founds a clan without opening it. Returns the branch it was founded under.</summary>
        [MetaMethod(Mode = ExecutionMode.Server)]
        Task<string> FoundClan(string clan);
    }

    [MetaServiceImpl(typeof(IHomesteadService), typeof(HomesteadState), typeof(IClanService))]
    public partial class HomesteadService : IHomesteadService
    {
        public string? GetOwnerPlayerId() => State.OwnerId;

        public Task Claim(string ownerId)
        {
            State.OwnerId = ownerId;
            return Task.CompletedTask;
        }

        public Task<string> HelpHarvest()
        {
            State.Harvest++;
            return Task.FromResult(Season.Major + "." + Season.Minor);
        }

        public async Task<string> FoundClan(string clan) => await GetIClanService(clan).PostAsync();

        public int GetSchema() => State.Schema;

        [MetaInit]
        public Task<int> Init(int version, int target)
        {
            State.Schema = target;
            return Task.FromResult(target);
        }
    }

    // ── A player's shop, whose new schema older builds can read ─────────────────

    [SharedState]
    [MetaStateVersion(1, "1.0", typeof(SeasonConfig))]
    [MetaStateVersion(2, "2.0", typeof(SeasonConfig))]
    [MemoryPackable]
    public partial class MarketStallState : ISharedState
    {
        [MemoryPackOrder(0)] public int Schema { get; set; }
        [MemoryPackOrder(1)] public string OwnerId { get; set; } = "";
    }

    [MetaService(StateType = typeof(MarketStallState))]
    [ServiceConfig(typeof(SeasonConfig), "Season")]
    public interface IMarketStallService : IMetaService
    {
        [MetaMethod(Mode = ExecutionMode.Server)]
        Task Claim(string ownerId);

        /// <summary>Came with schema 2. Returns the config branch the call ran under.</summary>
        [MetaMethod(Mode = ExecutionMode.Server), MinStateVersion(2)]
        Task<string> Audit();
    }

    [MetaServiceImpl(typeof(IMarketStallService), typeof(MarketStallState))]
    public partial class MarketStallService : IMarketStallService
    {
        public string? GetOwnerPlayerId() => State.OwnerId;

        public Task Claim(string ownerId)
        {
            State.OwnerId = ownerId;
            return Task.CompletedTask;
        }

        public Task<string> Audit() => Task.FromResult(Season.Major + "." + Season.Minor);

        [MetaInit]
        public Task<int> Init(int version, int target)
        {
            State.Schema = target;
            return Task.FromResult(target);
        }
    }

    // ── A clan ──────────────────────────────────────────────────────────────────

    [SharedState]
    [EntityScope(EntityScope.Shared)]
    [MetaStateVersion(1, "1.0", typeof(SeasonConfig))]
    [MetaStateVersion(2, "2.0", typeof(SeasonConfig), Breaking = true)]
    [MemoryPackable]
    public partial class ClanState : ISharedState
    {
        [MemoryPackOrder(0)] public int Schema { get; set; }
        [MemoryPackOrder(1)] public int Posts { get; set; }
        /// <summary>The version [MetaInit] saw in the context, per step.</summary>
        [MemoryPackOrder(2)] public List<string> InitRanFor { get; set; } = new();
        [MemoryPackOrder(3)] public int Wars { get; set; }
        /// <summary>A profile that [MetaInit] asks for the branch it runs under.</summary>
        [MemoryPackOrder(4)] public string Ally { get; set; } = "";
        [MemoryPackOrder(5)] public string AllyBranch { get; set; } = "";
    }

    [MetaService(StateType = typeof(ClanState))]
    [ServiceConfig(typeof(SeasonConfig), "Season")]
    public interface IClanService : IMetaService
    {
        /// <summary>Returns the config branch the call ran under.</summary>
        [MetaMethod(Mode = ExecutionMode.Server)]
        Task<string> Post();

        /// <summary>Came with schema 2.</summary>
        [MetaMethod(Mode = ExecutionMode.Server), MinStateVersion(2)]
        Task<string> StartWar();

        /// <summary>Came with schema 2. Fails when there is no war.</summary>
        [MetaMethod(Mode = ExecutionMode.Server), MinStateVersion(2)]
        Task EndWar();

        [MetaMethod(Mode = ExecutionMode.Server)]
        Task SetAlly(string profile);

        [MetaMethod(Mode = ExecutionMode.Query)]
        int GetSchema();

        /// <summary>Came with schema 2, for administrators.</summary>
        [MetaMethod(Mode = ExecutionMode.Query), MinStateVersion(2), RequirePermission("Admin")]
        int GetWars();

        /// <summary>The branch the client holds.</summary>
        [MetaMethod(Mode = ExecutionMode.LocalQuery)]
        string LocalBranch();
    }

    [MetaServiceImpl(typeof(IClanService), typeof(ClanState), typeof(IServiceConfigMigrationService))]
    public partial class ClanService : IClanService
    {
        public Task<string> Post()
        {
            State.Posts++;
            return Task.FromResult(Season.Major + "." + Season.Minor);
        }

        public Task<string> StartWar()
        {
            State.Wars++;
            return Task.FromResult(Season.Major + "." + Season.Minor + " schema " + State.Schema);
        }

        public Task EndWar()
        {
            if (State.Wars == 0) throw new System.InvalidOperationException("There is no war");
            State.Wars--;
            return Task.CompletedTask;
        }

        public int GetSchema() => State.Schema;

        public Task SetAlly(string profile)
        {
            State.Ally = profile;
            return Task.CompletedTask;
        }

        public int GetWars() => State.Wars;

        public string LocalBranch() => Season.Major + "." + Season.Minor;

        [MetaInit]
        public async Task<int> Init(int version, int target)
        {
            State.Schema = target;
            State.InitRanFor.Add(Context.CallerClientVersion ?? "");
            if (State.Ally.Length > 0) State.AllyBranch = await GetIServiceConfigMigrationService(State.Ally).GetConfigBranchAsync();
            return target;
        }
    }
}
