using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using Jarvis.Core.Apps;
using Jarvis.Core.Text;
using Jarvis.Core.Audio;
using Jarvis.Core.Windows;

namespace Jarvis.Core.Commands
{
    /// <summary>
    /// </summary>
    public static class MediaCommands
    {
        private static readonly bool IsWin = Environment.OSVersion.Platform == PlatformID.Win32NT;

        public static Func<string, int, List<(string Url, string Title)>>? WebSearch;
        private static string _lastQuery;   // последний запрос (для «открой первый результат»)
        private static bool _volHint;       // один раз предложить установить pycaw

        private const string VolPrefix = @"^(?:пожалуйста[, ]+)?(?:(?:поставь|установи|сделай|выставь|верни)\s+)?(?:мне\s+)?";

        /// <summary>«громкость 30», «поставь громкость на максимум», «яркость 50». null — не наша фраза.</summary>
        public static string? VolumeReply(string t)
        {
            string d = TextNormalizer.Digits(t);
            var m = Regex.Match(d, VolPrefix + @"(?:громкост\w*|звук)\s+(?:на\s+|до\s+|в\s+)?(?:(\d{1,3})(?:\s*(?:процент\w*|%))?|(макс\w*|полн\w*)|(полов\w*|пополам)|(мин\w*))$");
            if (m.Success)
            {
                int pct = m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : m.Groups[2].Success ? 100 : m.Groups[3].Success ? 50 : 0;
                if (pct > 100) return "Громкость задаётся от нуля до ста процентов, сэр.";
                if (!IsWin) return "Управление громкостью работает только в Windows, сэр.";
                bool exact = AudioDeviceHelper.SetMasterVolume(pct);
                string hint = "";
                if (!exact && !_volHint) { _volHint = true; hint = " Не удалось изменить громкость: нет доступа к аудиоустройству."; }
                return $"Громкость {pct} {RussianPlural.Plural(pct, "процент", "процента", "процентов")}.{hint}";
            }
            m = Regex.Match(d, VolPrefix + @"яркост\w*\s+(?:на\s+|до\s+)?(\d{1,3})(?:\s*(?:процент\w*|%))?$");
            if (m.Success)
            {
                int pct = int.Parse(m.Groups[1].Value);
                if (pct > 100) return "Яркость задаётся от нуля до ста процентов, сэр.";
                if (!IsWin) return "Управление яркостью работает только в Windows, сэр.";
                if (SystemControl.SetBrightness(pct))
                    return $"Яркость {pct} {RussianPlural.Plural(pct, "процент", "процента", "процентов")}.";
                return "Не получилось изменить яркость. Это работает на ноутбуках, на обычном мониторе используйте кнопки на нём.";
            }
            return null;
        }

        private static readonly (string Pat, string Name, string Url)[] Sites =
        {
            (@"гугл\w*|google", "Google", "https://www.google.com/search?q={q}"),
            (@"яндекс\w*", "Яндексе", "https://yandex.ru/search/?text={q}"),
            (@"ютуб\w*|ютьюб\w*|youtube", "YouTube", "https://www.youtube.com/results?search_query={q}"),
            (@"википеди\w*", "Википедии", "https://ru.wikipedia.org/w/index.php?search={q}"),
            (@"карт\w*", "Google Картах", "https://www.google.com/maps/search/{q}"),
            (@"озон\w*|ozon", "Ozon", "https://www.ozon.ru/search/?text={q}"),
            (@"вайлдберриз\w*|wildberries|вб", "Wildberries", "https://www.wildberries.ru/catalog/0/search.aspx?search={q}"),
            (@"авито|avito", "Авито", "https://www.avito.ru/rossiya?q={q}"),
        };
        private static readonly string SiteRe = string.Join("|", Array.ConvertAll(Sites, s => "(?:" + s.Pat + ")"));
        private const string VerbRe = @"(?:найди|найти|поищи|ищи|покажи|включи|запусти|открой|посмотри)";

        /// <summary>«найди в ютубе музыку», «загугли рецепт борща и открой первый результат», «открой первый результат».</summary>
        public static string? SearchReply(string t)
        {
            if (Regex.IsMatch(t, @"^(?:пожалуйста[, ]+)?(?:открой|открыть)\s+(?:самый\s+)?перв\w+\s+(?:результат|ссылк\w+|сайт)$"))
            {
                if (_lastQuery != null) return OpenFirst(_lastQuery);
                return "Сначала скажите, что искать. Например: «найди в гугле рецепт борща».";
            }
            bool wantFirst = false; string tt = t;
            var fm = Regex.Match(tt, @"\s+(?:и\s+)?(?:открой|открыть)\s+(?:самый\s+)?перв\w+\s+(?:результат|ссылк\w+|сайт)\s*$");
            if (fm.Success) { wantFirst = true; tt = tt.Substring(0, fm.Index); }
            string verb = null, siteWord = null, q = null;
            var m = Regex.Match(tt, @"^(?:пожалуйста[, ]+)?(?:за|по)гугли(?:те)?\s+(.+)$");
            if (m.Success) { verb = "загугли"; siteWord = "гугл"; q = m.Groups[1].Value; }
            else
            {
                m = Regex.Match(tt, $"^(?:пожалуйста[, ]+)?({VerbRe})\\s+(?:мне\\s+)?(?:в|на)\\s+({SiteRe})\\s+(.+)$");
                if (m.Success) { verb = m.Groups[1].Value; siteWord = m.Groups[2].Value; q = m.Groups[3].Value; }
                else
                {
                    m = Regex.Match(tt, $"^(?:пожалуйста[, ]+)?(найди|найти|поищи|ищи)\\s+(.+?)\\s+(?:в|на)\\s+({SiteRe})$");
                    if (m.Success) { verb = m.Groups[1].Value; q = m.Groups[2].Value; siteWord = m.Groups[3].Value; }
                }
            }
            if (q == null) return null;
            string name = null, url = null;
            foreach (var s in Sites)
                if (Regex.IsMatch(siteWord, "^" + s.Pat + "$")) { name = s.Name; url = s.Url; break; }
            if (name == null) return null;
            q = q.Trim(' ', ',', '.');
            _lastQuery = q;
            if (wantFirst) return OpenFirst(q);
            if (name == "YouTube" && (verb == "включи" || verb == "запусти" || verb == "посмотри")) return PlayFirstYoutube(q);
            AppLauncher.Launch(url.Replace("{q}", Quote(q)));
            bool on = name == "Google" || name == "YouTube" || name == "Ozon" || name == "Wildberries" || name == "Авито";
            return $"Ищу «{q}» {(on ? "на" : "в")} {name}.";
        }

        private static string OpenFirst(string q)
        {
            if (WebSearch != null)
                try
                {
                    var res = WebSearch(q, 3);
                    if (res != null && res.Count > 0)
                    {
                        AppLauncher.Launch(res[0].Url);
                        return "Открываю первый результат: " + Short(res[0].Title) + ".";
                    }
                }
                catch { }
            AppLauncher.Launch("https://duckduckgo.com/?q=%5C+" + Quote(q));  // «мне повезёт»
            return $"Открываю первый результат по запросу «{q}».";
        }

        private static string PlayFirstYoutube(string q)
        {
            if (WebSearch != null)
                try
                {
                    var res = WebSearch("site:youtube.com/watch " + q, 6);
                    if (res != null)
                        foreach (var r in res)
                            if (r.Url != null && (r.Url.Contains("youtube.com/watch") || r.Url.Contains("youtu.be/")))
                            {
                                AppLauncher.Launch(r.Url);
                                return "Включаю: " + Short(r.Title) + ".";
                            }
                }
                catch { }
            AppLauncher.Launch("https://www.youtube.com/results?search_query=" + Quote(q));
            return $"Открываю поиск на YouTube: {q}.";
        }

        private static string Quote(string s) => Uri.EscapeDataString(s).Replace("%20", "+");
        private static string Short(string s) => string.IsNullOrEmpty(s) ? "" : (s.Length <= 80 ? s : s.Substring(0, 80));

        private static readonly (string Pat, string Combo, string Reply)[] SimpleKeys =
        {
            (@"^(?:перемотай\s+)?(?:в\s+начало|сначала)(?:\s+видео)?$", "0", "Перематываю в начало."),
            (@"^(?:(?:включи|выключи|убери|покажи)\s+)?субтитры$", "c", "Переключаю субтитры."),
            (@"^(?:(?:включи|выключи|убери)\s+)?(?:полный экран|полноэкранный режим|на весь экран)$", "f", "Переключаю полный экран."),
            (@"^(?:ускорь|быстрее|сделай быстрее)(?:\s+видео)?$", "shift+.", "Ускоряю видео."),
            (@"^(?:замедли|медленнее|сделай медленнее)(?:\s+видео)?$", "shift+,", "Замедляю видео."),
            (@"^следующее видео$", "shift+n", "Следующее видео."),
            (@"^предыдущее видео$", "shift+p", "Предыдущее видео."),
            (@"^(?:театральный режим|широкий экран)$", "t", "Переключаю театральный режим."),
            (@"^(?:мини\s?плеер|миниплеер)$", "i", "Мини-плеер."),
            (@"^(?:заглуши|выключи звук в|включи звук в|выключи звук у|включи звук у)\s*видео$", "m", "Переключаю звук видео."),
        };

        /// <summary>Перемотка, субтитры, полноэкранник. null — не команда YouTube или окно не YouTube.</summary>
        public static string? YoutubeReply(string t, bool panelFocused = true)
        {
            var plan = YoutubePlan(t);
            if (plan == null || !IsWin) return null;
            if (panelFocused) { Input.Press("alt+tab"); Thread.Sleep(500); }
            if (!Regex.IsMatch(WindowsApi.ActiveTitle(), "youtube", RegexOptions.IgnoreCase))
            {
                if (panelFocused) Input.Press("alt+tab");  // вернёмся: пусть команду разберёт кто-то другой
                return null;
            }
            Input.Press(plan.Value.Combo, plan.Value.Times);
            return plan.Value.Reply;
        }

        private static (string Combo, int Times, string Reply)? YoutubePlan(string t)
        {
            string d = TextNormalizer.Digits(t);
            var m = Regex.Match(d, @"^(?:перемотай|промотай|отмотай)\s+(?:видео\s+)?(вперед|вперёд|назад)(?:\s+на\s+(\d+)\s*(секунд\w*|сек|минут\w*|мин))?$");
            if (m.Success)
            {
                bool fwd = m.Groups[1].Value != "назад";
                int secs = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) * (m.Groups[3].Value.StartsWith("мин") ? 60 : 1) : 10;
                if (secs < 10) return (fwd ? "right" : "left", Math.Max(1, (int)Math.Round(secs / 5.0)), fwd ? "Перематываю вперёд." : "Перематываю назад.");
                return (fwd ? "l" : "j", Math.Max(1, (int)Math.Round(secs / 10.0)), fwd ? "Перематываю вперёд." : "Перематываю назад.");
            }
            m = Regex.Match(d, @"^перемотай\s+на\s+(\d+)\s*(?:процент\w*|%)$");
            if (m.Success)
            {
                int pct = int.Parse(m.Groups[1].Value);
                return (Math.Min(9, pct / 10).ToString(), 1, $"Перематываю на {pct / 10 * 10} процентов.");
            }
            foreach (var s in SimpleKeys)
                if (Regex.IsMatch(d, s.Pat)) return (s.Combo, 1, s.Reply);
            return null;
        }

        private static readonly Regex LlmWords = new(
            @"^(?:мне\s+)?(?:эссе|сочинение|стих\w*|письмо|код|программ\w+|скрипт|истори\w+|рассказ|стать\w*|" +
            @"реферат|поздравлени\w*|отч[её]т|сообщени\w*|план|список|текст\s+(?:про|о|на тему)|песн\w*|" +
            @"сказк\w*|речь|пост|резюме|инструкци\w*|функци\w+)(?![а-я])", RegexOptions.Compiled);

        /// <summary>«напечатай привет, как дела» → вводит текст в активное окно.</summary>
        public static string? TypeReply(string orig, bool panelFocused = true)
        {
            var m = Regex.Match(orig, @"^(?:пожалуйста[, ]+)?(напиши|напечатай|набери|введи)(?:те)?(?:\s+текст)?[\s:,\-]+(.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (!m.Success) return null;
            string verb = m.Groups[1].Value.ToLower();
            string text = m.Groups[2].Value.Trim();
            // «напиши эссе про…» это просьба к нейросети, а не ввод текста
            if (verb == "напиши" && (text.Split().Length > 12 || LlmWords.IsMatch(text.ToLower())))
                return null;
            if (!IsWin) return "Ввод текста работает только в Windows, сэр.";
            if (panelFocused) { Input.Press("alt+tab"); Thread.Sleep(500); }
            Input.TypeText(text);
            return "Печатаю: " + (text.Length <= 60 ? text : text.Substring(0, 60) + "…");
        }

        private static readonly (string Pat, string Key, string Label)[] NamedKeys =
        {
            (@"энтер|enter|интер|ввод", "enter", "Enter"), (@"пробел", "space", "пробел"),
            (@"таб\b|tab|табуляци\w+", "tab", "Tab"), (@"эскейп|эскэйп|escape|esc|эск\b", "esc", "Escape"),
            (@"бэкспейс|бекспейс|backspace|стереть", "backspace", "Backspace"), (@"делит|delete|удалить", "delete", "Delete"),
            (@"(?:стрелк\w*\s+)?вверх", "up", "стрелку вверх"), (@"(?:стрелк\w*\s+)?вниз", "down", "стрелку вниз"),
            (@"(?:стрелк\w*\s+)?влево", "left", "стрелку влево"), (@"(?:стрелк\w*\s+)?вправо", "right", "стрелку вправо"),
            (@"хоум|home", "home", "Home"), (@"энд\b|end\b", "end", "End"),
            (@"пейдж\s?ап|page\s?up", "pageup", "Page Up"), (@"пейдж\s?даун|page\s?down", "pagedown", "Page Down"),
        };

        /// <summary>«нажми энтер», «нажми f5», «нажми стрелку вниз».</summary>
        public static string? PressReply(string t, bool panelFocused = true)
        {
            var m = Regex.Match(t, @"^(?:пожалуйста[, ]+)?(?:нажми|нажать|жми)\s+(?:на\s+)?(?:клавишу\s+)?(.+)$");
            if (!m.Success) return null;
            string what = m.Groups[1].Value.Trim(), combo = null, label = null;
            var fm = Regex.Match(what, @"^(?:ф|f)\s?(\d{1,2})$");
            int n;
            if (fm.Success && int.TryParse(fm.Groups[1].Value, out n) && n >= 1 && n <= 12) { combo = $"f{n}"; label = $"F{n}"; }
            else
                foreach (var k in NamedKeys)
                    if (Regex.IsMatch(what, "^" + k.Pat + "$")) { combo = k.Key; label = k.Label; break; }
            if (combo == null) return null;
            if (!IsWin) return "Нажатие клавиш работает только в Windows, сэр.";
            if (panelFocused) { Input.Press("alt+tab"); Thread.Sleep(500); }
            Input.Press(combo);
            return $"Нажал {label}.";
        }

        private static readonly Dictionary<string, string> MouseMsg = new() {
            ["left"] = "Клик.", ["right"] = "Правый клик.", ["double"] = "Двойной клик." };

        /// <summary>Клики и прокрутка там, где сейчас курсор мыши.</summary>
        public static string? MouseReply(string t)
        {
            string kind = null;
            if (Regex.IsMatch(t, @"^(?:двойной (?:клик|щелчок)|кликни дважды|дважды кликни)$")) kind = "double";
            else if (Regex.IsMatch(t, @"^(?:правый (?:клик|щелчок)|кликни правой(?: кнопкой)?|правой кнопкой(?: мыши)?)$")) kind = "right";
            else if (Regex.IsMatch(t, @"^(?:кликни|клик|щ[её]лкни|левый клик|нажми мышкой|кликни мышкой)(?:\s+(?:мышью|мышкой|здесь|тут|левой кнопкой))*$")) kind = "left";
            if (kind != null)
            {
                if (!IsWin) return "Управление мышью работает только в Windows, сэр.";
                Input.MouseClick(kind);
                return MouseMsg[kind];
            }
            var m = Regex.Match(TextNormalizer.Digits(t), @"^(?:прокрути(?:сь)?|пролистай|скролль|листай|промотай)\s+(вниз|вверх)(?:\s+(?:на\s+)?(\d+))?(?:\s+(побольше|сильнее|ещё|еще|много))?$");
            if (m.Success)
            {
                if (!IsWin) return "Управление мышью работает только в Windows, сэр.";
                int cnt = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : (m.Groups[3].Success ? 12 : 5);
                cnt = Math.Max(1, Math.Min(cnt, 50));
                Input.MouseScroll(m.Groups[1].Value == "вниз" ? -cnt : cnt);
                return "Прокручиваю " + m.Groups[1].Value + ".";
            }
            return null;
        }
    }
}
