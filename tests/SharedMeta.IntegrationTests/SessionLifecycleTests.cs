using SharedMeta.Client;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>What the client knows about its session, alone, and the right to open one.</summary>
public class SessionLifecycleTests
{
    private const string Conn = "connection-1";
    private static readonly EntityKey A = new("a", "S");
    private static readonly EntityKey B = new("b", "S");

    private readonly SessionLifecycle _session = new();
    private readonly RecoveryTurn _turn = new();

    private Guid OpenNew(string connection = Conn)
    {
        var id = Guid.NewGuid();
        _session.BeginOpening(Guid.Empty, isNew: true, connection);
        _session.Opened(id, isNew: true, _session.EndsByServer);
        return id;
    }

    [Fact]
    public void InterruptedConnection_KeepsTheSession()
    {
        var id = OpenNew();
        _session.ConnectionInterrupted();
        Assert.False(_session.IsConnected);
        Assert.Equal(id, _session.Id);
        Assert.True(_session.CanRecover);
    }

    [Fact]
    public void LostSession_IsRecoveredOnlyWhenANewOneIsOwed()
    {
        var id = OpenNew();
        Assert.Equal(id, _session.Lost());
        Assert.False(_session.CanRecover);

        _session.Owe(new[] { A });
        _session.OweAlso(A);
        _session.OweAlso(B);
        Assert.True(_session.CanRecover);
        Assert.Equal(new[] { A, B }, _session.Owed);

        // Still owed while the server is being asked, until the new session is there.
        _session.BeginOpening(Guid.Empty, isNew: true, Conn);
        Assert.True(_session.CanRecover);
        _session.Opened(Guid.NewGuid(), isNew: true, _session.EndsByServer);
        Assert.Null(_session.Owed);
    }

    [Fact]
    public void ConnectionLostWhileOpening_SessionIsOfNoUse()
    {
        var opening = _session.BeginOpening(Guid.Empty, isNew: true, Conn);
        _session.EnsureUsable(opening, _session.EndsByServer, transportConnected: true);

        _session.ConnectionInterrupted();
        Assert.Throws<IOException>(() => _session.EnsureUsable(opening, _session.EndsByServer, transportConnected: false));
        // The recovery itself disconnects to dial with a new token.
        _session.EnsureUsable(opening, _session.EndsByServer, transportConnected: true);

        _session.ConnectionReturned();
        Assert.Throws<IOException>(() => _session.EnsureUsable(opening, _session.EndsByServer, transportConnected: true));
    }

    [Fact]
    public void ServerEndsTheSessionBeforeItIsCommitted()
    {
        var opening = _session.BeginOpening(Guid.Empty, isNew: true, Conn);
        var whenAnswered = _session.EndsByServer;
        Assert.False(_session.EndedByServer());
        Assert.Throws<IOException>(() => _session.EnsureUsable(opening, whenAnswered, transportConnected: true));

        // With an owed one the recovery goes on, and the session is known to be over.
        _session.Owe(new[] { A });
        _session.EnsureUsable(opening, whenAnswered, transportConnected: true);
        _session.Opened(Guid.NewGuid(), isNew: true, whenAnswered);
        Assert.False(_session.IsConnected);
        Assert.True(_session.CanRecover);
    }

    [Fact]
    public void TakenOver_OnlyTheGameConnectsAgain()
    {
        OpenNew();
        var opening = _session.BeginOpening(_session.Id, isNew: false, Conn);
        Assert.True(_session.TryTakeOver(out _));
        Assert.False(_session.TryTakeOver(out var ownNotice));
        Assert.False(ownNotice);
        Assert.Throws<InvalidOperationException>(() => _session.EnsureUsable(opening, _session.EndsByServer, transportConnected: true));

        var asked = _session.BeginOpening(Guid.Empty, isNew: true, Conn);
        _session.EnsureUsable(asked, _session.EndsByServer, transportConnected: true);
        _session.Opened(Guid.NewGuid(), isNew: true, _session.EndsByServer);
        Assert.False(_session.IsTakenOver);
        // The session was the other device's, so the server tells that one about the change.
        Assert.True(_session.TryTakeOver(out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OwnSessionReplacedOnTheSameConnection_ItsNoticeIsIgnoredOnce(bool firstWasTaken)
    {
        if (firstWasTaken) OpenNew();
        // Opened on the server, while the client gave up waiting for the answer.
        else _session.BeginOpening(Guid.Empty, isNew: true, Conn);

        _session.Reset();
        OpenNew();
        Assert.False(_session.TryTakeOver(out var ownNotice));
        Assert.True(ownNotice);
        Assert.True(_session.IsConnected);
        Assert.True(_session.TryTakeOver(out _));
    }

    /// <summary>The answer to a restart was lost, and the next one began before the first notice came.</summary>
    [Fact]
    public void TwoOwnSessionsReplacedInARow_BothNoticesAreIgnored()
    {
        OpenNew();
        _session.Reset();
        _session.BeginOpening(Guid.Empty, isNew: true, Conn);
        _session.Reset();
        var opening = _session.BeginOpening(Guid.Empty, isNew: true, Conn);

        Assert.False(_session.TryTakeOver(out var firstIsOwn));
        Assert.False(_session.TryTakeOver(out var secondIsOwn));
        Assert.True(firstIsOwn && secondIsOwn);
        _session.EnsureUsable(opening, _session.EndsByServer, transportConnected: true);
        _session.Opened(Guid.NewGuid(), isNew: true, _session.EndsByServer);
        Assert.True(_session.TryTakeOver(out _));
    }

    [Fact]
    public void NoOwnSessionToReplace_FirstNoticeIsATakeover()
    {
        OpenNew();
        _session.Reset();
        OpenNew("connection-2");
        Assert.True(_session.TryTakeOver(out _));

        _session.Reset();
        OpenNew();
        _session.ConnectionClosed();
        OpenNew();
        Assert.True(_session.TryTakeOver(out _));

        _session.Reset();
        OpenNew();
        _session.Lost();
        OpenNew();
        Assert.True(_session.TryTakeOver(out _));
    }

    [Fact]
    public void ConnectionClosed_OwnNoticeDoesNotComeAnyMore()
    {
        OpenNew();
        OpenNew();
        _session.ConnectionClosed();
        Assert.True(_session.TryTakeOver(out _));
    }

    [Fact]
    public void OneTurnAtATime_WhatIsAskedForMeanwhileFollows()
    {
        var turn = _turn.TryBegin();
        Assert.NotEqual(0, turn);
        Assert.Equal(0, _turn.TryBegin(RecoveryRequest.Resume));
        Assert.Equal(RecoveryRequest.Resume, _turn.End(turn));
        Assert.False(_turn.IsTaken);

        turn = _turn.TryBegin();
        Assert.Equal(RecoveryRequest.None, _turn.End(turn));
    }

    [Fact]
    public void DialIsRepeatedOnlyAfterADrop()
    {
        var turn = _turn.TryBegin();
        Assert.Equal(0, _turn.TryBegin(RecoveryRequest.Dial));
        Assert.Equal(RecoveryRequest.None, _turn.End(turn));

        turn = _turn.TryBegin();
        _turn.NoteLostConnection();
        _turn.TryBegin(RecoveryRequest.Dial);
        _turn.TryBegin(RecoveryRequest.Resume);
        Assert.Equal(RecoveryRequest.Dial, _turn.End(turn));
    }

    [Fact]
    public void GivenUpTurn_DoesNotEndTheNextOne()
    {
        var hung = _turn.TryBegin();
        _turn.End(hung);
        var next = _turn.TryBegin();
        _turn.TryBegin(RecoveryRequest.Resume);

        Assert.Equal(RecoveryRequest.None, _turn.End(hung));
        Assert.Equal(next, _turn.Current);
        Assert.Equal(RecoveryRequest.Resume, _turn.End(next));
    }

    [Fact]
    public void Revoked_OnlyTheRunningTurn()
    {
        _turn.Revoke();
        Assert.False(_turn.IsRevoked);
        var turn = _turn.TryBegin();
        _turn.Revoke();
        Assert.True(_turn.IsRevoked);
        _turn.End(turn);
        Assert.False(_turn.IsRevoked);
    }
}
