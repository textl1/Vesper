using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using Jarvis.Core.Ai;
using Jarvis.Core.Apps;
using Jarvis.Core.Config;
using Jarvis.Core.Text;
using Jarvis.Core.Windows;

namespace Jarvis.Core.Commands
{
    /// <summary>
    /// PIN-защита опасных команд, цепочки «и/потом», обучение своим командам и их выполнение,
    /// утренняя сводка, заметки, факты-память, окна по имени, Wi-Fi/Bluetooth голосом,
    /// «что играет», анализ экрана (Vision-LLM) и «что выделено?», погода/время/дата голосом.
    /// </summary>
    public static class ExtraCommands
    {
        public static AiIntentClient? Ai;
        public static readonly CommandsStore Commands = new CommandsStore();

        private static readonly bool IsWin = Environment.OSVersion.Platform == PlatformID.Win32NT;

        private static readonly Regex GreetingRe = new(@"^(?:эй[, ]+|привет[, ]+)?веспер[,.:!]?\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Фраза без обращения «Веспер,» (оригинальный регистр).</summary>
        public static string Orig(string text) => GreetingRe.Replace((text ?? "").Trim(), "").Trim();

        public static string Low(string text) => Orig(text).ToLowerInvariant().Trim(' ', '.', '!', '?', ',');

        /// <summary>«1 процент», «2 процента», «5 процентов».</summary>
        public static string Plural(int n, string one, string few, string many)
        {
            int m10 = n % 10, m100 = n % 100;
            if (m10 == 1 && m100 != 11) return $"{n} {one}";
            if (m10 >= 2 && m10 <= 4 && (m100 < 12 || m100 > 14)) return $"{n} {few}";
            return $"{n} {many}";
        }

        private static string Cap1(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);

        private sealed class NoteItem { public string t { get; set; } = ""; public string text { get; set; } = ""; }

        private static List<NoteItem> LoadNotes(string file)
        {
            try
            {
                string p = JarvisConfig.Path(file);
                if (!File.Exists(p)) return new List<NoteItem>();
                var list = JsonSerializer.Deserialize<List<NoteItem>>(File.ReadAllText(p),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                return list?.Where(x => x != null && x.text != null).ToList() ?? new List<NoteItem>();
            }
            catch { return new List<NoteItem>(); }
        }

        private static void SaveNotes(string file, List<NoteItem> items)
        {
            try
            {
                string p = JarvisConfig.Path(file);
                string tmp = p + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = true }),
                    new UTF8Encoding(false));
                File.Copy(tmp, p, true);
                File.Delete(tmp);
            }
            catch { }
        }

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };

        private static string HttpGet(string url)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("Vesper/1.0");
            using var resp = Http.Send(req);
            resp.EnsureSuccessStatusCode();
            return resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        }

        private static string? RunExe(string file, string args, int timeoutMs = 30000)
        {
            try
            {
                Encoding enc;
                try { enc = Encoding.GetEncoding(866); } catch { enc = Encoding.UTF8; }
                var psi = new ProcessStartInfo(file, args)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    StandardOutputEncoding = enc,
                    StandardErrorEncoding = enc
                };
                using var p = Process.Start(psi);
                if (p == null) return null;
                string stdout = p.StandardOutput.ReadToEnd();
                string stderr = p.StandardError.ReadToEnd();
                if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } }
                return (stdout ?? "") + (stderr ?? "");
            }
            catch { return null; }
        }

        private static string? RunPsFile(string script, int timeoutSec, params string[] args)
        {
            string tmp = Path.Combine(Path.GetTempPath(), "jarvis_" + Guid.NewGuid().ToString("N") + ".ps1");
            try
            {
                File.WriteAllText(tmp, script, new UTF8Encoding(false));
                var psi = new ProcessStartInfo("powershell.exe")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-NoProfile");
                psi.ArgumentList.Add("-ExecutionPolicy");
                psi.ArgumentList.Add("Bypass");
                psi.ArgumentList.Add("-File");
                psi.ArgumentList.Add(tmp);
                foreach (string a in args) psi.ArgumentList.Add(a);
                using var p = Process.Start(psi);
                if (p == null) return null;
                string stdout = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(timeoutSec * 1000)) { try { p.Kill(); } catch { } }
                return stdout ?? "";
            }
            catch { return null; }
            finally { try { File.Delete(tmp); } catch { } }
        }

        private static Func<string>? _pendFn;
        private static DateTime _pendAt;

        public static string Ask(Func<string> fn, string text)
        {
            _pendFn = fn;
            _pendAt = DateTime.Now;
            return text;
        }

        /// <summary>Ответ на «да/нет» для отложенного действия; null — подтверждения не ждём.</summary>
        public static string? ConfirmReply(string text)
        {
            if (_pendFn == null) return null;
            if ((DateTime.Now - _pendAt).TotalSeconds > 30) { _pendFn = null; return null; }
            string t = Low(text);
            if (Regex.IsMatch(t, @"^(да|подтверждаю|давай|выполняй|точно|конечно)\b"))
            {
                var fn = _pendFn;
                _pendFn = null;
                return fn();
            }
            if (Regex.IsMatch(t, @"^(нет|отмена|отмени|не надо|не нужно|стоп)\b"))
            {
                _pendFn = null;
                return "Хорошо, отменил.";
            }
            return null;
        }

        private static readonly Regex DangerRe = new(
            @"выключи\w*\s+(?:компьютер|комп|пк|ноутбук|ноут|систему)|заверши\w*\s+работу|завершение работы|выключение\s+(?:компьютера|пк)|" +
            @"перезагруз\w*\s+(?:компьютер|комп|пк|систему|ноутбук)|перезагрузка\s+(?:компьютера|пк)|перезапусти\s+(?:компьютер|комп|пк)|" +
            @"спящий режим|режим сна|гибернац\w+|усыпи\s+(?:компьютер|комп|пк)|выйди из (?:системы|аккаунта|учётной записи)|" +
            @"удал\w+\s+(?:\S+\s+){0,3}?(?:файл\w*|папк\w*|загрузк\w*|корзин\w*)|очисти\s+(?:корзину|загрузки|папку)|отформатируй|снеси\s+(?:файл|папк)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static string? _pinText;
        private static DateTime _pinAt;
        private static int _pinTries;

        private static string NormPin(string? x)
        {
            if (x == null) return "";
            string d;
            try { d = TextNormalizer.Digits(x.ToLowerInvariant().Replace('ё', 'е')); }
            catch { d = x.ToLowerInvariant().Replace('ё', 'е'); }
            return Regex.Replace(d, @"[^a-zа-я0-9]", "");
        }

        private static bool IsDanger(string lowered)
        {
            if (DangerRe.IsMatch(lowered)) return true;
            try
            {
                foreach (var c in MatchCandidates(lowered))
                    if (c.Steps != null)
                        foreach (var st in c.Steps)
                        {
                            if ((StepStr(st, "system") ?? "") == "sleep") return true;
                            string run = StepStr(st, "run") ?? "";
                            if (run.Length > 0 && Regex.IsMatch(run, @"shutdown|rmdir|\bdel\b|format", RegexOptions.IgnoreCase)) return true;
                        }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Проверка кодового слова (VESPER_PIN) перед опасной командой. Возвращает ответ пользователю
        /// или null, если команду можно выполнять. rerun — повторный запуск сохранённой команды в обход защиты.
        /// </summary>
        public static string? GuardReply(string text, Func<string, string?> rerun)
        {
            string pin = (Environment.GetEnvironmentVariable("VESPER_PIN") ?? "").Trim();
            string t = Low(text);
            if (pin.Length == 0) { _pinText = null; return null; }

            if (_pinText != null && (DateTime.Now - _pinAt).TotalSeconds <= 60)
            {
                if (Regex.IsMatch(t, @"^(?:отмена|отмени|не надо|не нужно|стоп)$"))
                {
                    _pinText = null;
                    return "Хорошо, отменил.";
                }
                string np = NormPin(t);
                if (np.Length > 0 && np == NormPin(pin))
                {
                    string saved = _pinText;
                    _pinText = null;
                    return rerun(saved) ?? "Готово.";
                }
                _pinTries++;
                if (_pinTries >= 3)
                {
                    _pinText = null;
                    return "Кодовое слово неверное три раза. Команда отменена.";
                }
                return "Неверно. Скажите кодовое слово ещё раз или «отмена».";
            }
            _pinText = null;

            if (IsDanger(t))
            {
                _pinText = text;
                _pinAt = DateTime.Now;
                _pinTries = 0;
                return "Для этой команды нужно кодовое слово. Назовите его.";
            }
            return null;
        }

        private static readonly Regex SepStrong = new(@"\s*,?\s*(?:а\s+)?(?:потом|затем|после этого|следом|а затем)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex SepAnd = new(@"\s*,\s*|\s+и\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex VerbRe = new(
            @"^(?:пожалуйста\s+)?(?:открой\w*|запусти\w*|включи\w*|выключи\w*|закрой\w*|поставь\w*|установи\w*|сделай\w*|" +
            @"найди|поищи|покажи|убавь|прибавь|добавь|убери|переключи\w*|сверни\w*|разверни\w*|напомни\w*|пауза|продолжи\w*|" +
            @"следующ\w+|предыдущ\w+|громче|тише|скриншот|заблокируй|скажи|разложи|отмени|прочитай|переведи|перескажи|" +
            @"исправь|верни|нажми|прокрути|отправь|пришли|скинь|включ\w+|останови\w*|подними|опусти|свернуть|запиши|" +
            @"таймер|будильник|без звука|полный экран|назад|вперед|вперёд|обнови\w*)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex NoChainRe = new(
            @"^(?:пожалуйста\s+)?(?:напечатай|набери|введи|запиши|запомни|заметка|заметку|сделай заметку|напомни\w*|" +
            @"напоминай|что|как|почему|зачем|кто|расскажи|объясни|переведи|придумай)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Режет фразу на части по «потом/затем» или по «и»/запятой, если каждая часть начинается с глагола.</summary>
        public static List<string>? SplitChain(string text)
        {
            string t0 = Low(text);
            if (NoChainRe.IsMatch(t0)) return null;
            var parts = SepStrong.Split(t0).ToList();
            if (parts.Count == 1)
            {
                var ps = SepAnd.Split(t0).ToList();
                if (ps.Count > 1 && ps.Where(p => p.Trim().Length > 0).All(p => VerbRe.IsMatch(p.Trim())))
                    parts = ps;
            }
            parts = parts.Select(p => p.Trim(' ', ',')).Where(p => p.Trim(' ', ',').Length > 0).ToList();
            return parts.Count > 1 ? parts : null;
        }

        public static string? ChainReply(string text, bool panelFocused, Func<string, bool, string?> runChained)
        {
            var parts = SplitChain(text);
            if (parts == null) return null;
            try
            {
                string whole = TextNormalizer.StripFill(TextNormalizer.Norm(Orig(text)));
                if (MatchCandidates(whole).Count > 0) return null;   // вся фраза — одна своя команда
            }
            catch { }
            string low = Low(text);
            if (Regex.IsMatch(low, @"найд|загугл") && Regex.IsMatch(low, @"открой первый результат")) return null; // «найди … и открой первый» — целиком
            var replies = new List<string>();
            bool panel = panelFocused;
            for (int i = 0; i < parts.Count; i++)
            {
                string? r = runChained(parts[i], panel);
                replies.Add((r ?? $"«{parts[i]}» — не понял.").Trim());
                if (i == 0) panel = false;   // после первого шага фокус уже не на панели
                if (i < parts.Count - 1)
                    Thread.Sleep(Regex.IsMatch(parts[i], @"^(?:пожалуйста\s+)?(?:открой|запусти|включи)") ? 3000 : 1200);
            }
            return string.Join(" ", replies);
        }

        private static int Levenshtein(string a, string b)
        {
            if (a == b) return 0;
            var prev = new int[b.Length + 1];
            var curr = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) prev[j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                curr[0] = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    curr[j] = Math.Min(Math.Min(prev[j] + 1, curr[j - 1] + 1), prev[j - 1] + cost);
                }
                var tmp = prev; prev = curr; curr = tmp;
            }
            return prev[b.Length];
        }

        private static double Similarity(string a, string b)
        {
            int max = Math.Max(a.Length, b.Length);
            if (max == 0) return 1.0;
            return 1.0 - (double)Levenshtein(a, b) / max;
        }

        /// <summary>Все свои команды, чья фраза подошла (точное совпадение или ≥0.88 для длинных фраз).</summary>
        public static List<CommandDefinition> MatchCandidates(string text)
        {
            string tn = TextNormalizer.StripFill(TextNormalizer.Norm(text ?? ""));
            if (tn.Length == 0) return new List<CommandDefinition>();
            var outList = new List<CommandDefinition>();
            foreach (var cmd in Commands.GetCommands())
            {
                if (!cmd.Enabled) continue;
                var phrases = cmd.Phrases != null && cmd.Phrases.Count > 0 ? cmd.Phrases
                    : (!string.IsNullOrEmpty(cmd.Phrase) ? new List<string> { cmd.Phrase } : new List<string>());
                foreach (string p in phrases)
                {
                    string pn = TextNormalizer.StripFill(TextNormalizer.Norm(p ?? ""));
                    if (pn.Length > 0 && (tn == pn || (pn.Length >= 7 && Similarity(tn, pn) >= 0.88)))
                    {
                        outList.Add(cmd);
                        break;
                    }
                }
            }
            return outList;
        }

        private static object? StepVal(Dictionary<string, object> st, string key) =>
            st != null && st.TryGetValue(key, out var v) ? v : null;

        private static string? StepStr(Dictionary<string, object> st, string key)
        {
            var v = StepVal(st, key);
            if (v == null) return null;
            if (v is JsonElement je) return je.ValueKind == JsonValueKind.String ? je.GetString() : je.ToString();
            return v.ToString();
        }

        private static int StepInt(Dictionary<string, object> st, string key, int def)
        {
            var v = StepVal(st, key);
            if (v == null) return def;
            try
            {
                if (v is JsonElement je)
                {
                    if (je.ValueKind == JsonValueKind.Number && je.TryGetInt32(out int n)) return n;
                    if (je.ValueKind == JsonValueKind.String && int.TryParse(je.GetString(), out int m)) return m;
                    return def;
                }
                return Convert.ToInt32(v);
            }
            catch { return def; }
        }

        private static bool StepHas(Dictionary<string, object> st, string key) => StepVal(st, key) != null;

        private sealed class RunCtx { public bool Opened; public bool Switched; public bool Panel; }

        private static void NeedPrev(RunCtx ctx)
        {
            if (ctx.Panel && !ctx.Opened && !ctx.Switched)
            {
                Input.Press("alt+tab");
                Thread.Sleep(500);
                ctx.Switched = true;
            }
        }

        private static string? RunStep(Dictionary<string, object> st, RunCtx ctx)
        {
            if (StepHas(st, "open"))
            {
                string r = AppLauncher.OpenApp(StepStr(st, "open") ?? "");
                ctx.Opened = true;
                return r.StartsWith("Открываю") ? null : r;
            }
            if (StepHas(st, "close"))
            {
                string what = StepStr(st, "close") ?? "";
                string r = AppCommands.CloseByName(what);
                if (r.StartsWith("Закрываю") || r.Contains("сейчас не запущен")) return null;
                if (r.StartsWith("Не знаю")) return $"Не знаю, как закрыть «{what}».";
                return r;
            }
            if (StepHas(st, "url"))
            {
                AppLauncher.Launch(StepStr(st, "url") ?? "");
                ctx.Opened = true;
                return null;
            }
            if (StepHas(st, "wait"))
            {
                double sec = 0;
                try
                {
                    var v = StepVal(st, "wait");
                    sec = v is JsonElement je && je.ValueKind == JsonValueKind.Number ? je.GetDouble() : Convert.ToDouble(v);
                }
                catch { }
                Thread.Sleep((int)(Math.Min(Math.Max(sec, 0), 15) * 1000));
                return null;
            }
            if (StepHas(st, "say")) return StepStr(st, "say");
            if (StepHas(st, "time")) return TimeReply();
            if (StepHas(st, "date")) return DateReply();
            if (StepHas(st, "weather"))
            {
                var v = StepVal(st, "weather");
                string? city = v is JsonElement || v is string ? StepStr(st, "weather") : null;
                if (city != null && (city == "True" || city == "true")) city = null;
                return WeatherText(city, 0);
            }
            if (StepHas(st, "timer")) return StartTimerStep(StepStr(st, "timer") ?? "");
            if (!IsWin) return $"Шаг «{st.Keys.FirstOrDefault()}» работает только в Windows.";
            if (StepHas(st, "volume")) { SystemControl.SetVolume(StepInt(st, "volume", 50)); return null; }
            if (StepHas(st, "brightness")) { SystemControl.SetBrightness(StepInt(st, "brightness", 50)); return null; }
            if (StepHas(st, "keys"))
            {
                NeedPrev(ctx);
                Input.Press(StepStr(st, "keys") ?? "", Math.Max(1, StepInt(st, "times", 1)));
                return null;
            }
            if (StepHas(st, "type"))
            {
                NeedPrev(ctx);
                Input.TypeText(StepStr(st, "type") ?? "");
                return null;
            }
            if (StepHas(st, "click")) { Input.MouseClick(StepStr(st, "click") ?? "left"); return null; }
            if (StepHas(st, "scroll"))
            {
                int n = Math.Max(1, Math.Min(StepInt(st, "amount", 5), 50));
                Input.MouseScroll((StepStr(st, "scroll") ?? "") == "down" ? -n : n);
                return null;
            }
            if (StepHas(st, "run"))
            {
                try
                {
                    Process.Start(new ProcessStartInfo("cmd.exe", "/c " + StepStr(st, "run"))
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    });
                }
                catch { }
                return null;
            }
            if (StepHas(st, "system")) { WindowsApi.SystemAction(StepStr(st, "system") ?? "lock"); return null; }
            return $"Не знаю шаг «{st.Keys.FirstOrDefault()}».";
        }

        private static string StartTimerStep(string what)
        {
            string d = TextNormalizer.Digits(what.ToLowerInvariant());
            var m = Regex.Match(d, @"(\d+)\s*(сек\w*|минут\w*|час\w*)");
            if (!m.Success) return "Не понял длительность таймера.";
            int n = int.Parse(m.Groups[1].Value);
            int sec = m.Groups[2].Value.StartsWith("сек") ? n : m.Groups[2].Value.StartsWith("час") ? n * 3600 : n * 60;
            if (sec <= 0) return "Не понял длительность таймера.";
            var th = new Thread(() =>
            {
                Thread.Sleep(sec * 1000);
                SystemControl.BeepAsync();
            }) { IsBackground = true };
            th.Start();
            return $"Таймер на {what} запущен.";
        }

        private static string RunCommand(CommandDefinition cmd, bool switched, bool panel)
        {
            var outList = new List<string>();
            if (!string.IsNullOrEmpty(cmd.Reply)) outList.Add(cmd.Reply);
            var ctx = new RunCtx { Switched = switched, Panel = panel };
            if (cmd.Steps != null)
                foreach (var st in cmd.Steps)
                {
                    if (st == null) continue;
                    string? r;
                    try { r = RunStep(st, ctx); }
                    catch (Exception e) { r = $"Шаг не выполнен: {e.Message}"; }
                    if (!string.IsNullOrEmpty(r)) outList.Add(r);
                }
            return outList.Count > 0 ? string.Join(" ", outList) : "Готово.";
        }

        private static CommandDefinition? _pendCmd;
        private static DateTime _pendCmdAt;

        public static string? CustomReply(string text, bool panelFocused)
        {
            string t = Low(text);
            if (_pendCmd != null && (DateTime.Now - _pendCmdAt).TotalSeconds < 30)
            {
                if (Regex.IsMatch(t, @"^(да|подтверждаю|давай|выполняй|точно)(?![а-яё])"))
                {
                    var pc = _pendCmd;
                    _pendCmd = null;
                    return RunCommand(pc, false, panelFocused);
                }
                if (Regex.IsMatch(t, @"^(нет|отмена|не надо|отмени)(?![а-яё])"))
                {
                    _pendCmd = null;
                    return "Отменил.";
                }
            }

            var cands = MatchCandidates(text);
            if (cands.Count == 0) return null;

            bool switched = false;
            CommandDefinition? cmd;
            if (cands.Any(c => !string.IsNullOrEmpty(c.App)))
            {
                if (panelFocused) { Input.Press("alt+tab"); Thread.Sleep(500); switched = true; }
                string title = WindowsApi.ActiveTitle();
                cmd = cands.FirstOrDefault(c => string.IsNullOrEmpty(c.App) || Regex.IsMatch(title, c.App, RegexOptions.IgnoreCase));
                if (cmd == null)
                {
                    if (switched) Input.Press("alt+tab");
                    return null;
                }
            }
            else
            {
                cmd = cands.FirstOrDefault(c => string.IsNullOrEmpty(c.App)) ?? cands[0];
            }

            if (cmd.Confirm)
            {
                _pendCmd = cmd;
                _pendCmdAt = DateTime.Now;
                if (switched) Input.Press("alt+tab");
                return $"Выполнить «{(string.IsNullOrEmpty(cmd.Name) ? "команду" : cmd.Name)}»? Скажите «да» в ближайшие тридцать секунд.";
            }
            return RunCommand(cmd, switched, panelFocused);
        }

        private static readonly Regex LearnRe = new(
            @"^(?:пожалуйста[, ]+)?(?:запомни|научись|добавь команду|создай команду|новая команда)[,:\s]+(?:что\s+)?" +
            @"(?:когда|если|как только|на фразу)\s+я\s+(?:скажу|говорю|произнесу|назову)[:\s]+(.+)$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex LearnRe2 = new(
            @"^(?:пожалуйста[, ]+)?(?:запомни|научись|добавь команду|создай команду|новая команда)[,:\s]+(?:что\s+)?" +
            @"(?:фраз\w+|команд\w+)\s+(.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        private const string LearnSystem =
            "Ты превращаешь просьбу пользователя в шаги голосовой команды для Веспера (Windows). " +
            "Верни ТОЛЬКО JSON: {\"steps\": [...], \"reply\": \"короткий ответ пользователю по-русски\"}. " +
            "Допустимые шаги: {\"open\": \"программа или сайт, как говорит человек\"}, {\"close\": \"программа\"}, {\"url\": \"https://…\"}, " +
            "{\"keys\": \"ctrl+shift+t\", \"times\": 1}, {\"type\": \"текст\"}, {\"wait\": 2}, {\"say\": \"фраза\"}, {\"time\": true}, {\"date\": true}, " +
            "{\"weather\": true}, {\"volume\": 0-100}, {\"brightness\": 0-100}, {\"timer\": \"10 минут\"}, {\"run\": \"notepad.exe\"}, " +
            "{\"system\": \"lock|sleep|monitor_off\"}. " +
            "Подсказки: «выключи звук» = {\"volume\": 0}; «сверни всё» / «покажи рабочий стол» = {\"keys\": \"win+d\"}; " +
            "«сверни окно» = {\"keys\": \"win+down\"}; «закрой окно» = {\"keys\": \"alt+f4\"}; " +
            "Шаги идут по порядку, не больше 8. Если просьбу нельзя выразить этими шагами, верни {\"steps\": [], \"reply\": \"почему не получилось\"}.";

        private static readonly HashSet<string> StepKeys = new()
            { "open", "close", "url", "keys", "times", "type", "wait", "say", "time", "date", "weather", "volume", "brightness", "click", "scroll", "amount", "timer", "run", "system" };

        public static string LearnHelp() =>
            "Скажите так: «Веспер, запомни: когда я скажу " +
            "«ночь», выключи звук и сверни всё». Список своих команд: «мои команды», удалить: «забудь команду ночь».";

        private static (string? phrase, string? action) SplitPhraseAction(string rest)
        {
            rest = rest.Trim();
            var mq = Regex.Match(rest, "^[«\"“„'‘]([^»\"”“'’]{1,60})[»\"”“'’]\\s*[:,;–—-]*\\s*(?:то\\s+)?(.*)$", RegexOptions.Singleline);
            if (mq.Success) return (mq.Groups[1].Value.Trim(), mq.Groups[2].Value.Trim());
            var mm = Regex.Match(rest, @"^([^,:;]{1,60}?)\s*[:,;–—]\s*(?:то\s+)?(.+)$", RegexOptions.Singleline);
            if (mm.Success) return (mm.Groups[1].Value.Trim(), mm.Groups[2].Value.Trim());
            mm = Regex.Match(rest, @"^(\S+(?:\s\S+)?)\s+(?:то\s+)?((?:сделай|выполни|открой|закрой|включи|выключи|убавь|прибавь|сверни|запусти).+)$", RegexOptions.Singleline);
            if (mm.Success) return (mm.Groups[1].Value.Trim(), mm.Groups[2].Value.Trim());
            return (null, null);
        }

        private static object? JsonToObj(JsonElement v)
        {
            if (v.ValueKind == JsonValueKind.String) return v.GetString();
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            if (v.ValueKind == JsonValueKind.Number)
            {
                if (v.TryGetInt64(out long n) && n >= int.MinValue && n <= int.MaxValue) return (int)n;
                return v.GetDouble();
            }
            return v.ToString();
        }

        /// <summary>«запомни: когда я скажу „ночь“, выключи звук» → шаги через LLM, сохранение в jarvis_commands.json.</summary>
        public static string? LearnReply(string text)
        {
            string src = Orig(text);
            var m = LearnRe.Match(src);
            if (!m.Success) m = LearnRe2.Match(src);
            if (!m.Success)
            {
                if (Regex.IsMatch(Low(text), @"^(?:пожалуйста[, ]+)?(?:запомни|научись)\b[,:\s]+(?:когда|если)\s+я\s+(?:скажу|говорю)\s*$"))
                    return LearnHelp();
                return null;
            }
            var (phrase, action) = SplitPhraseAction(m.Groups[1].Value);
            if (string.IsNullOrEmpty(phrase) || string.IsNullOrEmpty(action)) return LearnHelp();

            string pn = TextNormalizer.Norm(phrase);
            if (pn.Length < 2 || pn.Split(' ').Length > 6)
                return "Фраза должна быть короткой: от одного до шести слов.";

            var all = Commands.GetCommands().ToList();
            var mine = all.FirstOrDefault(c => c.User && (c.Phrases ?? new List<string>()).Any(p => TextNormalizer.Norm(p) == pn));
            if (mine == null)
            {
                var exist = MatchCandidates(phrase);
                if (exist.Count > 0)
                    return $"Фраза «{phrase}» уже занята командой «{exist[0].Name}». Выберите другую.";
            }

            JsonElement j;
            try
            {
                if (Ai == null || !Ai.IsConfigured)
                    return "Не смог разобрать, что делать: нужна нейросеть (ключ в настройках).";
                string ans = Ai.AskText(LearnSystem, action);
                int a = ans.IndexOf('{'), b = ans.LastIndexOf('}');
                if (a < 0 || b <= a) return "Не смог разобрать, что делать. Скажите проще, например: «выключи звук и сверни всё».";
                using var doc = JsonDocument.Parse(ans.Substring(a, b - a + 1));
                j = doc.RootElement.Clone();
            }
            catch (Exception e)
            {
                return $"Не смог разобрать, что делать: {e.Message.Substring(0, Math.Min(120, e.Message.Length))}. Нужна нейросеть (ключ в настройках).";
            }

            var steps = new List<Dictionary<string, object>>();
            if (j.ValueKind == JsonValueKind.Object && j.TryGetProperty("steps", out var stepsEl) && stepsEl.ValueKind == JsonValueKind.Array)
                foreach (var st in stepsEl.EnumerateArray())
                {
                    if (st.ValueKind != JsonValueKind.Object) continue;
                    var d = new Dictionary<string, object>();
                    foreach (var prop in st.EnumerateObject())
                        if (StepKeys.Contains(prop.Name)) d[prop.Name] = JsonToObj(prop.Value) ?? "";
                    if (d.Count > 0) steps.Add(d);
                    if (steps.Count >= 12) break;
                }
            if (steps.Count == 0)
            {
                string reply = j.ValueKind == JsonValueKind.Object && j.TryGetProperty("reply", out var r0) ? r0.GetString() ?? "" : "";
                return "Не понял, как это сделать шагами. " + (reply.Length > 0 ? reply : "Скажите проще, например: «выключи звук и сверни всё».");
            }
            string reply2 = j.ValueKind == JsonValueKind.Object && j.TryGetProperty("reply", out var r1) ? (r1.GetString() ?? "").Trim() : "";
            if (reply2.Length > 160) reply2 = reply2.Substring(0, 160);
            steps.Add(new Dictionary<string, object> { ["say"] = reply2.Length > 0 ? reply2 : $"Выполнено: {phrase}." });

            var cmd = new CommandDefinition
            {
                Name = Cap1(phrase.Trim()),
                Pack = "Мои голосовые",
                User = true,
                Phrases = new List<string> { phrase.Trim() },
                Steps = steps
            };
            int idx = mine != null ? all.IndexOf(mine) : -1;
            if (idx >= 0) all[idx] = cmd; else all.Add(cmd);
            Commands.SaveAll(all);
            return $"Запомнил. Когда вы скажете «{phrase}», я сделаю: {action}.";
        }

        /// <summary>«мои команды» / «забудь команду X» (забываются только свои, добавленные голосом).</summary>
        public static string? MyCmdsReply(string text)
        {
            string t = Low(text);
            if (Regex.IsMatch(t, @"^(?:покажи |скажи |назови |прочитай )?(?:мои|мои голосовые|выученные) команды$|какие команды я (?:тебя |тебе )?(?:учил|добавил)"))
            {
                var mine = UserCommandsList();
                if (mine.Count == 0) return "Своих голосовых команд пока нет. " + LearnHelp();
                return "Ваши команды: " + string.Join("; ", mine.Select(c => "«" + FirstPhrase(c) + "»")) + ".";
            }
            var m = Regex.Match(Orig(text), @"^(?:пожалуйста[, ]+)?(?:забудь|удали|сотри)\s+команду\s+[«""]?(.+?)[»""]?$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                string phrase = m.Groups[1].Value.Trim();
                return DeleteUserCommand(phrase)
                    ? $"Забыл команду «{phrase}»."
                    : $"Среди ваших голосовых команд нет «{phrase}». Удалять можно только те, что вы добавили голосом.";
            }
            return null;
        }

        private static string FirstPhrase(CommandDefinition c)
        {
            if (c.Phrases != null && c.Phrases.Count > 0 && !string.IsNullOrEmpty(c.Phrases[0])) return c.Phrases[0];
            return string.IsNullOrEmpty(c.Phrase) ? "?" : c.Phrase;
        }

        /// <summary>Свои (user:true) команды — для /api/mycmds.</summary>
        public static List<CommandDefinition> UserCommandsList() =>
            Commands.GetCommands().Where(c => c.User).ToList();

        /// <summary>Удаляет свои команды с такой фразой. true — что-то удалили.</summary>
        public static bool DeleteUserCommand(string phrase)
        {
            string pn = TextNormalizer.Norm(phrase ?? "");
            var all = Commands.GetCommands().ToList();
            int before = all.Count;
            all = all.Where(c => !(c.User && (c.Phrases ?? new List<string>()).Any(p => TextNormalizer.Norm(p) == pn))).ToList();
            if (all.Count == before) return false;
            Commands.SaveAll(all);
            return true;
        }

        private const string MemFile = "jarvis_memory.json";
        private static readonly object MemLock = new();
        private static readonly Regex RemRe = new(
            @"^(?:пожалуйста[, ]+)?(?:запомни|помни|учти|имей в виду|запиши в память)[,:\s]+(?:что\s+)?(.+)$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex KvMemoryRe = new(@"^запомни\s+[^,]{1,60}\s+как\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static List<string> FactWords(string s)
        {
            var stop = new HashSet<string> { "что", "про", "это", "мне", "его", "моя", "мой" };
            var outList = new List<string>();
            foreach (Match mm in Regex.Matches(s.ToLowerInvariant().Replace('ё', 'е'), @"[a-zа-яё0-9]{3,}"))
            {
                string w = mm.Value;
                if (stop.Contains(w)) continue;
                outList.Add(w.Length <= 5 ? w.Substring(0, 3) : w.Substring(0, 5));
            }
            return outList;
        }

        public static string? FactsReply(string text)
        {
            string t = Low(text);
            string orig = Orig(text);
            if (Regex.IsMatch(t, @"^(?:что|чего) ты (?:помнишь|знаешь)(?: обо мне| про меня| о моих делах)?$|^(?:покажи |прочитай |скажи )?(?:свою )?память$|что (?:у тебя )?в (?:твоей )?памяти"))
            {
                var f = LoadNotes(MemFile);
                if (f.Count == 0) return "В памяти пока пусто. Скажите, например: «запомни, что у Димы день рождения 5 мая».";
                var last = f.Skip(Math.Max(0, f.Count - 15)).ToList();
                return "Я помню: " + string.Join(" ", last.Select((x, i) => $"{i + 1}) {x.text}.")).Replace("..", ".");
            }
            if (Regex.IsMatch(t, @"^(?:пожалуйста[, ]+)?(?:забудь|удали из памяти|сотри из памяти)\s+(?:всё|все)(?:\s+что (?:ты )?помнишь)?$") ||
                Regex.IsMatch(t, @"^(?:очисти|сотри) (?:свою )?память$"))
                return Ask(() => { lock (MemLock) SaveNotes(MemFile, new List<NoteItem>()); return "Память очищена."; },
                    "Забыть все факты, которые я помню? Скажите «да».");

            var mForget = Regex.Match(orig, @"^(?:пожалуйста[, ]+)?(?:забудь|удали из памяти|сотри из памяти)\s+(?:что\s+|про\s+|о\s+|об\s+)?(.+)$", RegexOptions.IgnoreCase);
            if (mForget.Success && !t.StartsWith("забудь команду") && !t.StartsWith("забудь заметк"))
            {
                var ws = FactWords(mForget.Groups[1].Value);
                if (ws.Count == 0) return null;
                int n;
                lock (MemLock)
                {
                    var f = LoadNotes(MemFile);
                    var keep = f.Where(x => !ws.All(w => FactWords(x.text).Any(v => v.Contains(w) || w.Contains(v)))).ToList();
                    n = f.Count - keep.Count;
                    if (n > 0) SaveNotes(MemFile, keep);
                }
                return n > 0 ? $"Забыл ({n})." : "Такого факта в памяти не нашёл.";
            }

            var m = RemRe.Match(orig);
            if (m.Success)
            {
                // «запомни X как Y» — это ключ-значение из MemoryReply в CommandHandler, не факт
                if (KvMemoryRe.IsMatch(t) && !t.StartsWith("запомни, что") && !t.StartsWith("запомни что")) return null;
                string fact = m.Groups[1].Value.Trim().TrimEnd('.', '!');
                if (Regex.IsMatch(fact.ToLowerInvariant(), @"^(видео|экран)\b") || fact.Length < 4) return null;
                if (fact.Length > 300) fact = fact.Substring(0, 300);
                fact = Cap1(fact);
                lock (MemLock)
                {
                    var f = LoadNotes(MemFile);
                    if (f.Any(x => string.Equals(x.text, fact, StringComparison.OrdinalIgnoreCase)))
                        return "Это я уже помню.";
                    f.Add(new NoteItem { t = DateTime.Now.ToString("dd.MM.yyyy"), text = fact });
                    SaveNotes(MemFile, f.Skip(Math.Max(0, f.Count - 100)).ToList());
                }
                return $"Запомнил: {fact}. Теперь буду учитывать это в ответах.";
            }
            return null;
        }

        private static readonly string[] MonthsGen = { "января", "февраля", "марта", "апреля", "мая", "июня", "июля", "августа", "сентября", "октября", "ноября", "декабря" };
        private static readonly string[] WeekDays = { "понедельник", "вторник", "среда", "четверг", "пятница", "суббота", "воскресенье" };

        public static string TimeReply()
        {
            var n = DateTime.Now;
            return $"Сейчас {Plural(n.Hour, "час", "часа", "часов")} {Plural(n.Minute, "минута", "минуты", "минут")}.";
        }

        public static string DateReply()
        {
            var n = DateTime.Now;
            return $"Сегодня {WeekDays[(int)n.DayOfWeek == 0 ? 6 : (int)n.DayOfWeek - 1]}, {n.Day} {MonthsGen[n.Month - 1]} {n.Year} года.";
        }

        private static readonly Dictionary<int, string> Wmo = new()
        {
            [0] = "ясно", [1] = "преимущественно ясно", [2] = "переменная облачность", [3] = "пасмурно",
            [45] = "туман", [48] = "туман с изморозью", [51] = "лёгкая морось", [53] = "морось", [55] = "сильная морось",
            [56] = "ледяная морось", [57] = "ледяная морось", [61] = "небольшой дождь", [63] = "дождь", [65] = "сильный дождь",
            [66] = "ледяной дождь", [67] = "ледяной дождь", [71] = "небольшой снег", [73] = "снег", [75] = "сильный снегопад",
            [77] = "снежная крупа", [80] = "небольшие ливни", [81] = "ливни", [82] = "сильные ливни",
            [85] = "снежные заряды", [86] = "сильные снежные заряды", [95] = "гроза", [96] = "гроза с градом", [99] = "сильная гроза с градом"
        };
        private static readonly HashSet<int> WetCodes = new() { 51, 53, 55, 56, 57, 61, 63, 65, 66, 67, 71, 73, 75, 77, 80, 81, 82, 85, 86, 95, 96, 99 };

        private static List<string> NameForms(string w)
        {
            var outList = new List<string>();
            void Add(string s) { if (!outList.Contains(s)) outList.Add(s); }
            if (w.EndsWith("нем")) Add(w.Substring(0, w.Length - 3) + "ний");
            if (w.EndsWith("ом")) { Add(w.Substring(0, w.Length - 2) + "ий"); Add(w.Substring(0, w.Length - 2) + "ый"); }
            if (w.EndsWith("е")) { Add(w.Substring(0, w.Length - 1) + "а"); Add(w.Substring(0, w.Length - 1)); Add(w.Substring(0, w.Length - 1) + "я"); Add(w); }
            else if (w.EndsWith("и")) { Add(w); Add(w.Substring(0, w.Length - 1) + "ь"); Add(w.Substring(0, w.Length - 1) + "я"); Add(w.Substring(0, w.Length - 1) + "а"); }
            else if (w.EndsWith("у")) { Add(w.Substring(0, w.Length - 1) + "а"); Add(w); }
            else Add(w);
            Add(w);
            return outList;
        }

        private static (double lat, double lon, string name)? Geocode(string name)
        {
            var parts = Regex.Split(name.Trim().ToLowerInvariant(), @"(?<=[а-яa-z])\s+")
                             .Where(p => p.Length > 0).Take(3).ToList();
            if (parts.Count == 0) return null;
            var combos = new List<string> { "" };
            foreach (string part in parts)
            {
                var next = new List<string>();
                foreach (string prefix in combos)
                    foreach (string form in NameForms(part))
                        next.Add(prefix.Length == 0 ? form : prefix + " " + form);
                combos = next;
            }
            int tried = 0;
            foreach (string q in combos)
            {
                if (++tried > 8) break;
                try
                {
                    string url = "https://geocoding-api.open-meteo.com/v1/search?name=" + Uri.EscapeDataString(q) + "&count=1&language=ru&format=json";
                    using var doc = JsonDocument.Parse(HttpGet(url));
                    var root = doc.RootElement;
                    if (root.TryGetProperty("results", out var res) && res.ValueKind == JsonValueKind.Array && res.GetArrayLength() > 0)
                    {
                        var r = res[0];
                        string nm = r.TryGetProperty("name", out var nv) ? nv.GetString() ?? q : q;
                        return (r.GetProperty("latitude").GetDouble(), r.GetProperty("longitude").GetDouble(), nm);
                    }
                }
                catch { }
            }
            return null;
        }

        private static (double lat, double lon, string name)? _homeCache;

        private static (double lat, double lon, string name)? HomePlace()
        {
            if (_homeCache.HasValue) return _homeCache;
            string city = (Environment.GetEnvironmentVariable("VESPER_CITY") ?? "").Trim();
            var place = city.Length > 0 ? Geocode(city) : null;
            if (place == null)
            {
                try
                {
                    using var doc = JsonDocument.Parse(HttpGet("http://ip-api.com/json/?lang=ru&fields=status,city,lat,lon"));
                    var root = doc.RootElement;
                    if (root.TryGetProperty("status", out var st) && st.GetString() == "success")
                        place = (root.GetProperty("lat").GetDouble(), root.GetProperty("lon").GetDouble(),
                                 root.TryGetProperty("city", out var cv) ? cv.GetString() ?? "ваш город" : "ваш город");
                }
                catch { }
            }
            if (place.HasValue) _homeCache = place;
            return place;
        }

        private static string TempStr(double v) => $"{Math.Round(v):0} градуса".Replace("-", "минус ");

        public static string WeatherText(string? city, int day)
        {
            var place = !string.IsNullOrEmpty(city) ? Geocode(city) : HomePlace();
            if (place == null)
                return !string.IsNullOrEmpty(city)
                    ? $"Не нашёл город «{city}», сэр."
                    : "Не могу определить, где вы находитесь. Скажите город или задайте переменную VESPER_CITY.";
            var (lat, lon, name) = place.Value;
            try
            {
                string url = "https://api.open-meteo.com/v1/forecast?latitude=" + lat.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                             "&longitude=" + lon.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                             "&timezone=auto&forecast_days=3&wind_speed_unit=ms" +
                             "&current=temperature_2m,apparent_temperature,weather_code,wind_speed_10m" +
                             "&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_probability_max";
                using var doc = JsonDocument.Parse(HttpGet(url));
                var root = doc.RootElement;
                var cur = root.GetProperty("current");
                var dl = root.GetProperty("daily");
                int code = dl.GetProperty("weather_code")[day].GetInt32();
                double lo = dl.GetProperty("temperature_2m_min")[day].GetDouble();
                double hi = dl.GetProperty("temperature_2m_max")[day].GetDouble();
                double rain = dl.TryGetProperty("precipitation_probability_max", out var rp) && rp[day].ValueKind == JsonValueKind.Number ? rp[day].GetDouble() : 0;
                string s;
                if (day == 0)
                {
                    int wind = (int)Math.Round(cur.GetProperty("wind_speed_10m").GetDouble());
                    s = $"{name}: сейчас {TempStr(cur.GetProperty("temperature_2m").GetDouble())}, {(Wmo.TryGetValue(cur.GetProperty("weather_code").GetInt32(), out var w0) ? w0 : "без подробностей")}. " +
                        $"Ощущается как {TempStr(cur.GetProperty("apparent_temperature").GetDouble())}, ветер {Plural(wind, "метр", "метра", "метров")} в секунду. " +
                        $"Сегодня от {TempStr(lo)} до {TempStr(hi)}";
                }
                else
                {
                    s = $"{name}: {(day == 2 ? "послезавтра" : "завтра")} от {TempStr(lo)} до {TempStr(hi)}, {(Wmo.TryGetValue(code, out var w1) ? w1 : "без подробностей")}";
                }
                if (rain >= 30) s += $", вероятность осадков {Plural((int)Math.Round(rain), "процент", "процента", "процентов")}";
                s += ".";
                return s;
            }
            catch (Exception e)
            {
                return $"Не получилось узнать погоду: нет связи с сервисом прогноза ({e.GetType().Name}).";
            }
        }

        /// <summary>«погода в Москве», «который час», «какое сегодня число» голосом.</summary>
        public static string? TimeDateWeatherReply(string text)
        {
            string t = Low(text);
            if (Regex.IsMatch(t, @"^погод|что на улице|какая температура|тепло ли|холодно ли|погода"))
            {
                int day = t.Contains("послезавтра") ? 2 : t.Contains("завтра") ? 1 : 0;
                string? city = null;
                var mc = Regex.Match(t, @"\sв\s+([а-яёa-z\- ]+)$");
                if (mc.Success)
                {
                    var stop = new HashSet<string> { "сегодня", "завтра", "послезавтра", "сейчас", "на", "будет", "какая", "какой", "и", "а", "скажи", "интернете", "сети", "мире", "зонт", "нужен", "ли" };
                    var words = new List<string>();
                    foreach (string w in mc.Groups[1].Value.Split(' '))
                    {
                        if (stop.Contains(w) || w.Length == 0) break;
                        words.Add(w);
                        if (words.Count >= 3) break;
                    }
                    city = string.Join(" ", words).Trim(' ', ',', '.', '!', '?');
                    if (city.Length == 0) city = null;
                }
                string ans = WeatherText(city, day);
                if (t.Contains("зонт") && !ans.StartsWith("Не"))
                {
                    // осадки уже упомянуты в ответе выше при rain>=30; добавляем совет поumbrella только если есть дождь/снег в тексте
                    if (Regex.IsMatch(ans, @"дождь|ливн|снег|мокр|осад")) ans += " Зонт лучше взять.";
                }
                return ans;
            }
            if (Regex.IsMatch(t, @"^(который час|сколько времени|какое время|скажи время)(:|$|\s)"))
                return TimeReply();
            if (Regex.IsMatch(t, @"^(какое (сегодня )?число|какой сегодня день|какая сегодня дата|какой сегодня)$"))
                return DateReply();
            return null;
        }

        private static string CurrencyText()
        {
            using var doc = JsonDocument.Parse(HttpGet("https://www.cbr-xml-daily.ru/daily_json.js"));
            var v = doc.RootElement.GetProperty("Valute");
            string F(string code)
            {
                var x = v.GetProperty(code);
                double per = x.GetProperty("Value").GetDouble() / x.GetProperty("Nominal").GetDouble();
                return per.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture).Replace(".", ",");
            }
            return $"Курс ЦБ: доллар {F("USD")}, евро {F("EUR")} рубля.";
        }

        private static string? JStr(JsonElement el, string key)
        {
            if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString();
            return null;
        }

        private static string TasksLine()
        {
            try
            {
                string p = JarvisConfig.Path("jarvis-data.json");
                if (!File.Exists(p)) return "Невыполненных задач нет.";
                using var doc = JsonDocument.Parse(File.ReadAllText(p));
                if (!doc.RootElement.TryGetProperty("tasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array)
                    return "Невыполненных задач нет.";
                var open = new List<(string text, string due)>();
                foreach (var x in tasks.EnumerateArray())
                {
                    bool done = x.ValueKind == JsonValueKind.Object && x.TryGetProperty("done", out var d) && d.ValueKind == JsonValueKind.True;
                    string txt = JStr(x, "text") ?? "";
                    if (done || txt.Length == 0) continue;
                    open.Add((txt, JStr(x, "due") ?? ""));
                }
                if (open.Count == 0) return "Невыполненных задач нет.";
                string today = DateTime.Now.ToString("yyyy-MM-dd");
                var sorted = open.OrderBy(x => (string.IsNullOrEmpty(x.due) || string.Compare(x.due.Substring(0, Math.Min(10, x.due.Length)), today, StringComparison.Ordinal) > 0) ? 1 : 0)
                                 .ThenBy(x => x.due).ToList();
                var items = new List<string>();
                foreach (var x in sorted.Take(5))
                {
                    string due = x.due.Length >= 10 ? x.due.Substring(0, 10) : x.due;
                    string mark = due.Length > 0 && string.Compare(due, today, StringComparison.Ordinal) < 0 ? " (срок вышел)" : due == today ? " (на сегодня)" : "";
                    items.Add($"{items.Count + 1}) {x.text}{mark}");
                }
                string more = open.Count > 5 ? $" И ещё {open.Count - 5}." : "";
                return $"Задач: {open.Count}. " + string.Join(" ", items) + more;
            }
            catch { return "Задачи посмотреть не удалось."; }
        }

        private static string RemindersLine()
        {
            try
            {
                string p = JarvisConfig.Path("jarvis-reminders.json");
                if (!File.Exists(p)) return "Ближайших напоминаний нет.";
                using var doc = JsonDocument.Parse(File.ReadAllText(p));
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return "Ближайших напоминаний нет.";
                int wd = (int)DateTime.Now.DayOfWeek == 0 ? 6 : (int)DateTime.Now.DayOfWeek - 1;
                string nowHm = DateTime.Now.ToString("HH:mm");
                var items = new List<string>();
                foreach (var r in doc.RootElement.EnumerateArray())
                {
                    string txt = JStr(r, "text") ?? "";
                    if (txt.Length == 0) continue;
                    string time = JStr(r, "time") ?? "";
                    string when = JStr(r, "when") ?? "";
                    bool todayOk = true;
                    if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty("days", out var days) && days.ValueKind == JsonValueKind.Array && days.GetArrayLength() > 0)
                    {
                        todayOk = false;
                        foreach (var d in days.EnumerateArray())
                            if (d.ValueKind == JsonValueKind.Number && d.GetInt32() == wd) todayOk = true;
                    }
                    if (!todayOk) continue;
                    if (time.Length == 5 && time.CompareTo(nowHm) < 0 && when.Length == 0) continue;
                    items.Add(time.Length > 0 ? $"в {time} {txt}" : txt);
                    if (items.Count >= 5) break;
                }
                return items.Count == 0 ? "Ближайших напоминаний нет." : "Напоминания: " + string.Join("; ", items) + ".";
            }
            catch { return "Ближайших напоминаний нет."; }
        }

        private static readonly Regex MorningRe = new(
            @"^(?:пожалуйста[, ]+)?(?:веспер[, ]+)?(?:доброе утро|утренняя сводка|сводка (?:на )?(?:утро|день|сегодня)|" +
            @"сводка дня|что на сегодня|что у меня (?:на )?сегодня|мой день|расскажи (?:про|о) мо[её]м дне)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static string? MorningReply(string text)
        {
            if (!MorningRe.IsMatch(Low(text))) return null;
            string weather = "", currency = "";
            var t1 = new Thread(() => { try { weather = WeatherText(null, 0); } catch { } }) { IsBackground = true };
            var t2 = new Thread(() => { try { currency = CurrencyText(); } catch { } }) { IsBackground = true };
            t1.Start(); t2.Start();
            string tasks = TasksLine();
            string rems = RemindersLine();
            t1.Join(12000); t2.Join(12000);

            var n = DateTime.Now;
            int h = n.Hour;
            string hello = h >= 4 && h < 12 ? "Доброе утро" : h >= 12 && h < 18 ? "Добрый день" : h >= 18 ? "Добрый вечер" : "Доброй ночи";
            int wd = (int)n.DayOfWeek == 0 ? 6 : (int)n.DayOfWeek - 1;
            var parts = new List<string>
            {
                $"{hello}, сэр. Сегодня {WeekDays[wd]}, {n.Day} {MonthsGen[n.Month - 1]}.",
                weather.Length > 0 ? weather : "Погоду узнать не удалось.",
                tasks, rems,
                currency.Length > 0 ? currency : "Курс валют узнать не удалось."
            };
            return string.Join("\n", parts.Where(p => p.Length > 0));
        }

        private const string NotesFile = "jarvis_notes.json";
        private static readonly Regex NoteAddRe = new(
            @"^(?:пожалуйста[, ]+)?(?:запиши|запомни|добавь заметку|новая заметка|сделай заметку|заметка|заметку)" +
            @"(?:\s+(?:идею|мысль|что|в заметки|в заметку))?[,:\s]+(.+)$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        private static void SaveNotesWithTxt(List<NoteItem> items)
        {
            SaveNotes(NotesFile, items);
            try
            {
                File.WriteAllText(JarvisConfig.Path("jarvis_notes.txt"),
                    string.Join("\n", items.Select(x => $"[{x.t}] {x.text}")), new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>«запиши идею …», «прочитай заметки», «удали последнюю заметку» и т.д.</summary>
        public static string? NotesReply(string text)
        {
            string t = Low(text);
            string orig = Orig(text);

            var m = NoteAddRe.Match(orig);
            if (m.Success && !Regex.IsMatch(m.Groups[1].Value, @"^(видео|экран)", RegexOptions.IgnoreCase))
            {
                // «запомни X как Y» без слова «заметка» — ключ-значение (MemoryReply), не заметка
                if (KvMemoryRe.IsMatch(t) && !t.Contains("заметк")) return null;
                // «запомни, что …» без маркера заметки — факт памяти (FactsReply раньше), сюда не попадаем
                string noteText = m.Groups[1].Value.Trim();
                var items = LoadNotes(NotesFile);
                items.Add(new NoteItem { t = DateTime.Now.ToString("dd.MM HH:mm"), text = noteText });
                SaveNotesWithTxt(items);
                return $"Записал: {noteText}";
            }

            if (Regex.IsMatch(t, @"(прочитай|покажи|зачитай|открой)\s+(мои\s+)?заметки|мои заметки|что в заметках|список заметок"))
            {
                var items = LoadNotes(NotesFile);
                if (items.Count == 0) return "Заметок пока нет.";
                if (t.StartsWith("открой"))
                {
                    try { Process.Start(new ProcessStartInfo(JarvisConfig.Path("jarvis_notes.txt")) { UseShellExecute = true }); } catch { }
                    return "Открываю файл с заметками.";
                }
                var last = items.Skip(Math.Max(0, items.Count - 5)).ToList();
                return $"Всего заметок: {items.Count}. Последние: " + string.Join(" ", last.Select((x, i) => $"{i + 1}) {x.text}."));
            }

            if (Regex.IsMatch(t, @"(последн\w+|прошл\w+) заметк") && !Regex.IsMatch(t, @"удали|сотри"))
            {
                var items = LoadNotes(NotesFile);
                return items.Count > 0 ? $"Последняя заметка: {items[items.Count - 1].text}" : "Заметок пока нет.";
            }

            if (Regex.IsMatch(t, @"(удали|сотри|убери) (последнюю|прошлую) заметку"))
            {
                var items = LoadNotes(NotesFile);
                if (items.Count == 0) return "Заметок нет.";
                var x = items[items.Count - 1];
                items.RemoveAt(items.Count - 1);
                SaveNotesWithTxt(items);
                return $"Удалил заметку: {x.text}";
            }

            if (Regex.IsMatch(t, @"(удали|очисти|сотри) (все )?заметки"))
                return Ask(() => { SaveNotesWithTxt(new List<NoteItem>()); return "Все заметки удалены."; },
                    "Удалить все заметки? Скажите «да».");

            var ms = Regex.Match(t, @"найди в заметках (.+)");
            if (ms.Success)
            {
                string q = ms.Groups[1].Value.Trim();
                var hit = LoadNotes(NotesFile).Where(x => x.text.ToLowerInvariant().Contains(q)).TakeLast(5).ToList();
                return hit.Count > 0 ? "Нашёл: " + string.Join(" ", hit.Select(x => x.text + ".")) : "В заметках такого нет.";
            }
            return null;
        }

        public sealed class WinInfo
        {
            public IntPtr Hwnd;
            public string Name = "";   // с .exe
            public string Title = "";
            public bool Min;
            public bool Self;
        }

        private delegate bool EnumWinProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWinProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int GetWindowTextLengthW(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] private static extern IntPtr GetWindowLongW(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);

        private static readonly Regex SelfTitleRe = new(@"vesper|веспер", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly HashSet<string> SelfProcs = new(StringComparer.OrdinalIgnoreCase)
            { "cmd.exe", "conhost.exe", "windowsterminal.exe", "python.exe", "pythonw.exe", "py.exe", "powershell.exe", "jarvis.app.exe", "jarvis.exe" };
        private static readonly HashSet<string> BrowserProcs = new(StringComparer.OrdinalIgnoreCase)
            { "chrome.exe", "msedge.exe", "firefox.exe", "opera.exe", "browser.exe", "brave.exe", "vivaldi.exe", "yandex.exe" };
        private static readonly Dictionary<string, HashSet<string>> AliasProcs = new()
        {
            ["проводник"] = new(StringComparer.OrdinalIgnoreCase) { "explorer.exe" },
            ["браузер"] = BrowserProcs,
            ["браузера"] = BrowserProcs,
            ["яндекс"] = new(StringComparer.OrdinalIgnoreCase) { "browser.exe" },
            ["гугл"] = new(StringComparer.OrdinalIgnoreCase) { "chrome.exe" },
            ["эксплорер"] = new(StringComparer.OrdinalIgnoreCase) { "explorer.exe" },
            ["терминал"] = new(StringComparer.OrdinalIgnoreCase) { "windowsterminal.exe", "cmd.exe" },
            ["настройки"] = new(StringComparer.OrdinalIgnoreCase) { "systemsettings.exe" },
            ["диспетчер"] = new(StringComparer.OrdinalIgnoreCase) { "taskmgr.exe" },
            ["диспетчер задач"] = new(StringComparer.OrdinalIgnoreCase) { "taskmgr.exe" }
        };
        private static readonly Dictionary<string, string> AliasTitles = new()
        {
            ["ютуб"] = "youtube", ["youtube"] = "youtube", ["ютубе"] = "youtube",
            ["вк"] = "vk|вконтакте", ["вконтакте"] = "vk|вконтакте",
            ["почту"] = "gmail|почта|outlook", ["почта"] = "gmail|почта|outlook", ["гитхаб"] = "github"
        };
        private static readonly Regex ThisWindowRe = new(
            @"^(?:(?:это|эту|его|её|ее|текущ\w+|активн\w+|открыт\w+|верхн\w+|последн\w+|переднее|передн\w+)\s*)*" +
            @"(?:окн\w+|окошк\w+|программ\w+|приложени\w+|это|его)?$", RegexOptions.Compiled);
        private static readonly HashSet<string> WNoise = new()
            { "окно", "окна", "окну", "окне", "окошко", "окошки", "программу", "программы", "приложение", "приложения", "мне", "пожалуйста",
              "ка", "все", "всё", "это", "эту", "его", "текущее", "активное", "последнее", "плиз", "веспер", "и", "а", "на", "в", "из", "от" };

        /// <summary>Верхнеуровневые окна сверху вниз (z-порядок).</summary>
        public static List<WinInfo> EnumWindows()
        {
            var outList = new List<WinInfo>();
            if (!IsWin) return outList;
            EnumWindows((hwnd, _) =>
            {
                try
                {
                    if (!IsWindowVisible(hwnd)) return true;
                    long ex = GetWindowLongW(hwnd, -20).ToInt64();
                    if ((ex & 0x80) != 0 && (ex & 0x40000) == 0) return true;   // служебные tool-окна
                    int n = GetWindowTextLengthW(hwnd);
                    if (n == 0) return true;
                    var buf = new StringBuilder(n + 1);
                    GetWindowTextW(hwnd, buf, n + 1);
                    string title = buf.ToString();
                    if (title == "Program Manager") return true;
                    GetWindowThreadProcessId(hwnd, out uint pid);
                    string name = "";
                    try
                    {
                        using var p = Process.GetProcessById((int)pid);
                        name = (p.ProcessName ?? "") + ".exe";
                    }
                    catch { }
                    outList.Add(new WinInfo
                    {
                        Hwnd = hwnd,
                        Name = name,
                        Title = title,
                        Min = IsIconic(hwnd),
                        Self = SelfTitleRe.IsMatch(title) || SelfProcs.Contains(name)
                    });
                }
                catch { }
                return true;
            }, IntPtr.Zero);
            return outList;
        }

        private static bool TokMatch(string tok, string alias) =>
            tok == alias || (alias.Length >= 3 && tok.StartsWith(alias)) || Similarity(tok, alias) >= 0.88;

        private static bool WindowMatches(WinInfo w, List<string> tokens)
        {
            string stem = w.Name.EndsWith(".exe") ? w.Name.Substring(0, w.Name.Length - 4) : w.Name;
            stem = stem.ToLowerInvariant();
            string title = w.Title.ToLowerInvariant();
            foreach (string tok in tokens)
            {
                foreach (var kv in AliasProcs)
                    if (TokMatch(tok, kv.Key) && kv.Value.Contains(w.Name)) return true;
                foreach (var kv in AliasTitles)
                    if ((tok == kv.Key || tok.StartsWith(kv.Key)) && Regex.IsMatch(title, kv.Value, RegexOptions.IgnoreCase)) return true;
                if (tok.Length >= 3)
                {
                    foreach (string c in new[] { tok, TextNormalizer.Translit(tok) })
                    {
                        if (stem.Length > 0 && (c == stem || (c.Length >= 4 && stem.Contains(c)) || (stem.Length >= 4 && c.Contains(stem)))) return true;
                        if (c.Length >= 4 && title.Contains(c)) return true;
                        if (stem.Length > 0 && c.Length >= 3 && stem.Length >= 4 && stem.StartsWith(c)) return true;
                    }
                }
            }
            return false;
        }

        private static void WinFront(IntPtr hwnd)
        {
            if (IsIconic(hwnd)) ShowWindow(hwnd, 9);
            Input.Press("alt");
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }

        private static string ShortTitle(WinInfo w) => w.Title.Length > 50 ? w.Title.Substring(0, 50) + "…" : w.Title;

        private static readonly Regex WindowVerbRe = new(
            @"^(?:пожалуйста[, ]+)?(?:(закрой(?:те)?|закрыть|закрывай)|(сверни(?:те)?|свернуть|спрячь|скрой)|" +
            @"(разверни(?:те)?|развернуть|раскрой|максимизируй)|(переключись на|переключись в|вернись в|вернись к|покажи окно|активируй окно)" +
            @"|(выйди из|выйти из))\s*(.*)$", RegexOptions.Compiled);

        /// <summary>«закрой/сверни/разверни/переключись на окно по имени», «выйди из …».</summary>
        public static string? WindowsByNameReply(string text)
        {
            string t = Low(text);
            var m = WindowVerbRe.Match(t);
            if (!m.Success) return null;
            bool close = m.Groups[1].Success, mini = m.Groups[2].Success, maxi = m.Groups[3].Success,
                 show = m.Groups[4].Success, leave = m.Groups[5].Success;
            string rest = m.Groups[6].Value.Trim();
            if ((close || mini || maxi) && rest.Length == 0) return null;
            if (Regex.IsMatch(rest, @"^(?:вкладк|все вкладк|эту вкладк|текущую вкладк)")) return null;
            if (Regex.IsMatch(rest, @"^(?:все|всё)(?:\s+(?:окна|программы|приложения|окошки))?$")) return null;
            if (leave)
            {
                string r = AppCommands.CloseByName(rest);
                return r.StartsWith("Не знаю") ? null : r;
            }
            if (!IsWin) return "Управление окнами работает только в Windows, сэр.";

            bool all = Regex.IsMatch(rest, @"\b(?:все|всё)\b") && !Regex.IsMatch(rest, @"^(?:все|всё)$");
            var toks = Regex.Matches(rest, @"[a-zа-яё0-9.\-]+").Select(x => x.Value)
                            .Where(w => !WNoise.Contains(w)).ToList();
            var wins = EnumWindows();
            bool wantsSelf = Regex.IsMatch(rest, @"веспер|vesper|консол|терминал");
            var pool = wins.Where(w => wantsSelf || !w.Self).ToList();

            List<WinInfo> sel;
            if (ThisWindowRe.IsMatch(rest) || toks.Count == 0)
            {
                if (pool.Count == 0) return "Не вижу подходящего окна.";
                sel = new List<WinInfo> { mini ? (pool.FirstOrDefault(w => !w.Min) ?? pool[0]) : pool[0] };
            }
            else
            {
                sel = pool.Where(w => WindowMatches(w, toks)).ToList();
                if (sel.Count == 0)
                {
                    if (close) return null;   // окна нет — пусть закрывает процесс AppCommands
                    return $"Окна «{string.Join(" ", toks)}» не нашёл среди открытых.";
                }
                if (show) sel = sel.Take(1).ToList();
                else if (!all)
                {
                    if (mini) sel = new List<WinInfo> { sel.FirstOrDefault(w => !w.Min) ?? sel[0] };
                    else sel = sel.Take(1).ToList();
                }
            }

            if (close)
            {
                foreach (var w in sel) PostMessageW(w.Hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero);   // WM_CLOSE
                return sel.Count > 1 ? $"Закрыл окон: {sel.Count}." : $"Закрываю окно: {ShortTitle(sel[0])}.";
            }
            if (mini)
            {
                foreach (var w in sel) ShowWindow(w.Hwnd, 6);
                return sel.Count > 1 ? $"Свернул окон: {sel.Count}." : $"Свернул: {ShortTitle(sel[0])}.";
            }
            if (maxi)
            {
                foreach (var w in sel) { ShowWindow(w.Hwnd, 3); WinFront(w.Hwnd); }
                return $"Развернул: {ShortTitle(sel[0])}.";
            }
            WinFront(sel[0].Hwnd);
            return $"Переключаюсь на: {ShortTitle(sel[0])}.";
        }

        private static readonly (string pat, string uri, string name)[] SettingsPages =
        {
            (@"wi-?fi|вай-?фай|вайфай", "ms-settings:network-wifi", "Wi-Fi"),
            (@"bluetooth|блютуз|блютус", "ms-settings:bluetooth", "Bluetooth"),
            (@"режим[а-я]* (полёта|полета|в самолёте|в самолете)|авиарежим", "ms-settings:network-airplanemode", "режим полёта"),
            (@"ночной свет|ночной режим", "ms-settings:nightlight", "ночной свет"),
            (@"не беспокоить|фокусировк\w+|уведомлени\w+", "ms-settings:notifications", "уведомления"),
            (@"звук\w*", "ms-settings:sound", "звук"),
            (@"экран\w*|дисплей|яркость", "ms-settings:display", "экран"),
            (@"обновлени\w+|апдейт\w*", "ms-settings:windowsupdate", "Центр обновления Windows"),
            (@"батаре\w+|питани\w+|электропитани\w+", "ms-settings:batterysaver", "батарея"),
            (@"приложени\w+", "ms-settings:appsfeatures", "приложения"),
            (@"сеть|интернет", "ms-settings:network", "сеть"),
            (@"принтер\w*", "ms-settings:printers", "принтеры"),
            (@"тёмн\w+ тем\w+|темн\w+ тем\w+|персонализаци\w+|тем[ауы]", "ms-settings:personalization", "персонализация"),
            (@"хранилищ\w+|диск\w*", "ms-settings:storagesense", "хранилище"),
            (@"vpn|впн", "ms-settings:network-vpn", "VPN")
        };

        private static void OpenUri(string uri)
        {
            try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch { }
        }

        private static string WifiIface()
        {
            string? outp = RunExe("netsh", "wlan show interfaces", 15000);
            if (outp != null)
                foreach (string line in outp.Split('\n'))
                {
                    int colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    string key = line.Substring(0, colon).Trim();
                    if (key == "Name" || key == "Имя")
                    {
                        string val = line.Substring(colon + 1).Trim();
                        if (val.Length > 0) return val;
                    }
                }
            return "Wi-Fi";
        }

        private static string WifiSwitch(bool on)
        {
            string name = WifiIface();
            string? outp = null;
            int rc = -1;
            try
            {
                var psi = new ProcessStartInfo("netsh", $"interface set interface name=\"{name}\" admin={(on ? "enabled" : "disabled")}")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi);
                if (p != null)
                {
                    string stdout = p.StandardOutput.ReadToEnd();
                    string stderr = p.StandardError.ReadToEnd();
                    p.WaitForExit(20000);
                    rc = p.ExitCode;
                    outp = stdout + stderr;
                }
            }
            catch (Exception e) { return $"Не получилось переключить Wi-Fi: {e.Message}"; }
            if (rc != 0)
            {
                if (rc == 1 || (outp != null && Regex.IsMatch(outp, @"elevat|administrator|администратор|повышени", RegexOptions.IgnoreCase)))
                    return "Для этого нужны права администратора: перезапустите Веспера от имени администратора (правая кнопка по ярлыку → «Запуск от имени администратора»).";
                return $"Не получилось: {(outp ?? "").Trim().Substring(0, Math.Min(150, (outp ?? "").Trim().Length))}";
            }
            return on ? "Wi-Fi включён." : "Wi-Fi выключен.";
        }

        private const string BtPs = @"
param($BluetoothStatus)
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | ? { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
Function Await($WinRtTask, $ResultType) {
  $asTask = $asTaskGeneric.MakeGenericMethod($ResultType)
  $netTask = $asTask.Invoke($null, @($WinRtTask))
  $netTask.Wait(-1) | Out-Null
  $netTask.Result
}
[Windows.Devices.Radios.Radio,Windows.System.Devices,ContentType=WindowsRuntime] | Out-Null
[Windows.Devices.Radios.RadioAccessStatus,Windows.System.Devices,ContentType=WindowsRuntime] | Out-Null
Await ([Windows.Devices.Radios.Radio]::RequestAccessAsync()) ([Windows.Devices.Radios.RadioAccessStatus]) | Out-Null
$radios = Await ([Windows.Devices.Radios.Radio]::GetRadiosAsync()) ([System.Collections.Generic.IReadOnlyList[Windows.Devices.Radios.Radio]])
$bluetooth = $radios | ? { $_.Kind -eq 'Bluetooth' }
if (-not $bluetooth) { Write-Output 'NO_BT'; exit 2 }
[Windows.Devices.Radios.RadioState,Windows.System.Devices,ContentType=WindowsRuntime] | Out-Null
Await ($bluetooth.SetStateAsync($BluetoothStatus)) ([Windows.Devices.Radios.RadioAccessStatus]) | Out-Null
Write-Output 'OK'
";

        private static string BtSwitch(bool on)
        {
            string? outp;
            try { outp = RunPsFile(BtPs, 40, on ? "On" : "Off"); }
            catch (Exception e) { return $"Не получилось переключить Bluetooth: {e.Message}"; }
            if (outp != null && outp.Contains("NO_BT")) return "Адаптер Bluetooth не найден.";
            if (outp != null && outp.Contains("OK")) return on ? "Bluetooth включён." : "Bluetooth выключен.";
            OpenUri("ms-settings:bluetooth");
            return "Не получилось переключить Bluetooth сам, открыл настройки: переключите вручную.";
        }

        /// <summary>«включи/выключи wi-fi», «выключи блютуз», «открой настройки звука» и т.п.</summary>
        public static string? NetReply(string text)
        {
            string t = Low(text);
            var m = Regex.Match(t, @"^(?:пожалуйста[, ]+)?(включи|выключи|отключи|запусти)\s+(wi-?fi|вай-?фай|вайфай|bluetooth|блютуз|блютус)$");
            if (m.Success)
            {
                if (!IsWin) return "Это работает только в Windows, сэр.";
                bool on = m.Groups[1].Value == "включи" || m.Groups[1].Value == "запусти";
                if (Regex.IsMatch(m.Groups[2].Value, @"wi|вай"))
                {
                    if (!on)
                        return Ask(() => WifiSwitch(false), "Выключить Wi-Fi? Связь пропадёт, в том числе для нейросети. Скажите «да».");
                    return WifiSwitch(true);
                }
                return BtSwitch(on);
            }
            m = Regex.Match(t, @"^(?:пожалуйста[, ]+)?(?:открой|покажи|открыть)\s+настройки\s+(.+)$");
            if (m.Success && IsWin)
                foreach (var s in SettingsPages)
                    if (Regex.IsMatch(m.Groups[1].Value, s.pat))
                    {
                        OpenUri(s.uri);
                        return $"Открываю настройки: {s.name}.";
                    }
            if (Regex.IsMatch(t, @"^(?:пожалуйста[, ]+)?(?:включи|выключи|отключи)\s+(режим[а-я]* (полёта|полета)|авиарежим|ночной свет|не беспокоить)") && IsWin)
                foreach (var s in SettingsPages)
                    if (Regex.IsMatch(t, s.pat))
                    {
                        OpenUri(s.uri);
                        return $"Эту функцию Windows нельзя переключить напрямую, открываю настройки: {s.name}.";
                    }
            return null;
        }

        private static readonly HashSet<string> MusicProcs = new(StringComparer.OrdinalIgnoreCase)
            { "spotify.exe", "yandexmusic.exe", "яндекс музыка.exe", "applemusic.exe", "itunes.exe", "vlc.exe", "aimp.exe",
              "foobar2000.exe", "wmplayer.exe", "music.ui.exe", "tidal.exe", "deezer.exe", "vk.exe" };
        private static readonly Regex MusicTitles = new(@"яндекс музык|youtube music|spotify|vk музык|apple music|deezer|tidal|soundcloud",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static List<WinInfo> MusicWindows() =>
            EnumWindows().Where(w => MusicProcs.Contains(w.Name) || MusicTitles.IsMatch(w.Title)).ToList();

        /// <summary>«что играет», «следующий трек», «пауза музыки» и т.п. (медиа-клавиши).</summary>
        public static string? MusicReply(string text)
        {
            string t = Low(text);
            if (Regex.IsMatch(t, @"что (сейчас )?(играет|за (трек|песня|музыка))|какая (сейчас )?(песня|музыка|композиция)|как(ой|ая) трек"))
            {
                if (!IsWin) return "Это работает только в Windows, сэр.";
                var ws = MusicWindows();
                foreach (var w in ws)
                {
                    if (Regex.IsMatch(w.Title, @"\s[-–—|]\s"))
                    {
                        string clean = Regex.Replace(w.Title,
                            @"\s[-–—|]\s*(?:яндекс музыка|youtube music|spotify|google chrome|microsoft edge).*$", "", RegexOptions.IgnoreCase);
                        return "Сейчас играет: " + clean + ".";
                    }
                }
                return ws.Count == 0 ? "Не вижу, чтобы что-то играло." : "Плеер открыт, но название трека не вижу.";
            }

            bool music = Regex.IsMatch(t, @"музык|трек|песн|композиц|плеер|плейлист");
            if (!music && !Regex.IsMatch(t, @"^(следующий|предыдущий|прошлый|дальше)\s*(трек)?$")) return null;

            string key, msg;
            if (Regex.IsMatch(t, @"следующ\w+|дальше|пропусти|переключи")) { key = "next"; msg = "Следующий трек."; }
            else if (Regex.IsMatch(t, @"предыдущ\w+|прошл\w+|верни|назад|заново")) { key = "prev"; msg = "Предыдущий трек."; }
            else if (Regex.IsMatch(t, @"останови|стоп|пауза|паузу|продолж|возобнови|играй|включи|запусти|выключи|заглуши|поставь"))
            {
                key = "playpause";
                bool stop = Regex.IsMatch(t, @"останови|стоп|пауза|паузу|выключи|заглуши");
                msg = stop ? "Музыка на паузе." : "Продолжаю музыку.";
                if (!stop && Regex.IsMatch(t, @"включи|запусти|играй|поставь") && IsWin && MusicWindows().Count == 0)
                {
                    AppLauncher.Launch("https://music.yandex.ru");
                    return "Плеер не запущен, открываю Яндекс Музыку.";
                }
            }
            else return null;

            if (!IsWin) return "Управление музыкой работает только в Windows, сэр.";
            Input.Press(key);
            return msg;
        }

        private static readonly Regex ScreenRe = new(
            @"(?:что|чего)\s+(?:там\s+|у меня\s+|сейчас\s+)*на\s+экране|что я (?:сейчас )?вижу|" +
            @"(?:посмотри|глянь|взгляни)\s+(?:на\s+)?(?:мой\s+)?экран|прочитай\s+(?:что\s+на\s+)?экран|" +
            @"переведи\s+(?:это|то,? что на экране|экран|текст на экране)(?:\s+на\s+\w+)?$|" +
            @"(?:объясни|разбери|что значит)\s+эт\w+\s+(?:ошибк\w+|сообщени\w+)|^объясни\s+ошибку$|^что за ошибка$|" +
            @"что\s+(?:тут|здесь)\s+(?:написано|происходит)|" +
            @"помоги\s+с\s+(?:эт\w+|моим)\s+(?:задани\w+|задач\w+|вопрос\w*|тест\w*|пример\w*)|" +
            @"реши\s+(?:это|эт\w+\s+(?:задач\w+|пример\w*|задани\w+))(?:\s+на экране)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex NoVisionRe = new(
            @"image|vision|multimodal|modalit|content must be a string|does not support|not support|unsupported|" +
            @"model_not_found|does not exist|no such model|HTTP 4(?:00|404|422)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static bool? VisionEnabled()
        {
            try
            {
                string p = JarvisConfig.Path("jarvis_extra.json");
                if (!File.Exists(p)) return null;
                using var doc = JsonDocument.Parse(File.ReadAllText(p));
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("vision", out var v) &&
                    (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False))
                    return v.GetBoolean();
            }
            catch { }
            return null;
        }

        private static void SetVisionEnabled(bool on)
        {
            try
            {
                string p = JarvisConfig.Path("jarvis_extra.json");
                var obj = new JsonObject();
                try
                {
                    if (File.Exists(p) && JsonNode.Parse(File.ReadAllText(p)) is JsonObject old)
                        foreach (var kv in old) obj[kv.Key] = kv.Value?.DeepClone();
                }
                catch { }
                obj["vision"] = on;
                File.WriteAllText(p, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            }
            catch { }
        }

        private const string ScreenshotPs = @"
Add-Type -AssemblyName System.Windows.Forms,System.Drawing
Add-Type -TypeDefinition 'using System.Runtime.InteropServices; public class DpiFix { [DllImport(""user32.dll"")] public static extern bool SetProcessDPIAware(); }'
[DpiFix]::SetProcessDPIAware() | Out-Null
$s = [Windows.Forms.Screen]::PrimaryScreen.Bounds
$bmp = New-Object Drawing.Bitmap $s.Width, $s.Height
$g = [Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen($s.Location, [Drawing.Point]::Empty, $s.Size); $g.Dispose()
$w = [Math]::Min(1600, $s.Width); $h = [int]($s.Height * $w / $s.Width)
$o = New-Object Drawing.Bitmap $w, $h
$g2 = [Drawing.Graphics]::FromImage($o); $g2.InterpolationMode = 'HighQualityBicubic'; $g2.DrawImage($bmp, 0, 0, $w, $h); $g2.Dispose()
$enc = [Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object { $_.MimeType -eq 'image/jpeg' }
$p = New-Object Drawing.Imaging.EncoderParameters 1
$p.Param[0] = New-Object Drawing.Imaging.EncoderParameter([Drawing.Imaging.Encoder]::Quality, [long]80)
$o.Save($args[0], $enc, $p)
";

        private static byte[]? ScreenshotJpeg()
        {
            if (!IsWin) return null;
            string path = Path.Combine(Path.GetTempPath(), "jarvis_screen_" + Guid.NewGuid().ToString("N") + ".jpg");
            try
            {
                RunPsFile(ScreenshotPs, 40, path);
                if (File.Exists(path))
                {
                    var data = File.ReadAllBytes(path);
                    return data.Length > 0 ? data : null;
                }
            }
            catch { }
            finally { try { File.Delete(path); } catch { } }
            return null;
        }

        /// <summary>«что на экране?», «переведи это», «объясни ошибку», «реши это» — снимок в Vision-LLM.</summary>
        public static string? ScreenReply(string text, bool panelFocused)
        {
            string t = Low(text);
            var mt = Regex.Match(t, @"^(выключи|включи|отключи)\s+(?:анализ экрана|взгляд на экран|функцию что на экране)");
            if (mt.Success)
            {
                bool on = mt.Groups[1].Value == "включи";
                SetVisionEnabled(on);
                return on ? "Анализ экрана включён." : "Анализ экрана выключен: скриншоты никуда не отправляются.";
            }
            if (t.Split(' ').Length > 14 || !ScreenRe.IsMatch(t)) return null;
            if (VisionEnabled() == false)
                return "Анализ экрана выключен. Чтобы включить, скажите «включи анализ экрана».";
            if (!IsWin) return "Снимок экрана работает только в Windows.";
            if (Ai == null || !Ai.IsConfigured)
                return "Для этого нужна нейросеть: впишите ключ в настройках.";

            byte[]? img = null;
            bool switched = false;
            try
            {
                if (panelFocused)
                {
                    Input.Press("alt+tab");
                    Thread.Sleep(800);
                    switched = true;
                }
                img = ScreenshotJpeg();
            }
            finally
            {
                if (switched) try { Input.Press("alt+tab"); } catch { }
            }
            if (img == null) return "Не получилось сделать снимок экрана.";

            string model = Ai.VisionModel();
            string task = Orig(text).Trim();
            string system =
                "Ты Веспер, ассистент пользователя. Тебе дан снимок его экрана. Выполни просьбу пользователя по этому снимку. " +
                "Если просят перевести: переведи видимый текст на русский (если он уже русский, то на английский). " +
                "Если на экране ошибка: назови причину и дай 1-3 шага исправления. Если задание или вопрос: реши и кратко объясни. " +
                "Если просьба общая (что на экране): коротко опиши, что открыто и что происходит. " +
                "Отвечай по-русски, не больше 6 предложений, без markdown и списков со звёздочками: ответ будет озвучен.";
            try
            {
                string ans = Ai.AskVision(system, task, Convert.ToBase64String(img), model);
                return Regex.Replace(ans, @"[*_`#]+", "").Trim();
            }
            catch (Exception e)
            {
                Console.WriteLine("Vesper vision: " + e.Message);
                if (NoVisionRe.IsMatch(e.Message))
                    return $"Модель «{model}» не приняла картинку: она не умеет смотреть на экран или такой модели нет у вашего сервиса. " +
                           "Откройте Настройки и в поле «Модель для «Что на экране?»» впишите модель с поддержкой картинок: " +
                           "для Groq meta-llama/llama-4-scout-17b-16e-instruct, для OpenAI gpt-4o-mini.";
                return $"Не получилось разобрать экран: {e.Message.Substring(0, Math.Min(200, e.Message.Length))}";
            }
        }

        private static readonly Regex SelectedRe = new(
            @"что (?:сейчас )?выделено|что я выделил|прочитай выделенн|объясни выделенн|переведи выделенн|выделенный текст|что в выделенном",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static string ClipboardTextSta()
        {
            string result = "";
            Exception? err = null;
            var th = new Thread(() =>
            {
                try { result = System.Windows.Clipboard.GetText() ?? ""; }
                catch (Exception e) { err = e; }
            });
            th.SetApartmentState(ApartmentState.STA);
            th.IsBackground = true;
            th.Start();
            if (!th.Join(3000) || err != null) return "";
            return result;
        }

        /// <summary>«что выделено?» — текст из буфера обмена в LLM (перевести/объяснить/пересказать).</summary>
        public static string? SelectedReply(string text)
        {
            string t = Low(text);
            if (!SelectedRe.IsMatch(t)) return null;
            if (!IsWin) return "Это работает только в Windows, сэр.";
            string clip = ClipboardTextSta();
            if (string.IsNullOrWhiteSpace(clip))
                return "В буфере обмена пусто. Сначала скопируйте текст (Ctrl+C), затем спросите снова.";
            if (Ai == null || !Ai.IsConfigured)
                return "Для этого нужна нейросеть: впишите ключ в настройках.";
            if (clip.Length > 4000) clip = clip.Substring(0, 4000);
            string system =
                "Ты Веспер, ассистент пользователя. Пользователь просил разобрать выделенный им текст (он ниже). " +
                "Если просят перевести — переведи на русский (если текст уже русский — на английский). " +
                "Если просят объяснить — объясни кратко и просто. Если пересказать — перескажи в нескольких предложениях. " +
                "Отвечай по-русски, не больше 6 предложений, без markdown: ответ будет озвучен.";
            try
            {
                string ans = Ai.AskText(system, "Просьба: " + Orig(text).Trim() + "\n\nВыделенный текст:\n" + clip);
                return Regex.Replace(ans, @"[*_`#]+", "").Trim();
            }
            catch (Exception e)
            {
                return $"Не получилось разобрать выделенное: {e.Message.Substring(0, Math.Min(200, e.Message.Length))}";
            }
        }
    }
}
