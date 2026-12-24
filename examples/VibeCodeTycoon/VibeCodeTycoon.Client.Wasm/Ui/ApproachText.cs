using VibeCodeTycoon.Client.Game;
using VibeCodeTycoon.Shared;

namespace VibeCodeTycoon.Client.Ui;

/// <summary>What a strategy changes, in numbers.</summary>
public static class ApproachText
{
    public static IEnumerable<(string Text, bool IsGood)> Of(ApproachDef a, Loc l, TycoonConfig c)
    {
        var desks = a.StartAgentIds.Length;
        if (a.MaxDesks < c.Balance.DeskUnlockCosts.Length) yield return (a.IsSolo ? l.Pick($"компов: до {a.MaxDesks}", $"PCs: up to {a.MaxDesks}") : l.Pick($"столов: {a.MaxDesks}", $"desks: {a.MaxDesks}"), false);
        if (a.IsSolo) yield return (l.Pick($"перебежка: {a.WalkSec}с", $"a run: {a.WalkSec}s"), false);
        if (a.FlowSpeedPct > 0) yield return (l.Pick($"поток: +{a.FlowSpeedPct}% скорости, −{a.FlowRiskCut}% риска", $"flow: +{a.FlowSpeedPct}% speed, −{a.FlowRiskCut}% risk"), true);
        if (desks > 1) yield return (l.Pick($"столов на старте: {desks}", $"desks at start: {desks}"), true);
        if (a.SpeedPct != 100) yield return ($"{Change(a.SpeedPct)} {l.Pick("скорость", "speed")}", a.SpeedPct > 100);
        if (a.SlowPerExtraDeskPct > 0) yield return (l.Pick($"созвоны: +{a.SlowPerExtraDeskPct}% времени за каждого", $"meetings: +{a.SlowPerExtraDeskPct}% time per colleague"), false);
        if (a.TokenUsePct != 100) yield return ($"{Change(a.TokenUsePct)} {l.Pick("расход токенов", "token use")}", a.TokenUsePct < 100);
        if (a.TokensPerMinAdd != 0) yield return ($"{a.TokensPerMinAdd:+0;−0} {l.Ui("labelTokensPerMin")}", a.TokensPerMinAdd > 0);
        if (a.FatiguePct != 100) yield return ($"{Change(a.FatiguePct)} {l.Pick("усталость", "fatigue")}", a.FatiguePct < 100);
        if (a.DeskCostPct != 100 && a.MaxDesks > 1) yield return ($"{Change(a.DeskCostPct)} {(a.IsSolo ? l.Pick("цена мест", "spot price") : l.Pick("цена столов", "desk price"))}", a.DeskCostPct < 100);
        if (a.HireCostPct != 100) yield return ($"{Change(a.HireCostPct)} {l.Pick("найм и обучение", "hiring and training")}", a.HireCostPct < 100);
        if (a.ModelCostPct != 100) yield return ($"{Change(a.ModelCostPct)} {l.Pick("цена моделей", "model price")}", a.ModelCostPct < 100);
        if (a.PayPct != 100) yield return ($"{Change(a.PayPct)} {l.Pick("выплаты", "pay")}", a.PayPct > 100);
        if (a.RiskAdd != 0) yield return ($"{a.RiskAdd:+0;−0}% {l.Pick("риск галлюц.", "hal chance")}", a.RiskAdd < 0);
        if (a.DebtAdd != 0) yield return ($"{a.DebtAdd:+0;−0} {l.Pick("техдолг за тикет", "tech debt per ticket")}", a.DebtAdd < 0);
    }

    private static string Change(int percent) => $"{percent - 100:+0;−0}%";
}
