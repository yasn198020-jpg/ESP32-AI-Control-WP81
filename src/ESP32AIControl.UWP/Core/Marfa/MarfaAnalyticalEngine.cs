using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ESP32AIControl.UWP.Core.Marfa
{
    /// <summary>
    /// Deterministic target resolver ported from Android MarfaAnalyticalEngine.
    /// This class only selects a widget; it never sends MQTT commands.
    /// </summary>
    public sealed class MarfaAnalyticalEngine
    {
        public enum Kind { TEMPERATURE, HUMIDITY, PRESSURE, VALUE }
        public enum EntityKind { DOOR, VENT, WINDOW, GATE, PUMP, FAN, HEATER, VALVE, LIGHT, IRRIGATION, GENERIC }

        public sealed class ControlCandidate
        {
            public MarfaDevice Device { get; set; }
            public MarfaWidgetState Widget { get; set; }
            public int Score { get; set; }
            public IList<string> Reasons { get; set; }
        }
        public sealed class SensorCandidate
        {
            public MarfaDevice Device { get; set; }
            public MarfaWidgetState Widget { get; set; }
            public int Score { get; set; }
            public IList<string> Reasons { get; set; }
        }
        public sealed class ControlResolution
        {
            public ControlCandidate Candidate { get; set; }
            public IList<ControlCandidate> Candidates { get; set; }
            public string Clarification { get; set; }
            public ControlResolution() { Candidates = new List<ControlCandidate>(); }
        }
        public sealed class SensorResolution
        {
            public SensorCandidate Candidate { get; set; }
            public IList<SensorCandidate> Candidates { get; set; }
            public string Clarification { get; set; }
            public SensorResolution() { Candidates = new List<SensorCandidate>(); }
        }

        private sealed class ContextToken
        {
            public string Original;
            public string Key;
        }

        private static readonly string[] PhysicalWords = { "реле", "выход", "выходной", "кнопк", "gpio", "канал", "исполнитель" };
        private static readonly string[] StateWords = { "состояние", "статус", "индикатор", "положение" };

        public ControlResolution ResolveControl(string text, IList<MarfaDevice> devices, string desiredValue = null)
        {
            devices = devices ?? new List<MarfaDevice>();
            string normalized = SemanticSearchText(text);
            string page = ExplicitPage(normalized, devices);
            string exactId = ExplicitElementId(normalized, devices);
            var all = devices.SelectMany(d => SafeWidgets(d).Where(IsControllable).Select(w =>
                new ControlCandidate { Device = d, Widget = w, Score = ControlScore(normalized, page, exactId, d, w, desiredValue), Reasons = ControlReasons(normalized, page, exactId, w, desiredValue) })).ToList();

            if (!String.IsNullOrEmpty(exactId))
            {
                var matches = all.Where(c => String.Equals((c.Widget.Id ?? "").Trim(), exactId, StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count == 1) return new ControlResolution { Candidate = matches[0], Candidates = matches };
                return new ControlResolution { Candidates = matches, Clarification = matches.Count > 1
                    ? "ID элемента «" + exactId + "» найден несколько раз. Нужен уникальный ID."
                    : "Элемент с ID «" + exactId + "» не найден." };
            }

            var contextPages = page == null ? MatchingContextPages(normalized, devices, desiredValue) : new List<string>();
            var contextTokens = page == null ? ContextTokens(normalized, devices) : new List<ContextToken>();
            bool hasNonLexicalPage = devices.SelectMany(SafeWidgets).Select(w => w.Page)
                .Where(x => !String.IsNullOrWhiteSpace(x)).Any(IsNonLexicalPage);
            var unknown = page == null && contextPages.Count == 0 && !hasNonLexicalPage
                ? UnknownContextWords(normalized, devices) : new List<string>();
            if (page == null && contextPages.Count == 0 && contextTokens.Count > 0 &&
                hasNonLexicalPage && unknown.Count == 0)
                return new ControlResolution();
            IEnumerable<ControlCandidate> scoped = all;
            if (page != null)
                scoped = all;
            else if (contextTokens.Count > 0)
            {
                var matching = all.Where(candidate =>
                {
                    string corpus = SemanticSearchText((candidate.Device.Name ?? "") + " " +
                        (candidate.Widget.Page ?? "") + " " + (candidate.Widget.Title ?? "") + " " +
                        (candidate.Widget.DefinitionName ?? ""));
                    return contextTokens.All(token => ContainsSemanticToken(corpus, token.Key));
                }).ToList();
                if (matching.Count == 0)
                    return new ControlResolution { Clarification = "Я нашла объект «" + EntityName(DetectEntityKind(normalized)) +
                        "», но не нашла совпадение контекста «" + String.Join(", ", contextTokens.Select(x => x.Original)) +
                        "». Уточните вкладку или объект. Доступные вкладки: " + AvailablePageNames(devices) + "." };
                scoped = matching;
            }
            else if (contextPages.Count > 0)
                scoped = all.Where(candidate => contextPages.Contains(SearchableText(candidate.Widget.Page).Trim()));
            else if (unknown.Count > 0)
                return new ControlResolution { Clarification = "Я нашла объект «" + EntityName(DetectEntityKind(normalized)) +
                    "», но не нашла совпадение контекста «" + String.Join(", ", unknown) +
                    "». Уточните вкладку. Доступные вкладки: " + AvailablePageNames(devices) + "." };

            var entity = DetectEntityKind(normalized);
            if (entity != EntityKind.GENERIC) scoped = scoped.Where(c => EntityMatches(entity, c.Widget));

            bool explicitPhysical = ContainsAny(normalized, PhysicalWords);
            if (!explicitPhysical && entity != EntityKind.GENERIC)
            {
                var logical = scoped.Where(c => IsLogicalStateWidget(c.Widget)).ToList();
                if (logical.Count > 0) scoped = logical;
            }

            var candidates = scoped.Where(c => c.Score > 0)
                .OrderByDescending(c => c.Score).ThenBy(c => c.Widget.Order)
                .ThenBy(c => SearchableText(c.Widget.Page)).ThenBy(c => c.Widget.Id ?? "").ToList();
            if (candidates.Count == 0)
            {
                string suffix = page == null ? "" : " на вкладке «" + PrettyPage(page, devices) + "»";
                return new ControlResolution { Clarification = "Я не нашла однозначный управляемый элемент" + suffix +
                    ". Назовите объект, ID элемента или вкладку." };
            }

            bool contextResolved = page != null || contextPages.Count == 1;
            if (candidates.Count == 1 && contextResolved)
                return new ControlResolution { Candidate = candidates[0], Candidates = candidates };

            int best = candidates[0].Score;
            bool tied = candidates.Count(c => c.Score == best) > 1;
            bool weak = best < 22;
            bool tooClose = candidates.Count > 1 && candidates[1].Score >= 18 && best - candidates[1].Score < 5;
            if (tied || weak || tooClose)
                return new ControlResolution { Candidates = candidates.Take(5).ToList(), Clarification = ClarificationForControls(candidates) };
            return new ControlResolution { Candidate = candidates[0], Candidates = candidates };
        }

        public SensorResolution ResolveSensor(string text, IList<MarfaDevice> devices)
        {
            devices = devices ?? new List<MarfaDevice>();
            string normalized = Normalize(text);
            string page = ExplicitPage(normalized, devices);
            Kind kind = DetectKind(normalized);
            bool limitSwitch = ContainsAny(normalized, "концевик", "концевого выключателя", "концевой выключатель", "концевой датчик", "limit switch");
            bool asksAutomation = ContainsAny(normalized, "положен", "состоян", "статус", "включен", "выключен", "работает", "активен") &&
                ContainsAny(normalized, "автомат", "управлен");
            var all = new List<SensorCandidate>();
            foreach (var device in devices)
            foreach (var widget in SafeWidgets(device))
            {
                bool supported = widget.Type == MarfaWidgetType.VALUE || widget.Type == MarfaWidgetType.STATUS ||
                    (asksAutomation && widget.Type == MarfaWidgetType.TOGGLE && ContainsAny(Normalize(widget.Title), "автомат", "управлен"));
                if (!supported) continue;
                if (limitSwitch)
                {
                    string corpus = Normalize((widget.Title ?? "") + " " + (widget.DefinitionName ?? "") + " " + (widget.ConfigJson ?? ""));
                    if ((widget.Type != MarfaWidgetType.VALUE && widget.Type != MarfaWidgetType.STATUS) ||
                        !ContainsAny(corpus, "концевик", "концевого выключателя", "концевой выключатель", "концевой датчик", "limit switch")) continue;
                }
                int score = SensorScore(normalized, kind, page, device, widget);
                if (score > 0) all.Add(new SensorCandidate { Device = device, Widget = widget, Score = score, Reasons = SensorReasons(normalized, kind, page, widget) });
            }
            if (limitSwitch && all.Count == 0)
                return new SensorResolution { Clarification = "Не нашла концевик в данных устройств. Проверьте, что виджет концевика передаётся Марфе как датчик или статус." };

            var contextPages = page == null ? MatchingContextPages(normalized, devices, null) : new List<string>();
            var contextTokens = page == null ? ContextTokens(normalized, devices) : new List<ContextToken>();
            IEnumerable<SensorCandidate> scoped = all;
            if (page != null) scoped = scoped.Where(c => SearchableText(c.Widget.Page).Trim() == page);
            else if (contextTokens.Count > 0)
            {
                var matching = all.Where(candidate =>
                {
                    string corpus = SemanticSearchText((candidate.Device.Name ?? "") + " " +
                        (candidate.Widget.Page ?? "") + " " + (candidate.Widget.Title ?? "") + " " +
                        (candidate.Widget.DefinitionName ?? ""));
                    return contextTokens.All(token => ContainsSemanticToken(corpus, token.Key));
                }).ToList();
                if (matching.Count == 0)
                    return new SensorResolution { Clarification = "Я нашла датчик, но не нашла совпадение контекста «" +
                        String.Join(", ", contextTokens.Select(x => x.Original)) + "». Уточните вкладку или объект. Доступные вкладки: " + AvailablePageNames(devices) + "." };
                scoped = matching;
            }
            else if (contextPages.Count > 0) scoped = scoped.Where(c => contextPages.Contains(SearchableText(c.Widget.Page).Trim()));
            else
            {
                var unknown = UnknownContextWords(normalized, devices);
                if (unknown.Count > 0) return new SensorResolution { Clarification = "Я нашла датчик, но не нашла совпадение контекста «" +
                    String.Join(", ", unknown) + "». Уточните вкладку или объект. Доступные вкладки: " + AvailablePageNames(devices) + "." };
            }

            var candidates = scoped.OrderByDescending(c => c.Score).ThenBy(c => SearchableText(c.Widget.Page))
                .ThenBy(c => c.Widget.Order).ThenBy(c => c.Widget.Id ?? "").ToList();
            if (candidates.Count == 0)
            {
                string question = kind == Kind.TEMPERATURE ? "Какую температуру показать? Укажите объект или вкладку." :
                    kind == Kind.HUMIDITY ? "Какую влажность показать? Укажите объект или вкладку." :
                    kind == Kind.PRESSURE ? "Какое давление показать? Укажите объект или вкладку." :
                    "Какой датчик показать? Назовите его или укажите вкладку.";
                return new SensorResolution { Clarification = question };
            }
            bool contextResolved = page != null || contextPages.Count == 1;
            if (candidates.Count == 1 && contextResolved)
                return new SensorResolution { Candidate = candidates[0], Candidates = candidates };
            int best = candidates[0].Score;
            bool tied = candidates.Count(c => c.Score == best) > 1;
            bool weak = best < 16;
            bool close = candidates.Count > 1 && candidates[1].Score >= 14 && best - candidates[1].Score < 4;
            if (tied || weak || close)
                return new SensorResolution { Candidates = candidates.Take(5).ToList(), Clarification = ClarificationForSensors(candidates) };
            return new SensorResolution { Candidate = candidates[0], Candidates = candidates };
        }

        public Kind DetectKind(string text)
        {
            string value = Normalize(text);
            if (ContainsAny(value, "температур", "темп", "градус", "жарко", "холодно")) return Kind.TEMPERATURE;
            if (ContainsAny(value, "влажност", "влажн")) return Kind.HUMIDITY;
            if (ContainsAny(value, "давлен")) return Kind.PRESSURE;
            return Kind.VALUE;
        }

        public string ExplicitPage(string text, IList<MarfaDevice> devices)
        {
            var marker = Regex.Match(text ?? "", @"(?:на\s+страниц(?:е|у)|на\s+вкладк(?:е|у)|во\s+вкладк(?:е|у)|в\s+вкладк(?:е|у)|страниц(?:а|у)|вкладк(?:а|у))\s+");
            if (!marker.Success) return null;
            string tail = " " + text.Substring(marker.Index + marker.Length).Trim() + " ";
            return devices.SelectMany(SafeWidgets).Select(w => SearchableText(w.Page).Trim()).Where(p => p.Length > 0)
                .Distinct().OrderByDescending(p => p.Length).FirstOrDefault(p => tail.Contains(" " + p + " "));
        }

        private int ControlScore(string text, string page, string exactId, MarfaDevice device, MarfaWidgetState widget, string desired)
        {
            if (exactId != null && !String.Equals((widget.Id ?? "").Trim(), exactId, StringComparison.OrdinalIgnoreCase)) return -100000;
            string title = SemanticSearchText(widget.Title), widgetPage = SemanticSearchText(widget.Page), deviceName = SemanticSearchText(device.Name);
            int score = 0;
            var aliases = EntityAliases(DetectEntityKind(text));
            if (aliases.Item1.Any(text.Contains))
            {
                if (aliases.Item2.Any(title.Contains)) score += 34;
                if (aliases.Item2.Any(widgetPage.Contains)) score += 10;
                if (aliases.Item2.Any(deviceName.Contains)) score += 8;
            }
            foreach (var token in Tokens(text).Where(t => t.Length >= 3))
            {
                string key = ContextTokenKey(token);
                if (ContainsSemanticToken(title, key)) score += 6;
                if (ContainsSemanticToken(widgetPage, key)) score += 3;
                if (ContainsSemanticToken(deviceName, key)) score += 2;
            }
            bool physical = ContainsAny(text, PhysicalWords);
            bool hasOpen = ContainsAny(title, "открыть", "открой", "открыва", "распах", "поднять", "подъем");
            bool hasClose = ContainsAny(title, "закрыть", "закрой", "закрыва", "опустить", "опуск");
            bool state = (title.Contains("открыт") && title.Contains("закрыт")) || ContainsAny(title, StateWords);
            if (desired == "1") score += (hasOpen ? 40 : 0) + (hasClose && !hasOpen ? -18 : 0) + (state && !physical ? 60 : 0) + (physical && !state ? 45 : 0);
            else if (desired == "0") score += (hasClose ? 40 : 0) + (hasOpen && !hasClose ? -18 : 0) + (state && !physical ? 60 : 0) + (physical && !state ? 45 : 0);
            else if (state && !physical) score += 12;
            if (page != null && widgetPage != page) return -100000;
            if (page != null) score += 500;
            return score;
        }

        private int SensorScore(string text, Kind kind, string page, MarfaDevice device, MarfaWidgetState widget)
        {
            string title = SemanticSearchText(widget.Title), widgetPage = SemanticSearchText(widget.Page), deviceName = SemanticSearchText(device.Name);
            int score = 0;
            if (kind == Kind.TEMPERATURE) { if (title.Contains("температур") || title.Contains("темп")) score += 22; if ((widget.Unit ?? "").Contains("°") || String.Equals(widget.Unit, "c", StringComparison.OrdinalIgnoreCase)) score += 10; }
            if (kind == Kind.HUMIDITY) { if (title.Contains("влажн")) score += 22; if ((widget.Unit ?? "").Contains("%")) score += 7; }
            if (kind == Kind.PRESSURE) { if (title.Contains("давлен")) score += 22; if (ContainsAny((widget.Unit ?? "").ToLowerInvariant(), "па", "bar")) score += 7; }
            bool asksState = ContainsAny(text, "положен", "состоян", "статус", "открыт", "закрыт", "включен", "выключен", "режим");
            if (asksState && widget.Type == MarfaWidgetType.STATUS) score += 20;
            if (asksState && ContainsAny(title, "положен", "состоян", "статус", "открыт", "закрыт", "включен", "выключен", "режим")) score += 18;
            foreach (var token in Tokens(text).Where(t => t.Length >= 3))
            {
                string key = ContextTokenKey(token);
                if (ContainsSemanticToken(title, key)) score += 8;
                if (ContainsSemanticToken(widgetPage, key)) score += 5;
                if (ContainsSemanticToken(deviceName, key)) score += 3;
            }
            if (Tokens(text).Any(t => String.Equals(t, (widget.Id ?? "").Trim(), StringComparison.OrdinalIgnoreCase))) score += 1000;
            if (page != null && widgetPage != page) return -100000;
            if (page != null) score += 500;
            return score;
        }

        private IList<string> ControlReasons(string text, string page, string id, MarfaWidgetState widget, string desired)
        {
            var result = new List<string>(); var entity = DetectEntityKind(text);
            if (entity != EntityKind.GENERIC) result.Add(entity.ToString().ToLowerInvariant());
            if (page != null && SearchableText(widget.Page).Trim() == page) result.Add("вкладка " + widget.Page);
            if (id != null && String.Equals((widget.Id ?? "").Trim(), id, StringComparison.OrdinalIgnoreCase)) result.Add("ID " + widget.Id);
            if (desired != null) result.Add("значение " + desired);
            if (!String.IsNullOrWhiteSpace(widget.Title)) result.Add("название " + widget.Title);
            return result;
        }
        private IList<string> SensorReasons(string text, Kind kind, string page, MarfaWidgetState widget)
        {
            var result = new List<string>(); if (kind != Kind.VALUE) result.Add(kind.ToString().ToLowerInvariant());
            if (page != null && SearchableText(widget.Page).Trim() == page) result.Add("вкладка " + ClarificationName(widget.Page));
            if (Tokens(text).Any(t => String.Equals(t, (widget.Id ?? "").Trim(), StringComparison.OrdinalIgnoreCase))) result.Add("ID " + widget.Id);
            if (!String.IsNullOrWhiteSpace(widget.Unit)) result.Add("единица " + widget.Unit);
            return result;
        }

        private static bool IsControllable(MarfaWidgetState w) { return w.Type == MarfaWidgetType.TOGGLE || w.Type == MarfaWidgetType.BUTTON || w.Type == MarfaWidgetType.INPUT; }
        private static bool IsLogicalStateWidget(MarfaWidgetState w)
        {
            if (w.Type != MarfaWidgetType.TOGGLE && w.Type != MarfaWidgetType.INPUT) return false;
            string title = SemanticSearchText((w.Title ?? "") + " " + (w.DefinitionName ?? ""));
            return (title.Contains("открыт") && title.Contains("закрыт")) || ContainsAny(title, "состояние", "статус", "положение", "режим", "состояние двери", "состояние форточ", "состояние окна", "состояние ворот");
        }
        private static bool EntityMatches(EntityKind kind, MarfaWidgetState w)
        {
            string s = SemanticSearchText((w.Title ?? "") + " " + (w.Page ?? "") + " " + (w.DefinitionName ?? "") + " " + (w.ConfigJson ?? ""));
            if (EntityAliases(kind).Item2.Any(s.Contains)) return true;
            switch (kind)
            {
                case EntityKind.DOOR: return s.Contains("двер") || s.Contains("вход");
                case EntityKind.VENT: return s.Contains("форточ") || s.Contains("фрамуг") || s.Contains("вент");
                case EntityKind.WINDOW: return s.Contains("окн") || s.Contains("форточ");
                case EntityKind.GATE: return s.Contains("ворот");
                case EntityKind.PUMP: return s.Contains("насос") || s.Contains("помп");
                case EntityKind.FAN: return s.Contains("вентил");
                case EntityKind.HEATER: return s.Contains("обогрев") || s.Contains("отоп") || s.Contains("нагрев");
                case EntityKind.VALVE: return s.Contains("клапан") || s.Contains("кран");
                case EntityKind.LIGHT: return s.Contains("свет") || s.Contains("ламп");
                case EntityKind.IRRIGATION: return s.Contains("полив") || s.Contains("орош");
                default: return kind == EntityKind.GENERIC;
            }
        }
        private static EntityKind DetectEntityKind(string s)
        {
            if (ContainsAny(s,"двер")) return EntityKind.DOOR;
            if (ContainsAny(s,"форточ","фрамуг")) return EntityKind.VENT;
            if (ContainsAny(s,"окн")) return EntityKind.WINDOW;
            if (ContainsAny(s,"ворот")) return EntityKind.GATE;
            if (ContainsAny(s,"насос","помп")) return EntityKind.PUMP;
            if (ContainsAny(s,"вентилят","вент")) return EntityKind.FAN;
            if (ContainsAny(s,"обогрев","отоп","нагрев")) return EntityKind.HEATER;
            if (ContainsAny(s,"клапан","кран")) return EntityKind.VALVE;
            if (ContainsAny(s,"свет","ламп")) return EntityKind.LIGHT;
            if (ContainsAny(s,"полив","орош")) return EntityKind.IRRIGATION;
            return EntityKind.GENERIC;
        }
        private static Tuple<string[],string[]> EntityAliases(EntityKind k)
        {
            switch(k)
            {
                case EntityKind.DOOR: return Tuple.Create(new[]{"двер"},new[]{"двер","вход"});
                case EntityKind.VENT: return Tuple.Create(new[]{"форточ","фрамуг"},new[]{"форточ","фрамуг","окн"});
                case EntityKind.WINDOW: return Tuple.Create(new[]{"окн"},new[]{"окн","форточ"});
                case EntityKind.GATE: return Tuple.Create(new[]{"ворот"},new[]{"ворот"});
                case EntityKind.PUMP: return Tuple.Create(new[]{"насос","помп"},new[]{"насос","помп"});
                case EntityKind.FAN: return Tuple.Create(new[]{"вентилят","вент"},new[]{"вентилят","вент"});
                case EntityKind.HEATER: return Tuple.Create(new[]{"обогрев","отоп","нагрев"},new[]{"обогрев","отоп","нагрев"});
                case EntityKind.VALVE: return Tuple.Create(new[]{"клапан","кран"},new[]{"клапан","кран"});
                case EntityKind.LIGHT: return Tuple.Create(new[]{"свет","ламп"},new[]{"свет","ламп"});
                case EntityKind.IRRIGATION: return Tuple.Create(new[]{"полив","орош"},new[]{"полив","орош"});
                default: return Tuple.Create(new string[0],new string[0]);
            }
        }
        private static string EntityName(EntityKind kind)
        {
            switch (kind)
            {
                case EntityKind.DOOR: return "дверь";
                case EntityKind.VENT: return "форточку";
                case EntityKind.WINDOW: return "окно";
                case EntityKind.GATE: return "ворота";
                case EntityKind.PUMP: return "насос";
                case EntityKind.FAN: return "вентилятор";
                case EntityKind.HEATER: return "обогрев";
                case EntityKind.VALVE: return "клапан";
                case EntityKind.LIGHT: return "свет";
                case EntityKind.IRRIGATION: return "полив";
                default: return "объект";
            }
        }

        private IList<string> MatchingContextPages(string text, IList<MarfaDevice> devices, string desired)
        {
            var commandTokens = ContextTokens(text, devices);
            if (commandTokens.Count == 0) return new List<string>();
            var ranked = new List<Tuple<string, int>>();
            var rawPages = devices.SelectMany(SafeWidgets).Select(w => w.Page)
                .Where(p => !String.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var rawPage in rawPages)
            {
                string lexicalPage = SearchableText(rawPage).Trim();
                if (lexicalPage.Length == 0) continue;
                var pageTokens = Tokens(lexicalPage).Select(ContextTokenKey).Where(x => x.Length > 0).ToList();
                if (pageTokens.Count == 0) continue;
                var relevant = commandTokens.Where(commandToken =>
                    pageTokens.Any(pageToken => LexicalMatch(commandToken, pageToken))).ToList();
                if (relevant.Count == 0) continue;
                int matched = relevant.Count;
                if (matched != relevant.Count) continue;

                int pageControlScore = devices.SelectMany(device => SafeWidgets(device)
                    .Where(widget => SearchableText(widget.Page).Trim() == lexicalPage)
                    .Select(widget => new { Device = device, Widget = widget }))
                    .Where(x => IsControllable(x.Widget))
                    .Select(x => ControlScore(text, null, null, x.Device, x.Widget, DesiredValueFromText(text)))
                    .DefaultIfEmpty(0).Max();
                ranked.Add(Tuple.Create(lexicalPage, matched * 1000 + pageControlScore));
            }
            if (ranked.Count == 0) return new List<string>();
            int bestScore = ranked.Max(x => x.Item2);
            return ranked.Where(x => x.Item2 == bestScore).Select(x => x.Item1).ToList();
        }

        private static IList<string> UnknownContextWords(string text, IList<MarfaDevice> devices)
        {
            var context = ContextTokens(text, devices);
            var pages = new HashSet<string>(devices.SelectMany(SafeWidgets)
                .SelectMany(w => Tokens(SearchableText(w.Page)))
                .Select(ContextTokenKey).Where(x => x.Length > 0), StringComparer.OrdinalIgnoreCase);
            return context.Where(token => !IsSelectionToken(token.Original) &&
                !pages.Any(page => LexicalMatch(token, page)))
                .Select(token => token.Original).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static IList<ContextToken> ContextTokens(string text, IList<MarfaDevice> devices)
        {
            var actionWords = new HashSet<string>(new[] {
                "открой","открыть","открывай","подними","поднять","распахни","раскрой",
                "закрой","закрыть","закрывай","опусти","опустить","запечатай",
                "включи","включить","включай","запусти","запустить","зажги",
                "выключи","выключить","выключай","останови","остановить","погаси",
                "установи","установить","поставь","поставить","задай","задать","назначь","назначить"
            }.Select(Normalize), StringComparer.OrdinalIgnoreCase);
            var grammarWords = new HashSet<string>(new[] {
                "а","и","на","во","в","по","к","ко","у","из","для","от","до","с","со",
                "это","эта","этот","этого","там","здесь","нет","да","если","когда","при","условии","как","только",
                "выше","больше","превысит","достигнет","ниже","меньше","опустится","опустилась","опустился","стала","стали","поднялась","поднялись","станет",
                "пожалуйста","марфа","марфу","марфе","марфой","сейчас","сегодня","завтра","потом","позже","сразу",
                "мне","меня","его","ее","её","эту","сюда","туда","тогда","через","спустя",
                "час","часа","часов","ч","минут","минуту","минуты","мин","секунд","секунду","секунды",
                "градус","градуса","градусов","вкладка","вкладке","вкладку","страница","странице","страницу",
                "номер","значение","режим","состояние","состояния","состоянием","состоянии",
                "статус","статуса","статусе","статусом","статусы","открыт","открыта","открыто","закрыт","закрыта","закрыто",
                "включен","включена","включено","выключен","выключена","выключено","работает","активен","активна","дольше","длительнее",
                "какая","какое","какие","какую","какой","сколько","покажи","показать","показывай","скажи","сказать","узнай","узнать",
                "что","датчик","датчики","температура","температуры","температур","темп","темпа",
                "влажность","влажности","влажн","давление","давления","давлен",
                "реле","выход","выхода","выходной","выходного","кнопка","кнопки","кнопку","кнопкой",
                "gpio","канал","канала","исполнитель","исполнителя",
                "положение","положен","положена","положено","положены",
                "концевик","концевика","концевику","концевиком","концевики","концевиков","концевикам","концевиками"
            }.Select(Normalize), StringComparer.OrdinalIgnoreCase);
            var numberWords = new HashSet<string>(new[] {
                "ноль","один","одна","одно","два","две","три","четыре","пять","шесть","семь","восемь","девять","десять",
                "одиннадцать","двенадцать","тринадцать","четырнадцать","пятнадцать","шестнадцать","семнадцать","восемнадцать",
                "девятнадцать","двадцать","тридцать","сорок","пятьдесят","шестьдесят","семьдесят","восемьдесят","девяносто","сто"
            }.Select(Normalize), StringComparer.OrdinalIgnoreCase);
            var timeUnits = new HashSet<string>(new[] {
                "секунда","секунды","секунду","секунд","минута","минуты","минуту","минут","мин","час","часа","часов","ч"
            }.Select(Normalize), StringComparer.OrdinalIgnoreCase);

            var entityAliases = new HashSet<string>(
                EntityAliases(DetectEntityKind(SemanticSearchText(text))).Item1.Select(Normalize),
                StringComparer.OrdinalIgnoreCase);
            var knownIds = new HashSet<string>(devices.SelectMany(SafeWidgets)
                .Select(w => Normalize(w.Id)).Where(x => x.Length > 0), StringComparer.OrdinalIgnoreCase);
            var tokens = Tokens(EmojiSemanticText.Normalize(text).ToLowerInvariant().Replace('ё', 'е'));
            var durationNumberIndexes = new HashSet<int>();
            for (int i = 0; i < tokens.Count; i++)
            {
                if (!numberWords.Contains(Normalize(tokens[i]))) continue;
                int j = i + 1, numberCount = 0;
                while (j < tokens.Count && numberCount < 3 && numberWords.Contains(Normalize(tokens[j])))
                { numberCount++; j++; }
                if (j < tokens.Count && timeUnits.Contains(Normalize(tokens[j])))
                {
                    durationNumberIndexes.Add(i);
                    for (int k = i + 1; k < j; k++) durationNumberIndexes.Add(k);
                }
            }

            var result = new List<ContextToken>();
            for (int i = 0; i < tokens.Count; i++)
            {
                string token = tokens[i], normalized = Normalize(token);
                if (actionWords.Contains(normalized) || grammarWords.Contains(normalized)) continue;
                if (Regex.IsMatch(token, @"^\d+$") || durationNumberIndexes.Contains(i)) continue;
                if (knownIds.Contains(normalized)) continue;
                if (entityAliases.Any(alias => alias.Length > 0 && normalized.StartsWith(alias, StringComparison.Ordinal))) continue;
                if (token.Length < 2) continue;
                string key = ContextTokenKey(token);
                if (key.Length > 0) result.Add(new ContextToken { Original = token, Key = key });
            }
            return result;
        }

        private static string ContextTokenKey(string token)
        {
            string normalized = Normalize(token).Trim();
            if (Regex.IsMatch(normalized, @"^\d+$")) return normalized;
            var cardinal = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
                { "ноль","0" }, { "один","1" }, { "одна","1" }, { "одно","1" },
                { "два","2" }, { "две","2" }, { "три","3" }, { "четыре","4" },
                { "пять","5" }, { "шесть","6" }, { "семь","7" }, { "восемь","8" },
                { "девять","9" }, { "десять","10" }
            };
            string value;
            if (cardinal.TryGetValue(normalized, out value)) return value;
            var ordinal = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
                { "первый","1" }, { "первая","1" }, { "первое","1" }, { "первую","1" }, { "первого","1" }, { "первом","1" }, { "первых","1" },
                { "второй","2" }, { "вторая","2" }, { "второе","2" }, { "вторую","2" }, { "второго","2" }, { "втором","2" }, { "вторых","2" },
                { "третий","3" }, { "третья","3" }, { "третье","3" }, { "третью","3" }, { "третьего","3" }, { "третьем","3" }, { "третьих","3" },
                { "четвертый","4" }, { "четвертая","4" }, { "четвертую","4" }, { "четвертого","4" }, { "четвертом","4" }, { "четвертых","4" },
                { "пятый","5" }, { "пятая","5" }, { "пятое","5" }, { "пятую","5" }, { "пятого","5" }, { "пятом","5" }, { "пятых","5" }
            };
            if (ordinal.TryGetValue(normalized, out value)) return value;
            return StemRussian(normalized);
        }

        private static string StemRussian(string word)
        {
            string[] endings = {
                "иями","ями","ами","ию","ью","ою","ею","ого","ему","ому","ыми","ими","ей","ов","ев",
                "ам","ям","ах","ях","ом","ем","ым","им","ую","юю","ая","яя","ое","ее","ые","ие",
                "ать","ить","еть","ять","ой","ый","ий","ь","й","ы","и","а","я","у","ю","о","е"
            };
            foreach (var ending in endings)
                if (word.Length > ending.Length + 2 && word.EndsWith(ending, StringComparison.Ordinal))
                    return word.Substring(0, word.Length - ending.Length);
            return word;
        }

        private static bool IsSelectionToken(string token)
        {
            string normalized = Normalize(token ?? "").Trim();
            if (Regex.IsMatch(normalized, @"^\d+$")) return true;
            return new HashSet<string>(new[] {
                "ноль", "один", "одна", "одно", "два", "две", "три", "четыре",
                "пять", "шесть", "семь", "восемь", "девять", "десять",
                "первый", "первая", "первое", "первую", "первого", "первом",
                "второй", "вторая", "второе", "вторую", "второго", "втором",
                "третий", "третья", "третье", "третью", "третьего", "третьем",
                "четвертый", "четвертая", "четвертую", "четвертого", "четвертом",
                "пятый", "пятая", "пятое", "пятую", "пятого", "пятом"
            }, StringComparer.OrdinalIgnoreCase).Contains(normalized);
        }

        private static bool LexicalMatch(ContextToken a, string b)
        {
            return a != null && (a.Key == b ||
                (a.Key.Length >= 5 && b.Length >= 5 &&
                    (a.Key.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a.Key, StringComparison.Ordinal))));
        }

        private static bool ContainsSemanticToken(string text, string key)
        {
            if (String.IsNullOrWhiteSpace(key)) return false;
            return Tokens(text).Select(ContextTokenKey).Any(target =>
                target == key || (target.Length >= 5 && key.Length >= 5 &&
                    (target.StartsWith(key, StringComparison.Ordinal) || key.StartsWith(target, StringComparison.Ordinal))));
        }

        private static bool IsNonLexicalPage(string page)
        {
            if (String.IsNullOrWhiteSpace(page)) return false;
            return String.IsNullOrWhiteSpace(Normalize(page)) &&
                page.Any(ch => !Char.IsLetterOrDigit(ch) && !Char.IsWhiteSpace(ch));
        }

        private static string SemanticSearchText(string value)
        {
            return RussianSemanticNormalizer.Normalize(EmojiSemanticText.Normalize(value ?? ""));
        }

        private static string SearchableText(string value) { return SemanticSearchText(value); }

        private static string ClarificationName(string value)
        {
            string semantic = EmojiSemanticText.ForSpeech(value ?? "").Trim();
            return String.IsNullOrWhiteSpace(semantic) ? (value ?? "") : semantic;
        }

        private static string AvailablePageNames(IList<MarfaDevice> devices)
        {
            var pages = devices.SelectMany(SafeWidgets).Select(w => (w.Page ?? "").Trim())
                .Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(ClarificationName).Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToList();
            return pages.Count == 0 ? "название вкладки не передано" : String.Join(", ", pages);
        }

        private static string PrettyPage(string page, IList<MarfaDevice> devices)
        {
            var original = devices.SelectMany(SafeWidgets).Select(w => w.Page)
                .FirstOrDefault(x => SearchableText(x).Trim() == page) ?? page;
            return ClarificationName(original);
        }

        private static string ClarificationForControls(IList<ControlCandidate> candidates)
        {
            var names = candidates.Take(5).Select(x =>
            {
                string title = ClarificationName(String.IsNullOrWhiteSpace(x.Widget.Title) ? x.Widget.Id : x.Widget.Title);
                return String.IsNullOrWhiteSpace(x.Widget.Page) ? title :
                    title + " (вкладка " + ClarificationName(x.Widget.Page) + ")";
            }).Distinct().ToList();
            return names.Count == 0 ? "Уточните, чем именно управлять." :
                "Уточните, что именно выбрать: " + String.Join(" или ", names);
        }

        private static string ClarificationForSensors(IList<SensorCandidate> candidates)
        {
            var names = candidates.Take(5).Select(x =>
            {
                string title = ClarificationName(String.IsNullOrWhiteSpace(x.Widget.Title) ? x.Widget.Id : x.Widget.Title);
                return String.IsNullOrWhiteSpace(x.Widget.Page) ? title :
                    title + " (вкладка " + ClarificationName(x.Widget.Page) + ")";
            }).Distinct().ToList();
            return names.Count == 0 ? "Уточните, какой датчик нужен." :
                "Уточните, какой датчик использовать: " + String.Join(" или ", names);
        }

        private static IList<string> Tokens(string value)
        {
            return Regex.Split(value ?? "", @"\s+").Where(x => x.Length > 0).ToList();
        }

        private static string DesiredValueFromText(string text)
        {
            if (ContainsAny(text, "открой", "открыть", "открывай", "подними", "поднять", "распахни", "раскрой",
                "включи", "включить", "включай", "запусти", "запустить", "зажги")) return "1";
            if (ContainsAny(text, "закрой", "закрыть", "закрывай", "опусти", "опустить", "запечатай",
                "выключи", "выключить", "выключай", "останови", "остановить", "погаси")) return "0";
            return null;
        }

        private static string Normalize(string value)
        {
            return RussianSemanticNormalizer.Normalize(EmojiSemanticText.Normalize(value ?? ""));
        }

        private static bool ContainsAny(string text, params string[] words)
        {
            return words.Any(word => (text ?? "").Contains(word));
        }

        private static IEnumerable<MarfaWidgetState> SafeWidgets(MarfaDevice d) { return d.Widgets ?? new List<MarfaWidgetState>(); }
        private static string ExplicitElementId(string text,IList<MarfaDevice>d) { var tokens=Tokens(text); return d.SelectMany(SafeWidgets).Select(w=>(w.Id ?? "").Trim()).Where(id=>!String.IsNullOrWhiteSpace(id)).Distinct().OrderByDescending(id=>id.Length).FirstOrDefault(id=>tokens.Any(t=>String.Equals(t,id,StringComparison.OrdinalIgnoreCase))); }
    }
}