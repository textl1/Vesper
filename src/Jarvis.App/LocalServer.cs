using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Threading;
using System.Windows.Forms;
using Jarvis.Core.Ai;
using Jarvis.Core.Audio;
using Jarvis.Core.Commands;
using Jarvis.Core.Features;

namespace Jarvis.App
{
    /// <summary>
    /// Локальный сервер интерфейса на http://127.0.0.1:5000/: статика из папки www
    /// и все маршруты /api/* (включая /settings) — как в исходной версии на HttpListener.
    /// </summary>
    public sealed class LocalServer
    {
        private readonly PlusFeatures _plus;
        private readonly AiIntentClient _ai;
        private volatile bool _stop;

        // состояние новых маршрутов: данные (задачи/undo), таймеры/алерты, учёба, микрофон, погода
        private readonly object _dataLock = new();
        private readonly object _timerLock = new();
        private readonly List<MyTimer> _timers = new();
        private readonly List<object> _alerts = new();
        private int _tid;
        private DateTime? _studyEnd;
        private DateTime _studyStart;
        private int _studyMin;
        private readonly object _micLock = new();
        private JarvisMicrophone _micShared;
        private HttpClient _http;   // лениво, обычным методом GetHttp(): статический инициализатор HttpClient ронял инициализацию типа
        private string _weatherCity;
        private DateTime _weatherTill;
        private object _weatherCache;
        private readonly object _clipLock = new();
        private readonly object _ioLock = new();
        private JsonArray _clipItems;
        private bool _clipPause;
        private bool _clipLoaded;
        private bool _clipWatchStarted;
        private long _nidCounter;
        private string Nid() => $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Interlocked.Increment(ref _nidCounter)}";
        private static long NowUnix() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        private sealed class MyTimer
        {
            public int Id;
            public string Kind = "";
            public double At;   // unix-секунды (UTC)
            public string Text = "";
            public System.Threading.Timer T;
        }

        private static string HomeDir => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);   // свойство, а не статическое поле: нет падающего инициализатора
        private static string DataPath(string name) => Path.Combine(AppContext.BaseDirectory, name);

        public const string AppVersion = "1.0.1";   // второй запуск со старой версией убивает её и стартует заново

        // серверная история диалога (память последних реплик; панель может прислать свою в /api/command)
        private readonly object _histLock = new();
        private readonly List<ChatMsg> _hist = new();

        /// <summary>Второй запуск (POST /api/show): показать/раскрыть окно.</summary>
        public Action OnShow;

        public LocalServer(PlusFeatures plus, AiIntentClient ai)
        {
            _plus = plus;
            _ai = ai;
        }

        private HttpClient GetHttp() => _http ??= new HttpClient { Timeout = TimeSpan.FromSeconds(25) };

        private HttpListener _listener;

        public void Start()
        {
            StartClipWatch();
            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add("http://127.0.0.1:5000/");
                _listener.Start();
                Task.Run(ListenLoop);
            }
            catch { _listener = null; }
        }

        public void Stop()
        {
            _stop = true;
            try { _listener?.Stop(); } catch { }
            try { _listener?.Close(); } catch { }
        }

        private async Task ListenLoop()
        {
            while (!_stop && _listener != null)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { break; }
                _ = Task.Run(() => HandleHttp(ctx));
            }
        }

        private void HandleHttp(HttpListenerContext httpCtx)
        {
            try
            {
                var req = httpCtx.Request;
                string body = "";
                if (req.HasEntityBody)
                {
                    using var sr = new StreamReader(req.InputStream, Encoding.UTF8);
                    body = sr.ReadToEnd();
                }
                var result = Dispatch(req.HttpMethod, req.Url?.ToString() ?? "/", body);
                var resp = httpCtx.Response;
                resp.StatusCode = result.Status;
                resp.ContentType = result.ContentType;
                foreach (var h in result.Headers) resp.Headers[h.Key] = h.Value;
                resp.ContentLength64 = result.Body.Length;
                resp.OutputStream.Write(result.Body, 0, result.Body.Length);
                resp.OutputStream.Close();
            }
            catch { try { httpCtx.Response.Abort(); } catch { } }
        }

        /// <summary>Результат обработки одного запроса интерфейса (без сети).</summary>
        public sealed class DispatchResult
        {
            public int Status = 404;
            public string ContentType = "text/plain";
            public byte[] Body = Array.Empty<byte>();
            public List<KeyValuePair<string, string>> Headers = new();
            public string Reason => Status switch { 200 => "OK", 204 => "No Content", 400 => "Bad Request", 404 => "Not Found", _ => "Error" };
        }

        /// <summary>Обработка одного HTTP-запроса интерфейса: метод, URI (полный или путь с query), JSON-тело.</summary>
        public DispatchResult Dispatch(string method, string uri, string body)
        {
            string path = uri ?? "/", query = "";
            if (Uri.TryCreate(uri, UriKind.Absolute, out var u)) { path = u.AbsolutePath; query = u.Query.TrimStart('?'); }
            else
            {
                int qi = path.IndexOf('?');
                if (qi >= 0) { query = path[(qi + 1)..]; path = path[..qi]; }
            }
            var ctx = new Ctx(method ?? "GET", path, body ?? "", query);
            Route(ctx);
            return ctx.Resp.Snapshot();
        }

        private void Route(Ctx ctx)
        {
            ctx.Resp.Header("Access-Control-Allow-Origin", "*");
            ctx.Resp.Header("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
            ctx.Resp.Header("Access-Control-Allow-Headers", "Content-Type");
            if (ctx.Method == "OPTIONS") { ctx.Resp.Status(204); return; }

            if (ctx.Method == "GET")
            {
                switch (ctx.Path)
                {
                    case "/": case "/index.html": ServeIndex(ctx); return;
                    case "/jarvis-local.html": ServeLocal(ctx); return;
                    case "/settings": case "/settings.html": ServeFile(ctx, "settings.html"); return;   // страница «Настроек Веспера» (iframe в модалке)
                    case "/api/system": ctx.Resp.Json(SystemStats()); return;
                    case "/api/alerts": ctx.Resp.Json(new { alerts = PopAlerts() }); return;
                    case "/api/files": ctx.Resp.Json(ListFiles(QueryParam(ctx, "folder", "downloads"))); return;
                    case "/api/tasks": ctx.Resp.Json(new { tasks = LoadData()["tasks"] }); return;
                    case "/api/tasks.ics": TasksIcs(ctx); return;
                    case "/api/info": ctx.Resp.Json(new { llm = _ai.IsConfigured, model = _ai.Model, url = _ai.Url, ver = AppVersion }); return;
                    case "/api/settings": SettingsGet(ctx); return;
                    case "/api/memory": ctx.Resp.Json(_plus.RecallAll()); return;
                }
            }
            else if (ctx.Method == "POST")
            {
                var doc = Parse(ctx.Body);
                switch (ctx.Path)
                {
                    case "/api/command": Command(ctx, doc); return;
                    case "/api/search": ctx.Resp.Json(Search(doc)); return;
                    case "/api/tts": Tts(ctx, doc); return;
                    case "/api/tts/info": TtsInfo(ctx); return;
                    case "/api/study": StudyRoute(ctx, doc); return;
                    case "/api/memory": SaveMemory(ctx, doc); return;
                    case "/api/settings": SaveSettings(ctx, doc); return;
                    case "/api/settings/test": SettingsTest(ctx); return;
                    case "/api/mic/devices": ctx.Resp.Json(MicDevices()); return;
                    case "/api/mic/test": ctx.Resp.Json(MicTest(doc)); return;
                    case "/api/files/sort": FilesSort(ctx, doc); return;
                    case "/api/files/delete": FilesDelete(ctx, doc); return;
                    case "/api/files/undo": FilesUndo(ctx); return;
                    case "/api/tasks/add": TaskAdd(ctx, doc); return;
                    case "/api/tasks/toggle": TaskToggle(ctx, doc); return;
                    case "/api/tasks/delete": TaskDelete(ctx, doc); return;
                    case "/api/weather": ctx.Resp.Json(Weather(doc)); return;
                    case "/api/reminders": ctx.Resp.Json(Reminders(doc)); return;
                    case "/api/sysinfo": ctx.Resp.Json(SysInfo()); return;
                    case "/api/launchers": ctx.Resp.Json(Launchers(doc)); return;
                    case "/api/launch": ctx.Resp.Json(Launch(doc)); return;
                    case "/api/screen": ScreenAction(ctx, doc); return;
                    case "/api/clip": ctx.Resp.Json(ClipAction(doc)); return;
                    case "/api/mic/listen": ctx.Resp.Json(MicListen(doc)); return;
                    case "/api/mic/result": ctx.Resp.Json(MicResult(doc)); return;
                    case "/api/mic/cancel": ctx.Resp.Json(MicCancel(doc)); return;
                    case "/api/mic/info": ctx.Resp.Json(MicInfo()); return;
                    case "/api/mycmds": ctx.Resp.Json(Mycmds(doc)); return;
                    case "/api/cliphist": ctx.Resp.Json(CliphistApi(doc)); return;
                    case "/api/shelf": ctx.Resp.Json(ShelfApi(doc)); return;
                    case "/api/qnotes": ctx.Resp.Json(QnotesApi(doc)); return;
                    case "/api/pc": ctx.Resp.Json(PcApi(doc)); return;
                    case "/api/music": ctx.Resp.Json(MusicApi(doc)); return;
                    case "/api/show": try { OnShow?.Invoke(); } catch { } ctx.Resp.Json(new { ok = true }); return;
                }
            }
            ctx.Resp.Status(404);
            ctx.Resp.Text("not found", "text/plain");
        }

        private void ServeIndex(Ctx ctx) => ServeFile(ctx, "index.html");

        private void ServeLocal(Ctx ctx) => ServeFile(ctx, "jarvis-local.html");

        private void ServeFile(Ctx ctx, string name)
        {
            var p = Path.Combine(AppContext.BaseDirectory, "www", name);
            if (!File.Exists(p)) { ctx.Resp.Status(404); return; }
            // строго UTF-8: текст читаем как UTF-8 и отдаём байты UTF-8 с charset в Content-Type
            string text = File.ReadAllText(p, Encoding.UTF8);
            ctx.Resp.Send(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(text));
        }

        /// <summary>История из тела запроса (панель шлёт role "server" — это ассистент), последние 8 реплик.</summary>
        private static List<ChatMsg> ClientHistory(JsonDocument doc)
        {
            var outList = new List<ChatMsg>();
            try
            {
                if (!doc.RootElement.TryGetProperty("history", out var h) || h.ValueKind != JsonValueKind.Array) return outList;
                foreach (var el in h.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    string role = el.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : "";
                    string content = el.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
                    if (role == "server") role = "assistant";
                    if (role != "user" && role != "assistant") continue;
                    if (content.Length > 2000) content = content[..2000];
                    if (content.Trim().Length == 0) continue;
                    outList.Add(new ChatMsg(role, content));
                }
                if (outList.Count > 8) outList = outList.GetRange(outList.Count - 8, 8);
            }
            catch { }
            return outList;
        }

        private void PushHistory(string user, string assistant)
        {
            lock (_histLock)
            {
                _hist.Add(new ChatMsg("user", user));
                _hist.Add(new ChatMsg("assistant", assistant));
                while (_hist.Count > 16) _hist.RemoveAt(0);
            }
        }

        private void Command(Ctx ctx, JsonDocument doc)
        {
            string text = Str(doc, "command");
            if (string.IsNullOrWhiteSpace(text)) { ctx.Resp.Json(new { response = "Команда пуста, сэр." }); return; }
            string local = StudyCommand(text) ?? TimerCommand(text);   // учёба/таймеры — своим реестром, до CommandHandler
            if (local != null) { PushHistory(text, local); ctx.Resp.Json(new { response = local }); return; }
            bool panel = Bool(doc, "panel_focused", true);

            var history = ClientHistory(doc);          // панель прислала свою историю — ей и верим
            if (history.Count == 0)
                lock (_histLock) history = new List<ChatMsg>(_hist);

            string reply;
            try
            {
                reply = CommandHandler.Route(text, panel, history)   // локальные обработчики + NLU/чат через _ai внутри (с историей)
                     ?? "Не понял команду.";
            }
            catch (Exception e) { reply = "Не получилось выполнить команду: " + e.Message; }
            PushHistory(text, reply);
            ctx.Resp.Json(new { response = reply });
        }

        /// <summary>POST /api/tts: нейроголос Edge-TTS (mp3 base64) в приоритете; нет его — ok:false, панель говорит голосом Windows.</summary>
        private void Tts(Ctx ctx, JsonDocument doc)
        {
            string text = Str(doc, "text");
            double rate = 1.0;
            try
            {
                if (doc.RootElement.TryGetProperty("rate", out var r) && r.ValueKind == JsonValueKind.Number)
                    rate = r.GetDouble();
            }
            catch { }
            byte[]? mp3 = null;
            try { mp3 = _plus.EdgeSynth(text, rate); } catch { }
            if (mp3 != null && mp3.Length >= 500)
                ctx.Resp.Json(new { ok = true, mime = "audio/mpeg", audio = Convert.ToBase64String(mp3) });
            else
                ctx.Resp.Json(new { ok = false, error = "нейросетевой голос недоступен" });
        }

        private void TtsInfo(Ctx ctx)
        {
            var (enabled, voice, reason) = _plus.EdgeInfo();
            ctx.Resp.Json(enabled
                ? new { enabled = true, voice }
                : (object)new { enabled = false, reason });
        }

        private void SaveMemory(Ctx ctx, JsonDocument doc)
        {
            string key = Str(doc, "key"), value = Str(doc, "value");
            if (string.IsNullOrEmpty(key)) { ctx.Resp.Status(400); return; }
            _plus.Remember(key, value);
            ctx.Resp.Json(new { ok = true });
        }

        private static readonly (string Key, string Label, string Hint, string Def)[] Fields =
        {
            ("LLM_API_KEY", "Ключ нейросети (API key)", "https://console.groq.com/keys, ключ начинается с gsk_", ""),
            ("LLM_URL", "Адрес API нейросети", "для Groq оставьте как есть", "https://api.groq.com/openai/v1/chat/completions"),
            ("LLM_MODEL", "Модель", "например openai/gpt-oss-120b", "openai/gpt-oss-120b"),
            ("STT_API_KEY", "Ключ распознавания речи (голос)", "Groq, gsk_... Если пусто, голос использует ключ нейросети (когда это тоже Groq)", ""),
            ("STT_MODEL", "Модель распознавания речи", "для Groq: whisper-large-v3-turbo", "whisper-large-v3-turbo"),
            ("STT_URL", "Адрес распознавания речи", "для Groq оставьте как есть", "https://api.groq.com/openai/v1/audio/transcriptions"),
            ("VESPER_MIC_DEVICE", "Микрофон", "выберите из списка; «По умолчанию» = микрофон, выбранный в Windows", ""),
            ("VESPER_MIC_THRESHOLD", "Чувствительность микрофона", "порог громкости: меньше число = чувствительнее. Обычно 400; если Веспер вас не слышит, поставьте 150–250", "400"),
            ("LLM_PROXY", "Прокси для нейросети", "нужен, только если VPN работает через прокси, например http://127.0.0.1:10808", ""),
            ("SEARCH_PROXY", "Прокси для поиска", "обычно пусто", ""),
            ("VESPER_TTS", "Голос Веспера", "нейросетевой голос работает через интернет; если связи нет, Веспер сам говорит голосом Windows", "ru-RU-DmitryNeural"),
            ("VISION_MODEL", "Модель для «Что на экране?»", "нужна модель, которая понимает картинки", ""),
            ("VESPER_PIN", "Кодовое слово для опасных команд", "слово или цифры; чтобы убрать, впишите минус «-»", ""),
            ("VESPER_CITY", "Ваш город", "для погоды, например Москва", ""),
            ("TG_BOT_TOKEN", "Токен Telegram-бота", "от @BotFather, для управления с телефона", ""),
            ("TG_USER_ID", "Ваш Telegram id", "напишите боту /id", ""),
            ("TG_PROXY", "Прокси для Telegram", "если Telegram не открывается без VPN-прокси", ""),
        };

        private static readonly HashSet<string> SecretKeys = new(StringComparer.OrdinalIgnoreCase)
            { "LLM_API_KEY", "TG_BOT_TOKEN", "STT_API_KEY", "VESPER_PIN" };

        /// <summary>GET /api/settings (_settings_get): fields/nlu/data_dir/version/vault — формат страницы настроек и кнопки «Настройки» в панели.</summary>
        private void SettingsGet(Ctx ctx)
        {
            var d = SettingsStore.Load();
            var fields = Fields.Select(f =>
            {
                bool secret = SecretKeys.Contains(f.Key);
                string cur = d.TryGetValue(f.Key, out var v) ? v : "";
                return new
                {
                    key = f.Key, label = f.Label, hint = f.Hint, secret,
                    set = secret ? (bool?)(!string.IsNullOrEmpty(cur) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(f.Key))) : null,
                    value = secret ? null : (object)(string.IsNullOrEmpty(cur) ? f.Def : cur)
                };
            }).ToList();
            ctx.Resp.Json(new
            {
                fields,
                nlu = !(d.TryGetValue("__nlu", out var nlu) && nlu == "0"),
                data_dir = AppContext.BaseDirectory,
                version = "1.0.1",
                vault = true
            });
        }

        /// <summary>POST /api/settings (_settings_post): {values:{...}, nlu}. Пустой секрет = не менять, "-" = удалить.</summary>
        private void SaveSettings(Ctx ctx, JsonDocument doc)
        {
            var root = doc.RootElement;
            if (!root.TryGetProperty("values", out var vals) || vals.ValueKind != JsonValueKind.Object)
            {
                ctx.Resp.Json(new { ok = false, error = "нет данных" }, 400);
                return;
            }
            var src = vals;
            var d = SettingsStore.Load();
            foreach (var f in Fields)
            {
                if (!src.TryGetProperty(f.Key, out var e) || e.ValueKind != JsonValueKind.String) continue;
                string v = (e.GetString() ?? "").Trim();
                if (SecretKeys.Contains(f.Key) && v.Length == 0) continue;
                if (SecretKeys.Contains(f.Key) && v == "-") v = "";
                d[f.Key] = v;
            }
            bool nluVal = true;
            if (root.TryGetProperty("nlu", out var nlu) && (nlu.ValueKind == JsonValueKind.True || nlu.ValueKind == JsonValueKind.False))
                nluVal = nlu.ValueKind == JsonValueKind.True;
            d["__nlu"] = nluVal ? "1" : "0";
            SettingsStore.Save(d);
            ApplyKeys();
            _ai.Reconfigure(SettingsStore.Get("LLM_API_KEY"));
            ctx.Resp.Json(new { ok = true });
        }

        /// <summary>POST /api/settings/test (_settings_test): одна короткая просьба к нейросети.</summary>
        private void SettingsTest(Ctx ctx)
        {
            if (!_ai.IsConfigured)
            {
                ctx.Resp.Json(new { ok = false, text = "Ключ нейросети не задан. Впишите его выше и нажмите «Сохранить»." });
                return;
            }
            try
            {
                var sw = Stopwatch.StartNew();
                string ans = _ai.Resolve("Ответь одним словом: работаешь?") ?? "";
                sw.Stop();
                ctx.Resp.Json(ans.Length > 0
                    ? new { ok = true, text = $"Нейросеть отвечает ({sw.Elapsed.TotalSeconds:F1} с): {ans[..Math.Min(120, ans.Length)]}" }
                    : new { ok = false, text = "Нейросеть не ответила (проверьте ключ, адрес и модель)." });
            }
            catch (Exception e) { ctx.Resp.Json(new { ok = false, text = e.Message }); }
        }

        private void ConfigureMic(JarvisMicrophone m)
        {
            var d = SettingsStore.Load();
            string Get(string k) => d.TryGetValue(k, out var v) ? v : "";
            m.MicDevice = Get("VESPER_MIC_DEVICE"); m.LlmApiKey = Get("LLM_API_KEY");
            // безусловно: иначе при очистке STT-ключа у shared-микрофона остался бы прежний ключ
            m.SttApiKey = !string.IsNullOrWhiteSpace(Get("STT_API_KEY")) ? Get("STT_API_KEY") : Get("LLM_API_KEY");
            if (double.TryParse(Get("VESPER_MIC_THRESHOLD"), out var th) && th > 0) m.Threshold = th;
            if (!string.IsNullOrEmpty(Get("STT_URL"))) m.SttUrl = Get("STT_URL");
            if (!string.IsNullOrEmpty(Get("STT_MODEL"))) m.SttModel = Get("STT_MODEL");
            if (!string.IsNullOrEmpty(Get("LLM_URL"))) m.LlmUrl = Get("LLM_URL");
        }

        private JarvisMicrophone Mic() { var m = new JarvisMicrophone(); ConfigureMic(m); return m; }

        // один shared-экземпляр на listen/result/cancel: фоновые задания распознавания живут внутри него
        private JarvisMicrophone SharedMic()
        {
            lock (_micLock) { _micShared ??= new JarvisMicrophone(); ConfigureMic(_micShared); return _micShared; }
        }

        private static Dictionary<string, object> BodyDict(JsonDocument doc)
        {
            var body = new Dictionary<string, object>();
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return body;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String) body[p.Name] = p.Value.GetString();
                else if (p.Value.ValueKind == JsonValueKind.True) body[p.Name] = true;
                else if (p.Value.ValueKind == JsonValueKind.False) body[p.Name] = false;
                else if (p.Value.ValueKind == JsonValueKind.Number)
                    body[p.Name] = (p.Name == "sid" || p.Name == "job") ? p.Value.GetRawText() : (object)p.Value.GetDouble();
            }
            return body;
        }

        private object MicListen(JsonDocument doc) { try { return SharedMic().ApiListen(BodyDict(doc)); } catch (Exception e) { return new { error = "network", message = e.Message }; } }
        private object MicResult(JsonDocument doc) { try { return SharedMic().ApiResult(BodyDict(doc)); } catch (Exception e) { return new { error = "network", message = e.Message }; } }
        private object MicCancel(JsonDocument doc) { try { return SharedMic().ApiCancel(BodyDict(doc)); } catch (Exception e) { return new { ok = false, error = e.Message }; } }
        private object MicInfo() { try { return SharedMic().ApiInfo(); } catch (Exception e) { return new { error = e.Message }; } }

        private object MicDevices()
        {
            try { using var m = Mic(); return m.ApiDevices(); }
            catch (Exception e) { return new { devices = Array.Empty<string>(), error = e.Message }; }
        }

        private object MicTest(JsonDocument doc)
        {
            try
            {
                using var m = Mic();
                var body = new Dictionary<string, object>();
                if (Num(doc, "secs", out int secs)) body["secs"] = (double)secs;
                return m.ApiTest(body);
            }
            catch (Exception e) { return new { ok = false, message = e.Message }; }
        }

        private object Mycmds(JsonDocument doc)
        {
            var keys = _plus.RecallAll().Keys.ToList();
            string action = Str(doc, "action");
            if (action == "forget" && Num(doc, "i", out int i) && i >= 0 && i < keys.Count)
                _plus.Forget(keys[i]);
            if (action == "delete")   // забыть свою голосовую команду по фразе
            {
                string phrase = Str(doc, "phrase");
                ExtraCommands.DeleteUserCommand(phrase);
                if (keys.Contains(phrase)) _plus.Forget(phrase);
            }
            var mem = _plus.RecallAll();
            var cmds = ExtraCommands.UserCommandsList().Select(c => new
            {
                phrase = (c.Phrases != null && c.Phrases.Count > 0) ? c.Phrases[0] : (c.Phrase ?? ""),
                name = c.Name ?? "",
                steps = c.Steps != null ? c.Steps.Count : 0
            }).ToList();
            return new
            {
                commands = cmds,
                memory = mem.Select((kv, idx) => new { i = idx, text = kv.Value, t = "" }).ToList()
            };
        }

        /// <summary>Ключи из settings.json → переменные окружения (LLM/STT для Jarvis.Core).</summary>
        public static void ApplyKeys()
        {
            foreach (var kv in SettingsStore.Load())
            {
                if (IsSecret(kv.Key) && !string.IsNullOrEmpty(kv.Value))
                    Environment.SetEnvironmentVariable(kv.Key, kv.Value);
                // адрес/модель нейросети — не секреты, но AiIntentClient читает их из окружения:
                // без этого Reconfigure после «Сохранить» подхватил бы старые значения
                else if (kv.Key.Equals("LLM_URL", StringComparison.OrdinalIgnoreCase)
                      || kv.Key.Equals("LLM_MODEL", StringComparison.OrdinalIgnoreCase))
                    Environment.SetEnvironmentVariable(kv.Key,
                        string.IsNullOrWhiteSpace(kv.Value) ? null : kv.Value);
            }
        }

        private static bool IsSecret(string name) =>
            name.IndexOf("KEY", StringComparison.OrdinalIgnoreCase) >= 0 ||
            name.IndexOf("TOKEN", StringComparison.OrdinalIgnoreCase) >= 0 ||
            name.Equals("VESPER_PIN", StringComparison.OrdinalIgnoreCase);

        private JsonObject LoadData()
        {
            try
            {
                if (File.Exists(DataPath("jarvis-data.json")))
                {
                    var o = JsonNode.Parse(File.ReadAllText(DataPath("jarvis-data.json"))) as JsonObject;
                    if (o != null) { o["tasks"] ??= new JsonArray(); o["undo"] ??= new JsonArray(); return o; }
                }
            }
            catch { }
            return new JsonObject { ["tasks"] = new JsonArray(), ["undo"] = new JsonArray() };
        }

        private void SaveData(JsonObject d)
        {
            try
            {
                var tmp = DataPath("jarvis-data.json.tmp");
                File.WriteAllText(tmp, d.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                File.Copy(tmp, DataPath("jarvis-data.json"), true);
                File.Delete(tmp);
            }
            catch { }
        }

        private JsonArray LoadArray(string name)
        {
            try { return File.Exists(DataPath(name)) ? JsonNode.Parse(File.ReadAllText(DataPath(name))) as JsonArray ?? new JsonArray() : new JsonArray(); }
            catch { return new JsonArray(); }
        }

        private void SaveArray(string name, JsonArray a)
        {
            try { File.WriteAllText(DataPath(name), a.ToJsonString(new JsonSerializerOptions { WriteIndented = true })); }
            catch { }
        }

        private sealed class FileEntry
        {
            public string name { get; set; } = "";
            public string sub { get; set; } = "";
            public long size { get; set; }
            public long mtime { get; set; }
            public string cat { get; set; } = "";
        }

        private List<(string Id, string Name, string Path)> Folders()
        {
            string EnvOr(string envName, params string[] cands)
            {
                var e = Environment.GetEnvironmentVariable(envName);
                if (!string.IsNullOrEmpty(e)) return e;
                foreach (var c in cands) if (Directory.Exists(c)) return c;
                return cands[0];
            }
            string H(string s) => Path.Combine(HomeDir, s);
            return new List<(string, string, string)>
            {
                ("downloads", "Загрузки", EnvOr("VESPER_DOWNLOADS", H("Downloads"), H(Path.Combine("OneDrive", "Downloads")), H("Загрузки"))),
                ("documents", "Документы", EnvOr("VESPER_DOCUMENTS", H("Documents"), H(Path.Combine("OneDrive", "Documents")), H("Документы"))),
                ("desktop", "Рабочий стол", EnvOr("VESPER_DESKTOP", H("Desktop"), H(Path.Combine("OneDrive", "Desktop")), H("Рабочий стол"))),
            };
        }

        private string FolderPath(string fid)
        {
            var f = Folders().FirstOrDefault(x => x.Id == fid);
            if (f.Id == null) throw new ArgumentException("неизвестная папка");
            return f.Path;
        }

        private string FolderName(string fid) => Folders().FirstOrDefault(x => x.Id == fid).Name ?? fid;

        private static readonly (string Cat, string[] Exts)[] Categories =
        {
            ("Изображения", new[] { "jpg", "jpeg", "png", "gif", "webp", "bmp", "svg", "heic", "tiff", "ico" }),
            ("Видео", new[] { "mp4", "mkv", "avi", "mov", "wmv", "webm", "flv" }),
            ("Аудио", new[] { "mp3", "wav", "flac", "ogg", "m4a", "aac" }),
            ("Документы", new[] { "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "md", "rtf", "odt", "ods", "csv" }),
            ("Архивы", new[] { "zip", "rar", "7z", "tar", "gz", "iso" }),
            ("Программы", new[] { "exe", "msi", "apk", "dmg" }),
        };

        private static readonly string[] CatNames = Categories.Select(c => c.Cat).Concat(new[] { "Прочее" }).ToArray();

        private static string CategoryOf(string name)
        {
            string ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
            foreach (var c in Categories) if (c.Exts.Contains(ext)) return c.Cat;
            return "Прочее";
        }

        private static bool SkippedFile(string name)
        {
            string n = name.ToLowerInvariant();
            string ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
            return n == "desktop.ini" || n == "thumbs.db" || n == ".ds_store" || n.StartsWith(".") || n.StartsWith("~$")
                || new[] { "lnk", "url", "crdownload", "part", "partial", "tmp" }.Contains(ext);
        }

        private static List<FileEntry> FilesIn(string root, string sub = "")
        {
            var list = new List<FileEntry>();
            try
            {
                var dir = new DirectoryInfo(sub.Length > 0 ? Path.Combine(root, sub) : root);
                if (!dir.Exists) return list;
                foreach (var f in dir.EnumerateFiles().OrderBy(f => f.Name.ToLowerInvariant()))
                {
                    if (SkippedFile(f.Name)) continue;
                    list.Add(new FileEntry
                    {
                        name = f.Name,
                        sub = sub,
                        size = f.Length,
                        mtime = new DateTimeOffset(f.LastWriteTime).ToUnixTimeSeconds(),
                        cat = CategoryOf(f.Name)
                    });
                }
            }
            catch { }
            return list;
        }

        private object ListFiles(string fid)
        {
            var defs = Folders();
            var folders = defs.Select(d =>
            {
                long size = 0; int count = 0;
                foreach (var f in FilesIn(d.Path)) { count++; size += f.size; }
                foreach (var cat in CatNames)
                {
                    foreach (var f in FilesIn(d.Path, cat)) { count++; size += f.size; }
                }
                return new { id = d.Id, name = d.Name, path = d.Path, exists = Directory.Exists(d.Path), count, size };
            }).ToList();

            string label = null;
            lock (_dataLock)
            {
                var undo = LoadData()["undo"].AsArray();
                if (undo.Count > 0) label = undo[undo.Count - 1]["label"]?.GetValue<string>();
            }

            if (!defs.Any(d => d.Id == fid))
                return new { folder = fid, folders, files = new List<FileEntry>(), truncated = false, undo = label, error = "неизвестная папка" };

            string root = FolderPath(fid);
            var all = FilesIn(root);
            foreach (var cat in CatNames) all.AddRange(FilesIn(root, cat));
            return new { folder = fid, folders, files = all.Take(500).ToList(), truncated = all.Count > 500, undo = label };
        }

        private List<(string Name, string Cat, string Src, string Dst)> PlanSort(string fid)
        {
            string root = FolderPath(fid);
            if (!Directory.Exists(root)) throw new ArgumentException("папка не найдена");
            var moves = new List<(string, string, string, string)>();
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string Unique(string dst)
            {
                if (!File.Exists(dst) && !taken.Contains(dst)) return dst;
                for (int i = 1; ; i++)
                {
                    var c = Path.Combine(Path.GetDirectoryName(dst), $"{Path.GetFileNameWithoutExtension(dst)} ({i}){Path.GetExtension(dst)}");
                    if (!File.Exists(c) && !taken.Contains(c)) return c;
                }
            }
            foreach (var f in FilesIn(root))
            {
                string dst = Unique(Path.Combine(root, f.cat, f.name));
                taken.Add(dst);
                moves.Add((f.name, f.cat, Path.Combine(root, f.name), dst));
            }
            return moves;
        }

        private void PushUndo(string label, List<(string Src, string Dst)> moves)
        {
            lock (_dataLock)
            {
                var d = LoadData();
                var arr = d["undo"].AsArray();
                var batch = new JsonObject
                {
                    ["id"] = Guid.NewGuid().ToString("N")[..8],
                    ["label"] = label,
                    ["time"] = DateTime.Now.ToString("s"),
                    ["moves"] = new JsonArray(moves.Select(m => (JsonNode)new JsonObject { ["src"] = m.Src, ["dst"] = m.Dst }).ToArray())
                };
                arr.Add(batch);
                while (arr.Count > 10) arr.RemoveAt(0);
                SaveData(d);
            }
        }

        private void FilesSort(Ctx ctx, JsonDocument doc)
        {
            string fid = Str(doc, "folder");
            if (string.IsNullOrEmpty(fid)) fid = "downloads";
            try
            {
                var moves = PlanSort(fid);
                if (!Bool(doc, "apply", false))
                {
                    ctx.Resp.Json(new { folder = fid, moves = moves.Select(m => new { name = m.Name, cat = m.Cat, src = m.Src, dst = m.Dst }).ToList() });
                    return;
                }
                var done = new List<(string Name, string Cat, string Src, string Dst)>();
                var errors = new List<string>();
                foreach (var m in moves)
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(m.Dst));
                        File.Move(m.Src, m.Dst);
                        done.Add(m);
                    }
                    catch (Exception e) { errors.Add($"{m.Name}: {e.Message}"); }
                }
                if (done.Count > 0) PushUndo($"сортировка «{FolderName(fid)}»", done.Select(m => (m.Src, m.Dst)).ToList());
                ctx.Resp.Json(new { folder = fid, moved = done.Select(m => new { name = m.Name, cat = m.Cat }).ToList(), errors });
            }
            catch (Exception e) { ctx.Resp.Json(new { error = e.Message }, 400); }
        }

        private void FilesDelete(Ctx ctx, JsonDocument doc)
        {
            string fid = Str(doc, "folder");
            if (string.IsNullOrEmpty(fid)) fid = "downloads";
            string name = Path.GetFileName(Str(doc, "name"));
            string sub = Str(doc, "sub");
            try
            {
                if (sub.Length > 0 && !CatNames.Contains(sub)) throw new ArgumentException("недопустимая подпапка");
                string root = FolderPath(fid);
                string baseDir = Path.GetFullPath(sub.Length > 0 ? Path.Combine(root, sub) : root);
                string p = Path.GetFullPath(Path.Combine(baseDir, name));
                if (!File.Exists(p) || Path.GetDirectoryName(p) != baseDir) throw new ArgumentException("файл не найден");
                string trash = Path.Combine(HomeDir, "Vesper_Trash");
                Directory.CreateDirectory(trash);
                string dst = Path.Combine(trash, name);
                for (int i = 1; File.Exists(dst); i++)
                    dst = Path.Combine(trash, $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
                File.Move(p, dst);
                PushUndo($"удаление {name}", new List<(string, string)> { (p, dst) });
                ctx.Resp.Json(new { deleted = name, trash = dst });
            }
            catch (Exception e) { ctx.Resp.Json(new { error = e.Message }, 400); }
        }

        private void FilesUndo(Ctx ctx)
        {
            JsonObject batch;
            lock (_dataLock)
            {
                var d = LoadData();
                var arr = d["undo"].AsArray();
                if (arr.Count == 0) { ctx.Resp.Json(new { error = "отменять нечего" }, 400); return; }
                batch = arr[arr.Count - 1].AsObject();
                arr.RemoveAt(arr.Count - 1);
                SaveData(d);
            }
            int restored = 0, skipped = 0;
            var moves = batch["moves"].AsArray().Select(m => m.AsObject()).Reverse().ToList();
            foreach (var m in moves)
            {
                string src = m["src"].GetValue<string>();
                string dst = m["dst"].GetValue<string>();
                try
                {
                    if (File.Exists(dst) && !File.Exists(src))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(src));
                        File.Move(dst, src);
                        restored++;
                        try
                        {
                            string par = Path.GetDirectoryName(dst);
                            if (CatNames.Contains(Path.GetFileName(par)) && !Directory.EnumerateFileSystemEntries(par).Any())
                                Directory.Delete(par);
                        }
                        catch { }
                        continue;
                    }
                }
                catch { }
                skipped++;
            }
            ctx.Resp.Json(new { label = batch["label"]?.GetValue<string>() ?? "", restored, skipped });
        }

        private static bool ValidDue(string s, out string due)
        {
            due = "";
            if (string.IsNullOrWhiteSpace(s)) return true;
            if (DateTime.TryParseExact(s.Trim(), new[] { "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm" },
                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dt))
            {
                due = dt.ToString("yyyy-MM-ddTHH:mm");
                return true;
            }
            return false;
        }

        private void TaskAdd(Ctx ctx, JsonDocument doc)
        {
            string text = Str(doc, "text").Trim();
            if (text.Length == 0) { ctx.Resp.Json(new { error = "пустая задача" }, 400); return; }
            if (!ValidDue(Str(doc, "due"), out var due)) { ctx.Resp.Json(new { error = "некорректная дата, нужен формат ГГГГ-ММ-ДДTЧЧ:ММ" }, 400); return; }
            var task = new JsonObject
            {
                ["id"] = Guid.NewGuid().ToString("N")[..8],
                ["text"] = text.Length > 300 ? text[..300] : text,
                ["due"] = due,
                ["done"] = false,
                ["created"] = DateTime.Now.ToString("s")
            };
            lock (_dataLock)
            {
                var d = LoadData();
                d["tasks"].AsArray().Insert(0, task);
                SaveData(d);
            }
            ctx.Resp.Json(new { task });
        }

        private void TaskToggle(Ctx ctx, JsonDocument doc)
        {
            string id = Str(doc, "id");
            JsonObject found = null;
            lock (_dataLock)
            {
                var d = LoadData();
                foreach (var n in d["tasks"].AsArray())
                {
                    var o = n.AsObject();
                    if (o["id"]?.GetValue<string>() == id)
                    {
                        o["done"] = !(o["done"]?.GetValue<bool>() ?? false);
                        found = o;
                        break;
                    }
                }
                if (found != null) SaveData(d);
            }
            if (found == null) { ctx.Resp.Json(new { error = "задача не найдена" }, 400); return; }
            ctx.Resp.Json(new { task = found });
        }

        private void TaskDelete(Ctx ctx, JsonDocument doc)
        {
            string id = Str(doc, "id");
            bool removed = false;
            lock (_dataLock)
            {
                var d = LoadData();
                var arr = d["tasks"].AsArray();
                for (int i = arr.Count - 1; i >= 0; i--)
                    if (arr[i]["id"]?.GetValue<string>() == id) { arr.RemoveAt(i); removed = true; }
                if (removed) SaveData(d);
            }
            if (!removed) { ctx.Resp.Json(new { error = "задача не найдена" }, 400); return; }
            ctx.Resp.Json(new { ok = true });
        }

        private void TasksIcs(Ctx ctx)
        {
            static string Esc(string s) => s.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace("\n", "\\n");
            var lines = new List<string> { "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//Vesper//Tasks//RU", "CALSCALE:GREGORIAN" };
            string now = DateTime.UtcNow.ToString("yyyyMMddTHHmmssZ");
            lock (_dataLock)
            {
                foreach (var n in LoadData()["tasks"].AsArray())
                {
                    var o = n.AsObject();
                    string due = o["due"]?.GetValue<string>() ?? "";
                    bool done = o["done"]?.GetValue<bool>() ?? false;
                    if (due.Length == 0 || done) continue;
                    if (!DateTime.TryParseExact(due, "yyyy-MM-ddTHH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var start)) continue;
                    var end = start.AddMinutes(30);
                    lines.Add("BEGIN:VEVENT");
                    lines.Add("UID:" + (o["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N")[..8]) + "@jarvis");
                    lines.Add("DTSTAMP:" + now);
                    lines.Add("DTSTART:" + start.ToString("yyyyMMddTHHmmss"));
                    lines.Add("DTEND:" + end.ToString("yyyyMMddTHHmmss"));
                    lines.Add("SUMMARY:" + Esc(o["text"]?.GetValue<string>() ?? ""));
                    lines.Add("END:VEVENT");
                }
            }
            lines.Add("END:VCALENDAR");
            ctx.Resp.Header("Content-Disposition", "attachment; filename=\"jarvis-tasks.ics\"");
            ctx.Resp.Send(200, "text/calendar; charset=utf-8", Encoding.UTF8.GetBytes(string.Join("\r\n", lines) + "\r\n"));
        }

        // Счётчики создаются лениво в EnsureCpuCounters() обычным методом под try/catch:
        // статическое поле PerformanceCounter падало в TypeInitializationException всего класса LocalServer.
        private readonly object _cpuLock = new();
        private PerformanceCounter _cpuTotal;
        private PerformanceCounter[] _cpuCores = Array.Empty<PerformanceCounter>();
        private bool _cpuInitTried;
        private double _cpuVal;
        private double[] _coresVal = Array.Empty<double>();
        private DateTime _cpuAt = DateTime.MinValue;

        private void EnsureCpuCounters()
        {
            if (_cpuInitTried) return;
            _cpuInitTried = true;
            try
            {
                _cpuTotal = new PerformanceCounter("% Processor Time", "_Total");
                _cpuTotal.NextValue();   // прайминг: первое чтение всегда 0
                var list = new List<PerformanceCounter>();
                try
                {
                    var cat = new PerformanceCounterCategory("% Processor Time");
                    foreach (var n in cat.GetInstanceNames().Where(x => x.All(char.IsDigit)))
                    {
                        var c = new PerformanceCounter("% Processor Time", "_Total", n);
                        c.NextValue();
                        list.Add(c);
                    }
                }
                catch { }
                _cpuCores = list.ToArray();
            }
            catch { _cpuTotal = null; _cpuCores = Array.Empty<PerformanceCounter>(); }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemInfo
        {
            public uint Length; public uint MemoryLoad;
            public ulong TotalPhys; public ulong AvailPhys;
            public ulong TotalPageFile; public ulong AvailPageFile;
            public ulong TotalVirtual; public ulong AvailVirtual; public ulong AvailExtendedVirtual;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GlobalMemoryStatusEx(ref MemInfo lpBuffer);

        private object SystemStats()
        {
            if ((DateTime.UtcNow - _cpuAt).TotalMilliseconds > 900)
            {
                lock (_cpuLock)
                {
                    if ((DateTime.UtcNow - _cpuAt).TotalMilliseconds > 900)
                    {
                        EnsureCpuCounters();
                        if (_cpuTotal != null)
                        {
                            try
                            {
                                Thread.Sleep(120);
                                _cpuVal = Math.Clamp(_cpuTotal.NextValue(), 0, 100);
                                _coresVal = _cpuCores.Select(c => Math.Round(Math.Clamp(c.NextValue(), 0, 100), 1)).ToArray();
                            }
                            catch { }
                        }
                        _cpuAt = DateTime.UtcNow;
                    }
                }
            }
            var mem = new MemInfo { Length = (uint)Marshal.SizeOf<MemInfo>() };
            GlobalMemoryStatusEx(ref mem);
            double totalGb = mem.TotalPhys / 1073741824.0;
            double usedGb = (mem.TotalPhys - mem.AvailPhys) / 1073741824.0;
            var cores = _coresVal.Length > 0 ? _coresVal : Enumerable.Repeat(Math.Round(_cpuVal, 1), Environment.ProcessorCount).ToArray();
            return new
            {
                cpu = Math.Round(_cpuVal, 1),
                ram = Math.Round((double)mem.MemoryLoad, 1),
                ram_used_gb = Math.Round(usedGb, 2),
                ram_total_gb = Math.Round(totalGb, 2),
                cores,
                status = "Online"
            };
        }

        private object SysInfo()
        {
            var outp = new Dictionary<string, object>();
            try
            {
                string root = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") + "\\";
                var drive = new DriveInfo(root);
                if (drive.IsReady && drive.TotalSize > 0)
                {
                    double pct = 100.0 * (1 - (double)drive.AvailableFreeSpace / drive.TotalSize);
                    outp["disk"] = new { pct = Math.Round(pct, 1), free_gb = Math.Round(drive.AvailableFreeSpace / 1073741824.0) };
                }
            }
            catch { }
            object battery = null;
            try
            {
                var ps = SystemInformation.PowerStatus;
                if (ps.BatteryLifePercent >= 0)
                    battery = new { pct = Math.Round(ps.BatteryLifePercent * 100, 1), plugged = ps.PowerLineStatus == PowerLineStatus.Online };
            }
            catch { }
            outp["battery"] = battery;
            try { outp["uptime_h"] = Math.Round(Environment.TickCount64 / 3600000.0, 1); } catch { }
            var procs = new List<(string Name, long Bytes)>();
            try
            {
                foreach (var g in Process.GetProcesses().GroupBy(p => p.ProcessName))
                {
                    long sum = 0;
                    foreach (var p in g) { try { sum += p.WorkingSet64; } catch { } }
                    procs.Add((g.Key, sum));   // ProcessName без .exe — как в Python (n[:-4] if endswith .exe)
                    foreach (var p in g) p.Dispose();
                }
            }
            catch { }
            outp["procs"] = procs.OrderByDescending(x => x.Bytes).Take(7)
                .Select(x => new { name = x.Name, mb = Math.Round(x.Bytes / 1048576.0) }).ToList();
            return outp;
        }

        private static double UnixNow() => (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;

        private void FireTimer(int id)
        {
            MyTimer t = null;
            lock (_timerLock)
            {
                t = _timers.FirstOrDefault(x => x.Id == id);
                if (t != null)
                {
                    _timers.Remove(t);
                    _alerts.Add(new { text = t.Text, kind = t.Kind, at = (long)DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
                }
            }
            if (t != null) { try { _plus.Speak(t.Text); } catch { } }
        }

        private MyTimer AddMyTimer(string kind, double seconds, string text)
        {
            int id = Interlocked.Increment(ref _tid);
            var t = new MyTimer { Id = id, Kind = kind, At = UnixNow() + seconds, Text = text };
            t.T = new System.Threading.Timer(_ => FireTimer(id), null,
                TimeSpan.FromMilliseconds(Math.Max(seconds, 0.5) * 1000), Timeout.InfiniteTimeSpan);
            lock (_timerLock) _timers.Add(t);
            return t;
        }

        private int CancelKind(string kind)
        {
            int n = 0;
            lock (_timerLock)
            {
                for (int i = _timers.Count - 1; i >= 0; i--)
                    if (_timers[i].Kind == kind) { _timers[i].T?.Dispose(); _timers.RemoveAt(i); n++; }
            }
            return n;
        }

        private object[] PopAlerts()
        {
            lock (_timerLock) { var a = _alerts.ToArray(); _alerts.Clear(); return a; }
        }

        private object Reminders(JsonDocument doc)
        {
            string action = Str(doc, "action");
            if (action == "cancel")
            {
                if (Num(doc, "id", out int id))
                {
                    lock (_timerLock)
                    {
                        var t = _timers.FirstOrDefault(x => x.Id == id);
                        if (t != null) { t.T?.Dispose(); _timers.Remove(t); }
                    }
                }
                if (Num(doc, "rec", out int ri))
                {
                    var rec = LoadArray("jarvis-reminders.json");
                    if (ri >= 0 && ri < rec.Count) { rec.RemoveAt(ri); SaveArray("jarvis-reminders.json", rec); }
                }
            }
            double now = UnixNow();
            List<MyTimer> act;
            lock (_timerLock) act = _timers.OrderBy(x => x.At).ToList();
            var timers = act.Select(t => new
            {
                id = t.Id,
                kind = t.Kind,
                left = (int)Math.Max(0, t.At - now),
                at = DateTimeOffset.FromUnixTimeSeconds((long)t.At).ToLocalTime().ToString("HH:mm"),
                text = t.Text
            }).ToList();
            var recurring = LoadArray("jarvis-reminders.json")
                .Select((n, i) => new
                {
                    i,
                    when = n["when"]?.GetValue<string>() ?? "каждый день",
                    time = n["time"]?.GetValue<string>() ?? "",
                    text = n["text"]?.GetValue<string>() ?? ""
                }).ToList();
            return new { timers, recurring };
        }

        private static double UntilTime(int h, int m)
        {
            var now = DateTime.Now;
            var dt = new DateTime(now.Year, now.Month, now.Day, h, m, 0);
            if (dt <= now) dt = dt.AddDays(1);
            return (dt - now).TotalSeconds;
        }

        private static double DurationSecs(string n, string unit)
        {
            double v = double.Parse(n, System.Globalization.CultureInfo.InvariantCulture);
            if (unit.StartsWith("час") || unit == "ч") return v * 3600;
            if (unit.StartsWith("сек")) return v;
            return v * 60;
        }

        private static string DurLabel(double secs)
        {
            if (secs % 3600 == 0 && secs >= 3600) return $"{secs / 3600:0} ч";
            if (secs % 60 == 0) return $"{secs / 60:0} мин";
            return $"{secs:0} сек";
        }

        private string TimerCommand(string text)
        {
            string t = text.Trim();
            const RegexOptions I = RegexOptions.IgnoreCase;

            var mr = Regex.Match(t, @"напоминай\s+каждый\s+день\s+в\s+(\d{1,2})[:.](\d{2})\s+(.+)", I);
            if (mr.Success)
            {
                string time = $"{int.Parse(mr.Groups[1].Value):D2}:{int.Parse(mr.Groups[2].Value):D2}";
                var rec = LoadArray("jarvis-reminders.json");
                rec.Add(new JsonObject { ["when"] = "каждый день", ["time"] = time, ["text"] = mr.Groups[3].Value.Trim() });
                SaveArray("jarvis-reminders.json", rec);
                return $"Буду напоминать каждый день в {time}: {mr.Groups[3].Value.Trim()}";
            }
            var mr2 = Regex.Match(t, @"напоминай\s+каждый\s+день\s+в\s+(\d{1,2})\s+(?:час|часа)\s+(.+)", I);
            if (mr2.Success)
            {
                string time = $"{int.Parse(mr2.Groups[1].Value):D2}:00";
                var rec = LoadArray("jarvis-reminders.json");
                rec.Add(new JsonObject { ["when"] = "каждый день", ["time"] = time, ["text"] = mr2.Groups[2].Value.Trim() });
                SaveArray("jarvis-reminders.json", rec);
                return $"Буду напоминать каждый день в {time}: {mr2.Groups[2].Value.Trim()}";
            }

            if (Regex.IsMatch(t, @"^(отмени|убери|выключи|стоп)\s+(таймер|будильник|напоминани)", I))
            {
                string kind = t.IndexOf("будильник", StringComparison.OrdinalIgnoreCase) >= 0 ? "alarm"
                    : t.IndexOf("напоминани", StringComparison.OrdinalIgnoreCase) >= 0 ? "reminder" : "timer";
                int n = CancelKind(kind);
                return n > 0 ? $"Отменил: {n}." : "Активных такого типа нет.";
            }

            var ma = Regex.Match(t, @"будильник\s+на\s+(\d{1,2})[:.](\d{2})", I);
            if (ma.Success)
            {
                int h = int.Parse(ma.Groups[1].Value), m = int.Parse(ma.Groups[2].Value);
                AddMyTimer("alarm", UntilTime(h, m), $"Будильник на {h:D2}:{m:D2}");
                return $"Будильник на {h:D2}:{m:D2} поставлен.";
            }

            var mt = Regex.Match(t, @"таймер\s+на\s+(\d+)\s*(секунд|минут|минуты|мин|час|часа|ч)\b\s*(?:напомни\s+)?(.*)", I);
            if (mt.Success)
            {
                double secs = DurationSecs(mt.Groups[1].Value, mt.Groups[2].Value.ToLowerInvariant());
                string label = DurLabel(secs);
                string user = mt.Groups[3].Value.Trim();
                AddMyTimer("timer", secs, $"Таймер на {label} закончился" + (user.Length > 0 ? ": " + user : ""));
                return $"Таймер на {label} поставлен.";
            }

            var mk = Regex.Match(t, @"напомни\s+через\s+(\d+)\s*(секунд|минут|минуты|мин|час|часа)\s+(.+)", I);
            if (mk.Success)
            {
                double secs = DurationSecs(mk.Groups[1].Value, mk.Groups[2].Value.ToLowerInvariant());
                string rest = mk.Groups[3].Value.Trim();
                AddMyTimer("reminder", secs, rest);
                return $"Напомню через {DurLabel(secs)}: {rest}";
            }

            var mv = Regex.Match(t, @"напомни\s+в\s+(\d{1,2})[:.](\d{2})\s+(.+)", I);
            if (mv.Success)
            {
                int h = int.Parse(mv.Groups[1].Value), m = int.Parse(mv.Groups[2].Value);
                string rest = mv.Groups[3].Value.Trim();
                AddMyTimer("reminder", UntilTime(h, m), rest);
                return $"Напомню в {h:D2}:{m:D2}: {rest}";
            }
            return null;
        }

        private void StartStudy(int mins)
        {
            foreach (var name in new[] { "steam", "discord" })
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        try { p.Kill(); } catch { }
                        p.Dispose();
                    }
                }
                catch { }
            }
            _studyStart = DateTime.Now;
            _studyMin = mins;
            _studyEnd = _studyStart.AddMinutes(mins);
            lock (_timerLock)
            {
                var log = LoadArray("jarvis-study.json");
                while (log.Count > 300) log.RemoveAt(0);
                log.Add(new JsonObject
                {
                    ["date"] = _studyStart.ToString("yyyy-MM-dd"),
                    ["start"] = _studyStart.ToString("HH:mm"),
                    ["min"] = mins,
                    ["result"] = ""
                });
                SaveArray("jarvis-study.json", log);
            }
            _plus.StartStudyTimer(mins, () =>
            {
                string txt = $"Время учёбы вышло: {mins} мин. Сделайте перерыв на пять минут.";
                lock (_timerLock) _alerts.Add(new { text = txt, kind = "study", at = (long)DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
                try { _plus.Speak(txt); } catch { }
                AddMyTimer("study", 300, "Перерыв закончился. Что получилось? Скажите «итог» и пару слов.");
            });
        }

        private string StudyCommand(string text)
        {
            string t = text.Trim();
            const RegexOptions I = RegexOptions.IgnoreCase;

            var mi = Regex.Match(t, @"^итог:\s*(.+)", I);
            if (mi.Success)
            {
                lock (_timerLock)
                {
                    var log = LoadArray("jarvis-study.json");
                    if (log.Count > 0) { log[log.Count - 1].AsObject()["result"] = mi.Groups[1].Value.Trim(); SaveArray("jarvis-study.json", log); }
                }
                return "Итог записан.";
            }

            if (Regex.IsMatch(t, @"^(стоп|отмени|закончи|заверши|выключи|останови|хватит)\s+(режим\s+)?учёб", I)
                || Regex.IsMatch(t, @"^(я\s+)?(закончил|закончила)\s+учиться", I))
            {
                if (_studyEnd == null) return "Режим учёбы сейчас не включён.";
                int spent = Math.Max(1, (int)(DateTime.Now - _studyStart).TotalMinutes);
                _plus.StopStudyTimer();
                _studyEnd = null;
                return $"Учёба завершена. Сегодня вышло около {spent} мин.";
            }

            var ms = Regex.Match(t, @"(?:таймер\s+)?учёб\w*\s+на\s+(\d{1,3})\s*(?:мин|минут)", I);
            if (ms.Success)
            {
                int mins = int.Parse(ms.Groups[1].Value);
                StartStudy(mins);
                return $"Режим учёбы на {mins} мин включён. Мешающие программы закрыл.";
            }
            return null;
        }

        private object StudyState()
        {
            bool active = _studyEnd.HasValue && DateTime.Now < _studyEnd.Value;
            if (_studyEnd.HasValue && !active) _studyEnd = null;
            string today = DateTime.Now.ToString("yyyy-MM-dd");
            var todays = LoadArray("jarvis-study.json").Select(n => n.AsObject())
                .Where(o => o["date"]?.GetValue<string>() == today).ToList();
            int todayMin = todays.Sum(o => o["min"]?.GetValue<int>() ?? 0);
            var sessions = todays.TakeLast(6).Reverse().Select(o => new
            {
                date = o["date"]?.GetValue<string>() ?? "",
                start = o["start"]?.GetValue<string>() ?? "",
                min = o["min"]?.GetValue<int>() ?? 0,
                result = o["result"]?.GetValue<string>() ?? ""
            }).ToList();
            return new
            {
                active,
                left = active ? (int)(_studyEnd.Value - DateTime.Now).TotalSeconds : 0,
                min = active ? _studyMin : 0,
                today_min = todayMin,
                sessions,
                close = new[] { "steam", "discord" }
            };
        }

        private void StudyRoute(Ctx ctx, JsonDocument doc)
        {
            if (Num(doc, "minutes", out int mins) && mins > 0) StartStudy(mins);
            ctx.Resp.Json(StudyState());
        }

        private static string WmoDesc(int code) => code switch
        {
            0 => "ясно", 1 => "преимущественно ясно", 2 => "переменная облачность", 3 => "пасмурно",
            45 => "туман", 48 => "туман с изморозью", 51 => "лёгкая морось", 53 => "морось", 55 => "сильная морось",
            56 => "ледяная морось", 57 => "ледяная морось", 61 => "небольшой дождь", 63 => "дождь", 65 => "сильный дождь",
            66 => "ледяной дождь", 67 => "ледяной дождь", 71 => "небольшой снег", 73 => "снег", 75 => "сильный снегопад",
            77 => "снежная крупа", 80 => "небольшие ливни", 81 => "ливни", 82 => "сильные ливни",
            85 => "снежные заряды", 86 => "сильные снежные заряды", 95 => "гроза", 96 => "гроза с градом",
            99 => "сильная гроза с градом", _ => ""
        };

        private object Weather(JsonDocument doc)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            string city = Str(doc, "city").Trim();
            if (city.Length == 0)
            {
                var stop = new HashSet<string> { "погода", "сегодня", "завтра", "послезавтра", "сейчас", "на", "будет", "какая", "какой", "и", "а", "скажи", "в" };
                city = string.Join(" ", Str(doc, "query").Split(' ').Where(w => !stop.Contains(w.ToLowerInvariant())).ToArray()).Trim();
            }
            if (city.Length == 0)
            {
                var d = SettingsStore.Load();
                city = d.TryGetValue("VESPER_CITY", out var c) && !string.IsNullOrEmpty(c) ? c : Environment.GetEnvironmentVariable("VESPER_CITY") ?? "";
            }
            if (string.IsNullOrWhiteSpace(city)) city = "Москва";

            bool force = Bool(doc, "force", false);
            lock (_timerLock)
            {
                if (!force && _weatherCache != null && _weatherCity == city && DateTime.Now < _weatherTill) return _weatherCache;
            }

            try
            {
                string geoUrl = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(city)}&count=1&language=ru&format=json";
                using var geo = JsonDocument.Parse(GetHttp().GetStringAsync(geoUrl).GetAwaiter().GetResult());
                bool has = geo.RootElement.TryGetProperty("results", out var results);
                if (!has || results.ValueKind != JsonValueKind.Array || results.GetArrayLength() == 0)
                    return new { ok = false, error = "Не могу определить город. Укажите его в настройках, поле «Ваш город»." };
                var first = results[0];
                double lat = first.GetProperty("latitude").GetDouble();
                double lon = first.GetProperty("longitude").GetDouble();
                string name = first.TryGetProperty("name", out var nm) ? nm.GetString() ?? city : city;

                string url = $"https://api.open-meteo.com/v1/forecast?latitude={lat.ToString(inv)}&longitude={lon.ToString(inv)}&wind_speed_unit=ms"
                    + "&current=temperature_2m,apparent_temperature,relative_humidity_2m,pressure_msl,wind_speed_10m,wind_direction_10m,weather_code,precipitation"
                    + "&hourly=temperature_2m,weather_code"
                    + "&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_sum,precipitation_probability_max,sunrise,sunset,uv_index_max"
                    + "&timezone=auto&forecast_days=2";
                using var fc = JsonDocument.Parse(GetHttp().GetStringAsync(url).GetAwaiter().GetResult());
                var root = fc.RootElement;
                var cur = root.GetProperty("current");
                var daily = root.GetProperty("daily");
                var hourly = root.GetProperty("hourly");

                double D(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
                int I(JsonElement e, string k) => (int)Math.Round(D(e, k));
                int code = I(cur, "weather_code");

                string[] times = hourly.GetProperty("time").EnumerateArray().Select(e => e.GetString() ?? "").ToArray();
                string curTime = cur.TryGetProperty("time", out var ct) ? ct.GetString() ?? "" : "";
                string nowIso = curTime.Length >= 13 ? curTime[..13] : curTime;   // как в Python: cur.time[:13]
                int idx = Array.FindIndex(times, x => x.Length >= 13 && string.CompareOrdinal(x[..13], nowIso) >= 0);
                if (idx < 0) idx = 0;
                var hTemp = hourly.GetProperty("temperature_2m");
                var hCode = hourly.GetProperty("weather_code");
                var hours = new List<object>();
                for (int i = idx; i < Math.Min(idx + 12, times.Length); i++)
                    hours.Add(new { t = times[i].Length > 16 ? times[i][11..16] : "", temp = Math.Round(hTemp[i].GetDouble()), code = hCode[i].GetInt32() });
                string SunStr(int i, string k) { var s = daily.GetProperty(k)[i].GetString() ?? ""; return s.Length > 11 ? s[11..] : s; }

                var result = new
                {
                    ok = true,
                    city = name,
                    temp = Math.Round(D(cur, "temperature_2m")),
                    feels = Math.Round(D(cur, "apparent_temperature")),
                    code,
                    desc = WmoDesc(code),
                    hum = I(cur, "relative_humidity_2m"),
                    pressure = Math.Round(D(cur, "pressure_msl") * 0.750062),
                    wind = Math.Round(D(cur, "wind_speed_10m"), 1),
                    wind_dir = D(cur, "wind_direction_10m"),   // градусы числом, как в Python: фронт сам переводит в румб
                    precip = D(cur, "precipitation"),
                    precip_day = daily.GetProperty("precipitation_sum")[0].ValueKind == JsonValueKind.Number ? daily.GetProperty("precipitation_sum")[0].GetDouble() : 0,
                    rain_p = daily.GetProperty("precipitation_probability_max")[0].ValueKind == JsonValueKind.Number ? daily.GetProperty("precipitation_probability_max")[0].GetDouble() : 0,
                    lo = Math.Round(daily.GetProperty("temperature_2m_min")[0].GetDouble()),
                    hi = Math.Round(daily.GetProperty("temperature_2m_max")[0].GetDouble()),
                    sunrise = SunStr(0, "sunrise"),
                    sunset = SunStr(0, "sunset"),
                    uv = Math.Round(daily.GetProperty("uv_index_max")[0].GetDouble(), 1),
                    hourly = hours
                };
                lock (_timerLock) { _weatherCity = city; _weatherCache = result; _weatherTill = DateTime.Now.AddMinutes(10); }
                return result;
            }
            catch (Exception e)
            {
                return new { ok = false, error = $"Нет связи с сервисом прогноза ({e.GetType().Name})." };
            }
        }

        private static string CleanHtml(string s)
        {
            s = Regex.Replace(s, "<[^>]+>", " ");
            s = s.Replace("&nbsp;", " ").Replace("&amp;", "&").Replace("&lt;", "<").Replace("&gt;", ">")
                 .Replace("&quot;", "\"").Replace("&#39;", "'").Replace("&apos;", "'");
            s = Regex.Replace(s, @"&#(\d+);", m => ((char)int.Parse(m.Groups[1].Value)).ToString());
            return Regex.Replace(s, @"\s+", " ").Trim();
        }

        private static string DdgUrl(string href)
        {
            href = href.Replace("&amp;", "&");
            int ui = href.IndexOf("uddg=", StringComparison.Ordinal);
            if (ui >= 0)
            {
                string rest = href[(ui + 5)..];
                int amp = rest.IndexOf('&');
                if (amp >= 0) rest = rest[..amp];
                return Uri.UnescapeDataString(rest);
            }
            if (href.StartsWith("//")) return "https:" + href;
            return href;
        }

        private object Search(JsonDocument doc)
        {
            string q = Str(doc, "query").Trim();
            var empty = new List<object>();
            if (q.Length == 0)
                return new { query = q, title = "", summary = "", points = empty, quiz = empty, sources = empty, via = "", error = "Пустой запрос" };
            try
            {
                var list = new List<(string Url, string Title, string Snippet)>();
                string via = "";
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, "https://html.duckduckgo.com/html/");
                    req.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["q"] = q, ["kl"] = "ru-ru" });
                    req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/124 Safari/537.36");
                    string page = GetHttp().SendAsync(req).GetAwaiter().GetResult().Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    var chunks = page.Split(new[] { "result__a" }, StringSplitOptions.None);
                    for (int i = 1; i < chunks.Length && list.Count < 6; i++)
                    {
                        var m = Regex.Match(chunks[i], "href=\"([^\"]+)\"[^>]*>(.*?)</a>", RegexOptions.Singleline);
                        if (!m.Success) continue;
                        string url = DdgUrl(m.Groups[1].Value);
                        string title = CleanHtml(m.Groups[2].Value);
                        var ms = Regex.Match(chunks[i], "result__snippet[^>]*>(.*?)</a>", RegexOptions.Singleline);
                        string snip = ms.Success ? CleanHtml(ms.Groups[1].Value) : "";
                        if (url.StartsWith("http") && !url.Contains("duckduckgo.com") && title.Length > 0)
                            list.Add((url, title, snip));
                    }
                    if (list.Count > 0) via = "DuckDuckGo";
                }
                catch { }
                if (list.Count == 0)
                {
                    string wurl = $"https://ru.wikipedia.org/w/api.php?action=query&list=search&srsearch={Uri.EscapeDataString(q)}&format=json&srlimit=5";
                    using var wiki = JsonDocument.Parse(GetHttp().GetStringAsync(wurl).GetAwaiter().GetResult());
                    foreach (var item in wiki.RootElement.GetProperty("query").GetProperty("search").EnumerateArray())
                    {
                        string title = item.GetProperty("title").GetString() ?? q;
                        string snip = CleanHtml(item.GetProperty("snippet").GetString() ?? "");
                        list.Add(($"https://ru.wikipedia.org/wiki/{Uri.EscapeDataString(title.Replace(' ', '_'))}", title + " — Википедия", snip));
                    }
                    if (list.Count > 0) via = "Википедия";
                }
                var sources = list.Select(x => new { url = x.Url, title = x.Title, snippet = x.Snippet }).ToList();
                return new
                {
                    query = q,
                    title = list.Count > 0 ? list[0].Title : q,
                    summary = list.Count > 0 ? list[0].Snippet : "",
                    points = Array.Empty<string>(),
                    quiz = Array.Empty<object>(),
                    sources,
                    via = list.Count > 0 ? via : "",
                    error = list.Count > 0 ? "" : "Поиск не дал результатов: DuckDuckGo и Википедия недоступны или ничего не нашлось."
                };
            }
            catch (Exception e)
            {
                return new { query = q, title = q, summary = "", points = empty, quiz = empty, sources = empty, via = "", error = $"Поиск не удался ({e.GetType().Name}): {e.Message}" };
            }
        }

        private static string IconData(string path)
        {
            try
            {
                using var ico = Icon.ExtractAssociatedIcon(path);
                if (ico == null) return "";
                using var bmp = new Bitmap(32, 32);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawIcon(ico, new Rectangle(0, 0, 32, 32));
                }
                using var ms = new MemoryStream();
                bmp.Save(ms, ImageFormat.Png);
                return "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
            }
            catch { return ""; }
        }

        private object Launchers(JsonDocument doc)
        {
            var items = LoadArray("jarvis-launchers.json");
            string action = Str(doc, "action");
            if (action == "add")
            {
                string path = Str(doc, "path").Trim().Trim('"');
                string ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
                if (!new[] { "exe", "lnk", "bat", "cmd", "url", "com" }.Contains(ext))
                    return new { ok = false, error = $"Нужен файл программы (.exe, .lnk, .bat, .cmd, .url), а не «{ext}»", items };
                if (!File.Exists(path))
                    return new { ok = false, error = $"Файл не найден: {path}", items };
                if (items.Any(n => string.Equals(n["path"]?.GetValue<string>(), path, StringComparison.OrdinalIgnoreCase)))
                    return new { ok = false, error = "Эта программа уже в ряду", items };
                if (items.Count >= 12)
                    return new { ok = false, error = "В ряду максимум 12 значков", items };
                string name = Str(doc, "name").Trim();
                if (name.Length == 0) name = Path.GetFileNameWithoutExtension(path);
                if (name.Length > 40) name = name[..40];
                items.Add(new JsonObject
                {
                    ["id"] = Guid.NewGuid().ToString("N")[..8],
                    ["path"] = path,
                    ["name"] = name,
                    ["icon"] = IconData(path)
                });
                SaveArray("jarvis-launchers.json", items);
                return new { ok = true, items = LoadArray("jarvis-launchers.json") };
            }
            if (action == "remove")
            {
                string id = Str(doc, "id");
                for (int i = items.Count - 1; i >= 0; i--)
                    if (items[i]["id"]?.GetValue<string>() == id) items.RemoveAt(i);
                SaveArray("jarvis-launchers.json", items);
            }
            return new { ok = true, items };
        }

        private object Launch(JsonDocument doc)
        {
            string id = Str(doc, "id");
            var it = LoadArray("jarvis-launchers.json").Select(n => n.AsObject()).FirstOrDefault(o => o["id"]?.GetValue<string>() == id);
            if (it == null) return new { ok = false, error = "Значок не найден" };
            string path = it["path"]?.GetValue<string>() ?? "";
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return new { ok = true, name = it["name"]?.GetValue<string>() ?? path };
            }
            catch (Exception e) { return new { ok = false, error = e.Message }; }
        }

        private static void StaRun(Action act)
        {
            Exception err = null;
            var th = new Thread(() => { try { act(); } catch (Exception e) { err = e; } }) { IsBackground = true };
            th.SetApartmentState(ApartmentState.STA);
            th.Start();
            th.Join(TimeSpan.FromSeconds(30));
            if (err != null) throw err;
        }

        private static string PicsDir()
        {
            string d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Vesper");
            try { Directory.CreateDirectory(d); } catch { }
            return d;
        }

        private object ClipAction(JsonDocument doc)
        {
            string action = Str(doc, "action");
            try
            {
                if (action == "set")
                {
                    string setText = Str(doc, "text");
                    StaRun(() => Clipboard.SetText(setText));
                    return new { ok = true };
                }
                if (action == "open")
                {
                    string dir = PicsDir();
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
                    return new { ok = true };
                }
                string text = "";
                StaRun(() => { if (Clipboard.ContainsText()) text = Clipboard.GetText() ?? ""; });
                if (text.Length > 20000) text = text[..20000];
                return new { ok = true, text };
            }
            catch (Exception e) { return new { ok = false, error = e.Message }; }
        }

        private static Rectangle? SelectArea()
        {
            var bounds = Screen.PrimaryScreen?.Bounds;
            if (bounds == null) return null;
            Rectangle? result = null;
            var done = new ManualResetEventSlim(false);
            var th = new Thread(() =>
            {
                try
                {
                    using var shot = new Bitmap(bounds.Value.Width, bounds.Value.Height);
                    using (var g = Graphics.FromImage(shot)) g.CopyFromScreen(bounds.Value.Location, Point.Empty, bounds.Value.Size);
                    var form = new Form
                    {
                        FormBorderStyle = FormBorderStyle.None,
                        Bounds = bounds.Value,
                        TopMost = true,
                        ShowInTaskbar = false,
                        KeyPreview = true
                    };
                    Point start = Point.Empty;
                    bool dragging = false;
                    Rectangle sel = Rectangle.Empty;
                    var pb = new PictureBox { Dock = DockStyle.Fill, Image = shot, TabStop = false };
                    form.Controls.Add(pb);
                    pb.MouseDown += (s, e) =>
                    {
                        if (e.Button == MouseButtons.Left) { dragging = true; start = e.Location; sel = new Rectangle(start, new Size(0, 0)); pb.Invalidate(); }
                    };
                    pb.MouseMove += (s, e) =>
                    {
                        if (dragging)
                        {
                            sel = new Rectangle(Math.Min(start.X, e.X), Math.Min(start.Y, e.Y), Math.Abs(e.X - start.X), Math.Abs(e.Y - start.Y));
                            pb.Invalidate();
                        }
                    };
                    pb.MouseUp += (s, e) =>
                    {
                        if (!dragging) return;
                        dragging = false;
                        if (sel.Width >= 5 && sel.Height >= 5)
                            result = new Rectangle(bounds.Value.Location.X + sel.X, bounds.Value.Location.Y + sel.Y, sel.Width, sel.Height);
                        form.Close();
                    };
                    pb.Paint += (s, e) =>
                    {
                        if (sel.Width > 0 && sel.Height > 0)
                        {
                            using var fill = new SolidBrush(Color.FromArgb(70, 0, 200, 255));
                            e.Graphics.FillRectangle(fill, sel);
                            using var pen = new Pen(Color.FromArgb(0, 220, 255), 2);
                            e.Graphics.DrawRectangle(pen, sel);
                        }
                    };
                    form.KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) form.Close(); };
                    form.Shown += (s, e) => form.Activate();
                    Application.Run(form);
                }
                catch { result = null; }
                finally { done.Set(); }
            }) { IsBackground = true };
            th.SetApartmentState(ApartmentState.STA);
            th.Start();
            if (!done.Wait(TimeSpan.FromSeconds(185))) return null;
            return result;
        }

        private void ScreenAction(Ctx ctx, JsonDocument doc)
        {
            if (Bool(doc, "ocr", false))
            {
                ctx.Resp.Json(new { ok = false, error = "Распознавание текста не настроено: установите Tesseract OCR" });
                return;
            }
            bool area = Str(doc, "mode") == "area";
            Rectangle? rect = area ? SelectArea() : Screen.PrimaryScreen?.Bounds;
            if (rect == null || rect.Value.Width < 2 || rect.Value.Height < 2)
            {
                ctx.Resp.Json(new { ok = false, cancel = true });
                return;
            }
            try
            {
                using var bmp = new Bitmap(rect.Value.Width, rect.Value.Height);
                using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(rect.Value.Location, Point.Empty, rect.Value.Size);
                string dir = PicsDir();
                string name = $"jarvis_{DateTime.Now:yyyyMMdd-HHmmss}.png";
                string path = Path.Combine(dir, name);
                bmp.Save(path, ImageFormat.Png);
                try { StaRun(() => { var copy = new Bitmap(bmp); Clipboard.SetImage(copy); }); } catch { }
                var resp = new Dictionary<string, object> { ["ok"] = true, ["path"] = path, ["name"] = name };
                if (Bool(doc, "png", false))
                {
                    using var ms = new MemoryStream();
                    bmp.Save(ms, ImageFormat.Png);
                    byte[] bytes = ms.ToArray();
                    if (bytes.Length < 6_000_000) resp["png"] = Convert.ToBase64String(bytes);
                }
                ctx.Resp.Json(resp);
            }
            catch (Exception e) { ctx.Resp.Json(new { ok = false, error = e.Message }); }
        }

        [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
        [DllImport("user32.dll")] private static extern uint RegisterClipboardFormatW(string name);
        [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
        [DllImport("user32.dll")] private static extern bool LockWorkStation();
        [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, [MarshalAs(UnmanagedType.LPWStr)] string l, uint flags, uint timeout, out IntPtr result);

        private static string JStr(JsonNode n, string k) { try { return n?[k]?.GetValue<string>() ?? ""; } catch { return ""; } }
        private static bool JBool(JsonNode n, string k) { try { return n?[k]?.GetValue<bool>() ?? false; } catch { return false; } }
        private static long JLong(JsonNode n, string k) { try { return n?[k]?.GetValue<long>() ?? 0; } catch { return 0; } }

        private void EnsureClipLoaded()
        {
            if (_clipLoaded) return;
            _clipItems = new JsonArray(); _clipPause = false;
            try
            {
                if (File.Exists(DataPath("clip_history.json")))
                {
                    var o = JsonNode.Parse(File.ReadAllText(DataPath("clip_history.json"))) as JsonObject;
                    if (o != null)
                    {
                        if (o["items"] is JsonArray arr)
                            foreach (var i in arr) if (i is JsonObject io && !string.IsNullOrEmpty(JStr(io, "t"))) _clipItems.Add(io.DeepClone());
                        _clipPause = JBool(o, "pause");
                    }
                }
            }
            catch { }
            _clipLoaded = true;
        }

        private void SaveClipHist()
        {
            try { File.WriteAllText(DataPath("clip_history.json"), new JsonObject { ["items"] = _clipItems?.DeepClone(), ["pause"] = _clipPause }.ToJsonString(new JsonSerializerOptions { WriteIndented = true })); } catch { }
        }

        private void ClipAdd(string text)
        {
            if (text.Length > 20000) text = text[..20000];
            lock (_clipLock)
            {
                EnsureClipLoaded();
                if (_clipItems.Count > 0 && JStr(_clipItems[0], "t") == text) return;
                bool pin = false;
                foreach (var i in _clipItems) if (JStr(i, "t") == text) pin = JBool(i, "pin");
                for (int k = _clipItems.Count - 1; k >= 0; k--) if (JStr(_clipItems[k], "t") == text) _clipItems.RemoveAt(k);
                _clipItems.Insert(0, new JsonObject { ["id"] = Nid(), ["t"] = text, ["ts"] = NowUnix(), ["pin"] = pin });
                var keep = new JsonArray(); int n = 0;
                foreach (var i in _clipItems) { if (JBool(i, "pin")) keep.Add(i.DeepClone()); else if (++n <= 30) keep.Add(i.DeepClone()); }
                _clipItems = keep;
                SaveClipHist();
            }
        }

        private void StartClipWatch()
        {
            lock (_clipLock) { if (_clipWatchStarted) return; _clipWatchStarted = true; }
            var th = new Thread(() =>
            {
                try
                {
                    uint excl = RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
                    uint last = GetClipboardSequenceNumber();
                    while (!_stop)
                    {
                        Thread.Sleep(800);
                        try
                        {
                            uint n = GetClipboardSequenceNumber();
                            if (n == last) continue;
                            last = n;
                            lock (_clipLock) { EnsureClipLoaded(); if (_clipPause) continue; }
                            if (excl != 0 && IsClipboardFormatAvailable(excl)) continue;
                            string t = "";
                            StaRun(() => { if (Clipboard.ContainsText()) t = Clipboard.GetText() ?? ""; });
                            if (!string.IsNullOrWhiteSpace(t)) ClipAdd(t);
                        }
                        catch { }
                    }
                }
                catch { }
            }) { IsBackground = true };
            th.Start();
        }

        private object CliphistApi(JsonDocument doc)
        {
            string act = Str(doc, "action"); if (string.IsNullOrEmpty(act)) act = "list";
            string id = Str(doc, "id"); string copyText = null;
            lock (_clipLock)
            {
                EnsureClipLoaded();
                if (act == "copy")
                {
                    foreach (var i in _clipItems) if (JStr(i, "id") == id) { copyText = JStr(i, "t"); break; }
                    if (copyText == null) return new { ok = false, error = "Запись не найдена." };
                }
                else if (act == "delete") { for (int k = _clipItems.Count - 1; k >= 0; k--) if (JStr(_clipItems[k], "id") == id) _clipItems.RemoveAt(k); SaveClipHist(); }
                else if (act == "pin") { foreach (var i in _clipItems) if (JStr(i, "id") == id && i is JsonObject io) io["pin"] = !JBool(io, "pin"); SaveClipHist(); }
                else if (act == "clear") { for (int k = _clipItems.Count - 1; k >= 0; k--) if (!JBool(_clipItems[k], "pin")) _clipItems.RemoveAt(k); SaveClipHist(); }
                else if (act == "pause") { _clipPause = Bool(doc, "on", false); SaveClipHist(); }
            }
            if (act == "copy")
            {
                try { string ct = copyText; StaRun(() => Clipboard.SetText(ct)); return new { ok = true }; }
                catch (Exception e) { return new { ok = false, error = e.Message }; }
            }
            lock (_clipLock)
            {
                var items = new List<object>();
                foreach (var i in _clipItems)
                {
                    string t = JStr(i, "t");
                    items.Add(new { id = JStr(i, "id"), t = t.Length > 400 ? t[..400] : t, n = t.Length, ts = JLong(i, "ts"), pin = JBool(i, "pin") });
                }
                return new { ok = true, pause = _clipPause, win = true, items };
            }
        }

        private static string SizeStr(long n)
        {
            string[] units = { "Б", "КБ", "МБ", "ГБ" };
            for (int k = 0; k < units.Length; k++)
            {
                if (n < 1024 || k == units.Length - 1)
                    return units[k] == "Б" ? $"{n} Б" : $"{n / 1024.0:F1} {units[k]}".Replace(".0 ", " ");
                n /= 1024;
            }
            return "";
        }

        private void ShelfAdd(List<string> paths)
        {
            lock (_ioLock)
            {
                var items = LoadArray("shelf.json");
                foreach (string raw in paths)
                {
                    string pth = (raw ?? "").Trim().Trim('"');
                    if (string.IsNullOrEmpty(pth) || !File.Exists(pth) && !Directory.Exists(pth)) continue;
                    bool dup = false;
                    foreach (var i in items) if (string.Equals(JStr(i, "path"), pth, StringComparison.OrdinalIgnoreCase)) dup = true;
                    if (dup) continue;
                    string name = Path.GetFileName(pth.TrimEnd('\\', '/'));
                    items.Insert(0, new JsonObject { ["id"] = Nid(), ["path"] = pth, ["name"] = string.IsNullOrEmpty(name) ? pth : name });
                }
                var keep = new JsonArray();
                for (int k = 0; k < items.Count && k < 30; k++) keep.Add(items[k].DeepClone());
                SaveArray("shelf.json", keep);
            }
        }

        private object ShelfApi(JsonDocument doc)
        {
            string act = Str(doc, "action"); if (string.IsNullOrEmpty(act)) act = "list";
            if (act == "add")
            {
                var paths = new List<string>();
                var single = Str(doc, "path");
                if (doc.RootElement.TryGetProperty("paths", out var pe) && pe.ValueKind == JsonValueKind.Array)
                    foreach (var e in pe.EnumerateArray()) paths.Add(e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "");
                else if (!string.IsNullOrEmpty(single)) paths.Add(single);
                ShelfAdd(paths);
            }
            JsonObject it = null; string id = Str(doc, "id");
            lock (_ioLock)
            {
                var items = LoadArray("shelf.json");
                foreach (var i in items) if (JStr(i, "id") == id) it = i as JsonObject;
                if (act == "remove") { var keep = new JsonArray(); foreach (var i in items) if (!ReferenceEquals(i, it) && JStr(i, "id") != id) keep.Add(i.DeepClone()); SaveArray("shelf.json", keep); items = keep; }
                else if (act == "clear") { items = new JsonArray(); SaveArray("shelf.json", items); }
                if (it != null && (act == "open" || act == "reveal" || act == "copyfile"))
                {
                    string pth = JStr(it, "path");
                    if (!File.Exists(pth) && !Directory.Exists(pth)) return new { ok = false, error = "Файл уже удалён или перемещён." };
                    try
                    {
                        if (act == "open") Process.Start(new ProcessStartInfo(pth) { UseShellExecute = true });
                        else if (act == "reveal") Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{pth}\"") { UseShellExecute = true });
                        else StaRun(() => Clipboard.SetFileDropList(new System.Collections.Specialized.StringCollection { pth }));
                    }
                    catch (Exception e) { return new { ok = false, error = e.GetType().Name }; }
                    return new { ok = true };
                }
                var outItems = new List<object>();
                foreach (var i in items)
                {
                    string pth = JStr(i, "path");
                    bool ex = File.Exists(pth) || Directory.Exists(pth);
                    bool isDir = ex && Directory.Exists(pth);
                    string sz = "";
                    try { if (ex && !isDir) sz = SizeStr(new FileInfo(pth).Length); } catch { }
                    outItems.Add(new { id = JStr(i, "id"), name = JStr(i, "name"), dir = isDir, size = sz, gone = !ex });
                }
                return new { ok = true, items = outItems };
            }
        }

        private object QnotesApi(JsonDocument doc)
        {
            string act = Str(doc, "action"); if (string.IsNullOrEmpty(act)) act = "list";
            lock (_ioLock)
            {
                var items = LoadArray("island_notes.json");
                string newId = null;
                if (act == "add")
                {
                    var note = new JsonObject { ["id"] = Nid(), ["text"] = Str(doc, "text"), ["ts"] = NowUnix() };
                    newId = JStr(note, "id"); items.Insert(0, note);
                }
                else if (act == "save")
                {
                    string id = Str(doc, "id"); string text = Str(doc, "text");
                    if (text.Length > 50000) text = text[..50000];
                    foreach (var n in items) if (JStr(n, "id") == id && n is JsonObject no) { no["text"] = text; no["ts"] = NowUnix(); }
                    var sorted = items.OrderByDescending(n => JLong(n, "ts")).ToList();
                    items = new JsonArray(); foreach (var n in sorted) items.Add(n.DeepClone());
                }
                else if (act == "delete")
                {
                    string id = Str(doc, "id");
                    var keep = new JsonArray(); foreach (var n in items) if (JStr(n, "id") != id) keep.Add(n.DeepClone());
                    items = keep;
                }
                if (act != "list")
                {
                    var keep = new JsonArray();
                    for (int k = 0; k < items.Count && k < 200; k++) keep.Add(items[k].DeepClone());
                    SaveArray("island_notes.json", keep); items = keep;
                }
                var outItems = new List<object>();
                foreach (var n in items) outItems.Add(new { id = JStr(n, "id"), text = JStr(n, "text"), ts = JLong(n, "ts") });
                return newId != null ? (object)new { ok = true, id = newId, items = outItems } : new { ok = true, items = outItems };
            }
        }

        private const string PsRadio = @"param($kind, $state)
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Devices.Radios.Radio, Windows.System.Devices, ContentType = WindowsRuntime]
$null = [Windows.Devices.Radios.RadioAccessStatus, Windows.System.Devices, ContentType = WindowsRuntime]
function Await($task, $type) {
  $m = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
  $t = $m.MakeGenericMethod($type).Invoke($null, @($task)); $t.Wait(-1) | Out-Null; $t.Result }
Await ([Windows.Devices.Radios.Radio]::RequestAccessAsync()) ([Windows.Devices.Radios.RadioAccessStatus]) | Out-Null
$radios = Await ([Windows.Devices.Radios.Radio]::GetRadiosAsync()) ([System.Collections.Generic.IReadOnlyList[Windows.Devices.Radios.Radio]])
if ($state -ne 'get') {
  $r = $radios | Where-Object { $_.Kind -eq $kind } | Select-Object -First 1
  if ($r) { $st = if ($state -eq 'on') { 'On' } else { 'Off' }; Await ($r.SetStateAsync($st)) ([Windows.Devices.Radios.RadioAccessStatus]) | Out-Null }
}
foreach ($r in $radios) { Write-Output ($r.Kind.ToString() + '=' + $r.State.ToString()) }
";

        private const string PsMusic = @"param($out, $cover)
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager, Windows.Media.Control, ContentType = WindowsRuntime]
$null = [Windows.Storage.Streams.IRandomAccessStreamWithContentType, Windows.Storage.Streams, ContentType = WindowsRuntime]
function Await($task, $type) {
  $m = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
  $t = $m.MakeGenericMethod($type).Invoke($null, @($task)); $t.Wait(-1) | Out-Null; $t.Result }
$o = @{ none = $true }
$mgr = Await ([Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager]::RequestAsync()) ([Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager])
$s = $mgr.GetCurrentSession()
if ($s) {
  $p = Await ($s.TryGetMediaPropertiesAsync()) ([Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties])
  $o = @{ none = $false; title = [string]$p.Title; artist = [string]$p.Artist; album = [string]$p.AlbumTitle; app = [string]$s.SourceAppUserModelId; playing = ($s.GetPlaybackInfo().PlaybackStatus.ToString() -eq 'Playing') }
  if ($cover -eq '1' -and $p.Thumbnail) {
    try { $st = Await ($p.Thumbnail.OpenReadAsync()) ([Windows.Storage.Streams.IRandomAccessStreamWithContentType])
      $ns = [System.IO.WindowsRuntimeStreamExtensions]::AsStreamForRead($st); $ms = New-Object IO.MemoryStream; $ns.CopyTo($ms)
      $o.cover = [Convert]::ToBase64String($ms.ToArray()) } catch { }
  }
}
[IO.File]::WriteAllText($out, ($o | ConvertTo-Json -Compress), (New-Object Text.UTF8Encoding $false))
";

        private static string RunPs(string script, int timeoutSec, params string[] args)
        {
            string tmp = Path.Combine(Path.GetTempPath(), "jarvis_" + Guid.NewGuid().ToString("N") + ".ps1");
            try
            {
                File.WriteAllText(tmp, script, Encoding.UTF8);
                var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                psi.ArgumentList.Add("-NoProfile"); psi.ArgumentList.Add("-ExecutionPolicy"); psi.ArgumentList.Add("Bypass"); psi.ArgumentList.Add("-File"); psi.ArgumentList.Add(tmp);
                foreach (string a in args) psi.ArgumentList.Add(a);
                using var p = Process.Start(psi);
                string stdout = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(timeoutSec * 1000)) { try { p.Kill(); } catch { } }
                return stdout ?? "";
            }
            finally { try { File.Delete(tmp); } catch { } }
        }

        private Dictionary<string, bool> Radios(string kind = "none", string state = "get")
        {
            string stdout = RunPs(PsRadio, 30, kind, state);
            var outMap = new Dictionary<string, bool>();
            foreach (string ln in stdout.Split('\n'))
            {
                int eq = ln.IndexOf('=');
                if (eq > 0) outMap[ln[..eq].Trim()] = ln[(eq + 1)..].Trim() == "On";
            }
            return outMap;
        }

        private static bool? DarkGet()
        {
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                var v = k?.GetValue("AppsUseLightTheme");
                return v == null ? (bool?)null : Convert.ToInt32(v) == 0;
            }
            catch { return null; }
        }

        private static void DarkSet(bool on)
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", true))
            {
                k?.SetValue("AppsUseLightTheme", on ? 0 : 1, Microsoft.Win32.RegistryValueKind.DWord);
                k?.SetValue("SystemUsesLightTheme", on ? 0 : 1, Microsoft.Win32.RegistryValueKind.DWord);
            }
            try { SendMessageTimeout(new IntPtr(0xFFFF), 0x1A, IntPtr.Zero, "ImmersiveColorSet", 2, 2000, out _); } catch { }
        }

        private string VpnFind()
        {
            var cand = new List<string>();
            try
            {
                var pc = JsonNode.Parse(File.ReadAllText(DataPath("pc_prefs.json"))) as JsonObject;
                string saved = pc != null ? JStr(pc, "vpn") : "";
                if (!string.IsNullOrEmpty(saved)) cand.Add(saved);
            }
            catch { }
            string loc = Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "";
            string pf = Environment.GetEnvironmentVariable("ProgramFiles") ?? "";
            string pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? "";
            foreach (string b in new[] { Path.Combine(loc, "Programs"), pf, pf86, loc })
                foreach (string n in new[] { "Happ", "Hiddify", "HiddifyNext" })
                {
                    cand.Add(Path.Combine(b, n, n + ".exe"));
                    cand.Add(Path.Combine(b, n, n.ToLowerInvariant() + ".exe"));
                }
            foreach (string c in cand) if (!string.IsNullOrEmpty(c) && File.Exists(c)) return c;
            foreach (string root in new[]
            {
                Path.Combine(Environment.GetEnvironmentVariable("APPDATA") ?? "", @"Microsoft\Windows\Start Menu\Programs"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Microsoft\Windows\Start Menu\Programs")
            })
            {
                try
                {
                    foreach (string f in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                        if (Path.GetFileNameWithoutExtension(f).ToLowerInvariant().Contains("happ") || Path.GetFileNameWithoutExtension(f).ToLowerInvariant().Contains("hiddify")) return f;
                }
                catch { }
            }
            return null;
        }

        private object PcApi(JsonDocument doc)
        {
            string act = Str(doc, "action"); if (string.IsNullOrEmpty(act)) act = "status";
            try
            {
                if (act == "status")
                {
                    var st = Radios();
                    return new { ok = true, wifi = st.TryGetValue("WiFi", out var w) ? (bool?)w : null, bt = st.TryGetValue("Bluetooth", out var b) ? (bool?)b : null, dark = DarkGet(), vpn = VpnFind() != null };
                }
                if (act == "wifi" || act == "bt")
                {
                    string kind = act == "wifi" ? "WiFi" : "Bluetooth";
                    var st = Radios(kind, Bool(doc, "on", false) ? "on" : "off");
                    if (!st.ContainsKey(kind)) return new { ok = false, error = "Не нашёл " + (act == "wifi" ? "Wi-Fi" : "Bluetooth") + " на этом компьютере." };
                    return new { ok = true, wifi = st.TryGetValue("WiFi", out var w) ? (bool?)w : null, bt = st.TryGetValue("Bluetooth", out var b) ? (bool?)b : null };
                }
                if (act == "dark") { DarkSet(Bool(doc, "on", false)); return new { ok = true, dark = DarkGet() }; }
                if (act == "vpn_set")
                {
                    string pth = Str(doc, "path").Trim().Trim('"');
                    if (!File.Exists(pth)) return new { ok = false, error = "Файл не найден." };
                    try { File.WriteAllText(DataPath("pc_prefs.json"), new JsonObject { ["vpn"] = pth }.ToJsonString()); } catch { }
                    return new { ok = true };
                }
                if (act == "vpn")
                {
                    string pth = VpnFind();
                    if (pth == null) return new { ok = false, novpn = true, error = "Не нашёл Happ или Hiddify. Укажите файл программы." };
                    Process.Start(new ProcessStartInfo(pth) { UseShellExecute = true });
                    return new { ok = true, name = Path.GetFileNameWithoutExtension(pth) };
                }
                if (act == "lock") { LockWorkStation(); return new { ok = true }; }
                if (act == "sleep") { Process.Start(new ProcessStartInfo("rundll32.exe", "powrprof.dll,SetSuspendState 0,1,0") { UseShellExecute = false, CreateNoWindow = true }); return new { ok = true }; }
                if (act == "restart" || act == "shutdown")
                {
                    if (!Bool(doc, "confirm", false)) return new { ok = false, error = "Нужно подтверждение." };
                    Process.Start(new ProcessStartInfo("shutdown", (act == "restart" ? "/r" : "/s") + " /t 6") { UseShellExecute = false, CreateNoWindow = true });
                    return new { ok = true, abort = true };
                }
                if (act == "abort") { Process.Start(new ProcessStartInfo("shutdown", "/a") { UseShellExecute = false, CreateNoWindow = true }); return new { ok = true }; }
            }
            catch (Exception e) { return new { ok = false, error = "Не получилось: " + e.GetType().Name }; }
            return new { ok = false, error = "Неизвестное действие." };
        }

        private object MusicApi(JsonDocument doc)
        {
            string act = Str(doc, "action"); if (string.IsNullOrEmpty(act)) act = "status";
            try
            {
                var keys = new Dictionary<string, byte> { ["playpause"] = 0xB3, ["next"] = 0xB0, ["prev"] = 0xB1 };
                if (keys.TryGetValue(act, out byte vk))
                {
                    keybd_event(vk, 0, 0, UIntPtr.Zero);
                    keybd_event(vk, 0, 2, UIntPtr.Zero);
                    return new { ok = true };
                }
                string outFile = DataPath("_music.json");
                try { File.Delete(outFile); } catch { }
                RunPs(PsMusic, 20, outFile, Bool(doc, "cover", false) ? "1" : "0");
                JsonObject d = null;
                try { d = File.Exists(outFile) ? JsonNode.Parse(File.ReadAllText(outFile)) as JsonObject : null; } catch { }
                try { File.Delete(outFile); } catch { }
                if (d == null) d = new JsonObject { ["none"] = true };
                string app = JStr(d, "app");
                app = Regex.Replace(app.Split('!')[0].Split('\\').Last().Split('_')[0].Split('.').Last(), @"\.exe$", "", RegexOptions.IgnoreCase);
                if (app.Length > 24) app = app[..24];
                var resp = new Dictionary<string, object>
                {
                    ["ok"] = true, ["none"] = JBool(d, "none"), ["title"] = JStr(d, "title"),
                    ["artist"] = JStr(d, "artist"), ["album"] = JStr(d, "album"),
                    ["app"] = app, ["playing"] = JBool(d, "playing")
                };
                string cover = JStr(d, "cover");
                if (!string.IsNullOrEmpty(cover)) resp["cover"] = cover;
                return resp;
            }
            catch (Exception e) { return new { ok = false, error = "Не получилось: " + e.GetType().Name }; }
        }

        private static string Str(JsonDocument doc, string name) =>
            doc.RootElement.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "";

        private static bool Bool(JsonDocument doc, string name, bool def) =>
            doc.RootElement.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.True;

        private static bool Num(JsonDocument doc, string name, out int value)
        {
            value = 0;
            if (!doc.RootElement.TryGetProperty(name, out var e)) return false;
            if (e.ValueKind == JsonValueKind.Number) { value = e.GetInt32(); return true; }
            return int.TryParse(e.GetString(), out value);
        }

        private static JsonDocument Parse(string body)
        {
            try { return string.IsNullOrEmpty(body) ? JsonDocument.Parse("{}") : JsonDocument.Parse(body); }
            catch { return JsonDocument.Parse("{}"); }
        }

        private sealed class Ctx
        {
            public string Method, Path, Body, Query;
            public Resp Resp;
            public Ctx(string method, string path, string body, string query = "")
            { Method = method; Path = path; Body = body; Query = query ?? ""; Resp = new Resp(); }
        }

        private static string QueryParam(Ctx ctx, string name, string def = "")
        {
            foreach (var part in ctx.Query.Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq > 0 && part[..eq] == name) return Uri.UnescapeDataString(part[(eq + 1)..]);
            }
            return def;
        }

        private sealed class Resp
        {
            private readonly List<KeyValuePair<string, string>> _headers = new();
            private int _code = 404;
            private string _type = "text/plain";
            private byte[] _bytes = Array.Empty<byte>();
            private bool _sent;
            public void Header(string k, string v) { _headers.Add(new KeyValuePair<string, string>(k, v)); }
            public void Status(int code) { Send(code, "text/plain", Array.Empty<byte>()); }
            public void Text(string s, string type) { Send(200, type, Encoding.UTF8.GetBytes(s)); }
            public void Json(object o, int code = 200) => Send(code, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(o)));
            public void Send(int code, string type, byte[] bytes)
            {
                if (_sent) return;   // как раньше с TCP: первый ответ — финальный (Status(404) + Text() ниже игнорируется)
                _sent = true; _code = code; _type = type; _bytes = bytes;
            }
            public DispatchResult Snapshot() => new DispatchResult { Status = _code, ContentType = _type, Body = _bytes, Headers = new List<KeyValuePair<string, string>>(_headers) };
        }
    }
}
