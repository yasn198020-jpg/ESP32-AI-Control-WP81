using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Windows.Storage;

namespace ESP32AIControl.UWP.Core.Marfa
{
    /// <summary>UWP persistence adapter for the platform-neutral Android Marfa scenario model.</summary>
    public sealed class StoredDeviceScenarioStore
    {
        private const string Key = "marfa_device_scenarios_v1";
        private const string FileName = "marfa-device-scenarios.json";
        private const string BackupFileName = "marfa-device-scenarios.json.bak";
        private readonly object gate = new object();
        private List<StoredDeviceScenario> items;
        private long revision;
        private bool loadFailed;
        private bool primaryWasInvalid;
        public long Revision { get { lock (gate) return revision; } }

        public StoredDeviceScenarioStore() { LoadLocked(); }

        public IList<StoredDeviceScenario> GetAll()
        {
            lock (gate) return items.Select(Clone).ToList();
        }

        public StoredDeviceScenario FindBySource(string source)
        {
            string normalized = IoTManagerJsonImporter.NormalizeScenarioSource(source);
            if (String.IsNullOrWhiteSpace(normalized)) return null;
            lock (gate)
            {
                var match = items.FirstOrDefault(x =>
                    IoTManagerJsonImporter.SameScenarioSource(x.Source, normalized));
                return match == null ? null : Clone(match);
            }
        }

        public bool Save(StoredDeviceScenario scenario)
        {
            if (scenario == null) throw new ArgumentNullException("scenario");
            if (String.IsNullOrWhiteSpace(scenario.Title)) throw new ArgumentException("Название сценария не задано.");
            lock (gate)
            {
                if (loadFailed) return false;
                var next = items.Select(Clone).ToList();
                int index = next.FindIndex(x => x.Id == scenario.Id);
                var duplicateSource = next.FirstOrDefault(x =>
                    !String.Equals(x.Id, scenario.Id, StringComparison.Ordinal) &&
                    IoTManagerJsonImporter.SameScenarioSource(x.Source, scenario.Source));
                if (duplicateSource != null) return false;
                if (index < 0) next.Add(Clone(scenario)); else next[index] = Clone(scenario);
                if (!PersistLocked(next)) return false;
                items = next;
                revision++;
                return true;
            }
        }

        public bool SetEnabled(string id, bool enabled)
        {
            lock (gate)
            {
                if (loadFailed) return false;
                var item = items.FirstOrDefault(x => String.Equals(x.Id, id, StringComparison.Ordinal));
                if (item == null) return false;
                if (item.Enabled == enabled) return true;
                var next = items.Select(Clone).ToList();
                var updated = next.First(x => String.Equals(x.Id, id, StringComparison.Ordinal));
                updated.Enabled = enabled;
                if (!PersistLocked(next)) return false;
                items = next;
                revision++;
                return true;
            }
        }

        public bool Delete(string id)
        {
            lock (gate)
            {
                if (loadFailed) return false;
                var next = items.Select(Clone).ToList();
                int count = next.RemoveAll(x => String.Equals(x.Id, id, StringComparison.Ordinal));
                if (count == 0) return false;
                if (!PersistLocked(next)) return false;
                items = next;
                revision++;
                return true;
            }
        }

        private void LoadLocked()
        {
            lock (gate)
            {
                string path = Path.Combine(ApplicationData.Current.LocalFolder.Path, FileName);
                string backupPath = Path.Combine(ApplicationData.Current.LocalFolder.Path, BackupFileName);
                bool primaryExists = File.Exists(path);

                if (primaryExists)
                {
                    try
                    {
                        items = ParseScenarioList(File.ReadAllText(path, Encoding.UTF8), "primary");
                        loadFailed = false;
                        return;
                    }
                    catch (Exception ex)
                    {
                        primaryWasInvalid = true;
                        MarfaCoreDiagnostics.Log("Scenario store primary file is invalid; trying backup: " + ex.Message);
                    }
                }

                if (File.Exists(backupPath))
                {
                    try
                    {
                        var recovered = ParseScenarioList(File.ReadAllText(backupPath, Encoding.UTF8), "backup");
                        if (!RestorePrimaryFromBackup(path, backupPath))
                        {
                            items = recovered;
                            loadFailed = true;
                            MarfaCoreDiagnostics.Log("Scenario store backup parsed but primary restore failed; writes disabled to protect backup.");
                            return;
                        }
                        items = recovered;
                        loadFailed = false;
                        primaryWasInvalid = false;
                        MarfaCoreDiagnostics.Log("Scenario store recovered " + items.Count + " definitions from backup.");
                        return;
                    }
                    catch (Exception ex)
                    {
                        MarfaCoreDiagnostics.Log("Scenario store backup is invalid: " + ex.Message);
                    }
                }

                bool legacyDataPresent = false;
                try
                {
                    object raw;
                    string legacy = ApplicationData.Current.LocalSettings.Values.TryGetValue(Key, out raw)
                        ? Convert.ToString(raw) : "";
                    legacyDataPresent = !String.IsNullOrWhiteSpace(legacy);
                    if (legacyDataPresent)
                    {
                        items = ParseScenarioList(legacy, "legacy");
                        if (!PersistLocked(items))
                        {
                            loadFailed = true;
                            MarfaCoreDiagnostics.Log("Scenario store legacy migration deferred; legacy settings retained and writes disabled.");
                            return;
                        }
                        ApplicationData.Current.LocalSettings.Values.Remove(Key);
                        loadFailed = false;
                        MarfaCoreDiagnostics.Log("Scenario store migrated " + items.Count + " definitions from LocalSettings.");
                        return;
                    }
                }
                catch (Exception ex)
                {
                    MarfaCoreDiagnostics.Log("Scenario store legacy data is invalid: " + ex.Message);
                }

                if (primaryExists || File.Exists(backupPath) || legacyDataPresent)
                {
                    items = new List<StoredDeviceScenario>();
                    loadFailed = true;
                    MarfaCoreDiagnostics.Log("Scenario store primary and backup are unreadable; writes disabled to protect scenario definitions.");
                    return;
                }

                items = new List<StoredDeviceScenario>();
                loadFailed = false;
            }
        }

        private static List<StoredDeviceScenario> ParseScenarioList(string json, string source)
        {
            if (String.IsNullOrWhiteSpace(json))
                throw new InvalidDataException("Scenario JSON is empty.");
            var loaded = JsonConvert.DeserializeObject<List<StoredDeviceScenario>>(json);
            if (loaded == null)
                throw new InvalidDataException("Scenario JSON root is null.");

            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in loaded)
            {
                if (item == null)
                    throw new InvalidDataException("Scenario list contains a null item.");
                if (String.IsNullOrWhiteSpace(item.Id) ||
                    String.IsNullOrWhiteSpace(item.Title) ||
                    String.IsNullOrWhiteSpace(item.Source))
                    throw new InvalidDataException("Scenario list contains an item without id, title or source.");
                if (!ids.Add(item.Id))
                    throw new InvalidDataException("Scenario list contains duplicate id: " + item.Id);
                item.Title = item.Title.Trim();
                item.SensorIds = (item.SensorIds ?? new List<string>())
                    .Where(x => !String.IsNullOrWhiteSpace(x))
                    .Select(x => x.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
            }
            return loaded;
        }

        private static bool RestorePrimaryFromBackup(string path, string backupPath)
        {
            string tempPath = path + ".restore.tmp";
            try
            {
                File.Copy(backupPath, tempPath, true);
                if (File.Exists(path))
                    File.Replace(tempPath, path, null);
                else
                    File.Move(tempPath, path);
                return true;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                MarfaCoreDiagnostics.Log("Scenario store backup restore failed: " + ex.Message);
                return false;
            }
        }

        private bool PersistLocked(IList<StoredDeviceScenario> value)
        {
            string path = Path.Combine(ApplicationData.Current.LocalFolder.Path, FileName);
            string backupPath = Path.Combine(ApplicationData.Current.LocalFolder.Path, BackupFileName);
            string tempPath = path + ".tmp";
            try
            {
                // Validate and serialize before touching either durable copy.
                string json = JsonConvert.SerializeObject(value);
                ParseScenarioList(json, "candidate");
                File.WriteAllText(tempPath, json, new UTF8Encoding(false));

                if (File.Exists(path))
                {
                    // Keep the last known-good primary as backup before replacing it.
                    // If the copy fails, the current primary remains untouched.
                    if (!primaryWasInvalid)
                        File.Copy(path, backupPath, true);
                    File.Replace(tempPath, path, null);
                    primaryWasInvalid = false;
                }
                else
                {
                    File.Move(tempPath, path);
                }
                return true;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                MarfaCoreDiagnostics.Log("Scenario store save failed; previous data retained: " + ex.Message);
                return false;
            }
        }

        private static StoredDeviceScenario Clone(StoredDeviceScenario x)
        {
            return new StoredDeviceScenario
            {
                Id = x.Id, Title = x.Title, Source = x.Source,
                SensorIds = (x.SensorIds ?? new List<string>()).ToList(), Enabled = x.Enabled
            };
        }
    }

    /// <summary>
    /// Conservative scenario-aware candidate refinement. It only narrows a
    /// shortlist when a single candidate is explicitly referenced by an
    /// enabled, successfully parsed stored scenario.
    /// </summary>
    public sealed class StoredScenarioAdvisor : IMarfaScenarioAdvisor
    {
        private readonly StoredDeviceScenarioStore store;
        private readonly object cacheGate = new object();
        private IList<Tuple<StoredDeviceScenario, DeviceScenarioModel>> cachedModels = new List<Tuple<StoredDeviceScenario, DeviceScenarioModel>>();
        private long cachedRevision = -1;
        public StoredScenarioAdvisor(StoredDeviceScenarioStore scenarioStore) { store = scenarioStore; }

        private IList<Tuple<StoredDeviceScenario, DeviceScenarioModel>> GetModels()
        {
            long revision = store.Revision;
            lock (cacheGate)
            {
                if (cachedRevision == revision) return cachedModels;
                cachedModels = store.GetAll().Where(x => x.Enabled)
                    .Select(x => new { Stored = x, Parsed = IoTScenarioParser.Parse(x.Source ?? "") })
                    .Where(x => x.Parsed.Errors.Count == 0)
                    .Select(x => new { x.Stored, Model = IoTScenarioSemanticAnalyzer.Analyze(x.Parsed) })
                    .Where(x => x.Model.ParserErrors.Count == 0)
                    .Select(x => Tuple.Create(x.Stored, x.Model)).ToList();
                cachedRevision = revision;
                return cachedModels;
            }
        }

        public IList<string> RefineControlCandidatesBeforeClarification(
            IList<string> candidateIds, string desiredValue, IList<MarfaDevice> devices)
        {
            if (candidateIds == null || candidateIds.Count < 2 || store == null)
                return candidateIds ?? new List<string>();
            devices = devices ?? new List<MarfaDevice>();

            var models = GetModels();
            if (models.Count == 0) return candidateIds;

            var actionTargets = new HashSet<string>(
                models.SelectMany(x => x.Item2.Rules).SelectMany(x => x.Actions).Select(x => x.TargetId),
                StringComparer.OrdinalIgnoreCase);
            var conditionIds = new HashSet<string>(
                models.SelectMany(x => x.Item2.Rules).SelectMany(x => x.Condition.Identifiers),
                StringComparer.OrdinalIgnoreCase);
            var stateIds = new HashSet<string>(actionTargets, StringComparer.OrdinalIgnoreCase);
            stateIds.IntersectWith(conditionIds);
            var controllableIds = new HashSet<string>(
                devices.SelectMany(d => d.Widgets ?? new List<MarfaWidgetState>())
                    .Where(IsControllable).Select(w => w.Id),
                StringComparer.OrdinalIgnoreCase);
            var shortlist = new HashSet<string>(candidateIds, StringComparer.OrdinalIgnoreCase);
            var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var candidate in candidateIds)
            {
                bool referenced = models.Any(x => x.Item2.Identifiers.Contains(candidate));
                bool graphController = models.Any(x => x.Item2.Rules.Any(rule =>
                    Same(Normalize(FindEquality(rule.Condition.Expression, candidate)), Normalize(desiredValue)) &&
                    rule.Actions.Any(action => !Same(action.TargetId, candidate) && stateIds.Contains(action.TargetId))));
                if (referenced && !actionTargets.Contains(candidate) && !graphController)
                {
                    removed.Add(candidate);
                    continue;
                }

                bool graphActuator = models.Any(x => x.Item2.Rules.Any(rule =>
                    rule.Actions.Any(action => Same(action.TargetId, candidate)) &&
                    shortlist.Any(logicalId => !Same(logicalId, candidate) &&
                        controllableIds.Contains(logicalId) &&
                        Same(Normalize(FindEquality(rule.Condition.Expression, logicalId)), Normalize(desiredValue)))));
                if (graphActuator) removed.Add(candidate);
            }

            var refined = candidateIds.Where(x => !removed.Contains(x)).ToList();
            if (refined.Count == 0) refined = candidateIds.ToList();

            foreach (var candidate in refined)
            {
                var match = devices.SelectMany(d => (d.Widgets ?? new List<MarfaWidgetState>())
                    .Where(w => Same(w.Id, candidate)).Select(w => new { Device = d, Widget = w })).ToList();
                if (match.Count != 1) continue;
                var action = new LocalCommandActionItem {
                    DeviceId = match[0].Device.Id, WidgetId = candidate, Value = desiredValue
                };
                var plan = IoTScenarioCommandPlanner.Plan(new List<LocalCommandActionItem> { action }, devices, store.GetAll());
                MarfaCoreDiagnostics.Log("MARFA pre-clarify scenario candidate=" + candidate +
                    " actions=" + String.Join(",", (plan.Actions ?? new List<LocalCommandActionItem>()).Select(x => x.WidgetId + "=" + x.Value)) +
                    " prerequisites=" + String.Join(",", (plan.Prerequisites ?? new List<ScenarioPrerequisite>()).Select(x => x.WidgetId + "=" + x.Value)) +
                    " blocked=" + (plan.BlockedReason ?? ""));
            }

            MarfaCoreDiagnostics.Log("MARFA scenario candidate roles: actionTargets=" + actionTargets.Count +
                " conditionIds=" + conditionIds.Count + " stateIds=" + stateIds.Count +
                " removed=" + String.Join(",", removed));
            return refined;
        }

        private static bool IsControllable(MarfaWidgetState widget)
        {
            return widget != null && (widget.Type == MarfaWidgetType.TOGGLE ||
                widget.Type == MarfaWidgetType.BUTTON || widget.Type == MarfaWidgetType.INPUT);
        }

        private static string FindEquality(IoTExpr expression, string widgetId)
        {
            var binary = expression as IoTExpr.Binary;
            if (binary != null)
            {
                if (binary.Operator == "==")
                {
                    var left = binary.Left as IoTExpr.Variable;
                    var right = binary.Right as IoTExpr.Variable;
                    if (left != null && Same(left.Name, widgetId)) return Literal(binary.Right);
                    if (right != null && Same(right.Name, widgetId)) return Literal(binary.Left);
                }
                return FindEquality(binary.Left, widgetId) ?? FindEquality(binary.Right, widgetId);
            }
            var unary = expression as IoTExpr.Unary;
            return unary == null ? null : FindEquality(unary.Expression, widgetId);
        }

        private static string Literal(IoTExpr expression)
        {
            var number = expression as IoTExpr.NumberLiteral;
            if (number != null) return number.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var text = expression as IoTExpr.StringLiteral;
            return text == null ? null : text.Value;
        }

        private static string Normalize(string value)
        {
            double number;
            string text = (value ?? "").Trim().Replace(',', '.');
            if (Double.TryParse(text, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out number))
                return number.ToString("0.################", System.Globalization.CultureInfo.InvariantCulture);
            return text.ToLowerInvariant();
        }

        private static bool Same(string left, string right)
        {
            return String.Equals(left ?? "", right ?? "", StringComparison.OrdinalIgnoreCase);
        }
    }
}