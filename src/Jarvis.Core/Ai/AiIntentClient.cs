using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jarvis.Core.Config;

namespace Jarvis.Core.Ai
{
    /// <summary>Одна реплика истории чата (для памяти последних ответов в диалоге).</summary>
    public sealed class ChatMsg
    {
        public string Role { get; }
        public string Content { get; }
        public ChatMsg(string role, string content) { Role = role; Content = content; }
    }
}

namespace Jarvis.Core.Ai
{
    /// <summary>
    /// Вольная фраза («открой-ка мне кс поиграть») → каноническая команда для CommandHandler;
    /// обычный вопрос → свободный текстовый ответ модели.
    /// </summary>
    public sealed class AiIntentClient
    {
        private const string NluCatalog =
            "открой <программа или игра> | закрой <программа или окно> | выйди из <программа> | " +
            "сверни <программа> | сверни это окно | сверни все окна | разверни <программа> | переключись на <программа> | " +
            "закрой это окно | громче | тише | поставь громкость на 40 | без звука | погода | погода в <город> | " +
            "погода завтра | который час | какое число | найди в интернете <запрос> | найди на ютубе <запрос> | " +
            "включи на ютубе <запрос> | поставь таймер на 5 минут | поставь будильник на 7:30 | " +
            "напомни через час <что> | напомни в 18:30 <что> | напоминай каждый день в 9 утра <что> | " +
            "запиши идею <текст> | прочитай заметки | следующий трек | предыдущий трек | пауза музыки | " +
            "продолжи музыку | что играет | сколько заряда | сколько места на диске | что грузит процессор | " +
            "какой у меня ip | заблокируй компьютер | выключи компьютер | перезагрузи компьютер | спящий режим | " +
            "переведи скопированное | перескажи скопированное | исправь ошибки в буфере | открой последний скачанный файл | " +
            "найди файл <имя> | разложи загрузки | скриншот | отчёт за день | выключи блютуз | включи блютуз | " +
            "открой настройки wi-fi | напечатай <текст> | нажми <клавиши> | прокрути вниз | кликни | " +
            "отложи на 10 минут | открой папку загрузки";

        private const string DefaultUrl = "https://api.groq.com/openai/v1/chat/completions";
        private const string DefaultModel = "openai/gpt-oss-120b";

        private string _apiKey;
        private string _url;
        private string _model;
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(45) };
        private readonly Dictionary<string, string?> _cache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Endpoint, реально используемый клиентом (LLM_URL или Groq по умолчанию).</summary>
        public string Url => _url;
        /// <summary>Модель, реально используемая клиентом (LLM_MODEL или Groq по умолчанию).</summary>
        public string Model => _model;

        /// <param name="apiKey">Ключ LLM (LLM_API_KEY).</param>
        /// <param name="url">Явный endpoint; null → LLM_URL из окружения → Groq.</param>
        /// <param name="model">Явная модель; null → LLM_MODEL из окружения → openai/gpt-oss-120b.</param>
        public AiIntentClient(string apiKey, string? url = null, string? model = null)
        {
            _apiKey = apiKey ?? "";
            _url = !string.IsNullOrWhiteSpace(url) ? url
                 : !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LLM_URL")) ? Environment.GetEnvironmentVariable("LLM_URL")!
                 : DefaultUrl;
            _model = !string.IsNullOrWhiteSpace(model) ? model
                 : !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LLM_MODEL")) ? Environment.GetEnvironmentVariable("LLM_MODEL")!
                 : DefaultModel;
        }

        /// <summary>Ключ задан — можно обращаться к модели.</summary>
        public bool IsConfigured => !string.IsNullOrWhiteSpace(_apiKey);

        /// <summary>Применить новые ключ/адрес/модель без перезапуска (так же, как конструктор) и сбросить кеш команд.</summary>
        /// <param name="apiKey">Ключ LLM (LLM_API_KEY).</param>
        /// <param name="url">Явный endpoint; null → LLM_URL из окружения → Groq.</param>
        /// <param name="model">Явная модель; null → LLM_MODEL из окружения → openai/gpt-oss-120b.</param>
        public void Reconfigure(string apiKey, string? url = null, string? model = null)
        {
            _apiKey = apiKey ?? "";
            _url = !string.IsNullOrWhiteSpace(url) ? url
                 : !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LLM_URL")) ? Environment.GetEnvironmentVariable("LLM_URL")!
                 : DefaultUrl;
            _model = !string.IsNullOrWhiteSpace(model) ? model
                 : !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LLM_MODEL")) ? Environment.GetEnvironmentVariable("LLM_MODEL")!
                 : DefaultModel;
            _cache.Clear();
        }

        /// <summary>
        /// Главный вход: нестандартная фраза → каноническая команда (запускается заново через CommandHandler)
        /// или свободный текстовый ответ модели. null — фраза не для LLM / модель недоступна.
        /// </summary>
        public string? Resolve(string text) => Resolve(text, null);

        public string? Resolve(string text, List<ChatMsg>? history)
        {
            if (!IsConfigured) return null;
            var raw = StripGreeting(text);
            if (raw.Length == 0 || raw.Split().Length > 12 || raw.Length > 140) return null;

            string? cmd;
            if (_cache.TryGetValue(raw, out var cached)) { cmd = cached; }
            else
            {
                cmd = AskCommand(raw);
                _cache[raw] = cmd;
                if (_cache.Count > 300)
                {
                    string? first = null;
                    foreach (var k in _cache.Keys) { first = k; break; }
                    if (first != null) _cache.Remove(first);
                }
            }
            if (!string.IsNullOrEmpty(cmd)) return cmd;   // команда для CommandHandler

            return AskChat(raw, history);                   // обычный вопрос — ответ текстом
        }

        /// <summary>Произвольный текстовый запрос к модели (обучение командам, «что выделено?»). Бросает при HTTP-ошибке.</summary>
        public string AskText(string system, string user) => Chat(system, user);

        /// <summary>Модель для анализа экрана: VISION_MODEL → для Groq llama-4-scout → обычная модель.</summary>
        public string VisionModel()
        {
            string m = (Environment.GetEnvironmentVariable("VISION_MODEL") ?? "").Trim();
            if (m.Length > 0) return m;
            if (_url.IndexOf("groq", StringComparison.OrdinalIgnoreCase) >= 0)
                return "meta-llama/llama-4-scout-17b-16e-instruct";
            return _model;
        }

        public string AskVision(string system, string task, string base64Jpeg, string model)
        {
            var messages = new List<object>
            {
                new { role = "system", content = system },
                new { role = "user", content = new object[]
                {
                    new { type = "text", text = "Просьба: " + task },
                    new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + base64Jpeg } }
                } }
            };
            return ChatMessages(messages, model);
        }

        /// <summary>Вольная фраза → каноническая команда или null.</summary>
        private string? AskCommand(string raw)
        {
            string system =
                "Ты разбираешь голосовые команды ассистента Веспера на компьютере с Windows. Пользователь сказал фразу в свободной форме. " +
                "Если это просьба выполнить действие на компьютере, перепиши её в ОДНУ каноническую команду из списка ниже, подставив параметры " +
                "(допускается до трёх действий, соединённых словом « и »). Названия программ пиши так, как говорит пользователь. " +
                "Если фраза — вопрос, просьба что-то написать или рассказать, разговор, или смысл неясен — верни null. " +
                "Не выдумывай команды вне списка и не отвечай на вопросы сам.\n" +
                "Ответ строго JSON без пояснений: {\"command\": \"...\"} или {\"command\": null}.\n\n" +
                "Шаблоны команд:\n" + NluCatalog;
            try
            {
                var ans = Chat(system, raw);
                var mm = Regex.Match(ans, @"\{.*\}", RegexOptions.Singleline);
                if (!mm.Success) return null;
                var doc = JsonDocument.Parse(mm.Value);
                var v = doc.RootElement.GetProperty("command").GetString();
                if (string.IsNullOrWhiteSpace(v)) return null;
                string cmd = v.Trim();
                if (cmd.Length > 160) return null;
                if (cmd.ToLowerInvariant().Trim('.', ' ') is "да" or "нет" or "null" or "none") return null;
                if (cmd.Equals(raw, StringComparison.OrdinalIgnoreCase)) return null;
                Console.WriteLine($"Vesper AI: «{raw}» → «{cmd}»");
                return cmd;
            }
            catch (Exception e) { Console.WriteLine("Vesper AI nlu: " + e.Message); return null; }
        }

        /// <summary>Обычный вопрос → свободный ответ модели (с историей диалога и фактами о пользователе).</summary>
        private string? AskChat(string raw, List<ChatMsg>? history)
        {
            try
            {
                string system = "Ты — Веспер, ИИ-ассистент в стиле помощника Тони Старка. Отвечай коротко, уверенно " +
                                "и уважительно, по-русски. Помогай с любыми вопросами: учёба, программирование, " +
                                "быт, игры, идеи. Если не знаешь ответа или не имеешь доступа к актуальным данным, " +
                                "так и скажи." + FactsPrompt();
                var messages = new List<object> { new { role = "system", content = system } };
                if (history != null)
                    foreach (var h in history)
                    {
                        if (h.Role != "user" && h.Role != "assistant") continue;
                        string c = h.Content ?? "";
                        if (c.Length > 2000) c = c[..2000];
                        if (c.Trim().Length == 0) continue;
                        messages.Add(new { role = h.Role, content = c });
                    }
                messages.Add(new { role = "user", content = raw });
                return ChatMessages(messages, _model);
            }
            catch (Exception e) { return "Нейросеть недоступна: " + e.Message; }
        }

        private static string FactsPrompt()
        {
            try
            {
                string p = JarvisConfig.Path("jarvis_memory.json");
                if (!File.Exists(p)) return "";
                using var doc = JsonDocument.Parse(File.ReadAllText(p));
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return "";
                var lines = new List<string>();
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("text", out var t)
                        && t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                        lines.Add("- " + t.GetString());
                }
                if (lines.Count == 0) return "";
                if (lines.Count > 60) lines = lines.GetRange(lines.Count - 60, 60);
                return "\nЧто ты знаешь о пользователе и его окружении (учитывай в ответах, когда это уместно; " +
                       "не перечисляй без вопроса):\n" + string.Join("\n", lines);
            }
            catch { return ""; }
        }

        private string Chat(string system, string user) =>
            ChatMessages(new List<object>
            {
                new { role = "system", content = system },
                new { role = "user", content = user }
            }, _model);

        private string ChatMessages(List<object> messages, string model)
        {
            var body = JsonSerializer.Serialize(new { model = model, messages = messages });
            var req = new HttpRequestMessage(HttpMethod.Post, _url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _apiKey);
            using var resp = _http.Send(req);
            var text = resp.Content.ReadAsStringAsync().Result;
            if (!resp.IsSuccessStatusCode)
                throw new HttpRequestException($"HTTP {(int)resp.StatusCode}: {text[..Math.Min(300, text.Length)]}");
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content")
                       .GetString()?.Trim() ?? "";
        }

        private static string StripGreeting(string s) =>
            Regex.Replace(s.Trim(), @"^(?:эй[, ]+|привет[, ]+)?веспер[,.:!]?\s*", "", RegexOptions.IgnoreCase).Trim();
    }
}
