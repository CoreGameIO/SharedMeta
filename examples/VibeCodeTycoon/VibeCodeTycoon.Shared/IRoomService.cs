using SharedMeta.Core;

namespace VibeCodeTycoon.Shared;

public enum RoomEntry
{
    /// <summary>Into a room that is there, by its code.</summary>
    Join = 0,
    /// <summary>Into a new room for friends.</summary>
    Create = 1,
    /// <summary>Where quick match says, new or not.</summary>
    Quick = 2,
}

/// <summary>
/// Players do not come and go here by themselves: their studio does it for them
/// (<see cref="IStudioService.JoinRoom"/>), so nobody can be in two rooms. In the room everybody waits for the
/// server, because its order decides who was first.
/// </summary>
[MetaService(StateType = typeof(RoomState), AccessPolicy = EntityAccessPolicy.Authorized)]
[ServiceConfig(typeof(TycoonConfig), "Config")]
public interface IRoomService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Server)] ActionResult ChooseApproach(int approachId);
    /// <summary>The race starts when everybody who is here is ready.</summary>
    [MetaMethod(Mode = ExecutionMode.Server)] ActionResult SetReady(bool ready);
    /// <summary>Quick match has waited long enough. Every page asks when the time comes, the first one starts the race.</summary>
    [MetaMethod(Mode = ExecutionMode.Server)] ActionResult StartIfDue();
    /// <summary>The page is still open.</summary>
    [MetaMethod(Mode = ExecutionMode.Server)] void StayHere();

    /// <summary>Stops the race for all if everybody else who still races agrees.</summary>
    [MetaMethod(Mode = ExecutionMode.Server)] ActionResult AskPause();
    [MetaMethod(Mode = ExecutionMode.Server)] ActionResult AnswerPause(bool agree);
    /// <summary>Ends the pause once everybody wants to.</summary>
    [MetaMethod(Mode = ExecutionMode.Server)] ActionResult GoOn();

    [MetaMethod(Mode = ExecutionMode.Server, GenerateClientApi = false)] ActionResult Enter(string playerId, int approachId, RoomEntry entry);
    [MetaMethod(Mode = ExecutionMode.Server, GenerateClientApi = false)] void Leave(string playerId);
    /// <summary>A studio wrote something into the log of its race.</summary>
    [MetaMethod(Mode = ExecutionMode.Notification)] void Report(string playerId, int raceNumber, StudioView view, LogEntry entry);
}

/// <summary>Called by studios and rooms only.</summary>
[MetaService(StateType = typeof(RoomDirectoryState), AccessPolicy = EntityAccessPolicy.Open)]
public interface IRoomDirectoryService : IMetaService
{
    /// <summary>Keeps a seat in an open room, or makes up the code of a new one.</summary>
    /// <param name="refusedCode">The room of the last answer, when it did not let the player in.</param>
    [MetaMethod(Mode = ExecutionMode.Server, GenerateClientApi = false)] string FindRoom(string refusedCode);
    /// <param name="seats">Taken, 0 = the room takes nobody any more.</param>
    [MetaMethod(Mode = ExecutionMode.Notification)] void Update(string code, int seats);
}
