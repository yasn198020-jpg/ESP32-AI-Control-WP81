using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ESP32AIControl.UWP.Core.Marfa
{
    /// <summary>Human-readable diagnostics and previews for imported IoTManager scenario trees.</summary>
    public static class DeviceScenarioModelFormatter
    {
        public static string Summary(DeviceScenarioModel model)
        {
            if (model == null) return "Модель сценария не создана.";
            var output = new StringBuilder();
            if (model.ParserErrors != null && model.ParserErrors.Count > 0)
            {
                output.AppendLine("ОШИБКИ РАЗБОРА:");
                foreach (var error in model.ParserErrors) output.AppendLine("• " + error);
            }
            output.AppendLine("Правил: " + (model.Rules == null ? 0 : model.Rules.Count));
            output.AppendLine("Идентификаторов: " + (model.Identifiers == null ? 0 : model.Identifiers.Count));
            if (model.Identifiers != null && model.Identifiers.Count > 0)
                output.AppendLine("ID: " + String.Join(", ", model.Identifiers.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)));
            if (model.Rules != null)
                foreach (var rule in model.Rules)
                {
                    output.AppendLine("ПРАВИЛО " + rule.Index + ": ЕСЛИ " + rule.Condition.Rendered);
                    foreach (var action in rule.Actions)
                        output.AppendLine("  → " + action.TargetId + " " + action.Operator + " " + action.Rendered);
                }
            if (model.Valid) output.AppendLine("Результат: сценарий разобран.");
            else if (model.ParserErrors == null || model.ParserErrors.Count == 0)
                output.AppendLine("Результат: не найдено ни одного исполняемого правила.");
            return output.ToString().Trim();
        }

        public static string Tree(DeviceScenarioModel model, IDictionary<string, string> labels)
        {
            if (model == null) return "Нет модели сценария.";
            var output = new StringBuilder();
            if (model.ParserErrors != null && model.ParserErrors.Count > 0)
                foreach (var error in model.ParserErrors) output.AppendLine("ОШИБКА: " + error);
            foreach (var statement in model.Statements ?? new List<IoTStatement>())
                AppendStatement(output, statement, "", "", labels);
            return output.ToString().Trim();
        }

        public static string ActionOverview(DeviceScenarioModel model, IDictionary<string, string> labels)
        {
            if (model == null || model.Rules == null || model.Rules.Count == 0) return "";
            labels = labels ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var lines = new List<string>();
            foreach (var rule in model.Rules)
            {
                string condition = rule.Condition == null ? "" : rule.Condition.Rendered;
                foreach (var action in rule.Actions ?? new List<DeviceScenarioAction>())
                {
                    string label;
                    if (!labels.TryGetValue(action.TargetId, out label) || String.IsNullOrWhiteSpace(label))
                        label = action.TargetId;
                    string value = LiteralText(action.Expression) ?? action.Rendered ?? "";
                    string semantic = SemanticActionName(label, value);
                    string verb = semantic ?? (value == "1" || value == "true" ? "включить" :
                        value == "0" || value == "false" ? "выключить" : "установить значение");
                    lines.Add("ЕСЛИ " + condition + " → " + verb + " «" + label + "» = " + value +
                        " [ID: " + action.TargetId + "]");
                }
            }
            return String.Join("\n", lines);
        }

        private static void AppendStatement(StringBuilder output, IoTStatement statement,
            string indent, string branch, IDictionary<string, string> labels)
        {
            if (statement == null) return;
            var conditional = statement as IoTStatement.If;
            if (conditional != null)
            {
                output.AppendLine(indent + branch + "ЕСЛИ " + Render(conditional.Condition, labels));
                AppendStatement(output, conditional.ThenBranch, indent + "    ", "├─ ", labels);
                if (conditional.ElseBranch != null)
                {
                    output.AppendLine(indent + "ИНАЧЕ");
                    AppendStatement(output, conditional.ElseBranch, indent + "    ", "└─ ", labels);
                }
                return;
            }
            var assignment = statement as IoTStatement.Assignment;
            if (assignment != null)
            {
                string title;
                if (labels == null || !labels.TryGetValue(assignment.Target, out title) || String.IsNullOrWhiteSpace(title))
                    title = assignment.Target;
                string literal = LiteralText(assignment.Expression);
                string semanticAction = SemanticActionName(title, literal);
                if (semanticAction != null)
                {
                    string state = literal == "1" ? "открыта" : literal == "0" ? "закрыта" : literal;
                    output.AppendLine(indent + branch + "ДЕЙСТВИЕ: " + semanticAction +
                        " → установить состояние «" + title + "» = " + state + " [ID: " + assignment.Target + "]");
                }
                else if (literal == "1" || literal == "0")
                    output.AppendLine(indent + branch + "ДЕЙСТВИЕ: " + (literal == "1" ? "включить" : "выключить") +
                        " «" + title + "» [ID: " + assignment.Target + "]");
                else
                    output.AppendLine(indent + branch + title + " [" + assignment.Target + "] " +
                        assignment.Operator + " " + Render(assignment.Expression, labels));
                return;
            }
            var block = statement as IoTStatement.Block;
            if (block != null)
            {
                foreach (var child in block.Statements ?? new List<IoTStatement>())
                    AppendStatement(output, child, indent, branch, labels);
                return;
            }
            var expression = statement as IoTStatement.ExpressionStatement;
            if (expression != null) output.AppendLine(indent + branch + Render(expression.Expression, labels));
        }

        private static string Render(IoTExpr expression, IDictionary<string, string> labels)
        {
            if (expression == null) return "?";
            var number = expression as IoTExpr.NumberLiteral;
            if (number != null) return number.Value.ToString("0.################", CultureInfo.InvariantCulture);
            var text = expression as IoTExpr.StringLiteral;
            if (text != null) return "\"" + text.Value + "\"";
            var variable = expression as IoTExpr.Variable;
            if (variable != null)
            {
                string label;
                return labels != null && labels.TryGetValue(variable.Name, out label) && !String.IsNullOrWhiteSpace(label)
                    ? label + " [" + variable.Name + "]" : variable.Name;
            }
            var unary = expression as IoTExpr.Unary;
            if (unary != null) return unary.Operator + Render(unary.Expression, labels);
            var binary = expression as IoTExpr.Binary;
            if (binary != null) return "(" + Render(binary.Left, labels) + " " + binary.Operator + " " + Render(binary.Right, labels) + ")";
            var call = expression as IoTExpr.Call;
            if (call != null) return call.Name + "(" + String.Join(", ", call.Args.Select(x => Render(x, labels))) + ")";
            return "?";
        }

        private static string SemanticActionName(string label, string value)
        {
            string name = (label ?? "").ToLowerInvariant().Replace('ё', 'е');
            if (value != "0" && value != "1" && value != "true" && value != "false") return null;
            bool open = value == "1" || value == "true";
            if (name.Contains("форточ") && (name.Contains("закрыта") || name.Contains("открыта")))
                return open ? "открыть форточку" : "закрыть форточку";
            if (name.Contains("двер") && (name.Contains("закрыта") || name.Contains("открыта")))
                return open ? "открыть дверь" : "закрыть дверь";
            return null;
        }

        private static string LiteralText(IoTExpr expression)
        {
            var number = expression as IoTExpr.NumberLiteral;
            if (number != null) return number.Value.ToString("0.################", CultureInfo.InvariantCulture);
            var text = expression as IoTExpr.StringLiteral;
            return text == null ? null : text.Value;
        }
    }
}