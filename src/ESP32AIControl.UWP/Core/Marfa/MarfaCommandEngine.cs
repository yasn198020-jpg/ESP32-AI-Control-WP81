using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ESP32AIControl.UWP.Core.Marfa
{
    /// <summary>
    /// Platform-neutral Marfa natural-language command router.
    /// It parses and resolves intent only; device transport and MQTT remain outside this class.
    /// </summary>
    public sealed class MarfaCommandEngine
    {
        private sealed class ActionSpec
        {
            public string Value;
            public string Reply;
            public string Infinitive;
        }
        private sealed class Candidate
        {
            public MarfaDevice Device;
            public MarfaWidgetState Widget;
            public int Score;
        }
        private sealed class Pending
        {
            public string OriginalText;
            public LocalCommandAction Kind;
            public ActionSpec Action;
            public IList<Candidate> Candidates = new List<Candidate>();
            public long DelayMs;
            public double? DurationMinutes;
        }

        private const long MaxDelayMs = 7L * 24L * 60L * 60L * 1000L;
        private readonly MarfaAnalyticalEngine analytical = new MarfaAnalyticalEngine();
        private readonly DialogContext dialog = new DialogContext();
        private readonly IMarfaScenarioAdvisor scenarioAdvisor;
        private readonly List<Pending> pending = new List<Pending>();
        private readonly List<LocalCommandResult> pendingResolvedResults = new List<LocalCommandResult>();
        private IList<Candidate> lastControlCandidates = new List<Candidate>();
        private ActionSpec lastAction;

        public MarfaCommandEngine(IMarfaScenarioAdvisor advisor = null) { scenarioAdvisor = advisor; }

        public string DiagnoseControlResolution(string command, IList<MarfaDevice> devices)
        {
            devices = devices ?? new List<MarfaDevice>();
            var action = DetectAction(Normalize(command ?? ""));
            var resolution = analytical.ResolveControl(command ?? "", devices, action == null ? null : action.Value);
            var output = new StringBuilder();
            output.AppendLine("=== ВОРОНКА КАНДИДАТОВ УПРАВЛЕНИЯ ===");
            output.AppendLine("Команда: " + (command ?? ""));
            output.AppendLine("Найдено кандидатов: " + resolution.Candidates.Count);
            if (!String.IsNullOrWhiteSpace(resolution.Clarification))
                output.AppendLine("Уточнение: " + resolution.Clarification);
            int index = 0;
            foreach (var candidate in resolution.Candidates.Take(12))
            {
                index++;
                output.AppendLine(index + ". " + (candidate.Device.Name ?? candidate.Device.Id) +
                    " / " + (candidate.Widget.Title ?? candidate.Widget.Id) +
                    " [ID=" + candidate.Widget.Id + ", " + candidate.Widget.Type + "]" +
                    " score=" + candidate.Score);
                foreach (var reason in candidate.Reasons ?? new List<string>())
                    output.AppendLine("   • " + reason);
            }
            if (resolution.Candidate != null)
                output.AppendLine("Выбрано: " + resolution.Candidate.Device.Id + "/" + resolution.Candidate.Widget.Id);
            else output.AppendLine("Однозначная цель не выбрана.");
            return output.ToString().Trim();
        }

        public LocalCommandResult Parse(string command, IList<MarfaDevice> devices)
        {
            devices = devices ?? new List<MarfaDevice>();
            string original = command ?? "";
            string text = Normalize(original);
            if (IsStop(text))
            {
                ClearDialogContext();
                return Result(LocalCommandAction.STOP, "Стоп. Текущая команда отменена.");
            }
            if (HasNegatedAction(original))
            {
                ClearDialogContext();
                return Result(LocalCommandAction.NOT_FOUND,
                    "В команде есть отрицание. Я ничего не буду выполнять. Скажите прямо, какое действие нужно сделать.");
            }
            if (String.IsNullOrWhiteSpace(text))
                return Result(LocalCommandAction.NOT_FOUND, "Я не услышала команду");

            if (MarfaMultiCommandSplitter.HasUnsupportedMixedIntent(text))
            {
                ClearDialogContext();
                return Result(LocalCommandAction.NOT_FOUND,
                    "В одной фразе смешаны управление и вопрос о датчике либо несколько действий с условием. " +
                    "Ничего не отправлено. Разделите запрос на отдельные команды или сформулируйте одно правило.");
            }

            IList<string> pieces = MarfaMultiCommandSplitter.Split(text, devices);
            if (pieces.Count > 1)
            {
                pending.Clear();
                pendingResolvedResults.Clear();
                var branches = pieces.Select(p => new MarfaCommandEngine(scenarioAdvisor)).ToList();
                var branchResults = branches.Select((branch, index) => branch.Parse(pieces[index], devices)).ToList();
                var pendingGroups = branches.SelectMany(branch => branch.pending).ToList();
                if (pendingGroups.Count > 0)
                {
                    pending.AddRange(pendingGroups);
                    pendingResolvedResults.AddRange(branchResults.Where(x => x.Action == LocalCommandAction.CONTROL));
                    lastControlCandidates = CandidatesForResults(pendingResolvedResults, devices);
                    lastAction = branches.Select(x => x.lastAction).FirstOrDefault(x => x != null) ?? lastAction;
                    var candidates = pendingGroups.SelectMany(x => x.Candidates).GroupBy(x => x.Device.Id + "/" + x.Widget.Id).Select(g => g.First()).ToList();
                    var actionForPrompt = pendingGroups.FirstOrDefault(x => x.Action != null);
                    dialog.BeginTurn(text);
                    dialog.SetPending(text);
                    return Result(LocalCommandAction.CLARIFY,
                        BuildClarification(candidates, actionForPrompt == null ? null : actionForPrompt.Action));
                }

                if (branchResults.All(x => x.Action == LocalCommandAction.CONTROL))
                {
                    lastControlCandidates = CandidatesForResults(branchResults, devices);
                    lastAction = branches.Select(x => x.lastAction).FirstOrDefault(x => x != null);
                    var all = branchResults.SelectMany(x => x.ActionItems)
                        .GroupBy(x => x.DeviceId + "/" + x.WidgetId + "/" + x.Value).Select(g => g.First()).ToList();
                    var combined = new LocalCommandResult
                    {
                        Action = LocalCommandAction.CONTROL, DeviceId = all[0].DeviceId, WidgetId = all[0].WidgetId,
                        Value = all[0].Value, ActionItems = all, NeedsConfirmation = true,
                        DelayMs = branchResults.Max(x => x.DelayMs),
                        Reply = String.Join("; ", branchResults.Select(x => x.Reply)),
                        SubResults = branchResults
                    };
                    return Remember(combined, text);
                }
            }
            dialog.BeginTurn(text);
            var pendingResult = ResolvePending(text, devices);
            if (pendingResult != null) return Remember(pendingResult, text);

            // Follow-up pronouns and short time phrases must be resolved against
            // the remembered dialog target before trying a fresh semantic search.
            var followUp = ParseFollowUp(text, devices);
            if (followUp != null) return Remember(followUp, text);

            if (LooksLikeSmartRule(text))
            {
                var smartRule = ParseSmartRule(text, devices);
                if (smartRule != null) return Remember(smartRule, text);
            }

            if (IsValueQuestion(text))
            {
                var resolution = analytical.ResolveSensor(text, devices);
                if (resolution.Candidate == null)
                {
                    pending.Clear();
                    if (resolution.Candidates.Count > 0)
                        pending.Add(new Pending
                        {
                            OriginalText = text, Kind = LocalCommandAction.READ_VALUE,
                            Candidates = resolution.Candidates.Select(x => new Candidate { Device = x.Device, Widget = x.Widget, Score = x.Score }).ToList()
                        });
                    dialog.SetPending(text);
                    return Result(LocalCommandAction.CLARIFY, resolution.Clarification ?? "Уточните, какой датчик использовать.");
                }
                var w = resolution.Candidate.Widget;
                return Remember(new LocalCommandResult
                {
                    Action = LocalCommandAction.READ_VALUE, DeviceId = resolution.Candidate.Device.Id,
                    WidgetId = w.Id, Value = w.Value ?? "", Reply = MarfaSpeechTextFormatter.FormatTemperatureForSpeech(w.Value, w.Unit, w.Title).Insert(0, (w.Title ?? w.Id) + ": ")
                }, text);
            }

            ActionSpec action = DetectAction(text);
            long delay = ParseTime(text);
            if (action != null)
            {
                var resolution = analytical.ResolveControl(text, devices, action.Value);
                IList<string> scenarioIds = new List<string>();
                if (resolution.Candidate == null && scenarioAdvisor != null)
                    scenarioIds = scenarioAdvisor.RefineControlCandidatesBeforeClarification(
                        resolution.Candidates.Select(x => x.Widget.Id).ToList(), action.Value, devices) ?? new List<string>();

                var selected = resolution.Candidate;
                if (selected == null && scenarioIds.Count == 1)
                    selected = resolution.Candidates.FirstOrDefault(x => x.Widget.Id == scenarioIds[0]);

                if (selected == null)
                {
                    var candidates = resolution.Candidates
                        .Where(x => scenarioIds.Count == 0 || scenarioIds.Contains(x.Widget.Id))
                        .Select(x => new Candidate { Device = x.Device, Widget = x.Widget, Score = x.Score }).ToList();
                    pending.Clear();
                    pending.Add(new Pending { OriginalText = text, Kind = LocalCommandAction.CONTROL, Action = action, Candidates = candidates, DelayMs = delay });
                    dialog.SetPending(text);
                    string clarification = candidates.Count > 0 ? BuildClarification(candidates, action) :
                        (resolution.Clarification ?? "Уточните, чем именно управлять.");
                    return Result(LocalCommandAction.CLARIFY, clarification, delay);
                }

                lastControlCandidates = resolution.Candidates
                    .Where(x => scenarioIds.Count == 0 || scenarioIds.Contains(x.Widget.Id))
                    .Select(x => new Candidate { Device = x.Device, Widget = x.Widget, Score = x.Score }).ToList();
                if (lastControlCandidates.Count == 0)
                    lastControlCandidates.Add(new Candidate { Device = selected.Device, Widget = selected.Widget, Score = selected.Score });
                lastAction = action;
                pending.Clear();
                dialog.ClearPending();

                var actions = new List<LocalCommandActionItem>
                {
                    new LocalCommandActionItem { DeviceId = selected.Device.Id, WidgetId = selected.Widget.Id, Value = action.Value }
                };
                var extra = ParseAdditionalActions(text, action, selected.Device, selected.Widget, devices);
                foreach (var item in extra)
                    if (!actions.Any(x => x.DeviceId == item.DeviceId && x.WidgetId == item.WidgetId && x.Value == item.Value)) actions.Add(item);

                var result = new LocalCommandResult
                {
                    Action = LocalCommandAction.CONTROL, DeviceId = actions[0].DeviceId, WidgetId = actions[0].WidgetId,
                    Value = actions[0].Value, ActionItems = actions, DelayMs = delay, NeedsConfirmation = true,
                    Reply = ControlReply(action, selected.Widget.Title, delay, actions.Count)
                };
                return Remember(result, text);
            }

            return Remember(Result(LocalCommandAction.NOT_FOUND,
                "Не поняла. Скажите, например: «открой форточку», «выключи насос через 20 минут», «какая температура?», «закрой её»."),
                text);
        }

        private LocalCommandResult ResolvePending(string text, IList<MarfaDevice> devices)
        {
            if (pending.Count == 0) return null;
            if (ContainsAny(text, "отмена", "отменяй", "не надо", "не выполняй", "забудь"))
            {
                pending.Clear();
                pendingResolvedResults.Clear();
                dialog.ClearPending();
                return Result(LocalCommandAction.NOT_FOUND, "Хорошо, отменяю уточнение");
            }

            var groups = pending.ToList();
            var resolvedNow = new List<LocalCommandResult>();
            var unresolved = new List<Pending>();
            foreach (var group in groups)
            {
                if (group.Candidates == null || group.Candidates.Count == 0)
                {
                    unresolved.Add(group);
                    continue;
                }

                var options = group.Candidates.Select(x => new MarfaClarificationCandidate
                {
                    DeviceId = x.Device.Id, WidgetId = x.Widget.Id, Title = x.Widget.Title,
                    Page = x.Widget.Page, DeviceName = x.Device.Name
                }).ToList();
                var selection = MarfaClarificationResolver.Resolve(text, options);
                if (selection == null || selection.Count == 0)
                {
                    unresolved.Add(group);
                    continue;
                }

                var selected = selection.Where(i => i >= 0 && i < group.Candidates.Count)
                    .Select(i => group.Candidates[i]).ToList();
                if (selected.Count == 0)
                {
                    unresolved.Add(group);
                    continue;
                }
                if (group.Kind == LocalCommandAction.SMART_RULE &&
                    selected.Any(candidate => devices.SelectMany(d => d.Widgets ?? new List<MarfaWidgetState>())
                        .Count(w => Same(w.Id, candidate.Widget.Id)) != 1))
                {
                    pending.Clear();
                    pendingResolvedResults.Clear();
                    dialog.ClearPending();
                    return Result(LocalCommandAction.NOT_FOUND,
                        "Нельзя создать правило: ID одного из переключателей повторяется на нескольких ESP. Сначала назначьте уникальные ID.");
                }

                if (group.Kind == LocalCommandAction.READ_VALUE)
                {
                    foreach (var candidate in selected)
                        resolvedNow.Add(new LocalCommandResult
                        {
                            Action = LocalCommandAction.READ_VALUE,
                            DeviceId = candidate.Device.Id,
                            WidgetId = candidate.Widget.Id,
                            Value = candidate.Widget.Value ?? "",
                            Reply = (candidate.Widget.Title ?? candidate.Widget.Id) + ": " +
                                MarfaSpeechTextFormatter.FormatTemperatureForSpeech(candidate.Widget.Value, candidate.Widget.Unit, candidate.Widget.Title)
                        });
                }
                else if (group.Kind == LocalCommandAction.CONTROL && group.Action != null)
                {
                    var items = selected.Select(x => new LocalCommandActionItem
                    {
                        DeviceId = x.Device.Id, WidgetId = x.Widget.Id, Value = group.Action.Value
                    }).ToList();
                    resolvedNow.Add(new LocalCommandResult
                    {
                        Action = LocalCommandAction.CONTROL,
                        DeviceId = items[0].DeviceId,
                        WidgetId = items[0].WidgetId,
                        Value = items[0].Value,
                        Reply = ControlReply(group.Action, String.Join(" и ", selected.Select(x => x.Widget.Title)), group.DelayMs, items.Count),
                        DelayMs = group.DelayMs,
                        ActionItems = items,
                        NeedsConfirmation = true
                    });
                    lastAction = group.Action;
                    lastControlCandidates = selected;
                }
                else if (group.Kind == LocalCommandAction.SMART_RULE && group.Action != null && group.DurationMinutes.HasValue)
                {
                    foreach (var candidate in selected)
                        resolvedNow.Add(CreateDurationRuleResult(candidate.Device, candidate.Widget, group.Action, group.DurationMinutes.Value));
                }
            }

            if (resolvedNow.Count == 0 || unresolved.Any(x => x.Candidates == null || x.Candidates.Count == 0))
            {
                string combined = String.Join(" ", groups.Select(x => x.OriginalText).Where(x => !String.IsNullOrWhiteSpace(x))) + " " + text;
                var alreadyResolved = pendingResolvedResults.Concat(resolvedNow).ToList();
                pending.Clear();
                pendingResolvedResults.Clear();
                dialog.ClearPending();
                var resumed = Parse(combined, devices);
                // Android snapshots results produced while reparsing the original
                // utterance; retain them when the reparsed command still needs
                // another clarification, and include them in the final aggregate.
                var newlyResolved = pendingResolvedResults.ToList();
                if (resumed.Action == LocalCommandAction.CONTROL && pending.Count == 0)
                    return CombinePendingResults(alreadyResolved.Concat(newlyResolved).Concat(new[] { resumed }).ToList());
                if (resumed.Action == LocalCommandAction.CLARIFY)
                {
                    pendingResolvedResults.Clear();
                    pendingResolvedResults.AddRange(alreadyResolved);
                    pendingResolvedResults.AddRange(newlyResolved);
                }
                else
                    pendingResolvedResults.Clear();
                return resumed;
            }

            if (unresolved.Count > 0)
            {
                pendingResolvedResults.AddRange(resolvedNow);
                lastControlCandidates = CandidatesForResults(pendingResolvedResults, devices);
                pending.Clear();
                pending.AddRange(unresolved);
                var remaining = unresolved.SelectMany(x => x.Candidates).GroupBy(x => x.Device.Id + "/" + x.Widget.Id).Select(g => g.First()).ToList();
                var firstAction = unresolved.FirstOrDefault(x => x.Action != null);
                return Result(LocalCommandAction.CLARIFY, BuildClarification(remaining, firstAction == null ? null : firstAction.Action));
            }

            var controlGroups = groups.Where(x => x.Kind == LocalCommandAction.CONTROL).ToList();
            if (controlGroups.Count > 0)
                lastAction = controlGroups.FirstOrDefault(x => x.Action != null)?.Action ?? lastAction;
            var allResults = pendingResolvedResults.Concat(resolvedNow).ToList();
            lastControlCandidates = CandidatesForResults(allResults, devices);
            pending.Clear();
            pendingResolvedResults.Clear();
            dialog.ClearPending();
            return CombinePendingResults(allResults);
        }

        private static IList<Candidate> CandidatesForResults(
            IEnumerable<LocalCommandResult> results, IList<MarfaDevice> devices)
        {
            var items = (results ?? Enumerable.Empty<LocalCommandResult>())
                .Where(x => x.Action == LocalCommandAction.CONTROL)
                .SelectMany(x => x.ActionItems ?? new List<LocalCommandActionItem>()).ToList();
            var candidates = new List<Candidate>();
            foreach (var item in items)
            {
                var device = devices.FirstOrDefault(x => x.Id == item.DeviceId);
                var widget = device == null ? null : device.Widgets.FirstOrDefault(x => x.Id == item.WidgetId);
                if (device != null && widget != null)
                    candidates.Add(new Candidate { Device = device, Widget = widget });
            }
            return candidates.GroupBy(x => x.Device.Id + "/" + x.Widget.Id)
                .Select(g => g.First()).ToList();
        }

        private LocalCommandResult CombinePendingResults(IList<LocalCommandResult> results)
        {
            if (results == null || results.Count == 0)
                return Result(LocalCommandAction.NOT_FOUND, "Не удалось разрешить уточнение.");
            var controls = results.Where(x => x.Action == LocalCommandAction.CONTROL).ToList();
            if (controls.Count == results.Count)
            {
                var first = controls[0];
                var items = controls.SelectMany(x => x.ActionItems ?? new List<LocalCommandActionItem>())
                    .GroupBy(x => x.DeviceId + "/" + x.WidgetId + "/" + x.Value).Select(g => g.First()).ToList();
                long delay = controls.Max(x => x.DelayMs);
                string reply = lastAction != null && items.Count > 1
                    ? ControlReply(lastAction, "", delay, items.Count)
                    : String.Join("; ", controls.Select(x => x.Reply));
                return new LocalCommandResult
                {
                    Action = LocalCommandAction.CONTROL, DeviceId = first.DeviceId, WidgetId = first.WidgetId,
                    Value = first.Value, ActionItems = items, NeedsConfirmation = controls.Any(x => x.NeedsConfirmation),
                    DelayMs = delay, Reply = reply, SubResults = controls
                };
            }
            var reads = results.Where(x => x.Action == LocalCommandAction.READ_VALUE).ToList();
            if (reads.Count == results.Count)
            {
                var first = reads[0];
                first.Reply = String.Join("; ", reads.Select(x => x.Reply));
                first.SubResults = reads;
                return first;
            }
            var rules = results.Where(x => x.Action == LocalCommandAction.SMART_RULE).ToList();
            if (rules.Count == results.Count)
            {
                var first = rules[0];
                first.Reply = rules.Count == 1 ? first.Reply :
                    "Поняла: создам " + rules.Count + " отдельных правила — " +
                    String.Join("; ", rules.Select(x => x.Reply.Replace("Поняла правило: ", "")));
                first.SubResults = rules;
                return first;
            }
            var firstResult = results[0];
            firstResult.Reply = String.Join("; ", results.Select(x => x.Reply));
            firstResult.SubResults = results;
            return firstResult;
        }
        private LocalCommandResult ParseFollowUp(string text, IList<MarfaDevice> devices)
        {
            ActionSpec action = DetectAction(text);
            long delay = ParseTime(text);
            bool question = IsValueQuestion(text);
            if (action == null && !question && delay == 0 &&
                lastControlCandidates.Count > 1 && !String.IsNullOrWhiteSpace(dialog.LastActionValue))
            {
                var options = lastControlCandidates.Select(c => new MarfaClarificationCandidate
                { DeviceId = c.Device.Id, WidgetId = c.Widget.Id, Title = c.Widget.Title, Page = c.Widget.Page, DeviceName = c.Device.Name }).ToList();
                var selection = MarfaClarificationResolver.Resolve(text, options);
                if (selection != null && selection.Count == 1)
                {
                    var c = lastControlCandidates[selection[0]];
                    var a = lastAction ?? new ActionSpec { Value = dialog.LastActionValue, Reply = dialog.LastActionValue == "1" ? "Открываю" : "Закрываю", Infinitive = dialog.LastActionValue == "1" ? "открыть" : "закрыть" };
                    return ControlResult(c, a, 0);
                }
            }

            if (action == null && !question && delay > 0 && dialog.LastTarget != null && !String.IsNullOrEmpty(dialog.LastActionValue))
            {
                var target = dialog.LastTarget;
                return new LocalCommandResult
                {
                    Action = LocalCommandAction.CONTROL, DeviceId = target.DeviceId, WidgetId = target.WidgetId,
                    Value = dialog.LastActionValue, ActionItems = new List<LocalCommandActionItem> { new LocalCommandActionItem { DeviceId = target.DeviceId, WidgetId = target.WidgetId, Value = dialog.LastActionValue } },
                    DelayMs = delay, NeedsConfirmation = true,
                    Reply = "Запланировала повтор: " + dialog.LastTargetTitle + " через " + FormatDelay(delay)
                };
            }

            if (action != null && HasReference(text))
            {
                var target = ResolveReference(text, devices);
                if (target != null) return ControlResult(target, action, delay);
            }

            if (question && ContainsAny(text, "там", "здесь") && dialog.LastIntent == LocalCommandAction.READ_VALUE && dialog.LastTarget != null)
            {
                var d = devices.FirstOrDefault(x => x.Id == dialog.LastTarget.DeviceId);
                var w = d == null ? null : d.Widgets.FirstOrDefault(x => x.Id == dialog.LastTarget.WidgetId);
                if (w != null) return new LocalCommandResult { Action = LocalCommandAction.READ_VALUE, DeviceId = d.Id, WidgetId = w.Id,
                    Value = w.Value ?? "", Reply = w.Title + ": " + MarfaSpeechTextFormatter.FormatTemperatureForSpeech(w.Value, w.Unit, w.Title) };
            }
            return null;
        }

        private static LocalCommandResult ControlResult(Candidate c, ActionSpec a, long delay)
        {
            var item = new LocalCommandActionItem { DeviceId = c.Device.Id, WidgetId = c.Widget.Id, Value = a.Value };
            return new LocalCommandResult { Action = LocalCommandAction.CONTROL, DeviceId = item.DeviceId, WidgetId = item.WidgetId,
                Value = item.Value, ActionItems = new List<LocalCommandActionItem> { item }, DelayMs = delay, NeedsConfirmation = true,
                Reply = ControlReply(a, c.Widget.Title, delay, 1) };
        }

        private Candidate ResolveReference(string text, IList<MarfaDevice> devices)
        {
            var all = devices.SelectMany(d => (d.Widgets ?? new List<MarfaWidgetState>())
                .Where(w => w.Type == MarfaWidgetType.TOGGLE || w.Type == MarfaWidgetType.BUTTON || w.Type == MarfaWidgetType.INPUT)
                .Select(w => new Candidate { Device = d, Widget = w, Score = 1 }))
                .OrderBy(x => x.Widget.Order).ThenBy(x => x.Widget.Title).ToList();
            if (ContainsAny(text, "первую", "первая", "первый", "первое", "номер один")) return all.ElementAtOrDefault(0);
            if (ContainsAny(text, "вторую", "вторая", "второй", "второе", "номер два")) return all.ElementAtOrDefault(1);
            if (ContainsAny(text, "третью", "третья", "третий", "третье", "номер три")) return all.ElementAtOrDefault(2);
            var last = dialog.LastTarget;
            if (last == null) return null;
            var lastDevice = devices.FirstOrDefault(x => x.Id == last.DeviceId);
            var lastWidget = lastDevice == null ? null : lastDevice.Widgets.FirstOrDefault(x => x.Id == last.WidgetId);
            return lastDevice == null || lastWidget == null ? null :
                new Candidate { Device = lastDevice, Widget = lastWidget, Score = 100 };
        }

        private static bool HasReference(string text)
        {
            return ContainsAny(text, "ее", "его", "их", "эту", "этот", "это", "там", "здесь",
                "первую", "вторую", "третью", "первый", "второй", "третий", "номер один", "номер два", "номер три");
        }

        private IList<LocalCommandActionItem> ParseAdditionalActions(string text, ActionSpec action, MarfaDevice chosenDevice, MarfaWidgetState chosenWidget, IList<MarfaDevice> devices)
        {
            var parts = Regex.Split(text, @"\s+и\s+", RegexOptions.None);
            if (parts.Length < 2) return new List<LocalCommandActionItem>();
            string second = String.Join(" и ", parts.Skip(1)).Trim();
            if (!ContainsAny(second, "форточ", "окн", "двер", "ворот", "насос", "помп", "вент", "обогрев", "отоп", "нагрев", "клапан", "кран", "свет", "ламп", "полив"))
                return new List<LocalCommandActionItem>();
            var resolution = analytical.ResolveControl(second, devices, action.Value);
            var c = resolution.Candidate;
            if (c == null || (c.Device.Id == chosenDevice.Id && c.Widget.Id == chosenWidget.Id)) return new List<LocalCommandActionItem>();
            return new List<LocalCommandActionItem> { new LocalCommandActionItem { DeviceId = c.Device.Id, WidgetId = c.Widget.Id, Value = action.Value } };
        }

        private static ActionSpec DetectAction(string text)
        {
            if (Regex.IsMatch(text, @"\b(?:открой|открыть|открывай|подними|поднять|распахни|раскрой)\b"))
                return new ActionSpec { Value = "1", Reply = "Открываю", Infinitive = "открыть" };
            if (Regex.IsMatch(text, @"\b(?:закрой|закрыть|закрывай|опусти|опустить|запечатай)\b"))
                return new ActionSpec { Value = "0", Reply = "Закрываю", Infinitive = "закрыть" };
            if (Regex.IsMatch(text, @"\b(?:включи|включить|включай|запусти|запустить|зажги)\b"))
                return new ActionSpec { Value = "1", Reply = "Включаю", Infinitive = "включить" };
            if (Regex.IsMatch(text, @"\b(?:выключи|выключить|выключай|останови|остановить|погаси)\b"))
                return new ActionSpec { Value = "0", Reply = "Выключаю", Infinitive = "выключить" };
            var set = Regex.Match(text, @"(?:установи|установить|поставь|поставить|задай|задать|назначь)\s+(-?\d+(?:[.,]\d+)?)");
            if (set.Success) return new ActionSpec { Value = set.Groups[1].Value.Replace(',', '.'), Reply = "Устанавливаю " + set.Groups[1].Value, Infinitive = "установить значение" };
            return null;
        }

        private LocalCommandResult ParseSmartRule(string text, IList<MarfaDevice> devices)
        {
            var durationMatch = Regex.Match(text,
                @"(?:больше|дольше|свыше|более)\s+(\d+(?:[.,]\d+)?)\s*(минут(?:а|ы)?|мин|час(?:а|ов)?|ч)\b");
            if (durationMatch.Success &&
                ContainsAny(text, "автомат", "управлен") &&
                ContainsAny(text, "включен", "включена", "включено", "включены", "работает", "активен", "активна"))
            {
                var durationMs = ParseDurationMilliseconds(durationMatch);
                var durationAction = DetectAction(text);
                if (durationMs <= 0 || durationAction == null)
                    return Result(LocalCommandAction.CLARIFY, "Укажите, какое действие выполнить после превышения времени работы автомата.");
                double minutes = durationMs / 60000.0;
                // Android resolves the automation toggle against the complete
                // utterance, not only the clause after the action verb. Context
                // may precede the verb ("... дольше 20 минут в теплице, выключи насос").
                var resolution = analytical.ResolveControl(text, devices, durationAction.Value);
                var toggleCandidates = resolution.Candidates
                    .Where(x => x.Widget.Type == MarfaWidgetType.TOGGLE)
                    .GroupBy(x => x.Device.Id + "/" + x.Widget.Id).Select(g => g.First()).ToList();
                var chosen = resolution.Candidate != null && resolution.Candidate.Widget.Type == MarfaWidgetType.TOGGLE
                    ? resolution.Candidate : toggleCandidates.Count == 1 ? toggleCandidates[0] : null;
                if (chosen != null && devices.SelectMany(d => d.Widgets ?? new List<MarfaWidgetState>())
                    .Count(w => Same(w.Id, chosen.Widget.Id)) != 1)
                    return Result(LocalCommandAction.CLARIFY,
                        "ID переключателя «" + chosen.Widget.Id + "» повторяется на нескольких ESP. Назначьте уникальные ID, затем повторите правило.");
                if (chosen == null && toggleCandidates.GroupBy(x => x.Widget.Id, StringComparer.Ordinal).Any(g => g.Count() > 1))
                    return Result(LocalCommandAction.CLARIFY,
                        "У нескольких переключателей совпадают ID. Для сценария с длительностью нужны уникальные ID элементов.");
                if (chosen == null)
                {
                    pending.Clear();
                    pending.Add(new Pending {
                        OriginalText = text, Kind = LocalCommandAction.SMART_RULE, Action = durationAction,
                        Candidates = toggleCandidates.Select(x => new Candidate { Device = x.Device, Widget = x.Widget, Score = x.Score }).ToList(),
                        DurationMinutes = minutes
                    });
                    dialog.SetPending(text);
                    return Result(LocalCommandAction.CLARIFY,
                        toggleCandidates.Count == 0
                            ? "Не нашла переключатель автомата. Уточните, какой автомат должен выключаться по времени."
                            : "Нашла несколько автоматов. Уточните нужный или скажите «обе», чтобы создать отдельные правила для каждого.");
                }
                return CreateDurationRuleResult(chosen.Device, chosen.Widget, durationAction, minutes);
            }

            var upperMatch = Regex.Match(text,
                @"(?:(?:стала|стал|стали|поднялась|поднялся|поднялось|станет|стать)\s+)?(?:выше|больше|превысит|превысить|достигнет|достичь)\s*(-?\d+(?:[.,]\d+)?)");
            var lowerMatch = Regex.Match(text,
                @"(?:(?:стала|стал|стали|опустилась|опустился|опустилось|станет|стать)\s+)?(?:ниже|меньше|опустится|опуститься)\s*(-?\d+(?:[.,]\d+)?)");
            var thresholdMatch = upperMatch.Success ? upperMatch : lowerMatch;
            if (!thresholdMatch.Success)
            {
                RememberUnresolvedSmartRule(text);
                return Result(LocalCommandAction.CLARIFY, "Укажите порог условия, например: «если температура выше 25 градусов, открой форточку».");
            }

            double threshold;
            if (!Double.TryParse(thresholdMatch.Groups[1].Value.Replace(',', '.'),
                NumberStyles.Number, CultureInfo.InvariantCulture, out threshold))
                return Result(LocalCommandAction.CLARIFY, "Не удалось разобрать числовой порог условия.");

            string operatorText = lowerMatch.Success && !upperMatch.Success ? "<" : ">";
            string tail = text.Substring(Math.Min(text.Length, thresholdMatch.Index + thresholdMatch.Length));
            tail = Regex.Replace(tail, @"^\s*(?:градусов?|градуса?|град)?\s*(?:тогда|то|и)?\s*", "");
            tail = tail.Trim(' ', ',', '.', ':', ';', '-');
            var action = DetectAction(tail) ?? DetectAction(text);
            if (action == null)
            {
                RememberUnresolvedSmartRule(text);
                return Result(LocalCommandAction.CLARIFY, "Укажите действие после условия: что Марфа должна включить, выключить, открыть или закрыть?");
            }

            var sensorResolution = analytical.ResolveSensor(text, devices);
            if (sensorResolution.Candidate == null)
            {
                RememberUnresolvedSmartRule(text);
                return Result(LocalCommandAction.CLARIFY,
                    sensorResolution.Clarification ?? "Уточните датчик, по которому проверять условие.");
            }

            string sensorText = text.Substring(0, thresholdMatch.Index);
            string targetText = (sensorText + " " + tail).Trim();
            var targetResolution = analytical.ResolveControl(targetText, devices, action.Value);
            if (targetResolution.Candidate == null)
            {
                RememberUnresolvedSmartRule(text);
                return Result(LocalCommandAction.CLARIFY,
                    targetResolution.Clarification ?? "Уточните устройство, которым управлять при выполнении условия.");
            }

            var sensor = sensorResolution.Candidate;
            var target = targetResolution.Candidate;
            int sensorIdCount = devices.SelectMany(d => d.Widgets ?? new List<MarfaWidgetState>())
                .Count(w => Same(w.Id, sensor.Widget.Id));
            int targetIdCount = devices.SelectMany(d => d.Widgets ?? new List<MarfaWidgetState>())
                .Count(w => Same(w.Id, target.Widget.Id));
            if (sensorIdCount != 1 || targetIdCount != 1)
                return Result(LocalCommandAction.CLARIFY,
                    "Для условного сценария ID датчика и исполнительного элемента должны быть уникальными во всей конфигурации ESP32.");

            var item = new LocalCommandActionItem
            {
                DeviceId = target.Device.Id, WidgetId = target.Widget.Id, Value = action.Value
            };
            var plan = new ScenarioCommandPlan { Actions = new List<LocalCommandActionItem> { item } };
            return new LocalCommandResult
            {
                Action = LocalCommandAction.SMART_RULE,
                Reply = "Поняла правило: если " + (sensor.Widget.Title ?? sensor.Widget.Id) + " " +
                    operatorText + " " + threshold.ToString(CultureInfo.InvariantCulture) + ", " +
                    action.Infinitive + " " + (target.Widget.Title ?? target.Widget.Id),
                ConditionDeviceId = sensor.Device.Id,
                ConditionWidgetId = sensor.Widget.Id,
                ConditionOperator = operatorText,
                ConditionThreshold = threshold,
                ActionDeviceId = target.Device.Id,
                ActionWidgetId = target.Widget.Id,
                ActionValue = action.Value,
                ActionItems = new List<LocalCommandActionItem> { item },
                ScenarioPlan = plan
            };
        }

        private void RememberUnresolvedSmartRule(string text)
        {
            pending.Clear();
            pending.Add(new Pending {
                OriginalText = text,
                Kind = LocalCommandAction.SMART_RULE,
                Action = DetectAction(text),
                Candidates = new List<Candidate>()
            });
            dialog.SetPending(text);
        }

        private static long ParseDurationMilliseconds(Match match)
        {
            double amount;
            if (match == null || !Double.TryParse(match.Groups[1].Value.Replace(',', '.'),
                NumberStyles.Number, CultureInfo.InvariantCulture, out amount) || amount <= 0) return 0;
            string unit = match.Groups[2].Value;
            double minutes = unit.StartsWith("ч", StringComparison.Ordinal) ? amount * 60.0 : amount;
            return (long)Math.Min(MaxDelayMs, minutes * 60000.0);
        }

        private static LocalCommandResult CreateDurationRuleResult(
            MarfaDevice device, MarfaWidgetState widget, ActionSpec action, double durationMinutes)
        {
            string title = String.IsNullOrWhiteSpace(widget.Title) ? widget.Id : widget.Title;
            long durationMs = (long)(durationMinutes * 60000.0);
            var item = new LocalCommandActionItem { DeviceId = device.Id, WidgetId = widget.Id, Value = action.Value };
            return new LocalCommandResult
            {
                Action = LocalCommandAction.SMART_RULE,
                Reply = "Поняла правило: если " + title + " включён дольше " + FormatDelay(durationMs) + " — " + action.Infinitive,
                ConditionDeviceId = device.Id,
                ConditionWidgetId = widget.Id,
                ConditionOperator = "ON_FOR_GT",
                ConditionThreshold = durationMinutes,
                ActionDeviceId = device.Id,
                ActionWidgetId = widget.Id,
                ActionValue = action.Value,
                ActionItems = new List<LocalCommandActionItem> { item }
            };
        }

        private static bool IsValueQuestion(string text)
        {
            return ContainsAny(text, "сколько", "какая", "какое", "покажи", "показать", "скажи", "сказать", "узнай", "узнать", "что там");
        }
        private static bool LooksLikeSmartRule(string text)
        {
            bool conditional = ContainsAny(text, "если ", "когда ", "при температур", "как только", "при условии", "при условие");
            bool temperature = ContainsAny(text, "температур", "темп", "градус", "жарко", "холодно");
            bool duration = ContainsAny(text, "автомат", "управлен") &&
                Regex.IsMatch(text, @"(?:дольше|больше|свыше|более)\s+\d+(?:[.,]\d+)?\s*(?:минут(?:а|ы)?|мин|час(?:а|ов)?|ч)") &&
                ContainsAny(text, "включен", "включена", "включено", "включены", "работает", "активен", "активна", "активн");
            return conditional && (temperature || duration);
        }
        private static bool IsStop(string text) { return text == "стоп" || text == "остановить" || text == "остановись" || text == "отмена" || text == "отменить" || text == "отмен"; }
        private static bool HasNegatedAction(string text)
        {
            string raw = (text ?? "").ToLowerInvariant().Replace('ё', 'е');
            string normalized = Normalize(raw);
            const string verbs = @"(?:открой(?:те)?|открывай(?:те)?|открыть|открывать|закрой(?:те)?|закрывай(?:те)?|закрыть|закрывать|включи(?:те)?|включай(?:те)?|включить|включать|выключи(?:те)?|выключай(?:те)?|выключить|выключать|вруби(?:те)?|врубить|выруби(?:те)?|вырубить|запусти(?:те)?|запустить|останови(?:те)?|остановить|погаси(?:те)?|погасить|распахни(?:те)?|распахнуть|подними(?:те)?|поднять|опусти(?:те)?|опустить)";
            string pattern = @"\bне\s+" + verbs + @"\b|\bне\s+(?:надо|нужно|следует)\s+" + verbs + @"\b";
            return Regex.IsMatch(raw, pattern) || Regex.IsMatch(normalized, pattern);
        }

        private static long ParseTime(string text)
        {
            var relative = Regex.Match(text, @"(?:через|спустя)\s+(.+)");
            if (relative.Success)
            {
                string tail = relative.Groups[1].Value;
                if (ContainsAny(tail, "полчаса", "полчасика")) return 30L * 60000L;
                if (ContainsAny(tail, "полтора часа", "полтора час")) return 90L * 60000L;
                long minutes = 0; bool found = false;
                foreach (Match m in Regex.Matches(tail, @"(\d+(?:[.,]\d+)?)\s*(час(?:а|ов)?|ч|минут(?:а|ы)?|мин)"))
                {
                    double n;
                    if (!Double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out n)) continue;
                    string unit = m.Groups[2].Value;
                    minutes += unit.StartsWith("ч", StringComparison.Ordinal) ? (long)(n * 60.0) : (long)n;
                    found = true;
                }
                var nums = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) {
                    {"один",1},{"одна",1},{"одно",1},{"два",2},{"две",2},{"три",3},{"четыре",4},{"пять",5},
                    {"шесть",6},{"семь",7},{"восемь",8},{"девять",9},{"десять",10},{"пятнадцать",15},
                    {"двадцать",20},{"тридцать",30},{"сорок",40},{"пятьдесят",50},{"шестьдесят",60}
                };
                foreach (Match word in Regex.Matches(tail,
                    @"\b(один|одна|одно|два|две|три|четыре|пять|шесть|семь|восемь|девять|десять|пятнадцать|двадцать|тридцать|сорок|пятьдесят|шестьдесят)\s+(час(?:а|ов)?|ч|минут(?:а|ы)?|мин)\b"))
                {
                    int n;
                    if (!nums.TryGetValue(word.Groups[1].Value, out n)) continue;
                    minutes += word.Groups[2].Value.StartsWith("ч", StringComparison.Ordinal) ? n * 60L : n;
                    found = true;
                }
                var halfHour = Regex.Match(tail, @"(\d+)\s+с\s+половиной\s+час");
                if (halfHour.Success)
                {
                    long wholeHours;
                    if (Int64.TryParse(halfHour.Groups[1].Value, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out wholeHours))
                    {
                        minutes += wholeHours * 60L + 30L;
                        found = true;
                    }
                }
                if (found && minutes > 0)
                    return Math.Min(MaxDelayMs, minutes * 60000L);
                // Android falls through to absolute clock-time parsing when
                // the text after "через/спустя" is not a valid duration.
            }

            var absolute = Regex.Match(text, @"\b(?:в|к)\s+(\d{1,2})(?::(\d{2}))?(?:\s*(?:час(?:а|ов)?|ч))?\b");
            if (absolute.Success)
            {
                int hour, minute = 0;
                if (Int32.TryParse(absolute.Groups[1].Value, out hour) &&
                    (absolute.Groups[2].Value.Length == 0 || Int32.TryParse(absolute.Groups[2].Value, out minute)) &&
                    hour >= 0 && hour <= 23 && minute >= 0 && minute <= 59)
                    return DelayUntil(hour, minute);
                // Android stops time parsing when the first numeric clock
                // expression is invalid; do not reinterpret a later word-time.
                return 0;
            }

            var wordTime = Regex.Match(text,
                @"\b(?:в|к)\s+(один|два|три|четыре|пять|шесть|семь|восемь|девять|десять|одиннадцать|двенадцать|тринадцать|четырнадцать|пятнадцать|шестнадцать|семнадцать|восемнадцать|девятнадцать|двадцать один|двадцать два|двадцать три|двадцать)\s*(?:час(?:а|ов)?|ч)?\b");
            if (wordTime.Success)
            {
                int hour = ParseRussianNumber(wordTime.Groups[1].Value);
                if (hour >= 0 && hour <= 23) return DelayUntil(hour, 0);
            }
            return 0;
        }

        private static int ParseRussianNumber(string value)
        {
            string number = Normalize(value ?? "");
            var values = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) {
                { "один",1 }, { "одна",1 }, { "одно",1 }, { "два",2 }, { "две",2 }, { "три",3 },
                { "четыре",4 }, { "пять",5 }, { "шесть",6 }, { "семь",7 }, { "восемь",8 }, { "девять",9 },
                { "десять",10 }, { "одиннадцать",11 }, { "двенадцать",12 }, { "тринадцать",13 },
                { "четырнадцать",14 }, { "пятнадцать",15 }, { "шестнадцать",16 }, { "семнадцать",17 },
                { "восемнадцать",18 }, { "девятнадцать",19 }, { "двадцать",20 },
                { "двадцать один",21 }, { "двадцать два",22 }, { "двадцать три",23 }
            };
            int result;
            return values.TryGetValue(number, out result) ? result : -1;
        }

        private static long DelayUntil(int hour, int minute)
        {
            DateTime now = DateTime.Now;
            DateTime target = new DateTime(now.Year, now.Month, now.Day, hour, minute, 0);
            if (target <= now) target = target.AddDays(1);
            return (long)Math.Min(MaxDelayMs, (target - now).TotalMilliseconds);
        }

        private static string BuildClarification(IList<Candidate> candidates, ActionSpec action)
        {
            var contexts = candidates.Select(c => ContextLabel(c)).Where(x => x.Length > 0).Distinct().ToList();
            var objects = candidates.Select(c => ObjectLabel(c)).Where(x => x.Length > 0).Distinct().ToList();
            string verb = action == null ? "выбрать" : action.Infinitive;
            string objectText = objects.Count == 0 ? "" : " " + String.Join(" и ", objects);
            if (contexts.Count > 1) return "Уточните, где " + verb + objectText + ": " + String.Join(" или ", contexts) + "?";
            if (objects.Count > 1) return "Уточните, какой объект выбрать: " + String.Join(" или ", objects) + "?";
            return "Уточните, чем именно управлять.";
        }
        private static string ContextLabel(Candidate c)
        {
            string page = (c.Widget.Page ?? "").Trim();
            if (page.Length > 0 && !page.Equals("Основная", StringComparison.OrdinalIgnoreCase)) return page;
            string name = (c.Device.Name ?? "").Trim();
            return Regex.IsMatch(name, @"^[0-9a-fA-F]{8,}(?:-[0-9a-fA-F]{4,})*$") ? "" : name;
        }
        private static string ObjectLabel(Candidate c)
        {
            string title = String.IsNullOrWhiteSpace(c.Widget.Title) ? "объект" : c.Widget.Title;
            title = Regex.Replace(title, @"(?i)\b(?:закрыта|закрыто|закрыт|открыта|открыто|открыт|состояние|статус|индикатор|положение)\b", " ");
            title = Regex.Replace(title, @"\s+", " ").Trim();
            return title.Length == 0 ? "объект" : title;
        }
        private static string ControlReply(ActionSpec action, string title, long delay, int count)
        {
            string clean = Regex.Replace(title ?? "", @"(?i)\b(?:закрыта|закрыто|закрыт|открыта|открыто|открыт)\b", " ");
            clean = Regex.Replace(clean, @"\s+", " ").Trim();
            if (clean.Length == 0) clean = title ?? "объект";
            string baseText = count > 1 ? action.Reply + ": выполняю " + count + " " + RussianItemForm(count) : action.Reply + ": " + clean;
            return delay > 0 ? baseText + " через " + FormatDelay(delay) : baseText;
        }
        private static string RussianItemForm(int count)
        {
            int value = Math.Abs(count) % 100;
            if (value >= 11 && value <= 14) return "элементов";
            value %= 10;
            if (value == 1) return "элемент";
            if (value >= 2 && value <= 4) return "элемента";
            return "элементов";
        }

        private static string FormatDelay(long ms)
        {
            long minutes = Math.Max(1, ms / 60000), hours = minutes / 60, rest = minutes % 60;
            if (hours > 0 && rest > 0) return hours + " ч " + rest + " мин";
            if (hours > 0) return hours + " ч";
            return minutes + " мин";
        }
        private LocalCommandResult Remember(LocalCommandResult result, string text)
        {
            dialog.Remember(text, result);
            return result;
        }
        public DialogTargetContext DialogSnapshot() { return dialog.Snapshot(); }
        public void ClearDialogContext()
        {
            dialog.Clear(); pending.Clear(); pendingResolvedResults.Clear(); lastControlCandidates.Clear(); lastAction = null;
        }
        private static LocalCommandResult Result(LocalCommandAction action, string reply, long delay = 0)
        { return new LocalCommandResult { Action = action, Reply = reply, DelayMs = delay }; }
        private static string Normalize(string value)
        {
            // Keep internal time/decimal separators: Android normalize() preserves
            // ':' and ',' so ParseTime can read HH:mm and decimal durations.
            return RussianSemanticNormalizer.Normalize(EmojiSemanticText.Normalize(value ?? ""));
        }
        private static bool Same(string left, string right)
        {
            return String.Equals(left ?? "", right ?? "", StringComparison.Ordinal);
        }
        private static bool ContainsAny(string text, params string[] words) { return words.Any(w => (text ?? "").Contains(w)); }
    }
}