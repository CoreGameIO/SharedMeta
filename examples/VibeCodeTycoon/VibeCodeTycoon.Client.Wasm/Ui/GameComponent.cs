using Microsoft.AspNetCore.Components;
using VibeCodeTycoon.Client.Game;
using VibeCodeTycoon.Shared;

namespace VibeCodeTycoon.Client.Ui;

/// <summary>A part of the page that shows the studio. Drawn again whenever its parent is.</summary>
public abstract class GameComponent : ComponentBase
{
    [Parameter, EditorRequired] public GameSession S { get; set; } = null!;
    [Inject] protected Loc L { get; set; } = null!;

    protected StudioState State => S.State;
    protected TycoonConfig C => S.Config;
    protected long Now => S.Now;
    protected int Tokens => StudioRules.TokensAt(State, C, Now).Tokens;

    /// <summary>Why a button that costs cash is disabled, or null when it is not.</summary>
    protected bool CanPay(int cost) => State.Cash >= cost;
    protected string Price(int cost) => cost == 0 ? L.Pick("бесплатно", "free") : "$" + L.Num(cost);

    protected static string ModelArt(ModelDef m) => Art("model-" + m.Key);
    protected static string AgentArt(AgentDef a) => Art("agent-" + a.Key);
    protected static string McpArt(McpDef m) => Art("mcp-" + m.Key);
    protected static string BoostArt(BoostDef b) => Art("boost-" + b.Key);

    protected static string HeroArt(string pose) => Art("hero-" + pose);

    protected bool IsSolo => StudioRules.Approach(State, C).IsSolo;
    /// <summary>A desk, or in a solo studio a computer, as the player calls it.</summary>
    protected string Place(int index) => $"{(IsSolo ? L.Pick("Комп", "PC") : L.Pick("Стол", "Desk"))} {index + 1}";

    /// <summary>What the hero does, also the name of the picture.</summary>
    protected string HeroPose(StudioState studio)
        => StudioRules.IsResting(studio.Hero, Now) ? "resting" : Now < studio.Hero.ArrivesAt ? "running" : "working";

    /// <summary>Two halves of the way to the danger, then two of the danger itself.</summary>
    protected int FatigueTier(int fatigue) => fatigue < C.Balance.BurnoutFrom / 2 ? 0 : fatigue < C.Balance.BurnoutFrom ? 1
        : fatigue < (C.Balance.BurnoutFrom + 100) / 2 ? 2 : 3;

    private static readonly string[] PersonArt = ["player-1", "player-2", "player-3"];
    protected static string TeamArt(Team t) => t.Person != null ? Art(PersonArt[(t.Seat - 1) % PersonArt.Length]) : t.Rival is { } rival ? Art("rival-" + rival.Key) : "img/icon-192.png";

    /// <summary>The strategy of a race, null for a race from before there were strategies.</summary>
    protected ApproachDef? ApproachOf(StudioState studio) => C.Approach(studio.Race.ApproachId);

    protected string TeamName(Team t) => t.Rival is { } rival ? L[rival.Name] : t.Person ?? L.Ui("raceYou");
    protected static string Clock(int seconds) => $"{seconds / 60}:{seconds % 60:00}";
    /// <summary>A minute of the race is an hour in the studio.</summary>
    protected string Hours(int seconds) => $"{seconds / 60} {L.Ui("unitHour")} {seconds % 60:00} {L.Ui("unitMin")}";
    /// <summary>Speed is kept in hundredths of a feature per minute.</summary>
    protected string Speed(int pace) => (pace / 100).ToString() + (L.IsRu ? "," : ".") + (pace % 100 / 10);

    private static string Art(string key) => $"img/{key.Replace('_', '-')}.webp";
}
