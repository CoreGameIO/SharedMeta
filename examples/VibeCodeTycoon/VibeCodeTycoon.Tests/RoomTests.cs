using VibeCodeTycoon.Shared;
using VibeCodeTycoon.Shared.Server;
using Xunit;

namespace VibeCodeTycoon.Tests;

public class RoomTests(GameServer server) : IClassFixture<GameServer>
{
    private static int _people;

    // The server is shared by all the tests: new people for each.
    private async Task<List<Person>> PeopleAsync(int count)
    {
        var people = new List<Person>();
        for (var i = 0; i < count; i++) people.Add(await server.ConnectAsync($"p{Interlocked.Increment(ref _people)}"));
        return people;
    }

    private async Task<List<Person>> RoomAsync(int count)
    {
        var people = await PeopleAsync(count);
        Assert.Equal(ActionResult.Ok, await people[0].Studio.CreateRoomAsync(3));
        await people[0].OpenRoomAsync();
        foreach (var guest in people.Skip(1)) await guest.EnterAsync(people[0].State.RoomCode);
        return people;
    }

    private async Task<List<Person>> RaceAsync(int count)
    {
        var people = await RoomAsync(count);
        foreach (var p in people) Assert.Equal(ActionResult.Ok, await p.Room.SetReadyAsync(true));
        await StartedAsync(people);
        return people;
    }

    private static async Task StartedAsync(List<Person> people)
    {
        foreach (var p in people)
            await p.UntilAsync(() => p.State.Race is { IsRunning: true, IsInRoom: true } && !StudioRules.IsHeld(p.State, p.ServerNow), "the start");
    }

    private static async Task DoneAsync(List<Person> people)
    {
        foreach (var p in people)
        {
            Assert.Empty(p.Desyncs);
            await p.DisposeAsync();
        }
    }

    [Fact]
    public async Task FriendsMeetByCode_AndStartWhenAllAreReady()
    {
        var people = await RoomAsync(4);
        await using var fifth = await server.ConnectAsync("fifth");
        Assert.Equal(ActionResult.RoomFull, await fifth.Studio.JoinRoomAsync(people[0].State.RoomCode, 3));
        Assert.Equal(ActionResult.RoomGone, await fifth.Studio.JoinRoomAsync("zzzzz", 3));
        Assert.Equal("", fifth.State.RoomCode);
        await Assert.ThrowsAnyAsync<Exception>(() => fifth.OpenRoomAsync(people[0].State.RoomCode));

        await people[1].Room.ChooseApproachAsync(1);
        foreach (var p in people.Take(3)) await p.Room.SetReadyAsync(true);
        Assert.Equal(0, people[0].Room.State.RaceNumber);
        await people[3].Room.SetReadyAsync(true);
        await people[0].UntilAsync(() => people[0].State.Race.IsInRoom, "the race");
        Assert.Equal(ActionResult.NotPossible, await people[0].Studio.StartTicketAsync(0, 1)); // the countdown
        await StartedAsync(people);

        Assert.Equal(1, people[1].State.Race.ApproachId);
        Assert.All(people, p => Assert.Equal(0, p.Now - p.State.Race.StartedAt, 1.5));
        Assert.Equal(ActionResult.Ok, await people[0].Studio.StartTicketAsync(0, 1));
        await DoneAsync(people);
    }

    [Fact]
    public async Task RoomDecidesPrizesAndPlaces()
    {
        var people = await RaceAsync(2);
        Person first = people[0], second = people[1];
        var milestone = GameServer.C.Milestones[0];

        // Without playing for ten minutes: the studios report to the room what they would after that.
        await ReportAsync(second, LogKind.Merge, milestone.Features);
        await first.UntilAsync(() => first.Room.State.Racer(second.Id)!.Milestones == 1, "the first milestone");
        await ReportAsync(first, LogKind.Merge, milestone.Features);
        await second.UntilAsync(() => second.State.Race.Log.Any(e => e is { Kind: LogKind.Milestone, Arg2: 0 }), "the prize of the first");
        await first.UntilAsync(() => first.State.Race.Log.Any(e => e is { Kind: LogKind.Milestone, Arg2: 1 }), "the news for the second");
        Assert.Equal(milestone.FirstCash - milestone.LaterCash, second.State.Cash - first.State.Cash);

        await ReportAsync(second, LogKind.Release, 80);
        await second.UntilAsync(() => second.State.Race.Place == 1, "the first place");
        Assert.True(first.State.Race.IsRunning);
        Assert.Equal(ActionResult.Ok, await first.Studio.GiveUpRaceAsync());
        await first.UntilAsync(() => first.State.Race.Place == 2, "the second place");
        await second.UntilAsync(() => !RoomRules.IsRacing(second.Room.State, second.ServerNow), "the end of the race");

        // A rematch in the same room.
        foreach (var p in people) await p.Room.SetReadyAsync(true);
        await first.UntilAsync(() => first.State.Race.RoomRace == 2, "the rematch");
        await DoneAsync(people);
    }

    private Task ReportAsync(Person p, LogKind kind, int features) => server.Grains.GetServerApi<IRoomService>(RoomRules.EntityId(p.State.RoomCode))
        .ReportAsync(p.Id, p.State.Race.RoomRace, new StudioView { PlayerId = p.Id, Features = features }, new LogEntry { Kind = kind, Features = features });

    [Fact]
    public async Task OthersSeeWhatAStudioDoes()
    {
        var people = await RaceAsync(2);
        await people[0].WorkAsync(1);
        await people[1].UntilAsync(() => people[1].Room.State.Racer(people[0].Id) is { View.Features: >= 1, Log.Count: >= 1 }, "the news");
        await DoneAsync(people);
    }

    [Fact]
    public async Task PauseNeedsEverybody()
    {
        var people = await RaceAsync(3);
        Person asks = people[0], agrees = people[1], last = people[2];
        Assert.Equal(ActionResult.NotPossible, await asks.Studio.PauseRaceAsync()); // not alone

        Assert.Equal(ActionResult.Ok, await asks.Room.AskPauseAsync());
        await agrees.Room.AnswerPauseAsync(true);
        Assert.Equal(0, agrees.Room.State.PauseTo);
        await last.Room.AnswerPauseAsync(false);
        await asks.UntilAsync(() => asks.Room.State.PauseRefusedBy == last.Id, "the refusal");

        Assert.Equal(ActionResult.Ok, await asks.Room.AskPauseAsync());
        await agrees.Room.AnswerPauseAsync(true);
        await last.Room.AnswerPauseAsync(true);
        foreach (var p in people) await p.UntilAsync(() => StudioRules.IsHeld(p.State, p.ServerNow), "the pause");
        var clocks = people.Select(p => p.Now).ToList();
        await Task.Delay(2_500);
        Assert.Equal(clocks, people.Select(p => p.Now));
        Assert.Equal(ActionResult.NotPossible, await last.Studio.StartTicketAsync(0, 1));

        await asks.Room.GoOnAsync();
        await agrees.Room.GoOnAsync();
        await Task.Delay(1_500);
        Assert.True(StudioRules.IsHeld(asks.State, asks.ServerNow)); // one is not back yet
        await last.Room.GoOnAsync();
        await StartedAsync(people);
        Assert.All(people.Zip(clocks), x => Assert.InRange(x.First.Now - x.Second, 0, 3));
        Assert.Equal(ActionResult.Ok, await last.Studio.StartTicketAsync(0, 1));

        Assert.Equal(ActionResult.LimitReached, await asks.Room.AskPauseAsync());
        await DoneAsync(people);
    }

    [Fact]
    public async Task PauseRequestNobodyAnswers_IsForgotten()
    {
        var people = await RaceAsync(2);
        await people[0].Room.AskPauseAsync();
        await Task.Delay(TimeSpan.FromSeconds(GameServer.C.Rooms.PauseAnswerSec + 1.5));
        Assert.Equal(ActionResult.NotPossible, await people[1].Room.AnswerPauseAsync(true));
        Assert.Equal(0, people[0].Room.State.PauseTo);
        await DoneAsync(people);
    }

    [Fact]
    public async Task LeavingGivesUp_AndTheOthersRaceOn()
    {
        var people = await RaceAsync(3);
        await people[0].Room.AskPauseAsync();
        await people[1].Room.AnswerPauseAsync(true);
        Assert.Equal(ActionResult.Ok, await people[2].Studio.LeaveRoomAsync());
        await people[2].UntilAsync(() => people[2].State.Race.Place == 3, "the last place");
        // The one who left was the last one the vote waited for.
        await people[1].UntilAsync(() => people[1].State.Holds.Count == 2, "the pause");
        Assert.Equal(2, people[0].Room.State.Members.Count);
        Assert.True(people[0].State.Race.IsRunning);
        await DoneAsync(people);
    }

    [Fact]
    public async Task QuickMatch_BringsStrangersTogether()
    {
        var people = await PeopleAsync(3);
        // All at once: they must not end up in rooms of their own.
        Assert.All(await Task.WhenAll(people.Select(p => p.Studio.QuickMatchAsync(3))), r => Assert.Equal(ActionResult.Ok, r));
        Assert.Single(people.Select(p => p.State.RoomCode).Distinct());
        foreach (var p in people) await p.OpenRoomAsync();
        await people[0].UntilAsync(() => people[0].ServerNow >= people[0].Room.State.StartsAt, "the end of the wait");
        await Task.WhenAll(people.Select(p => p.Room.StartIfDueAsync()));
        await StartedAsync(people);
        Assert.Equal(1, people[0].Room.State.RaceNumber);

        // The room is closed for others now.
        await using var late = await server.ConnectAsync("late");
        Assert.Equal(ActionResult.Ok, await late.Studio.QuickMatchAsync(3));
        Assert.NotEqual(people[0].State.RoomCode, late.State.RoomCode);
        await late.Studio.LeaveRoomAsync();
        await DoneAsync(people);
    }

    [Fact]
    public async Task InviteReachesAFriend()
    {
        var people = await PeopleAsync(2);
        await people[0].Studio.CreateRoomAsync(3);
        Assert.Equal(ActionResult.Ok, await people[0].Studio.InviteFriendAsync(people[1].Id));
        await people[1].UntilAsync(() => people[1].State.Invites.Count == 1, "the invitation");
        await people[1].EnterAsync(people[1].State.Invites[0].RoomCode);
        Assert.Empty(people[1].State.Invites);
        await DoneAsync(people);
    }

    [Fact]
    public async Task HelpIsNotForARaceWithPeople()
    {
        var people = await RaceAsync(2);
        await using var friend = await server.ConnectAsync("helper");
        await friend.Studio.HelpFriendAsync(people[0].Id, 1);
        Assert.Equal(ActionResult.NotPossible, await people[1].Studio.HelpFriendAsync("helper", 1));
        await Task.Delay(300);
        Assert.Equal(0, people[0].State.HelpsReceived);
        await DoneAsync(people);
    }
}
