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
            RunCase(lines, "IoTManager re-import comparison is line-ending stable and keeps case-sensitive IDs", () =>
            {
                const string source = "scenario=>if TEMP == 1 then {\nOUT = 1;\n}";
                Check(IoTManagerJsonImporter.SameScenarioSource(source.Replace("\n", "\r\n"), source),
                    "CRLF/LF variants were not recognized as the same scenario");
                Check(!IoTManagerJsonImporter.SameScenarioSource(source, source.Replace("TEMP", "temp")),
                    "case-sensitive DSL identifiers were incorrectly treated as identical");
                var imported = IoTManagerJsonImporter.Parse("greenhouse.json",
                    "\uFEFF{\"config\":[{\"id\":\"TEMP\"},{\"id\":\"temp\"},{\"id\":\"TEMP\"}]}\n" + source);
                Check(imported.Title == "greenhouse" && imported.ConfigCount == 3,
                    "import metadata was not preserved");
                Check(imported.SensorIds.Count == 2 && imported.SensorIds.Contains("TEMP") && imported.SensorIds.Contains("temp"),
                    "case-distinct widget IDs were collapsed or duplicate IDs were retained");
            }, ref passed, ref failed);
            RunCase(lines, "Keeps case-sensitive DSL identifiers distinct in model and evaluator", () =>
            {
                var parsed = IoTScenarioParser.Parse("if TEMP == 1 then UPPER = 1; if temp == 1 then lower = 1;");
                var model = IoTScenarioSemanticAnalyzer.Analyze(parsed);
                Check(parsed.Errors.Count == 0 && model.Rules.Count == 2, "case-distinct DSL did not parse");
                Check(model.Identifiers.Contains("TEMP") && model.Identifiers.Contains("temp") && model.Identifiers.Count == 4,
                    "model collapsed identifiers that differ by case");
                Check(model.Rules[0].Condition.Identifiers.Contains("TEMP") &&
                    !model.Rules[0].Condition.Identifiers.Contains("temp") &&
                    model.Rules[1].Condition.Identifiers.Contains("temp") &&
                    !model.Rules[1].Condition.Identifiers.Contains("TEMP"),
                    "condition identifier sets are not case-sensitive");
                var context = new IoTScenarioEvaluationContext
                {
                    Variables = new Dictionary<string, string> { { "TEMP", "1" }, { "temp", "0" } }
                };
                Check(IoTScenarioEvaluator.IsTruthy(IoTScenarioEvaluator.Evaluate(model.Rules[0].Condition.Expression, context)),
                    "uppercase variable did not resolve exactly");
                Check(!IoTScenarioEvaluator.IsTruthy(IoTScenarioEvaluator.Evaluate(model.Rules[1].Condition.Expression, context)),
                    "lowercase variable incorrectly resolved to uppercase widget value");
            }, ref passed, ref failed);
            RunCase(lines, "Planner resolves case-distinct widget IDs exactly", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("TEMP", "Верхний датчик", MarfaWidgetType.TOGGLE, "0"),
                    Widget("temp", "Нижний датчик", MarfaWidgetType.TOGGLE, "1"),
                    Widget("OUT", "Результат", MarfaWidgetType.TOGGLE, "0")) };
                var plan = Plan("if temp == 0 then OUT = 1;", devices, "esp", "OUT", "1");
                Check(plan.BlockedReason == null, plan.BlockedReason);
                Check(plan.Prerequisites.Count == 1 && plan.Prerequisites[0].WidgetId == "temp" &&
                    plan.Prerequisites[0].Value == "0",
                    "planner bound lowercase temp to a different-case widget");
            }, ref passed, ref failed);
            RunCase(lines, "Renders numeric literals like Android Double.toString", () =>
            {
                Check(IoTScenarioParser.Render(new IoTExpr.NumberLiteral(1.0)) == "1",
                    "integral number literal retained an unwanted .0 suffix");
                Check(IoTScenarioParser.Render(new IoTExpr.NumberLiteral(10000000.0)) == "1.0E7",
                    "large number literal did not use Android scientific notation");
                Check(IoTScenarioParser.Render(new IoTExpr.NumberLiteral(0.0001)) == "1.0E-4",
                    "small number literal did not use Android scientific notation");
            }, ref passed, ref failed);
            RunCase(lines, "Matches Android mixed number/text and boolean/text comparisons", () =>
            {
                var cases = new[]
                {
                    new { Expression = "1 == \"1.0\"", Expected = true },
                    new { Expression = "true == \"true\"", Expected = true },
                    new { Expression = "false == \"false\"", Expected = true },
                    new { Expression = "1 == \"1\"", Expected = false },
                    new { Expression = "10000000 == \"1.0E7\"", Expected = true },
                    new { Expression = "0.0001 == \"1.0E-4\"", Expected = true }
                };
                foreach (var item in cases)
                {
                    var parsed = IoTScenarioParser.Parse("if " + item.Expression + " then OUT = 1;");
                    var model = IoTScenarioSemanticAnalyzer.Analyze(parsed);
                    Check(parsed.Errors.Count == 0 && model.Rules.Count == 1, "failed to parse " + item.Expression);
                    var actual = IoTScenarioEvaluator.IsTruthy(
                        IoTScenarioEvaluator.Evaluate(model.Rules[0].Condition.Expression, new IoTScenarioEvaluationContext()));
                    Check(actual == item.Expected, "wrong mixed-type comparison for " + item.Expression);
                }
            }, ref passed, ref failed);
            RunCase(lines, "Evaluates live numeric sensor conditions", () =>
            {
                var model = IoTScenarioSemanticAnalyzer.Analyze(IoTScenarioParser.Parse("if TEMP > 28 then WINDOW = 1;"));
                var rule = model.Rules.Single();
                var context = new IoTScenarioEvaluationContext {
                    Variables = new Dictionary<string, string> { { "TEMP", "29.2" }, { "WINDOW", "0" } }
                };
                Check(IoTScenarioEvaluator.IsTruthy(IoTScenarioEvaluator.Evaluate(rule.Condition.Expression, context)),
                    "TEMP > 28 was not true");
            }, ref passed, ref failed);
            RunCase(lines, "Uses scenario identifiers when imported sensor metadata is empty", () =>
            {
                var devices = new List<MarfaDevice> { Device("dev-a",
                    Widget("MODE", "Автоматический режим", MarfaWidgetType.TOGGLE, "1"),
                    Widget("TARGET", "Привод", MarfaWidgetType.TOGGLE, "0")) };
                var source = "if MODE == 0 then TARGET = 1;";
                var plan = Plan(source, devices, "dev-a", "TARGET", "1");
                Check(plan.BlockedReason == null && plan.Actions.Count == 1 &&
                    plan.Actions[0].WidgetId == "TARGET" && plan.Prerequisites.Count == 0,
                    "model identifiers were not used for dependency discovery");
            }, ref passed, ref failed);
            RunCase(lines, "Reverse-resolves the close actuator to logical state zero", () =>
            {
                var devices = new List<MarfaDevice> { Device("door",
                    Widget("MODE", "Автомат управление", MarfaWidgetType.TOGGLE, "1"),
                    Widget("DOOR", "Закрыта / открыта дверь", MarfaWidgetType.TOGGLE, "1"),
                    Widget("OPEN", "Открыть дверь", MarfaWidgetType.BUTTON, "0"),
                    Widget("CLOSE", "Закрыть дверь", MarfaWidgetType.BUTTON, "0")) };
                var source = "if MODE == 1 then { if DOOR == 0 then { CLOSE = 1; OPEN = 0; DOOR = 0; } if DOOR == 1 then { OPEN = 1; CLOSE = 0; DOOR = 1; } }";
                var plan = Plan(source, devices, "door", "OPEN", "0");
                Check(plan.BlockedReason == null && plan.Actions.Any(x => x.WidgetId == "DOOR" && x.Value == "0"),
                    "close physical button did not resolve to logical state");
                Check(!plan.Actions.Any(x => x.WidgetId == "OPEN"), "physical open button was sent directly");
            }, ref passed, ref failed);
            RunCase(lines, "Parses a real IoTManager scenario export", () =>
            {
                var source = @"scenario=>if onStart then {
timer3 = 2
timer33 = 2
btn32 = 0
btn33 = 0
btn42 = 0
btn43 = 0
}
if vbtn90 == 0 then {
value27 := 0;
value37 := 0;
if dstmp31 > t31 & vbtn68 == 0 then { btn33 = 1; vbtn68 = 1; }
if dstmp31 < t32 & vbtn68 == 1 then { value83 = 0; btn32 = 1; vbtn68 = 0; }
if dstmp31 > value22 & vbtn78 == 0 then { btn43 = 1; vbtn78 = 1; }
}
if vbtn90 == 1 then { value27 := 1; value37 := 1; timer53 = 7200; }
if btn59 == 1 & btn32 == 1 then { btn32 = 0; value83 = 1; }
if btn32 == 1 | btn33 == 1 then timer3 = 6;";
                var model = IoTScenarioSemanticAnalyzer.Analyze(IoTScenarioParser.Parse(source));
                Check(model.ParserErrors.Count == 0 && model.Rules.Count == 8, "IoTManager rule count or parser diagnostics differ: " + DeviceScenarioModelFormatter.Summary(model));
                Check(model.Identifiers.Contains("vbtn90") && model.Identifiers.Contains("timer3") && model.Identifiers.Contains("btn59"),
                    "scenario identifiers are incomplete");
            }, ref passed, ref failed);
            RunCase(lines, "Parses silent assignment without spaces", () =>
            {
                var parsed = IoTScenarioParser.Parse("if MODE==1 then VALUE:=2;");
                var model = IoTScenarioSemanticAnalyzer.Analyze(parsed);
                Check(parsed.Errors.Count == 0 && model.Rules.Count == 1 &&
                    model.Rules[0].Actions[0].TargetId == "VALUE" && model.Rules[0].Actions[0].Operator == ":=",
                    "compact assignment syntax failed");
            }, ref passed, ref failed);
            RunCase(lines, "Adds controllable mode prerequisite", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp", Widget("MODE", "Режим", MarfaWidgetType.TOGGLE, "0"), Widget("DOOR", "Дверь", MarfaWidgetType.TOGGLE, "0")) };
                var plan = Plan("if MODE == 1 then DOOR = 1;", devices, "esp", "DOOR", "1");
                Check(plan.BlockedReason == null, plan.BlockedReason);
                Check(plan.Prerequisites.Count == 1 && plan.Prerequisites[0].WidgetId == "MODE" && plan.Prerequisites[0].Value == "1", "MODE prerequisite missing");
                Check(plan.Actions.Select(x => x.WidgetId).SequenceEqual(new[] { "MODE", "DOOR" }), "action order is incorrect");
            }, ref passed, ref failed);
            RunCase(lines, "Chooses the only controllable branch of OR dependency", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("A", "Температура", MarfaWidgetType.VALUE, "1"),
                    Widget("B", "Режим B", MarfaWidgetType.TOGGLE, "1"),
                    Widget("TARGET", "Привод", MarfaWidgetType.TOGGLE, "0")) };
                var plan = Plan("if A == 0 | B == 0 then TARGET = 1;", devices, "esp", "TARGET", "1");
                Check(plan.BlockedReason == null, plan.BlockedReason);
                Check(plan.Prerequisites.Count == 1 && plan.Prerequisites[0].WidgetId == "B" &&
                    plan.Prerequisites[0].Value == "0", "planner did not select the sole controllable OR branch");
            }, ref passed, ref failed);
            RunCase(lines, "Blocks equally plausible OR dependency branches", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("A", "Флаг A", MarfaWidgetType.TOGGLE, "1"),
                    Widget("B", "Флаг B", MarfaWidgetType.TOGGLE, "1"),
                    Widget("TARGET", "Привод", MarfaWidgetType.TOGGLE, "0")) };
                var plan = Plan("if A == 0 | B == 0 then TARGET = 1;", devices, "esp", "TARGET", "1");
                Check(!String.IsNullOrWhiteSpace(plan.BlockedReason),
                    "planner guessed between two equally plausible OR branches");
            }, ref passed, ref failed);
            RunCase(lines, "Blocks equally plausible dependencies from separate rules", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("MODE_A", "Флаг A", MarfaWidgetType.TOGGLE, "1"),
                    Widget("MODE_B", "Флаг B", MarfaWidgetType.TOGGLE, "1"),
                    Widget("TARGET", "Привод", MarfaWidgetType.TOGGLE, "0")) };
                var plan = Plan("if MODE_A == 0 then TARGET = 1; if MODE_B == 0 then TARGET = 1;",
                    devices, "esp", "TARGET", "1");
                Check(!String.IsNullOrWhiteSpace(plan.BlockedReason),
                    "planner guessed between two separate equally plausible rules");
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
            RunCase(lines, "Discovers manual mode through an internal IoTManager variable", () =>
            {
                var devices = new List<MarfaDevice> { Device("door",
                    Widget("vbtn90", "Ручной режим", MarfaWidgetType.TOGGLE, "0"),
                    Widget("vbtn78", "закрыта открыта дверь", MarfaWidgetType.TOGGLE, "0"),
                    Widget("btn43", "открыть дверь", MarfaWidgetType.BUTTON, "0"),
                    Widget("btn42", "закрыть дверь", MarfaWidgetType.BUTTON, "0"),
                    Widget("dstmp31", "Температура", MarfaWidgetType.VALUE, "20"),
                    Widget("value22", "Порог", MarfaWidgetType.VALUE, "25"),
                    Widget("value37", "Служебная переменная", MarfaWidgetType.VALUE, "0")) };
                var source = @"if vbtn90 == 0 then {
if dstmp31 > value22 & vbtn78 == 0 then { btn43 = 1; vbtn78 = 1; }
}
if vbtn90 == 1 then { value37 := 1; }
if value37 == 1 then {
if vbtn78 == 0 then { btn42 = 1; }
if vbtn78 == 1 then { btn43 = 1; }
}";
                var plan = Plan(source, devices, "door", "vbtn78", "1");
                Check(plan.BlockedReason == null, plan.BlockedReason);
                Check(plan.Actions.Select(x => x.WidgetId).SequenceEqual(new[] { "vbtn90", "vbtn78" }),
                    "manual mode was not resolved through value37");
                Check(plan.Actions.All(x => x.Value == "1"), "unexpected planned value");
                Check(plan.Prerequisites.Count == 1 && plan.Prerequisites[0].WidgetId == "vbtn90" &&
                    plan.Prerequisites[0].Value == "1", "manual mode prerequisite missing");
            }, ref passed, ref failed);
            RunCase(lines, "Blocks ambiguous writers for an internal scenario variable", () =>
            {
                var devices = new List<MarfaDevice> { Device("door",
                    Widget("vbtn90", "Ручной режим", MarfaWidgetType.TOGGLE, "0"),
                    Widget("OTHER", "Дополнительный флаг", MarfaWidgetType.TOGGLE, "0"),
                    Widget("vbtn78", "закрыта открыта дверь", MarfaWidgetType.TOGGLE, "0"),
                    Widget("btn43", "открыть дверь", MarfaWidgetType.BUTTON, "0"),
                    Widget("btn42", "закрыть дверь", MarfaWidgetType.BUTTON, "0"),
                    Widget("value37", "Служебная переменная", MarfaWidgetType.VALUE, "0")) };
                var source = @"if vbtn90 == 0 then { if vbtn78 == 0 then { btn42 = 1; } }
if vbtn90 == 1 then { value37 := 1; }
if OTHER == 1 then { value37 := 1; }
if value37 == 1 then { if vbtn78 == 1 then { btn43 = 1; } }";
                var plan = Plan(source, devices, "door", "vbtn78", "1");
                Check(!String.IsNullOrWhiteSpace(plan.BlockedReason),
                    "planner selected the first of two equally plausible writers");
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

            RunCase(lines, "Matches Android compound-condition truth-table samples", () =>
            {
                var cases = new[]
                {
                    new { Expr = "TEMP > 28 & HUM < 60", Values = new Dictionary<string,string> { { "TEMP", "30" }, { "HUM", "55" } }, Expected = true },
                    new { Expr = "TEMP > 28 | HUM < 60", Values = new Dictionary<string,string> { { "TEMP", "20" }, { "HUM", "50" } }, Expected = true },
                    new { Expr = "TEMP > 30 | HUM < 40 & MODE == 1", Values = new Dictionary<string,string> { { "TEMP", "20" }, { "HUM", "30" }, { "MODE", "1" } }, Expected = true },
                    new { Expr = "TEMP > 30 | HUM < 40 & MODE == 1", Values = new Dictionary<string,string> { { "TEMP", "20" }, { "HUM", "50" }, { "MODE", "1" } }, Expected = false },
                    new { Expr = "!AUTO & TEMP > 10", Values = new Dictionary<string,string> { { "AUTO", "0" }, { "TEMP", "11" } }, Expected = true },
                    new { Expr = "TEMP < -5", Values = new Dictionary<string,string> { { "TEMP", "-6" } }, Expected = true },
                    new { Expr = "TEMP < -5", Values = new Dictionary<string,string> { { "TEMP", "-5" } }, Expected = false },
                    new { Expr = "TEMP > 21.5", Values = new Dictionary<string,string> { { "TEMP", "21.6" } }, Expected = true },
                    new { Expr = "TEMP == 21.5", Values = new Dictionary<string,string> { { "TEMP", "21.5" } }, Expected = true },
                    new { Expr = "RAIN == 1 | SOIL < 25", Values = new Dictionary<string,string> { { "RAIN", "0" }, { "SOIL", "24" } }, Expected = true },
                    new { Expr = "TEMP >= 22 & TEMP <= 26 & HUM != 100", Values = new Dictionary<string,string> { { "TEMP", "26" }, { "HUM", "99" } }, Expected = true },
                    new { Expr = "TEMP >= 22 & TEMP <= 26 & HUM != 100", Values = new Dictionary<string,string> { { "TEMP", "27" }, { "HUM", "99" } }, Expected = false }
                };
                foreach (var item in cases)
                {
                    var model = IoTScenarioSemanticAnalyzer.Analyze(IoTScenarioParser.Parse("if " + item.Expr + " then TARGET = 1;"));
                    Check(model.ParserErrors.Count == 0 && model.Rules.Count == 1, "parse failed for " + item.Expr);
                    var context = new IoTScenarioEvaluationContext { Variables = item.Values };
                    var actual = IoTScenarioEvaluator.IsTruthy(IoTScenarioEvaluator.Evaluate(model.Rules[0].Condition.Expression, context));
                    Check(actual == item.Expected, "wrong truth value for " + item.Expr + " expected=" + item.Expected + " actual=" + actual);
                }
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

        private static MarfaWidgetState Widget(string id, string title, MarfaWidgetType type, string value,
            string page = "", string unit = "")
        {
            return new MarfaWidgetState { Id = id, Title = title, Type = type, Value = value, Page = page, Unit = unit };
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(String.IsNullOrWhiteSpace(message) ? "assertion failed" : message);
        }
    }
}            {
                var cases = new[]
                {
                    new { Expression = "1 == \"1.0\"", Expected = true },
                    new { Expression = "true == \"true\"", Expected = true },
                    new { Expression = "false == \"false\"", Expected = true },
                    new { Expression = "1 == \"1\"", Expected = false },
                    new { Expression = "10000000 == \"1.0E7\"", Expected = true },
                    new { Expression = "0.0001 == \"1.0E-4\"", Expected = true }
                };
                foreach (var item in cases)
                {
                    var parsed = IoTScenarioParser.Parse("if " + item.Expression + " then OUT = 1;");
                    var model = IoTScenarioSemanticAnalyzer.Analyze(parsed);
                    Check(parsed.Errors.Count == 0 && model.Rules.Count == 1, "failed to parse " + item.Expression);
                    var actual = IoTScenarioEvaluator.IsTruthy(
                        IoTScenarioEvaluator.Evaluate(model.Rules[0].Condition.Expression, new IoTScenarioEvaluationContext()));
                    Check(actual == item.Expected, "wrong mixed-type comparison for " + item.Expression);
                }
            }, ref passed, ref failed);
            RunCase(lines, "Evaluates live numeric sensor conditions", () =>
            {
                var model = IoTScenarioSemanticAnalyzer.Analyze(IoTScenarioParser.Parse("if TEMP > 28 then WINDOW = 1;"));
                var rule = model.Rules.Single();
                var context = new IoTScenarioEvaluationContext {
                    Variables = new Dictionary<string, string> { { "TEMP", "29.2" }, { "WINDOW", "0" } }
                };
                Check(IoTScenarioEvaluator.IsTruthy(IoTScenarioEvaluator.Evaluate(rule.Condition.Expression, context)),
                    "TEMP > 28 was not true");
            }, ref passed, ref failed);
            RunCase(lines, "Uses scenario identifiers when imported sensor metadata is empty", () =>
            {
                var devices = new List<MarfaDevice> { Device("dev-a",
                    Widget("MODE", "Автоматический режим", MarfaWidgetType.TOGGLE, "1"),
                    Widget("TARGET", "Привод", MarfaWidgetType.TOGGLE, "0")) };
                var source = "if MODE == 0 then TARGET = 1;";
                var plan = Plan(source, devices, "dev-a", "TARGET", "1");
                Check(plan.BlockedReason == null && plan.Actions.Count == 1 &&
                    plan.Actions[0].WidgetId == "TARGET" && plan.Prerequisites.Count == 0,
                    "model identifiers were not used for dependency discovery");
            }, ref passed, ref failed);
            RunCase(lines, "Reverse-resolves the close actuator to logical state zero", () =>
            {
                var devices = new List<MarfaDevice> { Device("door",
                    Widget("MODE", "Автомат управление", MarfaWidgetType.TOGGLE, "1"),
                    Widget("DOOR", "Закрыта / открыта дверь", MarfaWidgetType.TOGGLE, "1"),
                    Widget("OPEN", "Открыть дверь", MarfaWidgetType.BUTTON, "0"),
                    Widget("CLOSE", "Закрыть дверь", MarfaWidgetType.BUTTON, "0")) };
                var source = "if MODE == 1 then { if DOOR == 0 then { CLOSE = 1; OPEN = 0; DOOR = 0; } if DOOR == 1 then { OPEN = 1; CLOSE = 0; DOOR = 1; } }";
                var plan = Plan(source, devices, "door", "OPEN", "0");
                Check(plan.BlockedReason == null && plan.Actions.Any(x => x.WidgetId == "DOOR" && x.Value == "0"),
                    "close physical button did not resolve to logical state");
                Check(!plan.Actions.Any(x => x.WidgetId == "OPEN"), "physical open button was sent directly");
            }, ref passed, ref failed);
            RunCase(lines, "Parses a real IoTManager scenario export", () =>
            {
                var source = @"scenario=>if onStart then {
timer3 = 2
timer33 = 2
btn32 = 0
btn33 = 0
btn42 = 0
btn43 = 0
}
if vbtn90 == 0 then {
value27 := 0;
value37 := 0;
if dstmp31 > t31 & vbtn68 == 0 then { btn33 = 1; vbtn68 = 1; }
if dstmp31 < t32 & vbtn68 == 1 then { value83 = 0; btn32 = 1; vbtn68 = 0; }
if dstmp31 > value22 & vbtn78 == 0 then { btn43 = 1; vbtn78 = 1; }
}
if vbtn90 == 1 then { value27 := 1; value37 := 1; timer53 = 7200; }
if btn59 == 1 & btn32 == 1 then { btn32 = 0; value83 = 1; }
if btn32 == 1 | btn33 == 1 then timer3 = 6;";
                var model = IoTScenarioSemanticAnalyzer.Analyze(IoTScenarioParser.Parse(source));
                Check(model.ParserErrors.Count == 0 && model.Rules.Count == 8, "IoTManager rule count or parser diagnostics differ: " + DeviceScenarioModelFormatter.Summary(model));
                Check(model.Identifiers.Contains("vbtn90") && model.Identifiers.Contains("timer3") && model.Identifiers.Contains("btn59"),
                    "scenario identifiers are incomplete");
            }, ref passed, ref failed);
            RunCase(lines, "Parses silent assignment without spaces", () =>
            {
                var parsed = IoTScenarioParser.Parse("if MODE==1 then VALUE:=2;");
                var model = IoTScenarioSemanticAnalyzer.Analyze(parsed);
                Check(parsed.Errors.Count == 0 && model.Rules.Count == 1 &&
                    model.Rules[0].Actions[0].TargetId == "VALUE" && model.Rules[0].Actions[0].Operator == ":=",
                    "compact assignment syntax failed");
            }, ref passed, ref failed);
            RunCase(lines, "Adds controllable mode prerequisite", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp", Widget("MODE", "Режим", MarfaWidgetType.TOGGLE, "0"), Widget("DOOR", "Дверь", MarfaWidgetType.TOGGLE, "0")) };
                var plan = Plan("if MODE == 1 then DOOR = 1;", devices, "esp", "DOOR", "1");
                Check(plan.BlockedReason == null, plan.BlockedReason);
                Check(plan.Prerequisites.Count == 1 && plan.Prerequisites[0].WidgetId == "MODE" && plan.Prerequisites[0].Value == "1", "MODE prerequisite missing");
                Check(plan.Actions.Select(x => x.WidgetId).SequenceEqual(new[] { "MODE", "DOOR" }), "action order is incorrect");
            }, ref passed, ref failed);
            RunCase(lines, "Chooses the only controllable branch of OR dependency", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("A", "Температура", MarfaWidgetType.VALUE, "1"),
                    Widget("B", "Режим B", MarfaWidgetType.TOGGLE, "1"),
                    Widget("TARGET", "Привод", MarfaWidgetType.TOGGLE, "0")) };
                var plan = Plan("if A == 0 | B == 0 then TARGET = 1;", devices, "esp", "TARGET", "1");
                Check(plan.BlockedReason == null, plan.BlockedReason);
                Check(plan.Prerequisites.Count == 1 && plan.Prerequisites[0].WidgetId == "B" &&
                    plan.Prerequisites[0].Value == "0", "planner did not select the sole controllable OR branch");
            }, ref passed, ref failed);
            RunCase(lines, "Blocks equally plausible OR dependency branches", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("A", "Флаг A", MarfaWidgetType.TOGGLE, "1"),
                    Widget("B", "Флаг B", MarfaWidgetType.TOGGLE, "1"),
                    Widget("TARGET", "Привод", MarfaWidgetType.TOGGLE, "0")) };
                var plan = Plan("if A == 0 | B == 0 then TARGET = 1;", devices, "esp", "TARGET", "1");
                Check(!String.IsNullOrWhiteSpace(plan.BlockedReason),
                    "planner guessed between two equally plausible OR branches");
            }, ref passed, ref failed);
            RunCase(lines, "Blocks equally plausible dependencies from separate rules", () =>
            {
                var devices = new List<MarfaDevice> { Device("esp",
                    Widget("MODE_A", "Флаг A", MarfaWidgetType.TOGGLE, "1"),
                    Widget("MODE_B", "Флаг B", MarfaWidgetType.TOGGLE, "1"),
                    Widget("TARGET", "Привод", MarfaWidgetType.TOGGLE, "0")) };
                var plan = Plan("if MODE_A == 0 then TARGET = 1; if MODE_B == 0 then TARGET = 1;",
                    devices, "esp", "TARGET", "1");
                Check(!String.IsNullOrWhiteSpace(plan.BlockedReason),
                    "planner guessed between two separate equally plausible rules");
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
            RunCase(lines, "Discovers manual mode through an internal IoTManager variable", () =>
            {
                var devices = new List<MarfaDevice> { Device("door",
                    Widget("vbtn90", "Ручной режим", MarfaWidgetType.TOGGLE, "0"),
                    Widget("vbtn78", "закрыта открыта дверь", MarfaWidgetType.TOGGLE, "0"),
                    Widget("btn43", "открыть дверь", MarfaWidgetType.BUTTON, "0"),
                    Widget("btn42", "закрыть дверь", MarfaWidgetType.BUTTON, "0"),
                    Widget("dstmp31", "Температура", MarfaWidgetType.VALUE, "20"),
                    Widget("value22", "Порог", MarfaWidgetType.VALUE, "25"),
                    Widget("value37", "Служебная переменная", MarfaWidgetType.VALUE, "0")) };
                var source = @"if vbtn90 == 0 then {
if dstmp31 > value22 & vbtn78 == 0 then { btn43 = 1; vbtn78 = 1; }
}
if vbtn90 == 1 then { value37 := 1; }
if value37 == 1 then {
if vbtn78 == 0 then { btn42 = 1; }
if vbtn78 == 1 then { btn43 = 1; }
}";
                var plan = Plan(source, devices, "door", "vbtn78", "1");
                Check(plan.BlockedReason == null, plan.BlockedReason);
                Check(plan.Actions.Select(x => x.WidgetId).SequenceEqual(new[] { "vbtn90", "vbtn78" }),
                    "manual mode was not resolved through value37");
                Check(plan.Actions.All(x => x.Value == "1"), "unexpected planned value");
                Check(plan.Prerequisites.Count == 1 && plan.Prerequisites[0].WidgetId == "vbtn90" &&
                    plan.Prerequisites[0].Value == "1", "manual mode prerequisite missing");
            }, ref passed, ref failed);
            RunCase(lines, "Blocks ambiguous writers for an internal scenario variable", () =>
            {
                var devices = new List<MarfaDevice> { Device("door",
                    Widget("vbtn90", "Ручной режим", MarfaWidgetType.TOGGLE, "0"),
                    Widget("OTHER", "Дополнительный флаг", MarfaWidgetType.TOGGLE, "0"),
                    Widget("vbtn78", "закрыта открыта дверь", MarfaWidgetType.TOGGLE, "0"),
                    Widget("btn43", "открыть дверь", MarfaWidgetType.BUTTON, "0"),
                    Widget("btn42", "закрыть дверь", MarfaWidgetType.BUTTON, "0"),
                    Widget("value37", "Служебная переменная", MarfaWidgetType.VALUE, "0")) };
                var source = @"if vbtn90 == 0 then { if vbtn78 == 0 then { btn42 = 1; } }
if vbtn90 == 1 then { value37 := 1; }
if OTHER == 1 then { value37 := 1; }
if value37 == 1 then { if vbtn78 == 1 then { btn43 = 1; } }";
                var plan = Plan(source, devices, "door", "vbtn78", "1");
                Check(!String.IsNullOrWhiteSpace(plan.BlockedReason),
                    "planner selected the first of two equally plausible writers");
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

            RunCase(lines, "Matches Android compound-condition truth-table samples", () =>
            {
                var cases = new[]
                {
                    new { Expr = "TEMP > 28 & HUM < 60", Values = new Dictionary<string,string> { { "TEMP", "30" }, { "HUM", "55" } }, Expected = true },
                    new { Expr = "TEMP > 28 | HUM < 60", Values = new Dictionary<string,string> { { "TEMP", "20" }, { "HUM", "50" } }, Expected = true },
                    new { Expr = "TEMP > 30 | HUM < 40 & MODE == 1", Values = new Dictionary<string,string> { { "TEMP", "20" }, { "HUM", "30" }, { "MODE", "1" } }, Expected = true },
                    new { Expr = "TEMP > 30 | HUM < 40 & MODE == 1", Values = new Dictionary<string,string> { { "TEMP", "20" }, { "HUM", "50" }, { "MODE", "1" } }, Expected = false },
                    new { Expr = "!AUTO & TEMP > 10", Values = new Dictionary<string,string> { { "AUTO", "0" }, { "TEMP", "11" } }, Expected = true },
                    new { Expr = "TEMP < -5", Values = new Dictionary<string,string> { { "TEMP", "-6" } }, Expected = true },
                    new { Expr = "TEMP < -5", Values = new Dictionary<string,string> { { "TEMP", "-5" } }, Expected = false },
                    new { Expr = "TEMP > 21.5", Values = new Dictionary<string,string> { { "TEMP", "21.6" } }, Expected = true },
                    new { Expr = "TEMP == 21.5", Values = new Dictionary<string,string> { { "TEMP", "21.5" } }, Expected = true },
                    new { Expr = "RAIN == 1 | SOIL < 25", Values = new Dictionary<string,string> { { "RAIN", "0" }, { "SOIL", "24" } }, Expected = true },
                    new { Expr = "TEMP >= 22 & TEMP <= 26 & HUM != 100", Values = new Dictionary<string,string> { { "TEMP", "26" }, { "HUM", "99" } }, Expected = true },
                    new { Expr = "TEMP >= 22 & TEMP <= 26 & HUM != 100", Values = new Dictionary<string,string> { { "TEMP", "27" }, { "HUM", "99" } }, Expected = false }
                };
                foreach (var item in cases)
                {
                    var model = IoTScenarioSemanticAnalyzer.Analyze(IoTScenarioParser.Parse("if " + item.Expr + " then TARGET = 1;"));
                    Check(model.ParserErrors.Count == 0 && model.Rules.Count == 1, "parse failed for " + item.Expr);
                    var context = new IoTScenarioEvaluationContext { Variables = item.Values };
                    var actual = IoTScenarioEvaluator.IsTruthy(IoTScenarioEvaluator.Evaluate(model.Rules[0].Condition.Expression, context));
                    Check(actual == item.Expected, "wrong truth value for " + item.Expr + " expected=" + item.Expected + " actual=" + actual);
                }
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

        private static MarfaWidgetState Widget(string id, string title, MarfaWidgetType type, string value,
            string page = "", string unit = "")
        {
            return new MarfaWidgetState { Id = id, Title = title, Type = type, Value = value, Page = page, Unit = unit };
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(String.IsNullOrWhiteSpace(message) ? "assertion failed" : message);
        }
    }
}