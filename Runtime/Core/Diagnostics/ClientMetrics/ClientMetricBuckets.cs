using System;

namespace SharedMeta.Core.Diagnostics
{
    /// <summary>
    /// Histogram bucket bounds shared by client and server. A client counts samples per bucket; the
    /// server adds the counts of every client, which is what makes fleet-wide percentiles possible.
    /// Bucket <c>i</c> is <c>(bounds[i-1], bounds[i]]</c>; the last bucket is <c>(bounds[^1], +Inf)</c>.
    /// <para>
    /// Bounds are part of the wire contract: a series whose <see cref="BoundsHash"/> differs from the
    /// server's definition is dropped, so changing a preset invalidates older clients' series.
    /// </para>
    /// </summary>
    public static class ClientMetricBuckets
    {
        /// <summary>Most bounds a histogram may declare.</summary>
        public const int MaxBounds = 32;

        /// <summary>
        /// Latency in milliseconds, 1 ms … 15 s. Step ≈ ×1.4 through 10–800 ms, where field round
        /// trips live: ≈ 15–20 % percentile error with 23 buckets.
        /// </summary>
        public static readonly double[] LatencyMs =
        {
            1, 2, 3, 5, 8, 12, 18, 25, 35, 50, 70, 100, 140, 200, 280, 400, 560, 800, 1200, 2000, 5000, 15000,
        };

        /// <summary>Small counts and queue depths: 0, 1, 2, 4 … 1024.</summary>
        public static readonly double[] Count =
        {
            0, 1, 2, 4, 8, 16, 32, 64, 128, 256, 512, 1024,
        };

        /// <summary>Frames per second.</summary>
        public static readonly double[] Fps =
        {
            5, 10, 15, 20, 25, 30, 40, 50, 60, 75, 90, 120, 144,
        };

        /// <summary>Index of the bucket <paramref name="value"/> falls into: 0 … <c>bounds.Length</c>.</summary>
        public static int BucketIndex(double[] bounds, double value)
        {
            int lo = 0, hi = bounds.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (value <= bounds[mid]) hi = mid;
                else lo = mid + 1;
            }
            return lo;
        }

        /// <summary>FNV-1a over the bit patterns of the bounds. Stable across runtimes.</summary>
        public static uint BoundsHash(double[]? bounds)
        {
            unchecked
            {
                uint hash = 2166136261;
                if (bounds == null) return hash;
                foreach (var b in bounds)
                {
                    ulong bits = (ulong)BitConverter.DoubleToInt64Bits(b);
                    for (int i = 0; i < 8; i++)
                    {
                        hash ^= (byte)(bits >> (i * 8));
                        hash *= 16777619;
                    }
                }
                return hash;
            }
        }

        /// <summary>
        /// Throws unless the bounds are finite, non-negative, strictly ascending and at most
        /// <see cref="MaxBounds"/>. Histograms take non-negative samples only: the server exports the
        /// sum as a monotonic counter.
        /// </summary>
        public static void Validate(double[] bounds, string metricName)
        {
            if (bounds == null || bounds.Length == 0)
                throw new ArgumentException($"Client metric '{metricName}': a histogram needs at least one bound.");
            if (bounds.Length > MaxBounds)
                throw new ArgumentException($"Client metric '{metricName}': {bounds.Length} bounds, at most {MaxBounds}.");
            for (int i = 0; i < bounds.Length; i++)
            {
                if (double.IsNaN(bounds[i]) || double.IsInfinity(bounds[i]))
                    throw new ArgumentException($"Client metric '{metricName}': bound {i} is not finite.");
                if (bounds[i] < 0)
                    throw new ArgumentException($"Client metric '{metricName}': bound {i} is negative; histogram samples are non-negative.");
                if (i > 0 && bounds[i] <= bounds[i - 1])
                    throw new ArgumentException($"Client metric '{metricName}': bounds must be strictly ascending.");
            }
        }
    }
}
