using System;
using System.Collections.Generic;
using System.Linq;

namespace ESP32AIControl.UWP.Core.Marfa
{
    /// <summary>
    /// Device-safe smoke tests for the platform-neutral Marfa scenario parser and planner.
    /// These tests never access MQTT and can be run on Lumia or PC from the diagnostics page.
    /// </summary>
    public static class MarfaScenarioSelfTests
    {
        public static string Run()
        {
            var lines = new List<string>();
            int passed = 0, failed = 0;
            RunCase(lines, "Parser accepts IoTManager scenario=> export", () =>
            {
                var parsed = IoTScenarioParser.Parse("scenario=>if MODE == 1 then DOOR = 1;");
                var model = IoTScenarioSemanticAnalyzer.Analyze(parsed);
                Check(parsed.Errors.Count == 0 && model.Valid && model.Rules.Count == 1, "scenario export did not parse");
            }, ref passed, ref failed);
            RunCase(lines, "Adds controllable mode prerequisite", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp", Widget("MODE", "Режим", MarfaWidgetType.TOGGLE, "0"), Widget("DOOR", "Дверь", MarfaWidgetType.TOGGLE, "0")) };
                var plan = Plan("if MODE == 1 then DOOR = 1;", devices, "esp", "DOOR", "1");
                Check(plan.BlockedReason == null, plan.BlockedReason);
                Check(plan.Prerequisites.Count == 1 && plan.Prerequisites[0].WidgetId == "MODE" && plan.Prerequisites[0].Value == "1", "MODE prerequisite missing");
                Check(plan.Actions.Select(x => x.WidgetId).SequenceEqual(new[] { "MODE", "DOOR" }), "action order is incorrect");
            }, ref passed, ref failed);
            RunCase(lines, "Chooses one branch of OR dependency", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp", Widget("A", "Режим A", MarfaWidgetType.TOGGLE, "1"), Widget("B", "Режим B", MarfaWidgetType.TOGGLE, "1"), Widget("TARGET", "Привод", MarfaWidgetType.TOGGLE, "0")) };
                var plan = Plan("if A == 0 | B == 0 then TARGET = 1;", devices, "esp", "TARGET", "1");
                Check(plan.Prerequisites.Count == 1, "expected one prerequisite for OR");
                Check(new[] { "A", "B" }.Contains(plan.Prerequisites[0].WidgetId), "wrong OR branch");
            }, ref passed, ref failed);
            RunCase(lines, "Keeps all sibling AND dependencies", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp", Widget("TARGET", "Привод", MarfaWidgetType.TOGGLE, "0"), Widget("MODE", "Режим", MarfaWidgetType.TOGGLE, "0"), Widget("SAFE", "Защита", MarfaWidgetType.TOGGLE, "0"), Widget("RELAY", "Реле", MarfaWidgetType.BUTTON, "0")) };
                var plan = Plan("if TARGET == 1 & MODE == 1 & SAFE == 1 then RELAY = 1;", devices, "esp", "TARGET", "1");
                Check(new HashSet<string>(plan.Prerequisites.Select(x => x.WidgetId)).SetEquals(new[] { "MODE", "SAFE" }), "sibling prerequisites lost");
            }, ref passed, ref failed);
            RunCase(lines, "Resolves negated boolean prerequisite", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp", Widget("AUTO", "Автоматика", MarfaWidgetType.TOGGLE, "1"), Widget("TARGET", "Привод", MarfaWidgetType.TOGGLE, "0")) };
                var plan = Plan("if !AUTO then TARGET = 1;", devices, "esp", "TARGET", "1");
                Check(plan.Prerequisites.Count == 1 && plan.Prerequisites[0].WidgetId == "AUTO" && plan.Prerequisites[0].Value == "0", "negated dependency not derived");
            }, ref passed, ref failed);
            RunCase(lines, "Does not turn sensor threshold into a write", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp", Widget("TEMP", "Температура", MarfaWidgetType.VALUE, "24"), Widget("DOOR", "Дверь", MarfaWidgetType.TOGGLE, "0")) };
                var plan = Plan("if TEMP > 28 then DOOR = 1;", devices, "esp", "DOOR", "1");
                Check(plan.Actions.Count == 1 && plan.Actions[0].WidgetId == "DOOR" && plan.Prerequisites.Count == 0, "sensor was incorrectly added as a command");
            }, ref passed, ref failed);
            RunCase(lines, "Switches automatic mode before logical state command", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("MODE", "Ручной режим", MarfaWidgetType.TOGGLE, "0"),
                    Widget("DOOR", "Закрыта / открыта дверь", MarfaWidgetType.TOGGLE, "0"),
                    Widget("OPEN", "Открыть дверь", MarfaWidgetType.BUTTON, "0")) };
                var plan = Plan("if MODE == 0 then { if DOOR == 0 then { OPEN = 1; DOOR = 1; } } if MODE == 1 then { if DOOR == 1 then OPEN = 1; }",
                    devices, "esp", "DOOR", "1");
                Check(plan.BlockedReason == null, plan.BlockedReason);
                Check(plan.Actions.Any(x => x.WidgetId == "MODE" && x.Value == "1"), "manual mode action missing");
                Check(plan.Actions.Any(x => x.WidgetId == "DOOR" && x.Value == "1"), "logical state action missing");
            }, ref passed, ref failed);
            RunCase(lines, "Reverse-resolves physical actuator to logical state", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("MODE", "Режим", MarfaWidgetType.TOGGLE, "1"),
                    Widget("DOOR", "Закрыта / открыта дверь", MarfaWidgetType.TOGGLE, "0"),
                    Widget("OPEN", "Открыть дверь", MarfaWidgetType.BUTTON, "0")) };
                var plan = Plan("if MODE == 1 then { if DOOR == 1 then { OPEN = 1; DOOR = 1; } }",
                    devices, "esp", "OPEN", "1");
                Check(plan.BlockedReason == null, plan.BlockedReason);
                Check(plan.Actions.Any(x => x.WidgetId == "DOOR" && x.Value == "1"), "logical door state was not selected");
                Check(!plan.Actions.Any(x => x.WidgetId == "OPEN"), "physical relay was sent directly");
            }, ref passed, ref failed);
            RunCase(lines, "Rejects duplicate widget IDs across ESP devices", () =>
            {
                var devices = new List<MarfaDevice> {
                    Device("esp-a", Widget("DOOR", "Дверь A", MarfaWidgetType.TOGGLE, "0")),
                    Device("esp-b", Widget("DOOR", "Дверь B", MarfaWidgetType.TOGGLE, "0"))
                };
                var plan = Plan("if DOOR == 1 then DOOR = 1;", devices, "esp-a", "DOOR", "1");
                Check(!String.IsNullOrWhiteSpace(plan.BlockedReason), "duplicate ID was not blocked");
            }, ref passed, ref failed);
            RunCase(lines, "Never cross-binds actuator from another ESP", () =>
            {
                var devices = new List<MarfaDevice> {
                    Device("door-esp", Widget("DOOR", "Дверь", MarfaWidgetType.TOGGLE, "0")),
                    Device("other-esp", Widget("OPEN", "Открыть дверь", MarfaWidgetType.BUTTON, "0"))
                };
                var plan = Plan("if DOOR == 1 then OPEN = 1;", devices, "door-esp", "DOOR", "1");
                Check(plan.Actions.Count == 1 && plan.Actions[0].DeviceId == "door-esp" && plan.Actions[0].WidgetId == "DOOR", "cross-device actuator leaked into plan");
            }, ref passed, ref failed);

            lines.Insert(0, "MARFA SCENARIO CORE SELF-TESTS");
            lines.Add("");
            lines.Add("ИТОГО: " + passed + " успешно, " + failed + " ошибок.");
            lines.Add("MQTT: не использовался; команды устройствам не отправлялись.");
            return String.Join("\n", lines);
        }

        private static void RunCase(IList<string> output, string name, Action test, ref int passed, ref int failed)
        {
            try { test(); passed++; output.Add("✓ " + name); }
            catch (Exception ex) { failed++; output.Add("✗ " + name + " — " + ex.Message); }
        }

        private static ScenarioCommandPlan Plan(string source, IList<MarfaDevice> devices, string deviceId, string widgetId, string value)
        {
            var action = new LocalCommandActionItem { DeviceId = deviceId, WidgetId = widgetId, Value = value };
            var scenario = new StoredDeviceScenario { Title = "Self-test", Source = source, Enabled = true };
            return IoTScenarioCommandPlanner.Plan(new List<LocalCommandActionItem> { action }, devices, new List<StoredDeviceScenario> { scenario });
        }

        private static MarfaDevice Device(string id, params MarfaWidgetState[] widgets)
        {
            return new MarfaDevice { Id = id, Name = id, Online = true, Widgets = widgets.ToList() };
        }

        private static MarfaWidgetState Widget(string id, string title, MarfaWidgetType type, string value)
        {
            return new MarfaWidgetState { Id = id, Title = title, Type = type, Value = value };
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(String.IsNullOrWhiteSpace(message) ? "assertion failed" : message);
        }
    }
}