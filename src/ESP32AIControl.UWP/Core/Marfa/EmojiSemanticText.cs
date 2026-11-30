using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ESP32AIControl.UWP.Core.Marfa
{
    // Port of Android marfa-core EmojiSemanticText. Original UI labels are not changed.
    public static class EmojiSemanticText
    {
        private static readonly Dictionary<string, string> Replacements = new Dictionary<string, string>
        {
            ["⚙️"] = "настройки",
            ["⚙"] = "настройки",
            ["🍅"] = "помидоры",
            ["🥒"] = "огурцы",
            ["🥕"] = "морковь",
            ["🌶️"] = "перец",
            ["🌶"] = "перец",
            ["🍆"] = "баклажаны",
            ["🥬"] = "зелень",
            ["🥦"] = "капуста",
            ["🌽"] = "кукуруза",
            ["🍓"] = "клубника",
            ["🍇"] = "виноград",
            ["🍎"] = "яблоки",
            ["🌱"] = "растения",
            ["🌿"] = "зелень",
            ["☘️"] = "растения",
            ["☘"] = "растения",
            ["🌳"] = "дерево",
            ["🌲"] = "дерево",
            ["🪴"] = "растения горшок",
            ["🌾"] = "урожай",
            ["🔨"] = "инструменты",
            ["⚒️"] = "инструменты",
            ["⚒"] = "инструменты",
            ["🛠️"] = "инструменты",
            ["🛠"] = "инструменты",
            ["🔧"] = "инструменты",
            ["🔩"] = "крепеж",
            ["🪛"] = "отвертка",
            ["🪚"] = "пила",
            ["🌡️"] = "температура",
            ["🌡"] = "температура",
            ["💧"] = "вода влажность",
            ["💦"] = "вода влажность",
            ["🚿"] = "полив душ",
            ["🌧️"] = "дождь вода",
            ["🌧"] = "дождь вода",
            ["☔"] = "дождь",
            ["🌊"] = "вода поток",
            ["💨"] = "ветер воздух",
            ["🌬️"] = "ветер воздух",
            ["🌬"] = "ветер воздух",
            ["☀️"] = "солнце свет",
            ["☀"] = "солнце свет",
            ["🌤️"] = "погода солнце",
            ["🌤"] = "погода солнце",
            ["⛅"] = "погода облако",
            ["☁️"] = "облако",
            ["☁"] = "облако",
            ["❄️"] = "холод",
            ["❄"] = "холод",
            ["🥶"] = "холод",
            ["🔥"] = "нагрев тепло",
            ["♨️"] = "нагрев тепло",
            ["♨"] = "нагрев тепло",
            ["💡"] = "свет лампа",
            ["🔆"] = "свет яркость",
            ["🔅"] = "свет яркость",
            ["🚪"] = "дверь",
            ["🪟"] = "окно форточка",
            ["🏠"] = "дом",
            ["🔌"] = "питание электричество",
            ["🔋"] = "питание батарея",
            ["⚡"] = "электричество питание",
            ["🔦"] = "свет фонарь",
            ["📡"] = "связь сигнал",
            ["📶"] = "связь сигнал",
            ["🌐"] = "сеть интернет",
            ["📈"] = "графики рост",
            ["📉"] = "графики снижение",
            ["📊"] = "статистика графики",
            ["🔔"] = "уведомления звонок",
            ["🔕"] = "уведомления без звука",
            ["⏰"] = "время будильник",
            ["⏱️"] = "таймер время",
            ["⏱"] = "таймер время",
            ["🕒"] = "время часы",
            ["📅"] = "дата календарь",
            ["▶️"] = "запуск выполнить",
            ["▶"] = "запуск выполнить",
            ["⏸️"] = "пауза",
            ["⏸"] = "пауза",
            ["⏹️"] = "стоп остановить",
            ["⏹"] = "стоп остановить",
            ["🔄"] = "обновить перезапуск",
            ["🔃"] = "обновить",
            ["🔁"] = "повтор",
            ["✅"] = "готово да включено",
            ["☑️"] = "выбрано готово",
            ["☑"] = "выбрано готово",
            ["❌"] = "ошибка нет выключено",
            ["⛔"] = "запрет остановка",
            ["⚠️"] = "предупреждение",
            ["⚠"] = "предупреждение",
            ["ℹ️"] = "информация",
            ["ℹ"] = "информация",
            ["❓"] = "вопрос",
            ["❔"] = "вопрос",
            ["🔒"] = "закрыто блокировка",
            ["🔓"] = "открыто разблокировка",
            ["🔑"] = "ключ доступ",
            ["🛡️"] = "защита",
            ["🛡"] = "защита",
            ["🌀"] = "вентилятор вращение",
            ["🪭"] = "вентилятор",
            ["🧭"] = "направление",
            ["👁️"] = "просмотр",
            ["👁"] = "просмотр",
            ["🔍"] = "поиск",
            ["🔎"] = "поиск",
            ["🗑️"] = "удалить очистка",
            ["🗑"] = "удалить очистка",
            ["✏️"] = "изменить редактировать",
            ["✏"] = "изменить редактировать",
            ["➕"] = "добавить",
            ["➖"] = "убрать",
            ["➗"] = "разделить",
            ["⬆️"] = "вверх",
            ["⬆"] = "вверх",
            ["⬇️"] = "вниз",
            ["⬇"] = "вниз",
            ["⬅️"] = "назад влево",
            ["⬅"] = "назад влево",
            ["➡️"] = "вперед вправо",
            ["➡"] = "вперед вправо",
            ["🏡"] = "дом теплица"
        };
        // .NET on the supported UWP target has no Character.GetName(codePoint)
        // equivalent. Keep an explicit, deterministic code-point fallback for common
        // Unicode emoji; genuinely unmapped/newer symbols retain the generic fallback.
        private static readonly Dictionary<int, string> UnicodeCodePointMeanings = new Dictionary<int, string>
        {
            [0x1F600] = "улыбающееся лицо", [0x1F601] = "улыбающееся лицо",
            [0x1F602] = "смех радость", [0x1F603] = "улыбающееся лицо",
            [0x1F604] = "улыбающееся лицо", [0x1F605] = "улыбающееся лицо",
            [0x1F606] = "улыбающееся лицо", [0x1F609] = "подмигивание",
            [0x1F60A] = "улыбка", [0x1F60D] = "любовь сердце",
            [0x1F622] = "плач грусть", [0x1F62D] = "плач",
            [0x1F621] = "злость", [0x1F44D] = "палец вверх хорошо",
            [0x1F44E] = "палец вниз плохо", [0x1F44B] = "рука привет",
            [0x1F44F] = "руки хлопки", [0x1F64F] = "руки молитва",
            [0x1F916] = "робот", [0x2764] = "сердце любовь",
            [0x1F494] = "сердце разбитое", [0x1F498] = "сердце любовь",
            [0x1F436] = "собака", [0x1F431] = "кошка",
            [0x1F408] = "кошка", [0x1F43B] = "медведь",
            [0x1F435] = "обезьяна", [0x1F412] = "обезьяна",
            [0x1F98A] = "лиса", [0x1F43A] = "волк",
            [0x1F427] = "пингвин", [0x1F426] = "птица",
            [0x1F414] = "курица", [0x1F423] = "цыпленок",
            [0x1F438] = "лягушка", [0x1F40D] = "змея",
            [0x1F41D] = "пчела", [0x1F98B] = "бабочка",
            [0x1F41E] = "божья коровка", [0x1F33B] = "подсолнух цветок",
            [0x1F337] = "тюльпан цветок", [0x1F339] = "роза цветок",
            [0x1F33A] = "гибискус цветок", [0x1F340] = "лист клевер",
            [0x1F343] = "лист растение", [0x1F331] = "росток растение",
            [0x1F30D] = "земля глобус", [0x1F319] = "луна",
            [0x1F31E] = "солнце", [0x1F31F] = "звезда",
            [0x2B50] = "звезда", [0x1F308] = "радуга",
            [0x1F327] = "дождь", [0x1F32A] = "ветер",
            [0x1F32B] = "туман", [0x1F329] = "гроза молния",
            [0x1F525] = "огонь", [0x1F4A7] = "капля вода",
            [0x1F4A8] = "ветер воздух", [0x1F4A9] = "какашка",
            [0x1F680] = "ракета", [0x1F697] = "машина",
            [0x1F68C] = "автобус", [0x1F686] = "поезд",
            [0x2708] = "самолет", [0x1F4F1] = "телефон",
            [0x1F4BB] = "компьютер", [0x1F4D6] = "книга",
            [0x1F4A1] = "лампа свет", [0x1F527] = "ключ инструмент",
            [0x1F528] = "молоток инструмент", [0x1F6AA] = "дверь",
            [0x1F3E0] = "дом", [0x1F3E1] = "дом",
            [0x1F514] = "звонок уведомления", [0x1F515] = "звонок без звука",
            [0x23F0] = "часы будильник", [0x23F1] = "таймер часы",
            [0x1F4C5] = "календарь дата", [0x1F4CA] = "график статистика",
            [0x1F4C8] = "график рост", [0x1F4C9] = "график снижение",
            [0x2B06] = "стрелка вверх", [0x2B07] = "стрелка вниз",
            [0x2B05] = "стрелка влево", [0x27A1] = "стрелка вправо",
            [0x274C] = "крест ошибка", [0x2705] = "галочка готово",
            [0x26A0] = "предупреждение", [0x2753] = "вопрос",
            [0x2754] = "вопрос", [0x1F512] = "замок закрыто",
            [0x1F513] = "замок открыто", [0x1F511] = "ключ доступ"
        };

        private static string UnicodeFallback(int codePoint)
        {
            string meaning;
            return UnicodeCodePointMeanings.TryGetValue(codePoint, out meaning) ? meaning : "эмодзи";
        }
        public static string Normalize(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return value ?? "";
            string text = ReplaceKnown(value);
            var output = new StringBuilder(text.Length + 16);
            for (int i = 0; i < text.Length;)
            {
                int cp = Char.ConvertToUtf32(text, i);
                int width = Char.IsSurrogatePair(text, i) ? 2 : 1;
                UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(text, i);
                if (Char.IsLetterOrDigit(text, i) || Char.IsWhiteSpace(text, i)) output.Append(Char.ConvertFromUtf32(cp));
                else if (cp == 0x200D || cp == 0xFE0E || cp == 0xFE0F || (cp >= 0x1F3FB && cp <= 0x1F3FF) || cp == 0x20E3 || (cp >= 0xE0020 && cp <= 0xE007F)) { }
                else if (category == UnicodeCategory.OtherSymbol || category == UnicodeCategory.ModifierSymbol || category == UnicodeCategory.MathSymbol || (cp >= 0x1F000 && cp <= 0x1FAFF) || (cp >= 0x2600 && cp <= 0x27BF))
                {
                    output.Append(' ').Append(UnicodeFallback(cp)).Append(' ');
                }
                else output.Append(' ');
                i += width;
            }
            return Regex.Replace(output.ToString().ToLowerInvariant().Replace('ё','е'), @"\s+", " ").Trim();
        }
        public static string ForSpeech(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return value ?? "";
            string text = ReplaceKnown(value);
            var output = new StringBuilder(text.Length + 16);
            for (int i = 0; i < text.Length;)
            {
                int codePoint = Char.ConvertToUtf32(text, i);
                int width = Char.IsSurrogatePair(text, i) ? 2 : 1;
                UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(text, i);
                bool punctuation = category == UnicodeCategory.ConnectorPunctuation ||
                    category == UnicodeCategory.DashPunctuation ||
                    category == UnicodeCategory.OpenPunctuation ||
                    category == UnicodeCategory.ClosePunctuation ||
                    category == UnicodeCategory.OtherPunctuation ||
                    category == UnicodeCategory.InitialQuotePunctuation ||
                    category == UnicodeCategory.FinalQuotePunctuation;
                if (Char.IsLetterOrDigit(text, i) || Char.IsWhiteSpace(text, i) || punctuation)
                    output.Append(Char.ConvertFromUtf32(codePoint));
                else if (codePoint == 0x200D || codePoint == 0xFE0E || codePoint == 0xFE0F ||
                    (codePoint >= 0x1F3FB && codePoint <= 0x1F3FF) || codePoint == 0x20E3 ||
                    (codePoint >= 0xE0020 && codePoint <= 0xE007F))
                {
                    // Ignore emoji joiners, variation selectors and skin-tone modifiers.
                }
                else output.Append(" ").Append(UnicodeFallback(codePoint)).Append(" ");
                i += width;
            }
            return Regex.Replace(output.ToString(), @"\s+", " ").Trim();
        }
        public static bool IsEmojiOnly(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return false;
            return Normalize(value).Length == 0 || !value.Any(Char.IsLetterOrDigit) && !value.Any(Char.IsWhiteSpace);
        }
        private static string ReplaceKnown(string value)
        {
            string text = value;
            foreach (var pair in Replacements) text = text.Replace(pair.Key, " " + pair.Value + " ");
            return text;
        }
    }
}