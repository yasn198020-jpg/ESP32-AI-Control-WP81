using System;
using System.Collections.Generic;
using System.Linq;

namespace ESP32AIControl.UWP
{
    /// <summary>
    /// Reduces a fully collected History Sync batch to each series' configured
    /// sampling cadence. It is pure: it never changes timestamps, writes storage,
    /// or removes records from the staging input.
    /// </summary>
    internal static class HistorySyncPointReducer
    {
        public static IList<T> Select<T>(
            IEnumerable<T> points,
            Func<T, long> timestamp,
            Func<T, string> seriesKey,
            Func<T, long> intervalMs,
            Func<string, long?> initialAnchor = null)
        {
            if (points == null) return new List<T>();
            if (timestamp == null) throw new ArgumentNullException(nameof(timestamp));
            if (seriesKey == null) throw new ArgumentNullException(nameof(seriesKey));
            if (intervalMs == null) throw new ArgumentNullException(nameof(intervalMs));

            var selected = new List<T>();
            foreach (var group in points.Select((point, index) => new { point, index })
                .GroupBy(x => seriesKey(x.point) ?? String.Empty)
                .OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                var ordered = group.OrderBy(x => timestamp(x.point)).ThenBy(x => x.index).ToList();
                if (ordered.Count == 0) continue;

                int cursor = 0;
                long? savedAnchor = initialAnchor == null ? (long?)null : initialAnchor(group.Key);
                long anchor = savedAnchor ?? timestamp(ordered[0].point);
                if (!savedAnchor.HasValue)
                {
                    selected.Add(ordered[0].point);
                    cursor = 1;
                }

                while (cursor < ordered.Count)
                {
                    long cadence = Math.Max(1000L, intervalMs(ordered[cursor].point));
                    long tolerance = cadence / 5L;
                    long expected = anchor + cadence;
                    long lower = expected - tolerance;
                    long upper = expected + tolerance;

                    int inWindow = -1;
                    long bestDistance = Int64.MaxValue;
                    int scan = cursor;
                    while (scan < ordered.Count && timestamp(ordered[scan].point) <= upper)
                    {
                        long candidateTime = timestamp(ordered[scan].point);
                        if (candidateTime >= lower)
                        {
                            long distance = Math.Abs(candidateTime - expected);
                            if (distance < bestDistance ||
                                (distance == bestDistance && inWindow >= 0 &&
                                 candidateTime < timestamp(ordered[inWindow].point)))
                            {
                                inWindow = scan;
                                bestDistance = distance;
                            }
                        }
                        scan++;
                    }

                    // An empty tolerance window must not discard the rest of the
                    // timeline: retain the first sample after the missed window.
                    int chosen = inWindow;
                    if (chosen < 0)
                    {
                        int later = cursor;
                        while (later < ordered.Count && timestamp(ordered[later].point) < lower) later++;
                        if (later < ordered.Count) chosen = later;
                    }
                    if (chosen < 0) break;

                    selected.Add(ordered[chosen].point);
                    anchor = timestamp(ordered[chosen].point);
                    cursor = chosen + 1;
                }
            }

            return selected.OrderBy(timestamp).ThenBy(x => seriesKey(x), StringComparer.Ordinal).ToList();
        }
    }
}
