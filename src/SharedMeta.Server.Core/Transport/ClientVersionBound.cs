using System;
using SharedMeta.Core;

namespace SharedMeta.Server.Core.Transport
{
    /// <summary>
    /// The text form of a client-version bound. Setters take the strict form; the gate reads what a
    /// host has already configured leniently, as it reads client versions.
    /// </summary>
    internal static class ClientVersionBound
    {
        /// <summary>A minimum as a setter accepts it (<c>M.m</c> or <c>M.m.p</c>); null when blank.</summary>
        public static string? RequireMin(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            return MetaConfigVersion.TryParse(text, out _)
                ? text!.Trim()
                : throw new ArgumentException($"'{text}' is not a minimum client version (expected Major.Minor or Major.Minor.Patch).");
        }

        /// <summary>A maximum as a setter accepts it; null when blank.</summary>
        public static string? RequireMax(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            return TryReadMax(text, strict: true, out _)
                ? text!.Trim()
                : throw new ArgumentException($"'{text}' is not a maximum client version (expected Major.Minor.Patch, Major.Minor.* or Major.*).");
        }

        public static bool TryReadMin(string? text, out MetaConfigVersion min)
            => MetaConfigVersion.TryParseLenient(text, out min);

        /// <summary>The highest version the text lets in: a wildcard is the largest number there is.</summary>
        public static bool TryReadMax(string? text, out MetaConfigVersion max) => TryReadMax(text, strict: false, out max);

        private static bool TryReadMax(string? text, bool strict, out MetaConfigVersion max)
        {
            max = default;
            var parts = (text ?? "").Trim().Split('.');
            if (parts.Length < 2 || (strict && parts.Length > 3)) return false;
            if (!TryReadNumber(parts[0], out var major)) return false;

            if (IsAny(parts[1]))
            {
                if (strict && parts.Length == 3 && !IsAny(parts[2])) return false;
                max = new MetaConfigVersion(major, int.MaxValue, int.MaxValue);
                return true;
            }
            if (!TryReadNumber(parts[1], out var minor)) return false;

            int patch = int.MaxValue;
            if (parts.Length > 2 && !IsAny(parts[2]) && !TryReadNumber(parts[2], out patch))
            {
                if (strict) return false;
                patch = int.MaxValue;
            }
            max = new MetaConfigVersion(major, minor, patch);
            return true;
        }

        private static bool IsAny(string part) => part is "*" or "x" or "X";

        private static bool TryReadNumber(string part, out int value)
            => int.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value);
    }
}
