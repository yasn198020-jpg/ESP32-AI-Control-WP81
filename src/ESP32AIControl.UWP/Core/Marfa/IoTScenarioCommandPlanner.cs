using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ESP32AIControl.UWP.Core.Marfa
{
    /// <summary>
    /// Scenario-aware command planner. Resolves only unique element IDs and
    /// derives safe, controllable equality prerequisites before a logical write.
    /// It never sends MQTT commands itself.
    /// </summary>
    public static class IoTScenarioCommandPlanner
    {
        private sealed class Requirement
        {
            public string WidgetId;
            public string Value;
        }
        private sealed class WidgetEntry
        {
            public MarfaDevice Device;
            public MarfaWidgetState Widget;
        }

        private sealed class ChainResult
        {
            public IList<LocalCommandActionItem> Actions;
            public IList<string> ControllableDependencies;
        }

        public static ScenarioCommandPlan Plan(
            IList<LocalCommandActionItem> baseActions,
            IList<MarfaDevice> devices,
            IList<StoredDeviceScenario> storedScenarios)
        {
            baseActions = baseActions ?? new List<LocalCommandActionItem>();
            devices = devices ?? new List<MarfaDevice>();
            storedScenarios = storedScenarios ?? new List<StoredDeviceScenario>();
            if (baseActions.Count == 0)
                return new ScenarioCommandPlan { Actions = new List<LocalCommandActionItem>() };

            var plans = new List<ScenarioCommandPlan>();
            foreach (var action in baseActions)
                plans.Add(PlanOne(action, devices, storedScenarios));

            var blocked = plans.FirstOrDefault(x => !String.IsNullOrWhiteSpace(x.BlockedReason));
            if (blocked != null)
                return new ScenarioCommandPlan
                {
                    Actions = plans.SelectMany(x => x.Actions ?? new List<LocalCommandActionItem>())
                        .GroupBy(Key).Select(x => x.First()).ToList(),
                    Prerequisites = plans.SelectMany(x => x.Prerequisites ?? new List<ScenarioPrerequisite>())
                        .GroupBy(Key).Select(x => x.First()).ToList(),
                    BlockedReason = blocked.BlockedReason
                };

            return new ScenarioCommandPlan
            {
                Actions = plans.SelectMany(x => x.Actions ?? new List<LocalCommandActionItem>())
                    .GroupBy(Key).Select(x => x.First()).ToList(),
                Prerequisites = plans.SelectMany(x => x.Prerequisites ?? new List<ScenarioPrerequisite>())
                    .GroupBy(Key).Select(x => x.First()).ToList()
            };
        }

        private static ScenarioCommandPlan PlanOne(
            LocalCommandActionItem requested,
            IList<MarfaDevice> devices,
            IList<StoredDeviceScenario> storedScenarios)
        {
            var baseActions = new List<LocalCommandActionItem> { requested };
            if (requested == null || String.IsNullOrWhiteSpace(requested.WidgetId))
                return new ScenarioCommandPlan { Actions = baseActions, BlockedReason = "Не задан ID элемента команды." };

            var allWidgets = devices.SelectMany(d => (d.Widgets ?? new List<MarfaWidgetState>())
                .Where(w => w != null).Select(w => new WidgetEntry { Device = d, Widget = w })).ToList();
            var targetMatches = allWidgets.Where(x => Same(x.Widget.Id, requested.WidgetId)).ToList();
            if (targetMatches.Count != 1)
                return new ScenarioCommandPlan
                {
                    Actions = baseActions,
                    BlockedReason = targetMatches.Count == 0
                        ? "Элемент с ID «" + requested.WidgetId + "» не найден."
                        : "ID элемента «" + requested.WidgetId + "» найден на нескольких ESP. Команда остановлена из соображений безопасности."
                };

            var parsedModels = storedScenarios.Where(x => x != null && x.Enabled)
                .Select(x => new { Stored = x, Parsed = IoTScenarioParser.Parse(x.Source ?? "") })
                .Where(x => x.Parsed.Errors.Count == 0)
                .Select(x => new { x.Stored, Model = IoTScenarioSemanticAnalyzer.Analyze(x.Parsed) })
                .Where(x => x.Model.ParserErrors.Count == 0)
                .ToList();

            var parsedPairs = parsedModels.Select(x => Tuple.Create(x.Stored, x.Model)).ToList();
            var logicalTarget = ResolveLogicalTargetFromActuator(requested.WidgetId, requested.Value, allWidgets, parsedPairs);
            if (logicalTarget != null && String.IsNullOrWhiteSpace(logicalTarget.Item1))
                return new ScenarioCommandPlan { Actions = baseActions,
                    BlockedReason = "Сценарий связывает физический элемент с несколькими логическими состояниями. Нельзя безопасно выбрать цель." };
            if (logicalTarget != null && !Same(logicalTarget.Item1, requested.WidgetId))
            {
                var logicalMatches = allWidgets.Where(x => Same(x.Widget.Id, logicalTarget.Item1)).ToList();
                if (logicalMatches.Count != 1)
                    return new ScenarioCommandPlan { Actions = baseActions,
                        BlockedReason = "Логическое состояние «" + logicalTarget.Item1 + "» неоднозначно. Команда не отправлена." };
                requested = new LocalCommandActionItem {
                    DeviceId = logicalMatches[0].Device.Id,
                    WidgetId = logicalTarget.Item1,
                    Value = logicalTarget.Item2
                };
                baseActions = new List<LocalCommandActionItem> { requested };
                targetMatches = logicalMatches;
                MarfaCoreDiagnostics.Log("MARFA reverse actuator resolution: " + logicalTarget.Item1 + "=" + logicalTarget.Item2);
            }

            var matching = parsedModels.Where(x =>
                (x.Stored.SensorIds ?? new List<string>()).Concat(x.Model.Identifiers)
                    .Any(id => Same(id, requested.WidgetId)))
                .Where(x => (x.Stored.SensorIds ?? new List<string>()).Concat(x.Model.Identifiers)
                    .Any(id => allWidgets.Any(w => Same(w.Widget.Id, id) && Same(w.Device.Id, targetMatches[0].Device.Id))))
                .ToList();

            if (matching.Count == 0)
                return new ScenarioCommandPlan { Actions = baseActions };

            if (matching.Count > 1)
                return new ScenarioCommandPlan
                {
                    Actions = baseActions,
                    BlockedReason = "Для элемента «" + requested.WidgetId + "» подходят несколько сохранённых сценариев. Нельзя безопасно выбрать дерево управления."
                };

            var selected = matching[0];
            var identifiers = (selected.Stored.SensorIds ?? new List<string>())
                .Concat(selected.Model.Identifiers).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var resolved = new Dictionary<string, Tuple<MarfaDevice, MarfaWidgetState>>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in identifiers)
            {
                var found = allWidgets.Where(x => Same(x.Widget.Id, id)).ToList();
                if (found.Count > 1)
                    return new ScenarioCommandPlan { Actions = baseActions,
                        BlockedReason = "Сценарий содержит неоднозначный ID элемента «" + id + "»." };
                if (found.Count == 1) resolved[id] = Tuple.Create(found[0].Device, found[0].Widget);
            }

            string effectiveTargetId = requested.WidgetId;
            string effectiveDesiredValue = requested.Value ?? "1";
            var reverseCandidates = selected.Model.Rules.SelectMany(rule =>
            {
                bool writesRequestedActuator = rule.Actions.Any(a =>
                    Same(a.TargetId, requested.WidgetId) && ValueMatches(a.Expression, requested.Value, new IoTScenarioEvaluationContext()));
                if (!writesRequestedActuator) return new List<Tuple<string, string>>();
                return rule.Actions.Where(a => !Same(a.TargetId, requested.WidgetId))
                    .Select(a => new { Action = a, Value = EvaluateText(a.Expression, new IoTScenarioEvaluationContext()) })
                    .Where(x => x.Value != null && (Equivalent(x.Value, "0") || Equivalent(x.Value, "1")))
                    .Where(x => FindEquality(rule.Condition.Expression, x.Action.TargetId) != null)
                    .Where(x => resolved.ContainsKey(x.Action.TargetId) &&
                        Same(resolved[x.Action.TargetId].Item1.Id, targetMatches[0].Device.Id) &&
                        IsControllable(resolved[x.Action.TargetId].Item2) &&
                        !IsActuatorWidget(resolved[x.Action.TargetId].Item2, x.Value))
                    .Select(x => Tuple.Create(x.Action.TargetId, x.Value)).ToList();
            }).Distinct().ToList();

            if (reverseCandidates.Count == 1)
            {
                effectiveTargetId = reverseCandidates[0].Item1;
                effectiveDesiredValue = reverseCandidates[0].Item2;
                var logical = resolved[effectiveTargetId];
                baseActions = new List<LocalCommandActionItem>
                {
                    new LocalCommandActionItem { DeviceId = logical.Item1.Id, WidgetId = effectiveTargetId, Value = effectiveDesiredValue }
                };
                MarfaCoreDiagnostics.Log("MARFA scenario reverse-resolved actuator " + requested.WidgetId +
                    " to logical state " + effectiveTargetId + "=" + effectiveDesiredValue);
            }

            var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in resolved) variables[pair.Key] = pair.Value.Item2.Value ?? "";
            var context = new IoTScenarioEvaluationContext { Variables = variables };

            var manualModePlan = BuildLinkedManualModePlan(
                selected.Model, resolved, effectiveTargetId, effectiveDesiredValue,
                targetMatches[0].Device.Id, baseActions);
            if (manualModePlan != null) return manualModePlan;

            var modeFallbackPlan = BuildModeFallbackPlan(
                selected.Model, resolved, effectiveTargetId, effectiveDesiredValue,
                targetMatches[0].Device.Id, baseActions, devices);
            if (modeFallbackPlan != null) return modeFallbackPlan;

            var reversePlanCandidates = BuildReverseActuatorPlans(
                selected.Model, resolved, effectiveTargetId, effectiveDesiredValue,
                targetMatches[0].Device.Id, context);

            var relevantRules = selected.Model.Rules.Where(rule =>
                rule.Actions.Any(a => Same(a.TargetId, effectiveTargetId) &&
                    ValueMatches(a.Expression, effectiveDesiredValue, context)) ||
                (rule.Condition.Identifiers.Contains(effectiveTargetId) &&
                    rule.Actions.Any(a => !Same(a.TargetId, effectiveTargetId)))).ToList();
            if (relevantRules.Count == 0 && reversePlanCandidates.Count == 0)
                return new ScenarioCommandPlan { Actions = baseActions };

            var candidatePlans = new List<List<Requirement>>();
            foreach (var rule in relevantRules)
            {
                var condition = RemoveEquality(rule.Condition.Expression, effectiveTargetId);
                var modeRequirement = FindAutomaticModeRequirement(condition, resolved);
                if (modeRequirement != null &&
                    Same(resolved[modeRequirement.WidgetId].Item1.Id, targetMatches[0].Device.Id) &&
                    IsOnlyModeGate(condition, modeRequirement.WidgetId))
                {
                    var currentMode = resolved[modeRequirement.WidgetId].Item2.Value;
                    candidatePlans.Add(Equivalent(currentMode, "1")
                        ? new List<Requirement>()
                        : new List<Requirement> { modeRequirement });
                    continue;
                }

                if (IoTScenarioEvaluator.IsTruthy(IoTScenarioEvaluator.Evaluate(condition, context)))
                {
                    candidatePlans.Add(new List<Requirement>());
                    continue;
                }

                var validCandidates = new List<List<Requirement>>();
                foreach (var candidate in Derive(condition, context, resolved))
                {
                    var simulated = new Dictionary<string, string>(variables, StringComparer.OrdinalIgnoreCase);
                    foreach (var requirement in candidate) simulated[requirement.WidgetId] = requirement.Value;
                    var after = new IoTScenarioEvaluationContext { Variables = simulated };
                    if (IoTScenarioEvaluator.IsTruthy(IoTScenarioEvaluator.Evaluate(condition, after)))
                        validCandidates.Add(candidate);
                }
                if (validCandidates.Count > 0)
                {
                    int cheapest = validCandidates.Min(x => x.Count);
                    candidatePlans.Add(validCandidates.First(x => x.Count == cheapest));
                }
            }

            candidatePlans.AddRange(reversePlanCandidates);
            if (candidatePlans.Count == 0)
                return new ScenarioCommandPlan { Actions = baseActions };

            var chosenPlan = ChooseUniquePlan(candidatePlans);
            if (chosenPlan == null)
                return new ScenarioCommandPlan {
                    Actions = baseActions,
                    BlockedReason = "Не удалось однозначно определить зависимость команды: найдено несколько равнозначных условий сценария."
                };

            var prerequisites = new List<ScenarioPrerequisite>();
            foreach (var requirement in chosenPlan)
            {
                Tuple<MarfaDevice, MarfaWidgetState> entry;
                if (!resolved.TryGetValue(requirement.WidgetId, out entry) || !IsControllable(entry.Item2))
                    return new ScenarioCommandPlan { Actions = baseActions,
                        BlockedReason = "Зависимость «" + requirement.WidgetId + "» нельзя безопасно изменить." };
                if (Equivalent(entry.Item2.Value, requirement.Value)) continue;
                prerequisites.Add(new ScenarioPrerequisite
                {
                    DeviceId = entry.Item1.Id,
                    WidgetId = entry.Item2.Id,
                    Value = requirement.Value,
                    Reason = "Требование сценария: " + (String.IsNullOrWhiteSpace(entry.Item2.Title) ? entry.Item2.Id : entry.Item2.Title) + " = " + requirement.Value
                });
            }

            var actions = prerequisites.Select(x => new LocalCommandActionItem
            {
                DeviceId = x.DeviceId, WidgetId = x.WidgetId, Value = x.Value
            }).Concat(baseActions).GroupBy(Key).Select(x => x.First()).ToList();

            return new ScenarioCommandPlan { Actions = actions, Prerequisites = prerequisites };
        }

        private static ScenarioCommandPlan BuildModeFallbackPlan(
            DeviceScenarioModel model,
            IDictionary<string, Tuple<MarfaDevice, MarfaWidgetState>> resolved,
            string targetWidgetId,
            string desiredValue,
            string targetDeviceId,
            IList<LocalCommandActionItem> baseActions,
            IList<MarfaDevice> devices)
        {
            var device = devices.FirstOrDefault(x => Same(x.Id, targetDeviceId));
            var modes = device == null ? new List<MarfaWidgetState>() :
                (device.Widgets ?? new List<MarfaWidgetState>()).Where(w => IsControllable(w) && IsModeWidget(w)).ToList();
            if (modes.Count != 1) return null;
            var mode = modes[0];

            bool managed = model.Rules.Any(rule => rule.Actions.Any(action =>
            {
                Tuple<MarfaDevice, MarfaWidgetState> actuator;
                if (!resolved.TryGetValue(action.TargetId, out actuator) ||
                    !Same(actuator.Item1.Id, targetDeviceId) ||
                    !IsActuatorAction(action, desiredValue, resolved)) return false;
                string stateCondition = FindEquality(rule.Condition.Expression, targetWidgetId);
                bool stateWritten = rule.Actions.Any(stateAction =>
                    Same(stateAction.TargetId, targetWidgetId) &&
                    Equivalent(LiteralText(stateAction.Expression), desiredValue));
                bool stateMatches = stateCondition != null && Equivalent(stateCondition, desiredValue);
                return stateMatches || stateWritten;
            }));
            if (!managed) return null;

            var actions = new List<LocalCommandActionItem>();
            var prerequisites = new List<ScenarioPrerequisite>();
            if (!Equivalent(mode.Value, "1"))
            {
                actions.Add(new LocalCommandActionItem { DeviceId = targetDeviceId, WidgetId = mode.Id, Value = "1" });
                prerequisites.Add(new ScenarioPrerequisite {
                    DeviceId = targetDeviceId, WidgetId = mode.Id, Value = "1",
                    Reason = "Переключить «" + (mode.Title ?? mode.Id) + "» в ручной режим"
                });
            }
            actions.AddRange(baseActions);
            return new ScenarioCommandPlan {
                Actions = actions.GroupBy(Key).Select(x => x.First()).ToList(),
                Prerequisites = prerequisites
            };
        }

        private static IList<List<Requirement>> BuildReverseActuatorPlans(
            DeviceScenarioModel model,
            IDictionary<string, Tuple<MarfaDevice, MarfaWidgetState>> resolved,
            string targetWidgetId,
            string desiredValue,
            string targetDeviceId,
            IoTScenarioEvaluationContext context)
        {
            var result = new List<List<Requirement>>();
            string targetDesired = Normalize(desiredValue);
            if (targetDesired != "0" && targetDesired != "1") return result;
            foreach (var rule in model.Rules)
            foreach (var action in rule.Actions)
            {
                if (!IsActuatorAction(action, targetDesired, resolved)) continue;
                Tuple<MarfaDevice, MarfaWidgetState> actuator;
                if (!resolved.TryGetValue(action.TargetId, out actuator) ||
                    !Same(actuator.Item1.Id, targetDeviceId)) continue;
                string targetCondition = FindEquality(rule.Condition.Expression, targetWidgetId);
                if (targetCondition == null || !Equivalent(targetCondition, targetDesired)) continue;

                var branchCondition = RemoveEquality(rule.Condition.Expression, targetWidgetId);
                var candidates = Derive(branchCondition, context, resolved);
                bool branchAlreadyActive = IoTScenarioEvaluator.IsTruthy(
                    IoTScenarioEvaluator.Evaluate(branchCondition, context));
                foreach (var candidate in candidates)
                {
                    var filtered = candidate.Where(requirement =>
                    {
                        Tuple<MarfaDevice, MarfaWidgetState> entry;
                        return resolved.TryGetValue(requirement.WidgetId, out entry) &&
                            IsControllable(entry.Item2) &&
                            !Equivalent(entry.Item2.Value, requirement.Value);
                    }).GroupBy(x => x.WidgetId + "=" + x.Value, StringComparer.OrdinalIgnoreCase)
                      .Select(x => x.First()).ToList();
                    if (filtered.Count > 0 || branchAlreadyActive) result.Add(filtered);
                }
            }
            return result;
        }

        private static bool IsActuatorAction(
            DeviceScenarioAction action,
            string desiredValue,
            IDictionary<string, Tuple<MarfaDevice, MarfaWidgetState>> resolved)
        {
            if (action == null || !Equivalent(LiteralText(action.Expression), "1")) return false;
            Tuple<MarfaDevice, MarfaWidgetState> entry;
            return resolved.TryGetValue(action.TargetId, out entry) && IsActuatorWidget(entry.Item2, desiredValue);
        }

        private static List<Requirement> ChooseUniquePlan(IList<List<Requirement>> candidates)
        {
            if (candidates == null || candidates.Count == 0) return null;
            var unique = candidates.Select(candidate => candidate
                    .GroupBy(x => x.WidgetId + "=" + x.Value, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First()).OrderBy(x => x.WidgetId, StringComparer.OrdinalIgnoreCase).ToList())
                .GroupBy(PlanKey, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
            int minCount = unique.Min(x => x.Count);
            var best = unique.Where(x => x.Count == minCount).ToList();
            return best.Count == 1 ? best[0] : null;
        }

        private static Tuple<string, string> ResolveLogicalTargetFromActuator(
            string targetWidgetId,
            string desiredValue,
            IList<WidgetEntry> allWidgets,
            IList<Tuple<StoredDeviceScenario, DeviceScenarioModel>> models)
        {
            string desired = Normalize(desiredValue);
            if (desired != "0" && desired != "1") return null;
            var byId = allWidgets.Where(x => !String.IsNullOrWhiteSpace(x.Widget.Id)).GroupBy(x => x.Widget.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            List<WidgetEntry> requestedEntries;
            if (!byId.TryGetValue(targetWidgetId, out requestedEntries) || requestedEntries.Count != 1) return null;

            var direct = new List<Tuple<string, string>>();
            foreach (var pair in models)
            foreach (var rule in pair.Item2.Rules)
            {
                bool writesRequestedActuator = rule.Actions.Any(action =>
                    Same(action.TargetId, targetWidgetId) &&
                    Equivalent(LiteralText(action.Expression), desired));
                if (!writesRequestedActuator) continue;
                foreach (var stateAction in rule.Actions.Where(action => !Same(action.TargetId, targetWidgetId)))
                {
                    string stateValue = LiteralText(stateAction.Expression);
                    if (stateValue == null || (!Equivalent(stateValue, "0") && !Equivalent(stateValue, "1"))) continue;
                    List<WidgetEntry> entries;
                    if (!byId.TryGetValue(stateAction.TargetId, out entries) || entries.Count != 1) continue;
                    var widget = entries[0].Widget;
                    if (!Same(entries[0].Device.Id, requestedEntries[0].Device.Id) ||
                        !IsControllable(widget) ||
                        FindEquality(rule.Condition.Expression, stateAction.TargetId) == null ||
                        IsActuatorWidget(widget, stateValue)) continue;
                    direct.Add(Tuple.Create(stateAction.TargetId, stateValue));
                }
            }
            var uniqueDirect = direct.GroupBy(x => x.Item1 + "=" + x.Item2, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First()).ToList();
            if (uniqueDirect.Count == 1) return uniqueDirect[0];
            if (uniqueDirect.Count > 1) return Tuple.Create("", "");

            string requestedTitle = (requestedEntries[0].Widget.Title ?? "").Trim();
            if (requestedTitle.Length == 0) return null;
            var graph = new List<Tuple<string, string>>();
            foreach (var pair in models)
            foreach (var rule in pair.Item2.Rules)
            {
                bool hasDesiredActuator = rule.Actions.Any(action =>
                    !Same(action.TargetId, targetWidgetId) &&
                    Equivalent(LiteralText(action.Expression), desired));
                if (!hasDesiredActuator) continue;
                foreach (var id in rule.Condition.Identifiers)
                {
                    if (Same(id, targetWidgetId)) continue;
                    List<WidgetEntry> entries;
                    if (!byId.TryGetValue(id, out entries) || entries.Count != 1) continue;
                    var widget = entries[0].Widget;
                    if (!Same(entries[0].Device.Id, requestedEntries[0].Device.Id) ||
                        !IsControllable(widget) ||
                        !String.Equals((widget.Title ?? "").Trim(), requestedTitle, StringComparison.OrdinalIgnoreCase) ||
                        FindEquality(rule.Condition.Expression, id) == null) continue;
                    graph.Add(Tuple.Create(id, desired));
                }
            }
            var uniqueGraph = graph.GroupBy(x => x.Item1 + "=" + x.Item2, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First()).ToList();
            return uniqueGraph.Count == 1 ? uniqueGraph[0] : uniqueGraph.Count > 1 ? Tuple.Create("", "") : null;
        }

        private static ScenarioCommandPlan BuildLinkedManualModePlan(
            DeviceScenarioModel model,
            IDictionary<string, Tuple<MarfaDevice, MarfaWidgetState>> resolved,
            string targetWidgetId,
            string desiredValue,
            string targetDeviceId,
            IList<LocalCommandActionItem> baseActions)
        {
            if (model == null || (desiredValue != "0" && desiredValue != "1")) return null;

            var modeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var linkedRules = new List<DeviceScenarioRule>();
            foreach (var actuatorRule in model.Rules)
            {
                bool stateLinked = Same(FindEquality(actuatorRule.Condition.Expression, targetWidgetId), desiredValue) ||
                    actuatorRule.Actions.Any(a => Same(a.TargetId, targetWidgetId) &&
                        Equivalent(EvaluateText(a.Expression, new IoTScenarioEvaluationContext()), desiredValue));
                if (!stateLinked) continue;

                bool hasActuator = actuatorRule.Actions.Any(actuatorAction =>
                {
                    Tuple<MarfaDevice, MarfaWidgetState> actuator;
                    return resolved.TryGetValue(actuatorAction.TargetId, out actuator) &&
                        Same(actuator.Item1.Id, targetDeviceId) &&
                        IsActuatorWidget(actuator.Item2, desiredValue) &&
                        Equivalent(EvaluateText(actuatorAction.Expression, new IoTScenarioEvaluationContext()), "1");
                });
                if (!hasActuator) continue;

                linkedRules.Add(actuatorRule);
                var automaticMode = FindModeEquality(actuatorRule.Condition.Expression, resolved, "0");
                if (automaticMode != null) modeIds.Add(automaticMode);
                var directManualMode = FindModeEquality(actuatorRule.Condition.Expression, resolved, "1");
                if (directManualMode != null) modeIds.Add(directManualMode);

                foreach (var manualRule in model.Rules)
                {
                    var manualMode = FindModeEquality(manualRule.Condition.Expression, resolved, "1");
                    if (manualMode == null) continue;
                    bool linked = manualRule.Actions.Any(a =>
                        Same(a.TargetId, targetWidgetId) ||
                        actuatorRule.Condition.Identifiers.Contains(a.TargetId));
                    if (linked) modeIds.Add(manualMode);
                }
            }

            if (modeIds.Count == 0) return null;
            if (modeIds.Count > 1)
                return new ScenarioCommandPlan { Actions = baseActions.ToList(),
                    BlockedReason = "В сценарии найдено несколько связанных переключателей ручного режима." };

            string modeId = modeIds.Single();
            Tuple<MarfaDevice, MarfaWidgetState> modeEntry;
            if (!resolved.TryGetValue(modeId, out modeEntry) ||
                !Same(modeEntry.Item1.Id, targetDeviceId) || !IsControllable(modeEntry.Item2) || !IsModeWidget(modeEntry.Item2))
                return new ScenarioCommandPlan { Actions = baseActions.ToList(),
                    BlockedReason = "Не удалось безопасно разрешить переключатель ручного режима." };

            var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in resolved) variables[pair.Key] = pair.Value.Item2.Value ?? "";
            var context = new IoTScenarioEvaluationContext { Variables = variables };
            var candidateChains = new List<ChainResult>();

            foreach (var actuatorRule in linkedRules)
            {
                var condition = RemoveEquality(actuatorRule.Condition.Expression, targetWidgetId);
                foreach (var requirements in DeriveRaw(condition, context))
                {
                    var actions = new List<LocalCommandActionItem>();
                    var dependencies = new List<string> { modeId };
                    bool valid = true;

                    if (!Equivalent(modeEntry.Item2.Value, "1"))
                        actions.Add(new LocalCommandActionItem { DeviceId = modeEntry.Item1.Id, WidgetId = modeId, Value = "1" });

                    foreach (var requirement in requirements)
                    {
                        if (!valid) break;
                        string wanted = Normalize(requirement.Value);
                        if (Same(requirement.WidgetId, targetWidgetId))
                        {
                            if (!Equivalent(wanted, desiredValue)) valid = false;
                            continue;
                        }
                        if (Same(requirement.WidgetId, modeId))
                        {
                            // MODE==0 is the automatic branch; the voice plan deliberately replaces it with MODE=1.
                            if (!Equivalent(wanted, "0") && !Equivalent(wanted, "1")) valid = false;
                            continue;
                        }

                        var child = ResolveVariable(requirement.WidgetId, wanted, model, resolved, context, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                        if (child == null)
                        {
                            Tuple<MarfaDevice, MarfaWidgetState> current;
                            if (!resolved.TryGetValue(requirement.WidgetId, out current) ||
                                !Equivalent(current.Item2.Value, wanted))
                                valid = false;
                        }
                        else
                        {
                            actions.AddRange(child.Actions);
                            dependencies.AddRange(child.ControllableDependencies);
                        }
                    }

                    if (!valid) continue;
                    actions.AddRange(baseActions);
                    candidateChains.Add(new ChainResult
                    {
                        Actions = actions.GroupBy(Key).Select(x => x.First()).ToList(),
                        ControllableDependencies = dependencies.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                    });
                }
            }

            if (candidateChains.Count == 0)
                return new ScenarioCommandPlan
                {
                    Actions = baseActions.ToList(),
                    BlockedReason = "Марфа нашла связанный сценарий ручного режима, но не смогла безопасно разрешить все его зависимости. Команда не отправлена."
                };

            int cheapestChain = candidateChains.Min(x => x.Actions.Count);
            var bestChains = candidateChains.Where(x => x.Actions.Count == cheapestChain)
                .GroupBy(ChainKey, StringComparer.OrdinalIgnoreCase).Select(x => x.First()).ToList();
            if (bestChains.Count != 1)
                return new ScenarioCommandPlan
                {
                    Actions = baseActions.ToList(),
                    BlockedReason = "Для ручного режима найдено несколько равнозначных цепочек зависимостей. Команда не отправлена."
                };
            var best = bestChains[0];
            var prerequisiteItems = best.Actions.Where(x => !Same(x.WidgetId, targetWidgetId)).ToList();
            var prerequisites = new List<ScenarioPrerequisite>();
            foreach (var item in prerequisiteItems)
            {
                Tuple<MarfaDevice, MarfaWidgetState> widget;
                if (!resolved.TryGetValue(item.WidgetId, out widget)) continue;
                if (Equivalent(widget.Item2.Value, item.Value)) continue;
                prerequisites.Add(new ScenarioPrerequisite {
                    DeviceId = item.DeviceId, WidgetId = item.WidgetId, Value = item.Value,
                    Reason = Same(item.WidgetId, modeId)
                        ? "Переключить «" + (widget.Item2.Title ?? item.WidgetId) + "» в ручной режим"
                        : "Зависимость сценария: " + (widget.Item2.Title ?? item.WidgetId) + " = " + item.Value
                });
            }

            MarfaCoreDiagnostics.Log("MARFA manual-mode dependency chain: mode=" + modeId +
                ", dependencies=" + String.Join(",", best.ControllableDependencies) +
                ", actions=" + String.Join(",", best.Actions.Select(x => x.WidgetId + "=" + x.Value)));
            return new ScenarioCommandPlan { Actions = best.Actions, Prerequisites = prerequisites };
        }

        private static ChainResult ResolveVariable(
            string variable,
            string wanted,
            DeviceScenarioModel model,
            IDictionary<string, Tuple<MarfaDevice, MarfaWidgetState>> resolved,
            IoTScenarioEvaluationContext context,
            ISet<string> visiting)
        {
            Tuple<MarfaDevice, MarfaWidgetState> widget;
            if (resolved.TryGetValue(variable, out widget) && IsControllable(widget.Item2))
            {
                var actions = Equivalent(widget.Item2.Value, wanted)
                    ? new List<LocalCommandActionItem>()
                    : new List<LocalCommandActionItem> {
                        new LocalCommandActionItem { DeviceId = widget.Item1.Id, WidgetId = variable, Value = wanted }
                    };
                return new ChainResult { Actions = actions, ControllableDependencies = new List<string> { variable } };
            }

            if (visiting.Contains(variable)) return null;
            var next = new HashSet<string>(visiting, StringComparer.OrdinalIgnoreCase) { variable };
            var writers = model.Rules.Where(rule => rule.Actions.Any(action =>
                Same(action.TargetId, variable) &&
                Equivalent(EvaluateText(action.Expression, context), wanted))).ToList();

            var candidates = new List<ChainResult>();
            foreach (var writer in writers)
            {
                foreach (var requirements in DeriveRaw(writer.Condition.Expression, context))
                {
                    var actions = new List<LocalCommandActionItem>();
                    var dependencies = new List<string>();
                    bool valid = true;
                    foreach (var requirement in requirements)
                    {
                        var child = ResolveVariable(requirement.WidgetId, Normalize(requirement.Value),
                            model, resolved, context, next);
                        if (child == null)
                        {
                            Tuple<MarfaDevice, MarfaWidgetState> current;
                            if (!resolved.TryGetValue(requirement.WidgetId, out current) ||
                                !Equivalent(current.Item2.Value, Normalize(requirement.Value)))
                                valid = false;
                        }
                        else
                        {
                            actions.AddRange(child.Actions);
                            dependencies.AddRange(child.ControllableDependencies);
                        }
                    }
                    if (valid && dependencies.Count > 0)
                        candidates.Add(new ChainResult {
                            Actions = actions.GroupBy(Key).Select(x => x.First()).ToList(),
                            ControllableDependencies = dependencies.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                        });
                }
            }
            if (candidates.Count == 0) return null;
            int cheapest = candidates.Min(x => x.Actions.Count);
            var best = candidates.Where(x => x.Actions.Count == cheapest)
                .GroupBy(ChainKey, StringComparer.OrdinalIgnoreCase).Select(x => x.First()).ToList();
            return best.Count == 1 ? best[0] : null;
        }

        private static IList<List<Requirement>> DeriveRaw(
            IoTExpr expression, IoTScenarioEvaluationContext context)
        {
            if (IoTScenarioEvaluator.IsTruthy(IoTScenarioEvaluator.Evaluate(expression, context)))
                return new List<List<Requirement>> { new List<Requirement>() };
            var result = new List<List<Requirement>>();
            var binary = expression as IoTExpr.Binary;
            if (binary != null)
            {
                if (binary.Operator == "&")
                {
                    var left = DeriveRaw(binary.Left, context);
                    var right = DeriveRaw(binary.Right, context);
                    if (left.Count == 0 || right.Count == 0) return result;
                    foreach (var a in left)
                        foreach (var b in right)
                            result.Add(a.Concat(b).GroupBy(x => x.WidgetId + "=" + x.Value, StringComparer.OrdinalIgnoreCase)
                                .Select(g => g.First()).ToList());
                    return result;
                }
                if (binary.Operator == "|")
                {
                    result.AddRange(DeriveRaw(binary.Left, context));
                    result.AddRange(DeriveRaw(binary.Right, context));
                    return result;
                }
                if (binary.Operator == "==" || binary.Operator == "!=")
                {
                    var left = binary.Left as IoTExpr.Variable;
                    var right = binary.Right as IoTExpr.Variable;
                    string id = left != null ? left.Name : right != null ? right.Name : null;
                    IoTExpr literal = left != null ? binary.Right : right != null ? binary.Left : null;
                    if (id == null || literal == null) return result;
                    string wanted = LiteralText(literal);
                    if (wanted == null) return result;
                    string current;
                    bool equal = context.Variables.TryGetValue(id, out current) && Equivalent(current, wanted);
                    if (binary.Operator == "==" && !equal)
                        result.Add(new List<Requirement> { new Requirement { WidgetId = id, Value = wanted } });
                    else if (binary.Operator == "!=" && equal)
                    {
                        string opposite = Equivalent(wanted, "0") ? "1" : Equivalent(wanted, "1") ? "0" : null;
                        if (opposite != null) result.Add(new List<Requirement> { new Requirement { WidgetId = id, Value = opposite } });
                    }
                    else if ((binary.Operator == "==" && equal) || (binary.Operator == "!=" && !equal))
                        result.Add(new List<Requirement>());
                    return result;
                }
                return result;
            }
            var unary = expression as IoTExpr.Unary;
            if (unary != null && unary.Operator == "!")
            {
                var variable = unary.Expression as IoTExpr.Variable;
                if (variable == null) return result;
                string current;
                if (!context.Variables.TryGetValue(variable.Name, out current)) return result;
                bool isFalse = Equivalent(current, "0") || String.Equals(current, "false", StringComparison.OrdinalIgnoreCase) || String.IsNullOrWhiteSpace(current);
                if (isFalse) result.Add(new List<Requirement>());
                else result.Add(new List<Requirement> { new Requirement { WidgetId = variable.Name, Value = "0" } });
                return result;
            }
            var direct = expression as IoTExpr.Variable;
            if (direct != null) result.Add(new List<Requirement> { new Requirement { WidgetId = direct.Name, Value = "1" } });
            return result;
        }

        private static string FindModeEquality(
            IoTExpr expression,
            IDictionary<string, Tuple<MarfaDevice, MarfaWidgetState>> resolved,
            string wanted)
        {
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<IoTExpr> visit = null;
            visit = e =>
            {
                var binary = e as IoTExpr.Binary;
                if (binary != null)
                {
                    if (binary.Operator == "==")
                    {
                        var left = binary.Left as IoTExpr.Variable;
                        var right = binary.Right as IoTExpr.Variable;
                        string id = left != null ? left.Name : right != null ? right.Name : null;
                        IoTExpr literal = left != null ? binary.Right : right != null ? binary.Left : null;
                        Tuple<MarfaDevice, MarfaWidgetState> widget;
                        if (id != null && Equivalent(LiteralText(literal), wanted) &&
                            resolved.TryGetValue(id, out widget) && IsControllable(widget.Item2) && IsModeWidget(widget.Item2))
                            candidates.Add(id);
                    }
                    visit(binary.Left);
                    visit(binary.Right);
                }
                else
                {
                    var unary = e as IoTExpr.Unary;
                    if (unary != null) visit(unary.Expression);
                }
            };
            visit(expression);
            return candidates.Count == 1 ? candidates.First() : null;
        }

        private static bool IsModeWidget(MarfaWidgetState widget)
        {
            string value = ((widget == null ? "" : widget.Id) + " " + (widget == null ? "" : widget.Title)).ToLowerInvariant();
            return value.Contains("режим") || value.Contains("автомат") || value.Contains("ручн") || value.Contains("mode");
        }

        private static IoTExpr RemoveEquality(IoTExpr expression, string widgetId)
        {
            var truth = new IoTExpr.NumberLiteral(1.0);
            Func<IoTExpr, bool> isTargetEquality = e =>
            {
                var b = e as IoTExpr.Binary;
                if (b == null || b.Operator != "==") return false;
                var left = b.Left as IoTExpr.Variable;
                var right = b.Right as IoTExpr.Variable;
                return (left != null && Same(left.Name, widgetId) && LiteralText(b.Right) != null) ||
                    (right != null && Same(right.Name, widgetId) && LiteralText(b.Left) != null);
            };
            Func<IoTExpr, bool> isTrue = e =>
            {
                var number = e as IoTExpr.NumberLiteral;
                return number != null && Math.Abs(number.Value - 1.0) < 0.000001;
            };
            Func<IoTExpr, Tuple<IoTExpr, bool>> transform = null;
            transform = e =>
            {
                if (isTargetEquality(e)) return Tuple.Create((IoTExpr)truth, true);
                var b = e as IoTExpr.Binary;
                if (b != null)
                {
                    var left = transform(b.Left);
                    var right = transform(b.Right);
                    IoTExpr rewritten = new IoTExpr.Binary(b.Operator, left.Item1, right.Item1);
                    if (b.Operator == "&")
                    {
                        if (isTrue(left.Item1) && isTrue(right.Item1)) rewritten = truth;
                        else if (isTrue(left.Item1)) rewritten = right.Item1;
                        else if (isTrue(right.Item1)) rewritten = left.Item1;
                    }
                    else if (b.Operator == "|" && (isTrue(left.Item1) || isTrue(right.Item1)))
                        rewritten = truth;
                    return Tuple.Create(rewritten, left.Item2 || right.Item2);
                }
                var unary = e as IoTExpr.Unary;
                if (unary != null)
                {
                    var inner = transform(unary.Expression);
                    return Tuple.Create((IoTExpr)new IoTExpr.Unary(unary.Operator, inner.Item1), inner.Item2);
                }
                return Tuple.Create(e, false);
            };
            return transform(expression).Item1;
        }

        private static bool IsOnlyModeGate(IoTExpr expression, string widgetId)
        {
            var binary = expression as IoTExpr.Binary;
            if (binary == null || binary.Operator != "==") return false;
            var left = binary.Left as IoTExpr.Variable;
            var right = binary.Right as IoTExpr.Variable;
            string id = left != null ? left.Name : right != null ? right.Name : null;
            IoTExpr literal = left != null ? binary.Right : right != null ? binary.Left : null;
            return Same(id, widgetId) && Equivalent(LiteralText(literal), "0");
        }

        private static Requirement FindAutomaticModeRequirement(
            IoTExpr expression,
            IDictionary<string, Tuple<MarfaDevice, MarfaWidgetState>> resolved)
        {
            var binary = expression as IoTExpr.Binary;
            if (binary != null)
            {
                if (binary.Operator == "==" || binary.Operator == "=")
                {
                    var left = binary.Left as IoTExpr.Variable;
                    var right = binary.Right as IoTExpr.Variable;
                    string id = left != null ? left.Name : right != null ? right.Name : null;
                    IoTExpr literal = left != null ? binary.Right : right != null ? binary.Left : null;
                    string value = LiteralText(literal);
                    Tuple<MarfaDevice, MarfaWidgetState> entry;
                    if (id != null && value != null && Equivalent(value, "0") &&
                        resolved.TryGetValue(id, out entry) && IsControllable(entry.Item2))
                    {
                        string title = (entry.Item2.Title ?? "").ToLowerInvariant();
                        string widgetId = (entry.Item2.Id ?? "").ToLowerInvariant();
                        if (title.Contains("режим") || title.Contains("автомат") ||
                            title.Contains("ручн") || widgetId.Contains("mode"))
                            return new Requirement { WidgetId = id, Value = "1" };
                    }
                }
                var fromLeft = FindAutomaticModeRequirement(binary.Left, resolved);
                return fromLeft ?? FindAutomaticModeRequirement(binary.Right, resolved);
            }
            var unary = expression as IoTExpr.Unary;
            return unary == null ? null : FindAutomaticModeRequirement(unary.Expression, resolved);
        }

        private static IList<List<Requirement>> Derive(
            IoTExpr expression,
            IoTScenarioEvaluationContext context,
            IDictionary<string, Tuple<MarfaDevice, MarfaWidgetState>> resolved)
        {
            if (IoTScenarioEvaluator.IsTruthy(IoTScenarioEvaluator.Evaluate(expression, context)))
                return new List<List<Requirement>> { new List<Requirement>() };

            var result = new List<List<Requirement>>();
            var binary = expression as IoTExpr.Binary;
            if (binary != null)
            {
                if (binary.Operator == "&")
                {
                    var left = Derive(binary.Left, context, resolved);
                    var right = Derive(binary.Right, context, resolved);
                    if (left.Count == 0 || right.Count == 0) return result;
                    foreach (var a in left)
                        foreach (var b in right)
                            result.Add(a.Concat(b)
                                .GroupBy(x => x.WidgetId + "=" + x.Value, StringComparer.OrdinalIgnoreCase)
                                .Select(g => g.First()).ToList());
                    return result;
                }
                if (binary.Operator == "|")
                {
                    result.AddRange(Derive(binary.Left, context, resolved));
                    result.AddRange(Derive(binary.Right, context, resolved));
                    return result;
                }

                if (binary.Operator == "==" || binary.Operator == "!=")
                {
                    var leftVariable = binary.Left as IoTExpr.Variable;
                    var rightVariable = binary.Right as IoTExpr.Variable;
                    string id = leftVariable != null ? leftVariable.Name : rightVariable != null ? rightVariable.Name : null;
                    IoTExpr literal = leftVariable != null ? binary.Right : rightVariable != null ? binary.Left : null;
                    if (id == null || literal == null) return result;
                    Tuple<MarfaDevice, MarfaWidgetState> widget;
                    if (!resolved.TryGetValue(id, out widget) || !IsControllable(widget.Item2)) return result;
                    string required = LiteralText(literal);
                    if (required == null) return result;
                    string current;
                    bool hasCurrent = context.Variables.TryGetValue(id, out current);
                    bool equal = hasCurrent && Equivalent(current, required);
                    if (binary.Operator == "==" && !equal)
                        result.Add(new List<Requirement> { new Requirement { WidgetId = id, Value = required } });
                    else if (binary.Operator == "!=" && equal)
                    {
                        string opposite = Equivalent(required, "0") ? "1" :
                            Equivalent(required, "1") ? "0" : null;
                        if (opposite != null)
                            result.Add(new List<Requirement> { new Requirement { WidgetId = id, Value = opposite } });
                    }
                    else if ((binary.Operator == "==" && equal) || (binary.Operator == "!=" && !equal))
                        result.Add(new List<Requirement>());
                    return result;
                }
                return result;
            }

            var unary = expression as IoTExpr.Unary;
            if (unary != null && unary.Operator == "!")
            {
                var variable = unary.Expression as IoTExpr.Variable;
                if (variable == null) return result;
                Tuple<MarfaDevice, MarfaWidgetState> widget;
                if (!resolved.TryGetValue(variable.Name, out widget) || !IsControllable(widget.Item2)) return result;
                string current;
                if (!context.Variables.TryGetValue(variable.Name, out current)) return result;
                bool falseValue = Equivalent(current, "0") ||
                    String.Equals(current, "false", StringComparison.OrdinalIgnoreCase) ||
                    String.IsNullOrWhiteSpace(current);
                if (falseValue) result.Add(new List<Requirement>());
                else result.Add(new List<Requirement> { new Requirement { WidgetId = variable.Name, Value = "0" } });
                return result;
            }

            var direct = expression as IoTExpr.Variable;
            if (direct != null)
            {
                Tuple<MarfaDevice, MarfaWidgetState> widget;
                if (resolved.TryGetValue(direct.Name, out widget) && IsControllable(widget.Item2))
                    result.Add(new List<Requirement> { new Requirement { WidgetId = direct.Name, Value = "1" } });
            }
            return result;
        }

        private static string LiteralText(IoTExpr expression)
        {
            var number = expression as IoTExpr.NumberLiteral;
            if (number != null) return number.Value.ToString("0.################", CultureInfo.InvariantCulture);
            var text = expression as IoTExpr.StringLiteral;
            return text == null ? null : text.Value;
        }

        private static string EvaluateText(IoTExpr expression, IoTScenarioEvaluationContext context)
        {
            var n = expression as IoTExpr.NumberLiteral;
            if (n != null) return n.Value.ToString("0.################", CultureInfo.InvariantCulture);
            var s = expression as IoTExpr.StringLiteral;
            if (s != null) return s.Value;
            var v = expression as IoTExpr.Variable;
            if (v != null)
            {
                string raw;
                return context.Variables.TryGetValue(v.Name, out raw) ? raw : null;
            }
            return null;
        }

        private static bool ValueMatches(IoTExpr expression, string desired, IoTScenarioEvaluationContext context)
        {
            string value = EvaluateText(expression, context);
            return value != null && Equivalent(value, desired);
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
                    if (left != null && Same(left.Name, widgetId)) return LiteralText(binary.Right);
                    if (right != null && Same(right.Name, widgetId)) return LiteralText(binary.Left);
                }
                return FindEquality(binary.Left, widgetId) ?? FindEquality(binary.Right, widgetId);
            }
            var unary = expression as IoTExpr.Unary;
            return unary == null ? null : FindEquality(unary.Expression, widgetId);
        }

        private static bool IsActuatorWidget(MarfaWidgetState widget, string desiredValue)
        {
            if (widget == null || (widget.Type != MarfaWidgetType.TOGGLE && widget.Type != MarfaWidgetType.BUTTON))
                return false;
            string title = (widget.Title ?? "").ToLowerInvariant();
            bool open = new[] { "откры", "open", "подним", "распах", "отпер" }.Any(x => title.Contains(x));
            bool close = new[] { "закры", "close", "опуст", "запер" }.Any(x => title.Contains(x));
            return Equivalent(desiredValue, "1") ? open && !close : close && !open;
        }

        private static bool IsControllable(MarfaWidgetState widget)
        {
            return widget != null && (widget.Type == MarfaWidgetType.TOGGLE ||
                widget.Type == MarfaWidgetType.BUTTON || widget.Type == MarfaWidgetType.INPUT);
        }

        private static bool Equivalent(string left, string right)
        {
            return String.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);
        }
        private static string Normalize(string value)
        {
            double number;
            string text = (value ?? "").Trim().Replace(',', '.');
            if (Double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out number))
                return number.ToString("0.################", CultureInfo.InvariantCulture);
            return (value ?? "").Trim().ToLowerInvariant();
        }
        private static bool Same(string left, string right) { return String.Equals(left ?? "", right ?? "", StringComparison.OrdinalIgnoreCase); }
        private static string Key(LocalCommandActionItem x) { return x.DeviceId + "/" + x.WidgetId + "/" + x.Value; }
        private static string Key(ScenarioPrerequisite x) { return x.DeviceId + "/" + x.WidgetId + "/" + x.Value; }
        private static string PlanKey(IEnumerable<Requirement> items) { return String.Join("|", items.Select(x => x.WidgetId + "=" + x.Value)); }
        private static string ChainKey(ChainResult chain)
        {
            return String.Join("|", (chain.Actions ?? new List<LocalCommandActionItem>())
                .Select(Key).OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) + "#" +
                String.Join("|", (chain.ControllableDependencies ?? new List<string>())
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
        }
    }
}
