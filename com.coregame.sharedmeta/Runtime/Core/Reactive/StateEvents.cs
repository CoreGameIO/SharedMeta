using System;
using System.Collections.Generic;
using System.ComponentModel;
using SharedMeta.Core.Logging;

namespace SharedMeta.Core.Reactive
{
    /// <summary>
    /// Delivery of events about changed states. While the client puts its copies together again (a
    /// snapshot from the server, then the calls it does not contain), a handler would see a copy with
    /// a part of the player's calls missing, and a call it makes would run before older ones. The
    /// events wait until the copies are complete.
    /// </summary>
    /// <remarks>Belongs to one thread: the held work must not await.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class StateEvents
    {
        [ThreadStatic] private static List<(object? Source, Action Raise)>? _held;

        public static bool AreHeld => _held != null;

        /// <summary>
        /// Runs <paramref name="raise"/> now, or at the end of the hold. A <paramref name="source"/>
        /// that asks several times during one hold is raised once.
        /// </summary>
        public static void Raise(object? source, Action raise)
        {
            var held = _held;
            if (held == null)
            {
                raise();
                return;
            }
            if (source != null)
                foreach (var waiting in held)
                    if (ReferenceEquals(waiting.Source, source)) return;
            held.Add((source, raise));
        }

        /// <summary>Runs <paramref name="work"/>, then raises what it held back.</summary>
        public static void Hold(Action work)
        {
            if (_held != null)
            {
                work();
                return;
            }
            var held = new List<(object? Source, Action Raise)>();
            _held = held;
            try
            {
                work();
            }
            finally
            {
                _held = null;
                foreach (var (_, raise) in held)
                {
                    try { raise(); }
                    catch (Exception ex)
                    {
                        MetaLog.Error($"[StateEvents] A state handler threw: {ex.Message}", ex);
                    }
                }
            }
        }
    }
}
