using System;
using System.Collections.Generic;

namespace SharedMeta.Core.Diagnostics
{
    /// <summary>
    /// Observes calls through generated <c>[ServerMetaService]</c> Recorder wrappers.
    /// Zero-overhead when unused: <see cref="IServerRecordContext.ServerServiceTap"/> is null or
    /// <see cref="IsEnabled"/> is false, so callers allocate nothing.
    /// </summary>
    public interface IServerServiceCallTap
    {
        /// <summary>Fast check before calling <see cref="Begin"/>.</summary>
        bool IsEnabled { get; }

        /// <summary>
        /// Starts observing a server service call. Returns an opaque scope handed back to
        /// <see cref="End"/>, or null to skip this call. Sets <paramref name="captureArgs"/>
        /// when the tap wants argument values via <see cref="SetArgs"/>.
        /// </summary>
        object? Begin(string serviceName, string methodName, out bool captureArgs);

        /// <summary>Attaches named argument values when <c>captureArgs</c> was true.</summary>
        void SetArgs(object scope, KeyValuePair<string, object?>[] args);

        /// <summary>
        /// Finishes the call started by <see cref="Begin"/>. Always invoked in a <c>finally</c>
        /// block so the child trace scope is restored on both success and exception paths.
        /// </summary>
        void End(object scope, object? result, bool hasResult, Exception? error);
    }
}
