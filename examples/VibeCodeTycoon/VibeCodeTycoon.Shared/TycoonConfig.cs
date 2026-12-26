using System.Text.Json;
using System.Text.Json.Serialization;
using SharedMeta.Core;

namespace VibeCodeTycoon.Shared;

/// <summary>
/// Balance and texts. Both sides read the copy embedded in this assembly, so a cold start without a
/// network has everything the game logic needs.
/// </summary>
[MetaConfig]
[MetaConfigVersion(Client = "1.x.*", Config = "1.0.0")]
public class TycoonConfig
{
    /// <summary>Also keys the offline data: a new version sends the old WAL before it starts.</summary>
    public const string AppVersion = "1.5.0";

    public Balance Balance { get; set; } = new();
    public List<ModelDef> Models { get; set; } = new();
    public List<AgentDef> Agents { get; set; } = new();
    public List<McpDef> Mcps { get; set; } = new();
    public List<TicketDef> Tickets { get; set; } = new();
    public List<BoostDef> Boosts { get; set; } = new();
    public List<EventDef> Events { get; set; } = new();
    public List<HelpDef> Helps { get; set; } = new();
    public List<ObjectiveDef> Objectives { get; set; } = new();
    /// <summary>The strategies a race can be played with.</summary>
    public List<ApproachDef> Approaches { get; set; } = new();
    public List<RivalDef> Rivals { get; set; } = new();
    /// <summary>From the easiest to the hardest.</summary>
    public List<LeagueDef> Leagues { get; set; } = new();
    public RoomBalance Rooms { get; set; } = new();
    /// <summary>In the order of <see cref="MilestoneDef.Features"/>.</summary>
    public List<MilestoneDef> Milestones { get; set; } = new();
    public List<BenchmarkPrize> BenchmarkPrizes { get; set; } = new();

    public Dictionary<string, List<Text>> SyncPhrases { get; set; } = new();
    public List<Text> IdlePhrases { get; set; } = new();
    public List<Text> WorkPhrases { get; set; } = new();
    public List<Text> HallucinationPhrases { get; set; } = new();
    public List<Text> BurnoutPhrases { get; set; } = new();
    public Dictionary<string, Text> Ui { get; set; } = new();

    // Ids run from 1 without gaps; an unknown id gives null.
    public ModelDef? Model(int id) => At(Models, id);
    public AgentDef? Agent(int id) => At(Agents, id);
    public McpDef? Mcp(int id) => At(Mcps, id);
    public TicketDef? Ticket(int id) => At(Tickets, id);
    public BoostDef? Boost(int id) => At(Boosts, id);
    public EventDef? Event(int id) => At(Events, id);
    public HelpDef? Help(int id) => At(Helps, id);
    public ObjectiveDef? Objective(int id) => At(Objectives, id);

    public ApproachDef? Approach(int id) => At(Approaches, id);
    public RivalDef? Rival(int id) => At(Rivals, id);
    public LeagueDef? League(int id) => At(Leagues, id);
    /// <summary>The goal that ends a race.</summary>
    public ObjectiveDef Release => Objectives[^1];

    private static T? At<T>(List<T> list, int id) where T : class
        => id >= 1 && id <= list.Count ? list[id - 1] : null;

    private static readonly Lazy<TycoonConfig> Embedded = new(Load);
    public static TycoonConfig Bundled => Embedded.Value;

    private static TycoonConfig Load()
    {
        using var stream = typeof(TycoonConfig).Assembly.GetManifestResourceStream("content.json")
            ?? throw new InvalidOperationException("content.json is not embedded.");
        return JsonSerializer.Deserialize<TycoonConfig>(stream, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter<TicketFocus>(JsonNamingPolicy.CamelCase) },
        })!;
    }
}

public class Text
{
    public string Ru { get; set; } = "";
    public string En { get; set; } = "";
}

public class Balance
{
    public int StartCash { get; set; }
    public int StartTokens { get; set; }
    public int DeskTokenCapBonus { get; set; }
    /// <summary>By desk, the first one at index 0.</summary>
    public int[] DeskUnlockCosts { get; set; } = [];

    public int BaseTokenCap { get; set; }
    public int BaseTokensPerMin { get; set; }
    public int MinTicketTokenCost { get; set; }

    public int MinSpeedPct { get; set; }
    public int MinDurationSec { get; set; }
    public int SkillBuffSpeedBonusPct { get; set; }
    public int SkillBuffHalCutPct { get; set; }
    public int TierGapDurPenaltyPct { get; set; }
    public int TierGapHalAddPct { get; set; }
    public int MissingMcpDurPenaltyPct { get; set; }
    public int MissingMcpHalAddPct { get; set; }
    public int StalledMcpDurPenaltyPct { get; set; }
    public int StalledMcpHalAddPct { get; set; }
    public int HalMaxPct { get; set; }

    public int HalExtraCtx { get; set; }
    public int HalFixCostPct { get; set; }
    public int HalFixMinCost { get; set; }
    public int HalFixPayPct { get; set; }
    /// <summary>For each tier of the ticket.</summary>
    public int HalYoloDebtAdd { get; set; }
    public int MinCleanPay { get; set; }

    public int MinCtxGain { get; set; }
    public int CtxMaxPct { get; set; }
    public List<PenaltyTier> CtxTiers { get; set; } = new();
    public int CompactBaseTokenCost { get; set; }
    public int CompactCtxDivisor { get; set; }

    public int TechDebtMax { get; set; }
    public List<PenaltyTier> DebtTiers { get; set; } = new();
    public int FixDebtBaseCashCost { get; set; }
    public int FixDebtReduction { get; set; }

    /// <summary>Of a desk, per minute of work.</summary>
    public int FatiguePerMin { get; set; }
    /// <summary>Below this fatigue nobody burns out.</summary>
    public int BurnoutFrom { get; set; }
    /// <summary>Chance of a burnout after a ticket, for each point of fatigue above <see cref="BurnoutFrom"/>.</summary>
    public int BurnoutPctPerPoint { get; set; }
    public int BurnoutSec { get; set; }
    public int BreakSec { get; set; }

    public int EventMinFeatures { get; set; }
    public int EventCooldownSec { get; set; }
    public int EventTriggerChancePct { get; set; }

    public int BenchmarkKarmaCost { get; set; }
    /// <summary>For a release in a race, by place, the first one at index 0.</summary>
    public int[] PlaceKarma { get; set; } = [];
}

/// <summary>What a level of context or tech debt costs, from <see cref="From"/> up to the next tier.</summary>
public class PenaltyTier
{
    public int From { get; set; }
    public int DurPenaltyPct { get; set; }
    public int HalAddPct { get; set; }
    public int PayCutPct { get; set; }
}

public class Def
{
    public int Id { get; set; }
    public string Key { get; set; } = "";
    public Text Name { get; set; } = new();
    public Text Desc { get; set; } = new();
}

public class ModelDef : Def
{
    public int UnlockCash { get; set; }
    public int SpeedPct { get; set; }
    public int TokenMultPct { get; set; }
    public int HalBase { get; set; }
    public int CtxMultPct { get; set; }
    public int DebtAdd { get; set; }
    public int MaxTier { get; set; }
}

/// <summary>
/// Who, or in a solo studio what computer, works at a desk: <see cref="ApproachDef.AgentIds"/> tells who is
/// on offer. Arrays are by level, level 1 at index 0. <see cref="UpgradeCosts"/> starts with 1 → 2.
/// </summary>
public class AgentDef : Def
{
    public int HireCash { get; set; }
    public int[] UpgradeCosts { get; set; } = [];
    public int[] SpeedPct { get; set; } = [];
    public int[] HalMod { get; set; } = [];
    public int[] CtxModPct { get; set; } = [];
    public int[] DebtMod { get; set; } = [];
    public int[] PayBonusPct { get; set; } = [];
    public int[] CtxRotCutPct { get; set; } = [];
    public int MaxLevel => UpgradeCosts.Length + 1;
}

/// <summary>Arrays are by level, not connected at index 0. <see cref="UpgradeCosts"/> starts with 0 → 1.</summary>
public class McpDef : Def
{
    public int StartLevel { get; set; }
    public int[] UpgradeCosts { get; set; } = [];
    public int[] HalCutPct { get; set; } = [];
    public int[] DebtCut { get; set; } = [];
    public int[] CtxCutPct { get; set; } = [];
    public int[] TokenCapBonus { get; set; } = [];
    public int[] TokensPerMinBonus { get; set; } = [];
    public int[] PayBonusPct { get; set; } = [];
    public int[] SpeedBonusPct { get; set; } = [];
    public int MaxLevel => UpgradeCosts.Length;
}

public class TicketDef : Def
{
    public int Tier { get; set; }
    public int UnlockFeatures { get; set; }
    public int BaseSec { get; set; }
    public int TokenCost { get; set; }
    public int BasePay { get; set; }
    public int CtxCost { get; set; }
    public int DebtAdd { get; set; }
    public int HalAdd { get; set; }
    public int[] ReqMcpIds { get; set; } = [];
    public int FeaturesValue { get; set; }
}

public class BoostDef : Def
{
    public int CostCash { get; set; }
    public int CooldownSec { get; set; }
    public int TokensGain { get; set; }
    public int RemainingReducePct { get; set; }
    public int SkillBuffAddSec { get; set; }
    public int IdleCtxReduce { get; set; }
    public int FatigueReduce { get; set; }
    public bool ClearStalledMcps { get; set; }
    public int DebtReduce { get; set; }
    public bool FinishFastestDesk { get; set; }
}

public class EventDef : Def
{
    public int Weight { get; set; }
    public EventChoice ChoiceA { get; set; } = new();
    /// <summary>Always free, so an event can never block the player.</summary>
    public EventChoice ChoiceB { get; set; } = new();
}

public class EventChoice
{
    public Text Label { get; set; } = new();
    public int CostCash { get; set; }
    public int CostTokens { get; set; }
    public int CashDelta { get; set; }
    public int TokensDelta { get; set; }
    public int DebtDelta { get; set; }
    public int AllDesksCtxDelta { get; set; }
    public int StallMcpId { get; set; }
    public int StallRandomConnectedMcpCount { get; set; }
    public int StallSec { get; set; }
}

public class HelpDef : Def
{
    public int DailyLimit { get; set; }
    public int HelperKarma { get; set; }
    public int HelperTokens { get; set; }
    public int RemainingReducePct { get; set; }
    public int HalCutPct { get; set; }
    public bool ClearsHallucination { get; set; }
    public bool ZeroesDoneHal { get; set; }
    public int SkillBuffAddSec { get; set; }
    public int AllDesksCtxReduce { get; set; }
    public int TargetTokensGain { get; set; }
    public bool ClearStalledMcps { get; set; }
    public int DebtReduce { get; set; }
    public int BonusTokensIfNoStall { get; set; }
}

public class ObjectiveDef : Def
{
    public int FeaturesReq { get; set; }
    public int CashReq { get; set; }
    public int UnlockedDesksReq { get; set; }
    public int MinUnlockedModelId { get; set; }
    public int ReqMcpId { get; set; }
    public int ReqMcpLevel { get; set; }
    public int ReqMcpId2 { get; set; }
    public int ReqMcpLevel2 { get; set; }
    public int[] ReqAnyAgentIds { get; set; } = [];
    public int TotalCompactsReq { get; set; }
    public int TotalDebtFixesReq { get; set; }
    public int MaxTechDebt { get; set; }
    public int RewardCash { get; set; }
    public int RewardTokens { get; set; }
    public bool IsEndGoal { get; set; }

    /// <summary>What replaces this goal for a strategy that could not reach it.</summary>
    public List<ObjectiveDef> Variants { get; set; } = new();
    /// <summary>In a variant: whose it is.</summary>
    public int ApproachId { get; set; }
}

/// <summary>
/// A strategy chosen for a whole race: changes to the common rules, in points or in percent of the usual
/// value. The rivals have one too, under the same terms.
/// </summary>
public class ApproachDef : Def
{
    /// <summary>The rules without changes: races started before there were strategies.</summary>
    public static readonly ApproachDef Neutral = new();

    public Text Strength { get; set; } = new();
    public Text Weakness { get; set; } = new();

    public int MaxDesks { get; set; } = 4;
    /// <summary>Null = as in <see cref="Balance"/>.</summary>
    public int? StartCash { get; set; }
    public int? StartTokens { get; set; }
    public int StartModelId { get; set; } = 1;
    /// <summary>One for each desk that is open from the start.</summary>
    public int[] StartAgentIds { get; set; } = [1];
    /// <summary>Who can be hired.</summary>
    public int[] AgentIds { get; set; } = [1, 2, 3, 4];
    /// <summary>Who comes with a new desk, 0 = nobody.</summary>
    public int DeskAgentId { get; set; }

    /// <summary>
    /// More than 0: one person serves all desks and needs this long from one to another. See
    /// <see cref="HeroState"/>.
    /// </summary>
    public int WalkSec { get; set; }
    public bool IsSolo => WalkSec > 0;
    /// <summary>
    /// Flow: a ticket goes this much faster while the hero stays at its computer. Leaving or taking a break
    /// before it is done takes this from the rest of the ticket for good.
    /// </summary>
    public int FlowSpeedPct { get; set; }
    /// <summary>And its risk is this much lower, unless the flow breaks.</summary>
    public int FlowRiskCut { get; set; }

    public int DeskCostPct { get; set; } = 100;
    /// <summary>Hiring and training.</summary>
    public int HireCostPct { get; set; } = 100;
    public int ModelCostPct { get; set; } = 100;

    public int TokensPerMinAdd { get; set; }
    public int TokenCapAdd { get; set; }
    public int TokenUsePct { get; set; } = 100;
    public int SpeedPct { get; set; } = 100;
    /// <summary>Meetings: every agent after the first makes all tickets longer.</summary>
    public int SlowPerExtraDeskPct { get; set; }
    public int RiskAdd { get; set; }
    public int DebtAdd { get; set; }
    public int PayPct { get; set; } = 100;
    public int FatiguePct { get; set; } = 100;
}

/// <summary>A studio the player races against. It plays by the player's own rules, see <see cref="RaceTrack"/>.</summary>
public class RivalDef : Def
{
    public Text Strength { get; set; } = new();
    public Text Weakness { get; set; } = new();
    public string Color { get; set; } = "";
    public int ApproachId { get; set; }
    public RivalStrategy Strategy { get; set; } = new();
    public Text WinLine { get; set; } = new();
    public Text LoseLine { get; set; } = new();
}

public class RivalStrategy
{
    /// <summary>
    /// What to buy, in this order: <c>model:id</c>, <c>mcp:id:level</c>, <c>desk:number</c>,
    /// <c>hire:desk:agent</c>, <c>agentUp:desk:level</c>. Desks are numbered from 1.
    /// </summary>
    public string[] Plan { get; set; } = [];
    /// <summary>No ticket with a higher hallucination risk, unless there is no other.</summary>
    public int MaxRiskPct { get; set; }
    public TicketFocus TicketFocus { get; set; }
    public bool ShipHallucinations { get; set; }
    public int CompactAtPct { get; set; }
    public int FixDebtAt { get; set; }
    /// <summary>Sends a desk for a break at this fatigue.</summary>
    public int RestAtPct { get; set; }
    public bool PayForEvents { get; set; }
    /// <summary>Ids of the boosts this studio uses.</summary>
    public int[] Boosts { get; set; } = [];
}

public enum TicketFocus { Features, Cash, Safe }

/// <summary>Of races between people, see <see cref="RoomService"/>.</summary>
public class RoomBalance
{
    /// <summary>How long quick match waits for more people once there are two.</summary>
    public int QuickWaitSec { get; set; }
    public int StartCountdownSec { get; set; }
    /// <summary>From the last "yes" to the pause, and from the last "go on" to its end.</summary>
    public int PauseLeadSec { get; set; }
    public int PauseAnswerSec { get; set; }
    public int PauseMaxSec { get; set; }
    /// <summary>In one race, 0 = no limit. Those that were refused count too.</summary>
    public int PausesPerPlayer { get; set; }
    /// <summary>Of the other people in the room.</summary>
    public string[] PlayerColors { get; set; } = [];
}

public class LeagueDef
{
    public int Id { get; set; }
    public Text Name { get; set; } = new();
    public int[] RivalIds { get; set; } = [];
    /// <summary>How often a rival looks at its desks. The shorter, the harder.</summary>
    public int ReactionSec { get; set; }
    /// <summary>This place or better moves the player a league up.</summary>
    public int PromotePlace { get; set; }
    /// <summary>This place or worse moves the player a league down.</summary>
    public int DemotePlace { get; set; }
}

/// <summary>A goal of the market: the first team there gets more than the others.</summary>
public class MilestoneDef
{
    public int Features { get; set; }
    public Text Name { get; set; } = new();
    public int FirstCash { get; set; }
    public int LaterCash { get; set; }
}

public class BenchmarkPrize
{
    /// <summary>Key of the rarity name in <see cref="TycoonConfig.Ui"/>.</summary>
    public string Rarity { get; set; } = "";
    public int ChancePct { get; set; }
    /// <summary>0 = no model. A model the player already has is replaced by <see cref="DuplicateCash"/>.</summary>
    public int ModelId { get; set; }
    public int DuplicateCash { get; set; }
    public int Cash { get; set; }
    public int Tokens { get; set; }
    public int DebtReduce { get; set; }
    public int SkillBuffSec { get; set; }
}
