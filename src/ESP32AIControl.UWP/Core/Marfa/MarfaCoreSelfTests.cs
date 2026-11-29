using System;
using System.Collections.Generic;
using System.Linq;

namespace ESP32AIControl.UWP.Core.Marfa
{
    /// <summary>Offline smoke tests for Marfa language resolution, dialogue and learned phrases.</summary>
    public static class MarfaCoreSelfTests
    {
        private sealed class Repository : ITrainedCommandRepository
        {
            private readonly IList<TrainedVoiceCommand> items;
            public Repository(IList<TrainedVoiceCommand> commands) { items = commands; }
            public IList<TrainedVoiceCommand> Load() { return items; }
        }

        public static string Run()
        {
            var output = new List<string>();
            int passed = 0, failed = 0;
            Case(output, "Dialog target title strips delay suffix even without colon marker", () =>
            {
                var context = new DialogContext();
                context.Remember("включи свет", new LocalCommandResult
                {
                    Action = LocalCommandAction.CONTROL,
                    Reply = "свет через пять минут",
                    ActionItems = new List<LocalCommandActionItem>
                    {
                        new LocalCommandActionItem { DeviceId = "d1", WidgetId = "light", Value = "1" }
                    }
                });
                Check(context.Snapshot() != null && context.Snapshot().Title == "свет",
                    "dialog target title retained the delay suffix");
            }, ref passed, ref failed);
            Case(output, "Identical sensors request clarification", () =>
            {
                var result = new MarfaAnalyticalEngine().ResolveSensor("какая температура", SensorDevices());
                Check(result.Candidate == null && result.Clarification != null &&
                    result.Clarification.Contains("Помидоры") && result.Clarification.Contains("Огурцы"), "sensor ambiguity not reported");
            }, ref passed, ref failed);
            Case(output, "Explicit page resolves identical sensors", () =>
            {
                var result = new MarfaAnalyticalEngine().ResolveSensor("какая температура на вкладке Огурцы", SensorDevices());
                Check(result.Candidate != null && result.Candidate.Widget.Id == "t2", "wrong sensor selected");
            }, ref passed, ref failed);
            Case(output, "Humidity resolves by semantic type", () =>
            {
                var result = new MarfaAnalyticalEngine().ResolveSensor("какая влажность", SensorDevices());
                Check(result.Candidate != null && result.Candidate.Widget.Id == "h1", "humidity sensor not selected");
            }, ref passed, ref failed);
            Case(output, "Explicit sensor ID trims whitespace like Android", () =>
            {
                var devices = new List<MarfaDevice> { Device("d1",
                    Widget("  TEMP-C  ", "Датчик", MarfaWidgetType.VALUE, "22", "Огурцы")) };
                var result = new MarfaAnalyticalEngine().ResolveSensor("покажи датчик TEMP-C", devices);
                Check(result.Candidate != null && result.Candidate.Widget.Id.Trim() == "TEMP-C", "trimmed sensor ID was not resolved");
            }, ref passed, ref failed);
            Case(output, "Door state widget aliases are recognized as logical controls", () =>
            {
                var devices = new List<MarfaDevice> { Device("d1",
                    Widget("DOOR-STATE", "Состояние двери", MarfaWidgetType.TOGGLE, "0", "Теплица"),
                    Widget("DOOR-RELAY", "Реле двери", MarfaWidgetType.TOGGLE, "0", "Теплица")) };
                var result = new MarfaAnalyticalEngine().ResolveControl("открой дверь на вкладке Теплица", devices, "1");
                Check(result.Candidate != null && result.Candidate.Widget.Id == "DOOR-STATE", "logical door state control was not preferred");
            }, ref passed, ref failed);
            Case(output, "Explicit widget ID trims whitespace like Android", () =>
            {
                var devices = new List<MarfaDevice> { Device("d1",
                    Widget("  RELAY-1  ", "Реле", MarfaWidgetType.TOGGLE, "0", "Теплица")) };
                var result = new MarfaAnalyticalEngine().ResolveControl("включи RELAY-1", devices, "1");
                Check(result.Candidate != null && result.Candidate.Widget.Id.Trim() == "RELAY-1", "trimmed control ID was not resolved");
            }, ref passed, ref failed);
            Case(output, "Explicit widget ID is authoritative", () =>
            {
                var result = new MarfaAnalyticalEngine().ResolveSensor("покажи датчик t2", SensorDevices());
                Check(result.Candidate != null && result.Candidate.Widget.Id == "t2", "explicit ID ignored");
            }, ref passed, ref failed);
            Case(output, "Russian inflection and emoji page context resolve the right sensor", () =>
            {
                var devices = new List<MarfaDevice> { Device("g",
                    Widget("t1", "Температура", MarfaWidgetType.VALUE, "25", "Теплица 🍅", "°C"),
                    Widget("t2", "Температура", MarfaWidgetType.VALUE, "26", "Теплица 🥒", "°C")) };
                var result = new MarfaAnalyticalEngine().ResolveSensor("какая температура огурцами", devices);
                Check(result.Candidate != null && result.Candidate.Widget.Id == "t2", "emoji page context was not matched");
            }, ref passed, ref failed);
            Case(output, "Unknown object context never falls back to an arbitrary sensor", () =>
            {
                var result = new MarfaAnalyticalEngine().ResolveSensor("какая температура баклажанов", SensorDevices());
                Check(result.Candidate == null && result.Clarification != null &&
                    result.Clarification.Contains("баклажанов"), "unknown context did not request clarification");
            }, ref passed, ref failed);
            Case(output, "Control context matches object name and generic widget title together", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("AUTO", "Автомат управления", MarfaWidgetType.TOGGLE, "1", "Огурцы")) };
                var result = new MarfaAnalyticalEngine().ResolveControl("выключи автомат управления огурцами", devices, "0");
                Check(result.Candidate != null && result.Candidate.Widget.Id == "AUTO",
                    "generic control was not resolved using the object context");
            }, ref passed, ref failed);
            Case(output, "Spoken door does not select generic close buttons", () =>
            {
                var devices = new List<MarfaDevice> { Device("d1",
                    Widget("close1", "закрыть", MarfaWidgetType.BUTTON, "0", "Теплица 1"),
                    Widget("door1", "дверь", MarfaWidgetType.TOGGLE, "1", "Теплица 1"),
                    Widget("close2", "закрыть", MarfaWidgetType.BUTTON, "0", "Теплица 2"),
                    Widget("door2", "дверь", MarfaWidgetType.TOGGLE, "1", "Теплица 2")) };
                var result = new MarfaAnalyticalEngine().ResolveControl("закрой дверь", devices, "0");
                Check(result.Candidate == null, "ambiguous door request selected a generic close button or one door");
                Check(result.Candidates.All(x => (x.Widget.Title ?? "").IndexOf("дверь", StringComparison.OrdinalIgnoreCase) >= 0),
                    "candidate list contains a generic close button");
                Check(result.Clarification != null && result.Clarification.IndexOf("дверь", StringComparison.OrdinalIgnoreCase) >= 0,
                    "door clarification was not produced");
            }, ref passed, ref failed);
            Case(output, "Vent entity matcher retains Android fallback for generic vent labels", () =>
            {
                var devices = new List<MarfaDevice> { Device("d1",
                    Widget("v1", "Вент", MarfaWidgetType.TOGGLE, "0", "Теплица")) };
                var engine = new MarfaAnalyticalEngine();
                Check(engine.ResolveControl("открой вент на вкладке Теплица", devices, "1").Candidate != null,
                    "Android fallback for vent label was lost");
            }, ref passed, ref failed);
            Case(output, "Explicit limit-switch request never falls back to temperature", () =>
            {
                var result = new MarfaAnalyticalEngine().ResolveSensor("покажи концевик", SensorDevices());
                Check(result.Candidate == null && result.Clarification != null &&
                    result.Clarification.Contains("концевик"), "limit-switch fallback was not blocked");
            }, ref passed, ref failed);
            Case(output, "Value question is read locally", () =>
            {
                var result = new MarfaCommandEngine().Parse("скажи температуру огурцов", SensorDevices());
                Check(result.Action == LocalCommandAction.READ_VALUE && result.WidgetId == "t2" &&
                    result.Reply.Contains("26"), "value question did not resolve");
            }, ref passed, ref failed);
            Case(output, "Sensor question is dispatched before actuator verb detection", () =>
            {
                var devices = new List<MarfaDevice> { Device("home",
                    Widget("PUMP", "Насос", MarfaWidgetType.TOGGLE, "0", "Дом")) };
                var result = new MarfaCommandEngine().Parse("покажи как включить насос", devices);
                Check(result.Action == LocalCommandAction.CLARIFY &&
                    result.Action != LocalCommandAction.CONTROL,
                    "question phrase was misinterpreted as an actuator command");
            }, ref passed, ref failed);
            Case(output, "Parses spoken Russian absolute clock time", () =>
            {
                var devices = new List<MarfaDevice> { Device("d1",
                    Widget("door1", "Дверь", MarfaWidgetType.TOGGLE, "0", "Теплица")) };
                var result = new MarfaCommandEngine().Parse("открой дверь в двадцать один час", devices);
                Check(result.Action == LocalCommandAction.CONTROL && result.DelayMs > 0 &&
                    result.DelayMs <= 24L * 60L * 60L * 1000L, "spoken absolute time was not converted to a delay");
            }, ref passed, ref failed);
            Case(output, "Invalid numeric clock time blocks later spoken time", () =>
            {
                var devices = new List<MarfaDevice> { Device("d1",
                    Widget("door1", "Дверь", MarfaWidgetType.TOGGLE, "0", "Теплица")) };
                var result = new MarfaCommandEngine().Parse("открой дверь в 25 и в пять часов", devices);
                Check(result.Action == LocalCommandAction.CONTROL && result.DelayMs == 0,
                    "invalid first numeric clock time was reinterpreted using a later spoken hour");
            }, ref passed, ref failed);
            Case(output, "Unrecognized relative time falls through to absolute clock time", () =>
            {
                var devices = new List<MarfaDevice> { Device("d1",
                    Widget("door1", "Дверь", MarfaWidgetType.TOGGLE, "0", "Теплица")) };
                var result = new MarfaCommandEngine().Parse(
                    "открой дверь через некоторое время в 18:30", devices);
                Check(result.Action == LocalCommandAction.CONTROL && result.DelayMs > 0 &&
                    result.DelayMs <= 24L * 60L * 60L * 1000L,
                    "invalid relative duration blocked the later absolute clock time");
            }, ref passed, ref failed);
            Case(output, "Ambiguous door clarification keeps the action", () =>
            {
                var devices = DoorDevices();
                var engine = new MarfaCommandEngine();
                var first = engine.Parse("открой дверь", devices);
                var second = engine.Parse("вторую", devices);
                Check(first.Action == LocalCommandAction.CLARIFY, "first turn did not ask for clarification");
                Check(second.Action == LocalCommandAction.CONTROL && second.WidgetId == "door2" && second.Value == "1",
                    "ordinal follow-up did not resolve door2");
            }, ref passed, ref failed);
            Case(output, "Explicit page resolves duplicate door controls", () =>
            {
                var result = new MarfaCommandEngine().Parse("открой дверь на вкладке Теплица 2", DoorDevices());
                Check(result.Action == LocalCommandAction.CONTROL && result.WidgetId == "door2", "page context did not resolve door2");
            }, ref passed, ref failed);
            Case(output, "Smart rule resolves sensor and action using trailing page context", () =>
            {
                var devices = new List<MarfaDevice> { Device("greenhouse",
                    Widget("TEMP", "Температура", MarfaWidgetType.VALUE, "24", "Огурцы", "°C"),
                    Widget("VENT", "Форточка", MarfaWidgetType.TOGGLE, "0", "Огурцы")) };
                var result = new MarfaCommandEngine().Parse(
                    "если температура выше 25 градусов на вкладке Огурцы, открой форточку", devices);
                Check(result.Action == LocalCommandAction.SMART_RULE &&
                    result.ConditionWidgetId == "TEMP" && result.ActionWidgetId == "VENT" &&
                    result.ConditionOperator == ">", "threshold smart rule did not resolve its sensor and target");
            }, ref passed, ref failed);
            Case(output, "Temperature smart rule resumes after sensor clarification", () =>
            {
                var devices = new List<MarfaDevice> { Device("greenhouse",
                    Widget("TEMP-T", "Температура помидоров", MarfaWidgetType.VALUE, "29", "Помидоры", "°C"),
                    Widget("TEMP-C", "Температура огурцов", MarfaWidgetType.VALUE, "24", "Огурцы", "°C"),
                    Widget("VENT-T", "Форточка", MarfaWidgetType.TOGGLE, "0", "Помидоры"),
                    Widget("VENT-C", "Форточка", MarfaWidgetType.TOGGLE, "0", "Огурцы")) };
                var engine = new MarfaCommandEngine();
                var clarification = engine.Parse("если температура больше 25 градусов, открой форточку", devices);
                Check(clarification.Action == LocalCommandAction.CLARIFY,
                    "ambiguous sensor/action pair did not request clarification");
                var result = engine.Parse("помидоры", devices);
                Check(result.Action == LocalCommandAction.SMART_RULE &&
                    result.ConditionWidgetId == "TEMP-T" && result.ActionWidgetId == "VENT-T" &&
                    result.ConditionOperator == ">",
                    "page clarification did not resume the original threshold rule");
            }, ref passed, ref failed);
            Case(output, "Smart rule accepts falling-temperature grammar", () =>
            {
                var devices = new List<MarfaDevice> { Device("greenhouse",
                    Widget("TEMP", "Температура", MarfaWidgetType.VALUE, "19", "Теплица", "°C"),
                    Widget("VENT", "Форточка", MarfaWidgetType.TOGGLE, "1", "Теплица")) };
                var result = new MarfaCommandEngine().Parse(
                    "если температура опустилась ниже 18 градусов, закрой форточку", devices);
                Check(result.Action == LocalCommandAction.SMART_RULE && result.ConditionOperator == "<" &&
                    result.ConditionThreshold == 18, "falling-temperature threshold was not parsed");
            }, ref passed, ref failed);
            Case(output, "Duration smart rule resolves the target from its action clause", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("PUMP", "Насос", MarfaWidgetType.TOGGLE, "1", "Теплица")) };
                var result = new MarfaCommandEngine().Parse(
                    "если автомат включен дольше 20 минут, выключи насос", devices);
                Check(result.Action == LocalCommandAction.SMART_RULE &&
                    result.ConditionWidgetId == "PUMP" && result.ConditionOperator == "ON_FOR_GT" &&
                    result.ConditionThreshold == 20, "duration automation rule was not created");
            }, ref passed, ref failed);
            Case(output, "Duration smart rule retains context before its action verb", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("PUMP-G", "Насос", MarfaWidgetType.TOGGLE, "1", "Гараж"),
                    Widget("PUMP-T", "Насос", MarfaWidgetType.TOGGLE, "1", "Теплица")) };
                var result = new MarfaCommandEngine().Parse(
                    "если автомат включен дольше 20 минут в теплице, выключи насос", devices);
                Check(result.Action == LocalCommandAction.SMART_RULE &&
                    result.ConditionWidgetId == "PUMP-T" && result.ActionWidgetId == "PUMP-T",
                    "leading page context was dropped before duration-target resolution");
            }, ref passed, ref failed);
            Case(output, "Relative decimal duration truncates each component like Android", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("PUMP", "Насос", MarfaWidgetType.TOGGLE, "1", "Теплица")) };
                var result = new MarfaCommandEngine().Parse(
                    "выключи насос через 0,5 минуты 1 минута", devices);
                Check(result.Action == LocalCommandAction.CONTROL && result.DelayMs == 60000L,
                    "decimal minute components were not truncated individually like Android");
            }, ref passed, ref failed);
            Case(output, "Duration smart rule accepts the Android 'свыше' form and active state", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("PUMP", "Насос", MarfaWidgetType.TOGGLE, "1", "Теплица")) };
                var result = new MarfaCommandEngine().Parse(
                    "если автомат активна свыше 20 минут, выключи насос", devices);
                Check(result.Action == LocalCommandAction.SMART_RULE &&
                    result.ConditionWidgetId == "PUMP" && result.ConditionThreshold == 20,
                    "normalized duration comparator or active-state word was lost");
            }, ref passed, ref failed);
            Case(output, "Temperature rule accepts normalized 'превысит' form", () =>
            {
                var devices = new List<MarfaDevice> { Device("greenhouse",
                    Widget("TEMP", "Температура", MarfaWidgetType.VALUE, "24", "Огурцы", "°C"),
                    Widget("VENT", "Форточка", MarfaWidgetType.TOGGLE, "0", "Огурцы")) };
                var result = new MarfaCommandEngine().Parse(
                    "если температура превысит 25 градусов, открой форточку", devices);
                Check(result.Action == LocalCommandAction.SMART_RULE &&
                    result.ConditionWidgetId == "TEMP" && result.ActionWidgetId == "VENT" &&
                    result.ConditionOperator == ">", "normalized upper-threshold verb was not accepted");
            }, ref passed, ref failed);
            Case(output, "Temperature rule accepts 'при условии' and normalized 'достигнет'", () =>
            {
                var devices = new List<MarfaDevice> { Device("greenhouse",
                    Widget("TEMP", "Температура", MarfaWidgetType.VALUE, "24", "Огурцы", "°C"),
                    Widget("VENT", "Форточка", MarfaWidgetType.TOGGLE, "0", "Огурцы")) };
                var result = new MarfaCommandEngine().Parse(
                    "при условии температура достигнет 25 градусов, открой форточку", devices);
                Check(result.Action == LocalCommandAction.SMART_RULE &&
                    result.ConditionWidgetId == "TEMP" && result.ActionWidgetId == "VENT" &&
                    result.ConditionOperator == ">", "conditional prefix or normalized threshold verb was lost");
            }, ref passed, ref failed);
            Case(output, "Smart rule dispatch accepts the Android temperature abbreviation", () =>
            {
                var devices = new List<MarfaDevice> { Device("greenhouse",
                    Widget("TEMP", "Температура", MarfaWidgetType.VALUE, "24", "Огурцы", "°C"),
                    Widget("VENT", "Форточка", MarfaWidgetType.TOGGLE, "0", "Огурцы")) };
                var result = new MarfaCommandEngine().Parse(
                    "если темп выше 25 градусов, открой форточку", devices);
                Check(result.Action == LocalCommandAction.SMART_RULE &&
                    result.ConditionWidgetId == "TEMP" && result.ActionWidgetId == "VENT",
                    "abbreviated temperature rule fell through to ordinary control");
            }, ref passed, ref failed);
            Case(output, "Smart rule dispatch accepts compact hour units", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("PUMP", "Насос", MarfaWidgetType.TOGGLE, "1", "Теплица")) };
                var result = new MarfaCommandEngine().Parse(
                    "если автомат включен дольше 20ч, выключи насос", devices);
                Check(result.Action == LocalCommandAction.SMART_RULE &&
                    result.ConditionWidgetId == "PUMP" && result.ConditionThreshold == 120,
                    "compact hour duration was not routed to smart-rule parser");
            }, ref passed, ref failed);
            Case(output, "Relative duration combines multiple spoken units", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("PUMP", "Насос", MarfaWidgetType.TOGGLE, "1", "Теплица")) };
                var result = new MarfaCommandEngine().Parse(
                    "выключи насос через один час двадцать минут", devices);
                Check(result.Action == LocalCommandAction.CONTROL &&
                    result.DelayMs == 4800000L,
                    "compound spoken duration was not accumulated to 80 minutes");
            }, ref passed, ref failed);
            Case(output, "Relative duration understands half-hour suffix", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("PUMP", "Насос", MarfaWidgetType.TOGGLE, "1", "Теплица")) };
                var result = new MarfaCommandEngine().Parse(
                    "выключи насос через 2 с половиной часа", devices);
                Check(result.Action == LocalCommandAction.CONTROL &&
                    result.DelayMs == 9000000L,
                    "two and a half hours was not parsed as 150 minutes");
            }, ref passed, ref failed);
            Case(output, "Absolute time keeps the HH:mm separator", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("PUMP", "Насос", MarfaWidgetType.TOGGLE, "1", "Теплица")) };
                DateTime now = DateTime.Now;
                DateTime target = new DateTime(now.Year, now.Month, now.Day, 18, 30, 0);
                if (target <= now) target = target.AddDays(1);
                long expected = (long)(target - now).TotalMilliseconds;
                var result = new MarfaCommandEngine().Parse("выключи насос в 18:30", devices);
                Check(result.Action == LocalCommandAction.CONTROL && result.DelayMs > 0 &&
                    Math.Abs(result.DelayMs - expected) < 5000,
                    "HH:mm was parsed as a whole-hour time");
            }, ref passed, ref failed);
            Case(output, "Decimal comma is preserved in relative duration", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("PUMP", "Насос", MarfaWidgetType.TOGGLE, "1", "Теплица")) };
                var result = new MarfaCommandEngine().Parse("выключи насос через 1,5 часа", devices);
                Check(result.Action == LocalCommandAction.CONTROL && result.DelayMs == 5400000L,
                    "decimal comma duration was not parsed as 90 minutes");
            }, ref passed, ref failed);
            Case(output, "Multi-action speech is split before target resolution", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("DOOR", "Дверь", MarfaWidgetType.TOGGLE, "0", "Теплица"),
                    Widget("LIGHT", "Свет", MarfaWidgetType.TOGGLE, "0", "Теплица")) };
                var split = MarfaMultiCommandSplitter.Split("открой дверь и включи свет", devices);
                Check(split.Count == 2, "expected two simple commands, got " + split.Count);
            }, ref passed, ref failed);
            Case(output, "Android 52-case splitter corpus representative parity", () =>
            {
                var devices = new List<MarfaDevice> { Device("greenhouse",
                    Widget("door-c", "Дверь", MarfaWidgetType.TOGGLE, "0", "Огурцы"),
                    Widget("door-t", "Дверь", MarfaWidgetType.TOGGLE, "0", "Помидоры"),
                    Widget("vent-c", "Форточка", MarfaWidgetType.TOGGLE, "0", "Огурцы"),
                    Widget("vent-t", "Форточка", MarfaWidgetType.TOGGLE, "0", "Помидоры")) };
                var cases = new[]
                {
                    new KeyValuePair<string, string[]>("Вруби свет огурцов", new[] { "включить свет огурец" }),
                    new KeyValuePair<string, string[]>("Для помидоров вруби свет", new[] { "включить свет помидор" }),
                    new KeyValuePair<string, string[]>("Лампу помидоров включи", new[] { "включить лампа помидор" }),
                    new KeyValuePair<string, string[]>("Открой дверь и форточку помидоров", new[] { "открыть дверь помидор", "открыть форточка помидор" }),
                    new KeyValuePair<string, string[]>("Открой дверь огурцов и форточку помидоров", new[] { "открыть дверь огурец", "открыть форточка помидор" }),
                    new KeyValuePair<string, string[]>("Открой дверь огурцов, включи свет помидоров и останови насос огурцов", new[] { "открыть дверь огурец", "включить свет помидор", "остановить насос огурец" }),
                    new KeyValuePair<string, string[]>("Включи свет огурцов и включи свет помидоров", new[] { "включить свет огурец", "включить свет помидор" }),
                    new KeyValuePair<string, string[]>("Открой дверь огурцов и помидоров", new[] { "открыть дверь огурец", "открыть дверь помидор" }),
                    new KeyValuePair<string, string[]>("Если температура выше 25 градусов, открой форточку помидоров", new[] { "если температура выше 25 градусов открыть форточка помидор" })
                };
                foreach (var item in cases)
                {
                    var actual = MarfaMultiCommandSplitter.Split(item.Key, devices);
                    Check(actual.SequenceEqual(item.Value), "split mismatch for «" + item.Key + "»: " + String.Join(" | ", actual));
                }
            }, ref passed, ref failed);
            Case(output, "Android parity: two explicit contexts resolve as two controls", () =>
            {
                var devices = new List<MarfaDevice> { Device("greenhouse",
                    Widget("door-c", "Дверь", MarfaWidgetType.TOGGLE, "0", "Огурцы"),
                    Widget("door-t", "Дверь", MarfaWidgetType.TOGGLE, "0", "Помидоры"),
                    Widget("vent-c", "Форточка", MarfaWidgetType.TOGGLE, "0", "Огурцы"),
                    Widget("vent-t", "Форточка", MarfaWidgetType.TOGGLE, "0", "Помидоры")) };
                var result = new MarfaCommandEngine().Parse("Открой дверь огурцов и помидоров", devices);
                var ids = result.ActionItems.Select(x => x.WidgetId).ToList();
                Check(result.Action == LocalCommandAction.CONTROL && ids.Count == 2 &&
                    ids.Contains("door-c") && ids.Contains("door-t") &&
                    result.SubResults.Count == 2,
                    "two explicit contexts were not returned as two ordinary controls");
            }, ref passed, ref failed);
            Case(output, "Android parity: two objects share one trailing context", () =>
            {
                var devices = new List<MarfaDevice> { Device("greenhouse",
                    Widget("door-c", "Дверь", MarfaWidgetType.TOGGLE, "0", "Огурцы"),
                    Widget("door-t", "Дверь", MarfaWidgetType.TOGGLE, "0", "Помидоры"),
                    Widget("vent-c", "Форточка", MarfaWidgetType.TOGGLE, "0", "Огурцы"),
                    Widget("vent-t", "Форточка", MarfaWidgetType.TOGGLE, "0", "Помидоры")) };
                var result = new MarfaCommandEngine().Parse("Открой дверь и форточку огурцов", devices);
                var ids = result.ActionItems.Select(x => x.WidgetId).ToList();
                Check(result.Action == LocalCommandAction.CONTROL &&
                    ids.Contains("door-c") && ids.Contains("vent-c") && ids.Count == 2,
                    "trailing context was not shared by both objects");
            }, ref passed, ref failed);
            Case(output, "Android parity: separate object contexts stay separate", () =>
            {
                var devices = new List<MarfaDevice> { Device("greenhouse",
                    Widget("door-c", "Дверь", MarfaWidgetType.TOGGLE, "0", "Огурцы"),
                    Widget("door-t", "Дверь", MarfaWidgetType.TOGGLE, "0", "Помидоры"),
                    Widget("vent-c", "Форточка", MarfaWidgetType.TOGGLE, "0", "Огурцы"),
                    Widget("vent-t", "Форточка", MarfaWidgetType.TOGGLE, "0", "Помидоры")) };
                var result = new MarfaCommandEngine().Parse("Открой дверь огурцов и форточку помидоров", devices);
                var ids = result.ActionItems.Select(x => x.WidgetId).ToList();
                Check(result.Action == LocalCommandAction.CONTROL &&
                    ids.Contains("door-c") && ids.Contains("vent-t") && ids.Count == 2,
                    "separate contexts leaked between objects");
            }, ref passed, ref failed);
            Case(output, "Android parity: different verbs preserve each action value", () =>
            {
                var devices = new List<MarfaDevice> { Device("greenhouse",
                    Widget("door-c", "Дверь", MarfaWidgetType.TOGGLE, "0", "Огурцы"),
                    Widget("door-t", "Дверь", MarfaWidgetType.TOGGLE, "0", "Помидоры"),
                    Widget("vent-c", "Форточка", MarfaWidgetType.TOGGLE, "0", "Огурцы")) };
                var result = new MarfaCommandEngine().Parse(
                    "Открой дверь и форточку огурцов, закрой дверь помидоров", devices);
                Check(result.Action == LocalCommandAction.CONTROL &&
                    result.ActionItems.Count == 3 &&
                    result.ActionItems.Any(x => x.WidgetId == "door-c" && x.Value == "1") &&
                    result.ActionItems.Any(x => x.WidgetId == "vent-c" && x.Value == "1") &&
                    result.ActionItems.Any(x => x.WidgetId == "door-t" && x.Value == "0"),
                    "different verbs or their values were lost while aggregating branches");
            }, ref passed, ref failed);
            Case(output, "Android parity: a new multi-command cannot inherit an old pending branch", () =>
            {
                var devices = new List<MarfaDevice> { Device("greenhouse",
                    Widget("door-c", "Дверь", MarfaWidgetType.TOGGLE, "0", "Огурцы"),
                    Widget("door-t", "Дверь", MarfaWidgetType.TOGGLE, "0", "Помидоры"),
                    Widget("vent-c", "Форточка", MarfaWidgetType.TOGGLE, "0", "Огурцы"),
                    Widget("vent-t", "Форточка", MarfaWidgetType.TOGGLE, "0", "Помидоры")) };
                var engine = new MarfaCommandEngine();
                Check(engine.Parse("Открой дверь", devices).Action == LocalCommandAction.CLARIFY,
                    "setup did not create an old pending clarification");
                var first = engine.Parse("Закрой дверь огурцов и помидор", devices);
                var ids = first.SubResults.Select(x => x.WidgetId).ToList();
                Check(first.Action == LocalCommandAction.CONTROL &&
                    ids.SequenceEqual(new[] { "door-c", "door-t" }),
                    "new multi-command was captured by the previous pending branch");
            }, ref passed, ref failed);
            Case(output, "Multi-command splitter recognizes all actuator synonyms supported by parser", () =>
            {
                var devices = new List<MarfaDevice> { Device("home",
                    Widget("DOOR", "Дверь", MarfaWidgetType.TOGGLE, "0", "Дом"),
                    Widget("LIGHT", "Свет", MarfaWidgetType.TOGGLE, "1", "Дом")) };
                var split = MarfaMultiCommandSplitter.Split("распахни дверь и погаси свет", devices);
                Check(split.Count == 2 && split[0] == "открыть дверь" && split[1] == "выключить свет",
                    "splitter failed to canonicalize parser-supported actuator synonyms: " + String.Join(" | ", split));
                var result = new MarfaCommandEngine().Parse("распахни дверь и погаси свет", devices);
                Check(result.Action == LocalCommandAction.CONTROL &&
                    result.ActionItems.Count == 2 &&
                    result.ActionItems.Any(x => x.WidgetId == "DOOR" && x.Value == "1") &&
                    result.ActionItems.Any(x => x.WidgetId == "LIGHT" && x.Value == "0"),
                    "different synonym actions were merged or assigned the same value");
            }, ref passed, ref failed);
            Case(output, "Learned variant returns all actions for one phrase", () =>
            {
                var commands = new List<TrainedVoiceCommand> {
                    new TrainedVoiceCommand { Phrase = "включи свет", DeviceId = "esp", WidgetId = "LIGHT1", Value = "1", Variants = new List<string> { "зажги свет" } },
                    new TrainedVoiceCommand { Phrase = "включи свет", DeviceId = "esp", WidgetId = "LIGHT2", Value = "1", Variants = new List<string> { "зажги свет" } }
                };
                var matches = new TrainedCommandMatcher(new Repository(commands)).MatchAll("зажги свет");
                Check(matches.Count == 2, "learned phrase did not return both actions");
            }, ref passed, ref failed);
            Case(output, "Learned exact phrase collision is rejected", () =>
            {
                var commands = new List<TrainedVoiceCommand> {
                    new TrainedVoiceCommand { Phrase = "включи свет", DeviceId = "esp", WidgetId = "LIGHT", Value = "1", Variants = new List<string> { "сделай" } },
                    new TrainedVoiceCommand { Phrase = "открой дверь", DeviceId = "esp", WidgetId = "DOOR", Value = "1", Variants = new List<string> { "сделай" } }
                };
                var matches = new TrainedCommandMatcher(new Repository(commands)).MatchAll("сделай");
                Check(matches.Count == 0, "ambiguous exact variant selected unrelated actions");
            }, ref passed, ref failed);
            Case(output, "Learned contained phrase chooses most specific variant", () =>
            {
                var commands = new List<TrainedVoiceCommand> {
                    new TrainedVoiceCommand { Phrase = "включи свет", DeviceId = "esp", WidgetId = "LIGHT", Value = "1", Variants = new List<string> { "включи свет" } },
                    new TrainedVoiceCommand { Phrase = "включи свет в комнате", DeviceId = "esp", WidgetId = "ROOM_LIGHT", Value = "1", Variants = new List<string> { "включи свет в комнате" } }
                };
                var matches = new TrainedCommandMatcher(new Repository(commands)).MatchAll("пожалуйста включи свет в комнате сейчас");
                Check(matches.Count == 1 && matches[0].WidgetId == "ROOM_LIGHT", "less-specific learned variant won");
            }, ref passed, ref failed);
            Case(output, "Learned partial phrase tie is rejected", () =>
            {
                var commands = new List<TrainedVoiceCommand> {
                    new TrainedVoiceCommand { Phrase = "температура домик", DeviceId = "esp", WidgetId = "TEMP", Value = TrainedCommandConstants.ReadValue, Variants = new List<string> { "какая температура домик" } },
                    new TrainedVoiceCommand { Phrase = "температура сарай", DeviceId = "esp", WidgetId = "HUM", Value = TrainedCommandConstants.ReadValue, Variants = new List<string> { "какая температура сарай" } }
                };
                var matches = new TrainedCommandMatcher(new Repository(commands)).MatchAll("какая температура");
                Check(matches.Count == 0, "ambiguous partial learned phrase selected a command");
            }, ref passed, ref failed);
            Case(output, "Learned contained phrase specificity tie is rejected", () =>
            {
                var commands = new List<TrainedVoiceCommand> {
                    new TrainedVoiceCommand { Phrase = "включи свет домик", DeviceId = "esp", WidgetId = "LIGHT_A", Value = "1", Variants = new List<string> { "включи свет домик" } },
                    new TrainedVoiceCommand { Phrase = "включи свет сарай", DeviceId = "esp", WidgetId = "LIGHT_B", Value = "1", Variants = new List<string> { "включи свет сарай" } }
                };
                var matches = new TrainedCommandMatcher(new Repository(commands)).MatchAll("включи свет домик сарай");
                Check(matches.Count == 0, "equal-specificity contained phrases were not rejected");
            }, ref passed, ref failed);
            Case(output, "Clarification ordinal uses presented candidate order", () =>
            {
                var candidates = new List<MarfaClarificationCandidate> {
                    new MarfaClarificationCandidate { WidgetId = "door1", Title = "Дверь", Page = "Теплица 1" },
                    new MarfaClarificationCandidate { WidgetId = "door2", Title = "Дверь", Page = "Теплица 2" }
                };
                var selected = MarfaClarificationResolver.Resolve("вторую", candidates);
                Check(selected != null && selected.Count == 1 && selected[0] == 1, "ordinal did not select second candidate");
            }, ref passed, ref failed);
            Case(output, "Humidity speech uses percent declension", () =>
            {
                Check(MarfaSpeechTextFormatter.FormatTemperatureForSpeech("61", "%", "Влажность") == "61 процентов",
                    "humidity formatting differs");
            }, ref passed, ref failed);
            Case(output, "Emoji semantics are retained for speech", () =>
            {
                Check(EmojiSemanticText.Normalize("🌡").Contains("температур"), "thermometer emoji did not map to temperature");
                Check(EmojiSemanticText.Normalize("❤️").Contains("сердце"), "unlisted heart emoji lost its Unicode meaning");
                Check(EmojiSemanticText.Normalize("🐶").Contains("собака"), "unlisted dog emoji lost its Unicode meaning");
                Check(EmojiSemanticText.ForSpeech("❤️ 🐶").Contains("сердце") &&
                    EmojiSemanticText.ForSpeech("❤️ 🐶").Contains("собака"),
                    "speech fallback did not translate known Unicode emoji");
                Check(EmojiSemanticText.Normalize("🫠") == "эмодзи",
                    "unknown/new Unicode emoji must retain the generic fallback");
            }, ref passed, ref failed);

            Case(output, "Negated control and smart rule never become executable actions", () =>
            {
                var devices = new List<MarfaDevice> { Device("greenhouse",
                    Widget("TEMP-C", "Температура огурцов", MarfaWidgetType.VALUE, "26", "Огурцы", "°C"),
                    Widget("VENT-C", "Форточка", MarfaWidgetType.TOGGLE, "0", "Огурцы")) };
                var direct = new MarfaCommandEngine().Parse("не открывай форточку", devices);
                Check(direct.Action == LocalCommandAction.NOT_FOUND &&
                    (direct.ActionItems == null || direct.ActionItems.Count == 0) &&
                    String.IsNullOrWhiteSpace(direct.ConditionWidgetId) &&
                    direct.Reply.Contains("отрицание"), "negated direct control was not blocked");
                var rule = new MarfaCommandEngine().Parse(
                    "если температура в огурцах больше 20, не открывай форточку", devices);
                Check(rule.Action == LocalCommandAction.NOT_FOUND &&
                    (rule.ActionItems == null || rule.ActionItems.Count == 0) &&
                    String.IsNullOrWhiteSpace(rule.ConditionWidgetId) &&
                    rule.Reply.Contains("отрицание"), "negated smart rule was not blocked");
            }, ref passed, ref failed);
            Case(output, "Negated reply cancels pending control", () =>
            {
                var devices = new List<MarfaDevice> { Device("greenhouse",
                    Widget("VENT-T", "Форточка", MarfaWidgetType.TOGGLE, "0", "Помидоры"),
                    Widget("VENT-C", "Форточка", MarfaWidgetType.TOGGLE, "0", "Огурцы")) };
                var engine = new MarfaCommandEngine();
                var first = engine.Parse("открой форточку", devices);
                Check(first.Action == LocalCommandAction.CLARIFY, "initial command did not request clarification");
                var refusal = engine.Parse("не открывай форточку", devices);
                Check(refusal.Action == LocalCommandAction.NOT_FOUND &&
                    (refusal.ActionItems == null || refusal.ActionItems.Count == 0),
                    "negative reply did not cancel pending command");
                var laterYes = engine.Parse("да", devices);
                Check(laterYes.Action == LocalCommandAction.NOT_FOUND &&
                    (laterYes.ActionItems == null || laterYes.ActionItems.Count == 0),
                    "stale clarification survived the negative reply");
            }, ref passed, ref failed);
            Case(output, "Pending cancellation phrases survive semantic stemming", () =>
            {
                var devices = new List<MarfaDevice> { Device("greenhouse",
                    Widget("VENT-T", "Форточка", MarfaWidgetType.TOGGLE, "0", "Помидоры"),
                    Widget("VENT-C", "Форточка", MarfaWidgetType.TOGGLE, "0", "Огурцы")) };
                foreach (string refusalText in new[] { "не надо", "не выполняй", "отменяй", "забудь" })
                {
                    var engine = new MarfaCommandEngine();
                    var first = engine.Parse("открой форточку", devices);
                    Check(first.Action == LocalCommandAction.CLARIFY, "setup did not create pending clarification");
                    var refusal = engine.Parse(refusalText, devices);
                    Check(refusal.Action == LocalCommandAction.NOT_FOUND,
                        "cancellation phrase was not recognized: " + refusalText);
                    var stale = engine.Parse("вторую", devices);
                    Check(stale.Action != LocalCommandAction.CONTROL,
                        "pending command survived cancellation phrase: " + refusalText);
                }
            }, ref passed, ref failed);
            Case(output, "Negated 'не нужно' remains a refusal after normalization", () =>
            {
                var devices = DoorDevices();
                var result = new MarfaCommandEngine().Parse("не нужно открывай дверь", devices);
                Check(result.Action == LocalCommandAction.NOT_FOUND &&
                    (result.ActionItems == null || result.ActionItems.Count == 0) &&
                    result.Reply.Contains("отрицание"),
                    "negated need phrase was not blocked before control resolution");
            }, ref passed, ref failed);
            Case(output, "Raw negated infinitive is checked before semantic stemming", () =>
            {
                var devices = new List<MarfaDevice> { Device("home",
                    Widget("DOOR", "Дверь", MarfaWidgetType.TOGGLE, "0", "Дом")) };
                var result = new MarfaCommandEngine().Parse("не открывать дверь", devices);
                Check(result.Action == LocalCommandAction.NOT_FOUND &&
                    (result.ActionItems == null || result.ActionItems.Count == 0) &&
                    result.Reply.Contains("отрицание"),
                    "negated infinitive was lost during semantic normalization");
            }, ref passed, ref failed);
            Case(output, "Android actuator synonyms survive WP normalization", () =>
            {
                var devices = new List<MarfaDevice> { Device("home",
                    Widget("DOOR", "Дверь", MarfaWidgetType.TOGGLE, "0", "Дом")) };
                var result = new MarfaCommandEngine().Parse("распахни дверь", devices);
                Check(result.Action == LocalCommandAction.CONTROL &&
                    result.WidgetId == "DOOR" && result.Value == "1",
                    "Android-supported opening synonym was stemmed before action detection");
            }, ref passed, ref failed);
            Case(output, "Numeric setter verbs survive WP normalization", () =>
            {
                var devices = new List<MarfaDevice> { Device("home",
                    Widget("SETPOINT", "Уставка температуры", MarfaWidgetType.INPUT, "20", "Дом", "°C")) };
                var result = new MarfaCommandEngine().Parse("установи 22 уставку температуры", devices);
                Check(result.Action == LocalCommandAction.CONTROL &&
                    result.WidgetId == "SETPOINT" && result.Value == "22",
                    "numeric setter verb was stemmed before action detection");
            }, ref passed, ref failed);
            Case(output, "Mixed sensor question and actuator command fail closed", () =>
            {
                var devices = new List<MarfaDevice> { Device("home",
                    Widget("TEMP", "Температура", MarfaWidgetType.VALUE, "24", "Огурцы", "°C"),
                    Widget("DOOR", "Дверь", MarfaWidgetType.TOGGLE, "0", "Дом")) };
                var result = new MarfaCommandEngine().Parse("открой дверь и какая температура огурцов", devices);
                Check(result.Action == LocalCommandAction.NOT_FOUND &&
                    (result.ActionItems == null || result.ActionItems.Count == 0) &&
                    String.IsNullOrWhiteSpace(result.ConditionWidgetId) &&
                    result.Reply.Contains("смешаны"),
                    "mixed sensor/control phrase was silently reduced to one intent");
            }, ref passed, ref failed);
            Case(output, "Multiple actuator verbs with a condition fail closed", () =>
            {
                var devices = new List<MarfaDevice> { Device("home",
                    Widget("TEMP", "Температура", MarfaWidgetType.VALUE, "24", "Огурцы", "°C"),
                    Widget("DOOR", "Дверь", MarfaWidgetType.TOGGLE, "0", "Дом"),
                    Widget("LIGHT", "Свет", MarfaWidgetType.TOGGLE, "0", "Дом")) };
                var result = new MarfaCommandEngine().Parse(
                    "открой дверь и включи свет если температура выше 25 градусов", devices);
                Check(result.Action == LocalCommandAction.NOT_FOUND &&
                    (result.ActionItems == null || result.ActionItems.Count == 0) &&
                    String.IsNullOrWhiteSpace(result.ConditionWidgetId) &&
                    result.Reply.Contains("смешаны"),
                    "conditional tail was discarded and actuator actions became executable");
            }, ref passed, ref failed);
            Case(output, "Compound command keeps resolved branch while clarifying another", () =>
            {
                var devices = new List<MarfaDevice> { Device("home",
                    Widget("vent-living", "Форточка", MarfaWidgetType.TOGGLE, "0", "Гостиная"),
                    Widget("door-tomato", "Дверь", MarfaWidgetType.TOGGLE, "0", "Помидоры"),
                    Widget("door-cucumber", "Дверь", MarfaWidgetType.TOGGLE, "0", "Огурцы")) };
                var engine = new MarfaCommandEngine();
                var clarification = engine.Parse("открой форточку на вкладке Гостиная и дверь", devices);
                Check(clarification.Action == LocalCommandAction.CLARIFY,
                    "compound command did not retain an unresolved door branch");
                var result = engine.Parse("помидоры", devices);
                var ids = (result.ActionItems ?? new List<LocalCommandActionItem>()).Select(x => x.WidgetId).ToList();
                Check(result.Action == LocalCommandAction.CONTROL &&
                    ids.Contains("vent-living") && ids.Contains("door-tomato") &&
                    !ids.Contains("door-cucumber"),
                    "resolved vent branch was lost or wrong door was selected");
                Check(result.Reply.Contains("выполняю 2 элемента"),
                    "combined clarification reply did not summarize both selected controls");
            }, ref passed, ref failed);
            Case(output, "Partially resolved clarification keeps remaining branch for next answer", () =>
            {
                var devices = new List<MarfaDevice> { Device("home",
                    Widget("door-tomato", "Дверь", MarfaWidgetType.TOGGLE, "0", "Помидоры"),
                    Widget("door-cucumber", "Дверь", MarfaWidgetType.TOGGLE, "0", "Огурцы"),
                    Widget("vent-left", "Форточка", MarfaWidgetType.TOGGLE, "0", "Левая"),
                    Widget("vent-right", "Форточка", MarfaWidgetType.TOGGLE, "0", "Правая")) };
                var engine = new MarfaCommandEngine();
                var first = engine.Parse("открой дверь и форточку", devices);
                Check(first.Action == LocalCommandAction.CLARIFY, "compound command did not ask for clarification");
                var second = engine.Parse("помидоры", devices);
                Check(second.Action == LocalCommandAction.CLARIFY &&
                    second.Reply.Contains("Левая") && second.Reply.Contains("Правая"),
                    "second unresolved branch was not kept for the next answer");
                var result = engine.Parse("левая", devices);
                var ids = (result.ActionItems ?? new List<LocalCommandActionItem>()).Select(x => x.WidgetId).ToList();
                Check(result.Action == LocalCommandAction.CONTROL &&
                    ids.Contains("door-tomato") && ids.Contains("vent-left") &&
                    !ids.Contains("door-cucumber") && !ids.Contains("vent-right"),
                    "successive clarification did not combine the two selected branches");
            }, ref passed, ref failed);
            Case(output, "Sensor clarification does not execute actuator text as a selected sensor", () =>
            {
                var devices = new List<MarfaDevice> { Device("home",
                    Widget("TEMP-T", "Температура", MarfaWidgetType.VALUE, "29", "Помидоры", "°C"),
                    Widget("TEMP-C", "Температура", MarfaWidgetType.VALUE, "24", "Огурцы"),
                    Widget("DOOR", "Дверь", MarfaWidgetType.TOGGLE, "0", "Дом")) };
                var engine = new MarfaCommandEngine();
                var first = engine.Parse("какая температура", devices);
                Check(first.Action == LocalCommandAction.CLARIFY, "sensor ambiguity did not enter clarification");
                var second = engine.Parse("открой дверь", devices);
                Check(second.Action != LocalCommandAction.CONTROL &&
                    (second.ActionItems == null || second.ActionItems.Count == 0),
                    "actuator utterance was interpreted as a selected sensor or executed while sensor clarification was pending");
            }, ref passed, ref failed);
            Case(output, "Sensor clarification selection returns read-only result without control items", () =>
            {
                var devices = new List<MarfaDevice> { Device("home",
                    Widget("TEMP-T", "Температура", MarfaWidgetType.VALUE, "29", "Помидоры", "°C"),
                    Widget("TEMP-C", "Температура", MarfaWidgetType.VALUE, "24", "Огурцы", "°C")) };
                var engine = new MarfaCommandEngine();
                Check(engine.Parse("какая температура", devices).Action == LocalCommandAction.CLARIFY,
                    "setup did not ask sensor clarification");
                var result = engine.Parse("огурцы", devices);
                Check(result.Action == LocalCommandAction.READ_VALUE &&
                    result.WidgetId == "TEMP-C" &&
                    (result.ActionItems == null || result.ActionItems.Count == 0) &&
                    String.IsNullOrWhiteSpace(result.ConditionWidgetId),
                    "sensor clarification leaked control/scenario payload");
            }, ref passed, ref failed);
            Case(output, "Unknown context word is not mistaken for ordinal selection", () =>
            {
                var devices = new List<MarfaDevice> { Device("greenhouse",
                    Widget("LIGHT", "Свет", MarfaWidgetType.TOGGLE, "0", "Теплица")) };
                var result = new MarfaAnalyticalEngine().ResolveControl("включи свет пятница", devices, "1");
                Check(result.Candidate == null && !String.IsNullOrWhiteSpace(result.Clarification) &&
                    result.Clarification.Contains("пятница"),
                    "unmatched context 'пятница' was discarded as an ordinal selection token");
            }, ref passed, ref failed);
            Case(output, "Stop clears remembered target and pending dialogue", () =>
            {
                var devices = DoorDevices();
                var engine = new MarfaCommandEngine();
                var opened = engine.Parse("открой дверь на вкладке Теплица 1", devices);
                Check(opened.Action == LocalCommandAction.CONTROL, "setup command did not resolve");
                Check(engine.DialogSnapshot() != null, "setup did not create a remembered target");
                var stopped = engine.Parse("стоп", devices);
                Check(stopped.Action == LocalCommandAction.STOP, "stop command was not recognized");
                Check(engine.DialogSnapshot() == null, "stop repopulated the cleared remembered target");
                var followUp = engine.Parse("закрой её", devices);
                Check(followUp.Action != LocalCommandAction.CONTROL,
                    "pronoun follow-up reused a target after stop");
            }, ref passed, ref failed);
            Case(output, "Stop clears unresolved control clarification and blocks stale ordinal reply", () =>
            {
                var devices = DoorDevices();
                var engine = new MarfaCommandEngine();
                Check(engine.Parse("открой дверь", devices).Action == LocalCommandAction.CLARIFY,
                    "ambiguous door setup did not create clarification");
                var stopped = engine.Parse("стоп", devices);
                Check(stopped.Action == LocalCommandAction.STOP && engine.DialogSnapshot() == null,
                    "stop did not clear the pending dialogue context");
                var stale = engine.Parse("вторую", devices);
                Check(stale.Action != LocalCommandAction.CONTROL &&
                    (stale.ActionItems == null || stale.ActionItems.Count == 0),
                    "ordinal follow-up resurrected cancelled command");
            }, ref passed, ref failed);
            Case(output, "Normalized stop and cancel words cannot become actuator commands", () =>
            {
                var devices = DoorDevices();
                var engine = new MarfaCommandEngine();
                var stop = engine.Parse("стоп", devices);
                var cancel = engine.Parse("отмена", devices);
                Check(stop.Action == LocalCommandAction.STOP && cancel.Action == LocalCommandAction.STOP &&
                    (stop.ActionItems == null || stop.ActionItems.Count == 0) &&
                    (cancel.ActionItems == null || cancel.ActionItems.Count == 0),
                    "normalized stop/cancel phrase was not intercepted before control parsing");
            }, ref passed, ref failed);
            output.Insert(0, "MARFA LANGUAGE / DIALOGUE SELF-TESTS");
            output.Add("");
            output.Add("ИТОГО: " + passed + " успешно, " + failed + " ошибок.");
            output.Add("MQTT: не использовался.");
            return String.Join("\n", output);
        }

        private static IList<MarfaDevice> SensorDevices()
        {
            return new List<MarfaDevice> { Device("g1",
                Widget("t1", "Температура", MarfaWidgetType.VALUE, "25", "Помидоры", "°C"),
                Widget("t2", "Температура", MarfaWidgetType.VALUE, "26", "Огурцы", "°C"),
                Widget("h1", "Влажность", MarfaWidgetType.VALUE, "61", "Помидоры", "%")) };
        }

        private static IList<MarfaDevice> DoorDevices()
        {
            return new List<MarfaDevice> { Device("d1",
                Widget("door1", "Закрыта / открыта дверь", MarfaWidgetType.TOGGLE, "0", "Теплица 1"),
                Widget("door2", "Закрыта / открыта дверь", MarfaWidgetType.TOGGLE, "0", "Теплица 2")) };
        }

        private static MarfaDevice Device(string id, params MarfaWidgetState[] widgets)
        {
            return new MarfaDevice { Id = id, Name = id, Online = true, Widgets = widgets.ToList() };
        }

        private static MarfaWidgetState Widget(string id, string title, MarfaWidgetType type, string value,
            string page = "", string unit = "")
        {
            return new MarfaWidgetState { Id = id, Title = title, Type = type, Value = value, Page = page, Unit = unit };
        }

        private static void Case(IList<string> output, string name, Action test, ref int passed, ref int failed)
        {
            try { test(); passed++; output.Add("✓ " + name); }
            catch (Exception ex) { failed++; output.Add("✗ " + name + " — " + ex.Message); }
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(String.IsNullOrWhiteSpace(message) ? "assertion failed" : message);
        }
    }
}