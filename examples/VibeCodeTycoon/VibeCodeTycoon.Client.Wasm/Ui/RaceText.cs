using VibeCodeTycoon.Client.Game;
using VibeCodeTycoon.Shared;

namespace VibeCodeTycoon.Client.Ui;

/// <summary>Entries of the decision log in words.</summary>
public static class RaceText
{
    /// <param name="studio">Whose log it is: a solo studio has computers instead of desks and agents.</param>
    public static string Of(LogEntry e, Loc l, TycoonConfig c, StudioState studio)
    {
        var solo = StudioRules.Approach(studio, c).IsSolo;
        string Desk(int index) => $"{(solo ? l.Pick("комп", "PC") : l.Pick("стол", "desk"))} {index + 1}";
        return e.Kind switch
        {
            LogKind.Desk => $"{l.Ui(solo ? "logPlace" : "logDesk")} {e.Arg + 1}",
            LogKind.Hire => $"{l.Ui(solo ? "logComputer" : "logHire")}: {l[c.Agent(e.Arg2)!.Name]}, {Desk(e.Arg)}",
            LogKind.AgentUp => $"{l.Ui(solo ? "logComputerUp" : "logAgentUp")}: {Desk(e.Arg)}, {l.Ui("labelLevel")}{e.Arg2}",
            LogKind.Model => $"{l.Ui("logModel")}: {l[c.Model(e.Arg2)!.Name]}{(e.Arg < 0 ? "" : ", " + Desk(e.Arg))}",
            LogKind.Mcp => $"{l.Ui("logMcp")}: {l[c.Mcp(e.Arg)!.Name]}, {l.Ui("labelLevel")}{e.Arg2}",
            LogKind.FixDebt => l.Ui("logFixDebt"),
            LogKind.ShipYolo => $"{l.Ui("logShipYolo")}: {l[c.Ticket(e.Arg)!.Name]}",
            LogKind.Rewrite => $"{l.Ui("logRewrite")}: {l[c.Ticket(e.Arg)!.Name]}",
            LogKind.Compact => $"{l.Ui("logCompact")}: {Desk(e.Arg)}",
            LogKind.Break => solo ? l.Ui("heroResting") : $"{l.Ui("logBreak")}: {Desk(e.Arg)}",
            LogKind.Burnout => solo ? l.Ui("logBurnout") : $"{l.Ui("logBurnout")}: {Desk(e.Arg)}",
            LogKind.Boost => $"{l.Ui("logBoost")}: {l[c.Boost(e.Arg)!.Name]}",
            LogKind.Event => $"{l[c.Event(e.Arg)!.Name]}: {l[(e.Arg2 == 1 ? c.Event(e.Arg)!.ChoiceA : c.Event(e.Arg)!.ChoiceB).Label]}",
            LogKind.Help => $"{l.Ui("logHelp")}: {l[c.Help(e.Arg)!.Name]}",
            LogKind.Milestone => $"{l.Ui(e.Arg2 == 0 ? "raceMilestoneFirst" : "raceMilestoneLate")}: {l[c.Milestones[e.Arg].Name]}",
            LogKind.Release => l.Ui("logRelease"),
            LogKind.GiveUp => l.Pick("Студия сдалась", "The studio gave up"),
            LogKind.DebtTier => $"{l.Ui("resTechDebt")}: {l.Ui("debtTier" + e.Arg)}",
            _ => "",
        };
    }
}
