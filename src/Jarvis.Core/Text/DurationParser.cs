using System;
using System.Text.RegularExpressions;

namespace Jarvis.Core.Text
{
    /// <summary>
    /// </summary>
    public static class DurationParser
    {
        private static readonly Regex Dur = new Regex(
            @"(\d+(?:[.,]\d+)?)\s*(час\w*|ч|минут\w*|мин|секунд\w*|сек)(?![а-яa-z])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly string DurWords =
            @"(?:\d+(?:[.,]\d+)?\s*(?:час\w*|ч|минут\w*|мин|секунд\w*|сек)(?![а-яa-z])|полчаса|полтора\s+часа|" +
            @"четверть\s+часа|час(?![а-яa-z])|минуту|секунду)";

        /// <summary>«1 час 5 минут», «полчаса», «через минуту» → секунды или null.</summary>
        public static int? ParseDuration(string t)
        {
            t = TextNormalizer.Digits(t);
            double total = 0;
            bool found = false;

            if (Regex.IsMatch(t, @"полтора\s+час", RegexOptions.IgnoreCase)) { total += 5400; found = true; }
            else if (Regex.IsMatch(t, @"пол\s?часа", RegexOptions.IgnoreCase)) { total += 1800; found = true; }
            else if (Regex.IsMatch(t, @"четверть\s+часа", RegexOptions.IgnoreCase)) { total += 900; found = true; }

            foreach (Match m in Dur.Matches(t))
            {
                double n = double.Parse(m.Groups[1].Value.Replace(',', '.'));
                string u = m.Groups[2].Value.ToLowerInvariant();
                total += n * (u.StartsWith("ч") ? 3600 : u.StartsWith("мин") ? 60 : 1);
                found = true;
            }

            if (!found)
            {
                var m = Regex.Match(t, @"(?:^|\s)(час|минуту|секунду)(?![а-я])", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    total = m.Groups[1].Value.ToLowerInvariant() switch {
                        "час" => 3600, "минуту" => 60, _ => 1
                    };
                    found = true;
                }
            }

            return found && total > 0 ? (int)total : (int?)null;
        }

        /// <summary>Форматирует секунды для речи: «2 часа 30 минут».</summary>
        public static string FmtDur(double sec, bool acc = true)
        {
            sec = Math.Round(sec);
            int h = (int)sec / 3600;
            int r = (int)sec % 3600;
            int m = r / 60;
            int s = r % 60;

            var parts = new List<string>();
            if (h > 0) parts.Add($"{h} {RussianPlural.Plural(h, "час", "часа", "часов")}");
            if (m > 0) parts.Add($"{m} {RussianPlural.Plural(m, acc ? "минуту" : "минута", acc ? "минуты" : "минуты", acc ? "минут" : "минут")}");
            if (s > 0 && h == 0) parts.Add($"{s} {RussianPlural.Plural(s, acc ? "секунду" : "секунда", acc ? "секунды" : "секунды", acc ? "секунд" : "секунд")}");
            return parts.Count > 0 ? string.Join(" ", parts) : "меньше секунды";
        }

        /// <summary>«в 7:30», «на 7 утра», «в 19 45» → (час, минута, остаток текста) или null.</summary>
        public static (int h, int mi, string rest)? ParseClock(string t)
        {
            t = TextNormalizer.Digits(t);
            var m = Regex.Match(t, @"(?:\bв|\bна|\bк)\s+(?<h>\d{1,2})(?:\s*[:.]\s*|\s+)(?<mi>\d{2})(?!\d)(?:\s*(?<per>утра|вечера|дня|ночи))?", RegexOptions.IgnoreCase);
            if (!m.Success)
            {
                m = Regex.Match(t, @"(?:\bв|\bна|\bк)\s+(?<h>\d{1,2})(?![\d:.])(?:\s*час\w*)?(?:\s+(?<per>утра|вечера|дня|ночи))?", RegexOptions.IgnoreCase);
                if (!m.Success) return null;
            }

            int h = int.Parse(m.Groups["h"].Value);
            int mi = m.Groups["mi"].Success ? int.Parse(m.Groups["mi"].Value) : 0;
            string per = m.Groups["per"].Value.ToLowerInvariant();
            if ((per == "вечера" || per == "дня") && h < 12) h += 12;
            if (per == "ночи" && h == 12) h = 0;
            if (h > 23 || mi > 59) return null;

            string rest = t.Substring(0, m.Index) + " " + t.Substring(m.Index + m.Length);
            return (h, mi, rest);
        }

        /// <summary>Следующее время h:mi (с учётом «завтра»).</summary>
        public static DateTime NextAt(int h, int mi, bool tomorrow)
        {
            var now = DateTime.Now;
            var at = now.Date.AddHours(h).AddMinutes(mi);
            if (tomorrow || at <= now) at = at.AddDays(1);
            return at;
        }
    }
}
