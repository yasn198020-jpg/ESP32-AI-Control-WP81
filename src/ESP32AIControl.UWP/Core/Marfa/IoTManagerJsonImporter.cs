using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace ESP32AIControl.UWP.Core.Marfa
{
    public sealed class IoTManagerJsonImportResult
    {
        public string Title { get; set; }
        public string Source { get; set; }
        public IList<string> SensorIds { get; set; }
        public int ConfigCount { get; set; }
    }

    /// <summary>Imports the combined IoTManager export: JSON config followed by scenario=> DSL.</summary>
    public static class IoTManagerJsonImporter
    {
        public static string NormalizeScenarioSource(string source)
        {
            return (source ?? "").TrimStart('\uFEFF').Replace("\r\n", "\n").Replace("\r", "\n").Trim();
        }

        public static bool SameScenarioSource(string left, string right)
        {
            return String.Equals(NormalizeScenarioSource(left), NormalizeScenarioSource(right), StringComparison.Ordinal);
        }

        public static IoTManagerJsonImportResult Parse(string fileName, string raw)
        {
            raw = raw ?? "";
            Match marker = Regex.Match(raw, @"(?m)^\s*scenario=>");
            if (!marker.Success)
                throw new ArgumentException("В JSON-файле не найден блок scenario=>.");

            string jsonText = raw.Substring(0, marker.Index).Trim().TrimStart('\uFEFF');
            string scenario = raw.Substring(marker.Index).Trim();
            JObject root;
            try { root = JObject.Parse(jsonText); }
            catch (Exception ex) { throw new ArgumentException("Не удалось прочитать JSON-конфигурацию: " + ex.Message); }

            var config = root["config"] as JArray;
            if (config == null)
                throw new ArgumentException("В JSON-файле отсутствует массив config.");

            var ids = config.OfType<JObject>()
                .Select(x => Convert.ToString(x["id"] ?? "").Trim())
                .Where(x => !String.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.Ordinal).ToList();
            if (ids.Count == 0)
                throw new ArgumentException("В config не найдено ни одного ID датчика/виджета.");

            string title = Path.GetFileNameWithoutExtension(fileName ?? "");
            if (String.IsNullOrWhiteSpace(title)) title = "Сценарий IoTManager";
            return new IoTManagerJsonImportResult
            {
                Title = title,
                Source = scenario,
                SensorIds = ids,
                ConfigCount = config.Count
            };
        }
    }
}