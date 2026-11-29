using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ESP32AIControl.UWP.Core.Marfa
{
    public sealed class StoredScenarioDeviation
    {
        public string ScenarioId { get; set; }
        public string ScenarioTitle { get; set; }
        public string DeviceId { get; set; }
        public int RuleIndex { get; set; }
        public string WidgetId { get; set; }
        public string Expected { get; set; }
        public string Actual { get; set; }
        public string Condition { get; set; }
        public long SinceUnixMs { get; set; }
        public string Message
        {
            get
            {
                return "По сценарию «" + ScenarioTitle + "» при условии " + Condition +
                    " элемент " + WidgetId + " должен иметь значение " + Expected +
                    ", но сейчас " + Actual + ".";
            }
        }
    }

    /// <summary>
    /// Evaluates stored DSL scenarios against live device snapshots and tracks
    /// persistent deviations. It is platform-neutral; the page owns toast UI.
    /// </summary>
    public sealed class StoredScenarioMonitor
    {
        private sealed class Pending
        {
            public StoredScenarioDeviation Deviation;
            public long FirstSeenUnixMs;
        }
        private sealed class CompiledScenario
        {
            public StoredDeviceScenario Stored;
            public DeviceScenarioModel Model;
            public IList<string> Ids;
        }

        private const long GraceMs = 4000L;
        private const long RepeatMs = 10L * 60L * 1000L;
        private readonly StoredDeviceScenarioStore store;
        private readonly object gate = new object();
        private readonly Dictionary<string, Pending> active = new Dictionary<string, Pending>(StringComparer.Ordinal);
        private readonly Dictionary<string, long> notifiedAt = new Dictionary<string, long>(StringComparer.Ordinal);
        private IList<CompiledScenario> compiledIndex = new List<CompiledScenario>();
        private long compiledRevision = -1;

        public StoredScenarioMonitor(StoredDeviceScenarioStore scenarioStore)
        {
            store = scenarioStore;
        }

        private void RefreshModels()
        {
            long currentRevision = store.Revision;
            lock (gate)
            {
                if (compiledRevision == currentRevision) return;
                var compiled = new List<CompiledScenario>();
                foreach (var stored in store.GetAll())
                {
                    var parsed = IoTScenarioParser.Parse(stored.Source ?? "");
                    if (parsed.Errors.Count > 0) continue;
                    var model = IoTScenarioSemanticAnalyzer.Analyze(parsed);
                    if (model.ParserErrors.Count > 0) continue;
                    compiled.Add(new CompiledScenario {
                        Stored = stored, Model = model,
                        Ids = (stored.SensorIds ?? new List<string>()).Concat(model.Identifiers)
                            .Distinct(StringComparer.Ordinal).ToList()
                    });
                }
                compiledIndex = compiled;
                compiledRevision = currentRevision;
                MarfaCoreDiagnostics.Log("MARFA scenario index compiled: scenarios=" + compiled.Count + " revision=" + currentRevision);
            }
        }

        public IList<StoredScenarioDeviation> Snapshot()
        {
            lock (gate) return active.Values.Select(x => x.Deviation).OrderByDescending(x => x.SinceUnixMs).ToList();
        }

        public IList<StoredScenarioDeviation> OnDevicesUpdated(IList<MarfaDevice> devices)
        {
            devices = devices ?? new List<MarfaDevice>();
            RefreshModels();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var notify = new List<StoredScenarioDeviation>();
            var all = devices.SelectMany(d => (d.Widgets ?? new List<MarfaWidgetState>())
                .Where(w => w != null).Select(w => new { Device = d, Widget = w })).ToList();

            lock (gate)
            {
                foreach (var compiled in compiledIndex.Where(x => x.Stored.Enabled))
                {
                    var stored = compiled.Stored;
                    var model = compiled.Model;
                    var ids = compiled.Ids;
                    var variables = new Dictionary<string, string>(StringComparer.Ordinal);
                    bool inventoryReady = true;
                    foreach (var id in ids)
                    {
                        var matches = all.Where(x => String.Equals(x.Widget.Id, id, StringComparison.Ordinal)).ToList();
                        if (matches.Count != 1 || !matches[0].Device.Online)
                        {
                            inventoryReady = false;
                            break;
                        }
                        variables[id] = matches[0].Widget.Value ?? "";
                    }
                    if (!inventoryReady) continue;
                    var context = new IoTScenarioEvaluationContext { Variables = variables };

                    foreach (var rule in model.Rules)
                    {
                        if (!IoTScenarioEvaluator.IsTruthy(IoTScenarioEvaluator.Evaluate(rule.Condition.Expression, context)))
                            continue;

                        foreach (var action in rule.Actions)
                        {
                            var targets = all.Where(x => String.Equals(x.Widget.Id, action.TargetId, StringComparison.Ordinal)).ToList();
                            if (targets.Count != 1 || !targets[0].Device.Online) continue;
                            var expected = ComparableText(IoTScenarioEvaluator.Evaluate(action.Expression, context));
                            if (expected == null) continue;
                            string actual = (targets[0].Widget.Value ?? "").Trim();
                            if (Equivalent(actual, expected)) continue;

                            string key = stored.Id + "/" + rule.Index + "/" + targets[0].Widget.Id + "/" + expected;
                            seen.Add(key);
                            Pending previous;
                            if (!active.TryGetValue(key, out previous))
                            {
                                previous = new Pending
                                {
                                    FirstSeenUnixMs = now,
                                    Deviation = new StoredScenarioDeviation
                                    {
                                        ScenarioId = stored.Id,
                                        ScenarioTitle = stored.Title,
                                        DeviceId = targets[0].Device.Id,
                                        RuleIndex = rule.Index,
                                        WidgetId = targets[0].Widget.Id,
                                        Expected = expected,
                                        Actual = String.IsNullOrWhiteSpace(actual) ? "неизвестно" : actual,
                                        Condition = rule.Condition.Rendered,
                                        SinceUnixMs = now
                                    }
                                };
                                active[key] = previous;
                            }
                            else
                            {
                                previous.Deviation.Actual = String.IsNullOrWhiteSpace(actual) ? "неизвестно" : actual;
                            }

                            if (now - previous.FirstSeenUnixMs >= GraceMs)
                            {
                                long last;
                                if (!notifiedAt.TryGetValue(key, out last) || now - last >= RepeatMs)
                                {
                                    notifiedAt[key] = now;
                                    notify.Add(previous.Deviation);
                                    MarfaCoreDiagnostics.Log("MARFA scenario deviation: " + previous.Deviation.Message);
                                }
                            }
                        }
                    }
                }

                foreach (var key in active.Keys.Where(x => !seen.Contains(x)).ToList())
                {
                    active.Remove(key);
                    notifiedAt.Remove(key);
                }
            }

            return notify;
        }

        internal static string ComparableText(IoTValue value)
        {
            var number = value as IoTValue.Number;
            if (number != null) return number.Value.ToString("0.################", CultureInfo.InvariantCulture);
            var text = value as IoTValue.Text;
            if (text != null) return text.Value;
            var boolean = value as IoTValue.BooleanValue;
            // Android DeviceScenarioManager.asComparableText() maps boolean
            // values to the ESP32 widget wire representation.
            if (boolean != null) return boolean.Value ? "1" : "0";
            return null;
        }

        private static bool Equivalent(string actual, string expected)
        {
            double a, b;
            string left = (actual ?? "").Trim().Replace(',', '.');
            string right = (expected ?? "").Trim().Replace(',', '.');
            if (Double.TryParse(left, NumberStyles.Any, CultureInfo.InvariantCulture, out a) &&
                Double.TryParse(right, NumberStyles.Any, CultureInfo.InvariantCulture, out b))
                return Math.Abs(a - b) < 0.000001;
            return String.Equals((actual ?? "").Trim(), (expected ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }
}
