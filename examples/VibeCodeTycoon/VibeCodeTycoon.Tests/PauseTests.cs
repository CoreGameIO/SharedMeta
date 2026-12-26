using MemoryPack;
using VibeCodeTycoon.Shared;
using Xunit;

namespace VibeCodeTycoon.Tests;

public class PauseTests
{
    private static TycoonConfig C => TycoonConfig.Bundled;

    private static string Rivals(Studio s)
        => string.Join(" ", RaceTrack.Of(s.State, C, s.Now).Rivals.Select(r => Convert.ToHexString(MemoryPackSerializer.Serialize(r.State))));

    /// <summary>With an hour of pause in the middle the race is the same to the last byte.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void APauseChangesNothing(int approachId)
    {
        Studio plain = Studio.New(7, approachId), paused = Studio.New(7, approachId);
        for (var second = 0; second < 900; second++)
        {
            if (second is 100 or 431)
            {
                Assert.Equal(ActionResult.Ok, paused.Run(x => x.PauseRace()));
                var before = Rivals(paused);
                paused.Wall += 3_600;
                Assert.Equal(before, Rivals(paused));
                Assert.Equal(ActionResult.Ok, paused.Run(x => x.ResumeRace()));
            }
            Bot.Play(plain);
            Bot.Play(paused);
            plain.Wall++;
            paused.Wall++;
        }
        Assert.Equal(7_200, paused.State.PausedSec);
        Assert.True(plain.State.Features > 0);
        Assert.Equal(Rivals(plain), Rivals(paused));
        paused.State.PausedSec = 0;
        Assert.Equal(MemoryPackSerializer.Serialize(plain.State), MemoryPackSerializer.Serialize(paused.State));
    }

    [Fact]
    public void NothingCanBeDoneDuringAPause()
    {
        var s = Studio.New(1, 1);
        Assert.Equal(ActionResult.NotPossible, s.Run(x => x.ResumeRace()));
        Assert.Equal(ActionResult.Ok, s.Run(x => x.StartTicket(0, 1)));
        var left = StudioRules.RemainingSec(s.State.Desks[0], s.Now);
        s.Run(x => x.PauseRace());
        s.Wall += 600;
        s.State.Cash = 100_000;
        Assert.Equal(left, StudioRules.RemainingSec(s.State.Desks[0], s.Now));
        var before = MemoryPackSerializer.Serialize(s.State);
        foreach (var action in new Func<StudioService, ActionResult>[]
                 {
                     x => x.PauseRace(), x => x.GiveUpRace(), x => x.StartRace(1), x => x.StartTicket(0, 1), x => x.CollectTicket(0).Result,
                     x => x.ResolveHallucination(0, HallucinationFix.Rewrite).Result, x => x.UnlockDesk(1), x => x.HireAgent(0, 6), x => x.UpgradeAgent(0),
                     x => x.UnlockModel(3), x => x.EquipModel(0, 1), x => x.UpgradeMcp(2), x => x.CompactContext(0), x => x.TakeBreak(0), x => x.GoTo(1),
                     x => x.FixTechDebt(), x => x.UseBoost(1), x => x.ResolveEvent(1, true), x => x.ClaimObjective(1),
                 })
            Assert.Equal(ActionResult.NotPossible, s.Run(action));
        Assert.Equal(before, MemoryPackSerializer.Serialize(s.State));
        s.Run(x => x.ResumeRace());
        s.Wall += left;
        Assert.Equal(ActionResult.Ok, s.Run(x => x.CollectTicket(0)).Result);
    }

    [Fact]
    public void HelpReachesAPausedStudio()
    {
        var s = Studio.New(1);
        s.Run(x => x.PauseRace());
        s.Wall += 600;
        s.Help(1);
        Assert.Equal((1, s.Wall), (s.State.HelpsReceived, s.State.HelpLog[0].At));
    }

    [Fact]
    public void WithoutARaceThereIsNothingToPause()
    {
        var s = Studio.New(1);
        s.Run(x => x.GiveUpRace());
        Assert.Equal(ActionResult.NotPossible, s.Run(x => x.PauseRace()));
    }
}
