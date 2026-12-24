using System;
using SharedMeta.Core.Transport;

namespace SharedMeta.Client
{
    /// <summary>An entity as the client tracks it: one id can stand for states of several types.</summary>
    internal readonly struct EntityKey : IEquatable<EntityKey>
    {
        public EntityKey(string entityId, string stateTypeName)
        {
            EntityId = entityId;
            StateTypeName = stateTypeName;
        }

        public string EntityId { get; }
        public string StateTypeName { get; }

        public static EntityKey Of(SubscriptionResult verdict) => new(verdict.EntityId, verdict.StateTypeName);

        public void Deconstruct(out string entityId, out string stateTypeName)
        {
            entityId = EntityId;
            stateTypeName = StateTypeName;
        }

        public bool Equals(EntityKey other) => EntityId == other.EntityId && StateTypeName == other.StateTypeName;
        public override bool Equals(object? obj) => obj is EntityKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(EntityId, StateTypeName);
        public static bool operator ==(EntityKey a, EntityKey b) => a.Equals(b);
        public static bool operator !=(EntityKey a, EntityKey b) => !a.Equals(b);

        public override string ToString() => $"{EntityId} ({StateTypeName})";
    }
}
