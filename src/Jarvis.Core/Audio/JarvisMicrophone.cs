using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;

namespace Jarvis.Core.Audio
{
    /// <summary>
    /// Обеспечивает запись, обнаружение речи и передачу на распознавание Whisper (Groq).
    /// </summary>
    public sealed class JarvisMicrophone : IDisposable
    {
        public const int RATE = 16000;
        public const int BLOCK = 480;                  // 30 мс звука
        public const double BLOCK_SEC = BLOCK / (double)RATE;
        public const double DEFAULT_THRESHOLD = 400.0;
        public const string DEFAULT_URL = "https://api.groq.com/openai/v1/audio/transcriptions";
        public const string DEFAULT_MODEL = "whisper-large-v3-turbo";
        public string UserAgent { get; set; } = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Vesper/1.0";
        private const int MAX_PER_MIN = 18;
        private const int JOB_TTL_SEC = 120;

        private readonly IMicSourceFactory _sourceFactory;
        private Func<string, byte[], Dictionary<string, string>, (int Code, string Text)> _post;

        private readonly object _lock = new object();
        private readonly object _jobsLock = new object();
        private CancellationTokenSource _cancel = new CancellationTokenSource();
        private readonly Dictionary<string, JobRecord> _jobs = new Dictionary<string, JobRecord>();
        private readonly LinkedList<double> _calls = new LinkedList<double>(); // время последних запросов к Whisper
        private string _activeSid;
        private bool _disposed;

        public string SttUrl { get; set; } = DEFAULT_URL;
        public string SttModel { get; set; } = DEFAULT_MODEL;
        public string SttApiKey { get; set; } = "";
        public string LlmUrl { get; set; } = "https://api.groq.com/openai/v1/chat/completions";
        public string LlmApiKey { get; set; } = "";
        public string MicDevice { get; set; } = ""; // номер или часть названия
        public double Threshold { get; set; } = DEFAULT_THRESHOLD;

        /// <summary>
        /// Делегат фабрики источника (для подмены в тестах).
        /// </summary>
        public delegate IMicSource SourceFactory();

        public JarvisMicrophone(IMicSourceFactory sourceFactory = null,
                                Func<string, byte[], Dictionary<string, string>, (int, string)> post = null)
        {
            _sourceFactory = sourceFactory ?? new DefaultMicSourceFactory();
            _post = post ?? DefaultPost;
        }

        /// <summary>
        /// </summary>
        public void Configure(Func<string, byte[], Dictionary<string, string>, (int, string)> post = null,
                              string userAgent = null)
        {
            if (post != null) _post = post;
            if (!string.IsNullOrEmpty(userAgent)) UserAgent = userAgent;
        }

        /// <summary>
        /// Ждёт начала фразы (до wait секунд), записывает её и запускает распознавание в фоне.
        /// Возвращает словарь для панели; сам текст приходит позже через Result().
        /// </summary>
        public Dictionary<string, object> Listen(double wait = 8.0, double maxLen = 15.0,
                                                  double tail = 0.8, double minSpeech = 0.3, string sid = null)
        {
            _activeSid = sid;
            _cancel.Cancel(); // старый слушатель, если он был, уходит
            lock (_lock)
            {
                _cancel = new CancellationTokenSource();
                var src = _sourceFactory.Create();
                try
                {
                    int dev = MicDeviceHelper.ResolveDevice(MicDevice);
                    src.Open(dev);
                }
                catch (Exception e)
                {
                    src.Dispose();
                    return MicError(e);
                }

                try
                {
                    double thrMin = Threshold;
                    double? noise = null;
                    var pre = new Queue<byte[]>(10); // 0,3 с до начала голоса
                    var speech = new List<byte[]>();
                    bool started = false;
                    int voiced = 0, silent = 0, loud = 0;
                    double thr = thrMin;
                    DateTime t0 = DateTime.UtcNow;

                    while (true)
                    {
                        if (_cancel.IsCancellationRequested)
                            return new Dictionary<string, object> { ["cancelled"] = true };

                        byte[] blk = src.Read();
                        double lvl = AudioLevel.Rms(blk);

                        if (!started)
                        {
                            noise = noise == null ? lvl : noise.Value * 0.95 + Math.Min(lvl, noise.Value * 3 + 50) * 0.05;
                            thr = Math.Max(thrMin, noise.Value * 3);
                            pre.Enqueue(blk);
                            voiced = lvl > thr ? voiced + 1 : 0;
                            if (voiced >= 3)
                            {
                                started = true;
                                speech = pre.ToList();
                                loud = voiced;
                            }
                            else if ((DateTime.UtcNow - t0).TotalSeconds > wait)
                            {
                                return new Dictionary<string, object> { ["silence"] = true };
                            }
                        }
                        else
                        {
                            speech.Add(blk);
                            if (lvl > thr)
                            {
                                silent = 0;
                                loud++;
                            }
                            else
                            {
                                silent++;
                            }
                            if (silent * BLOCK_SEC >= tail || speech.Count * BLOCK_SEC >= maxLen)
                                break;
                        }
                    }

                    if (loud * BLOCK_SEC < minSpeech)
                        return new Dictionary<string, object> { ["silence"] = true, ["noise"] = true };

                    string job = Guid.NewGuid().ToString("N").Substring(0, 10);
                    var ev = new ManualResetEventSlim(false);
                    lock (_jobsLock)
                    {
                        CleanupOldJobs();
                        _jobs[job] = new JobRecord { Event = ev, Result = null, Time = (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds };
                    }

                    byte[] audio = WavWriter.BuildWav(speech.ToArray(), RATE, 1, 16);
                    Task.Run(() => RunJob(job, audio), _cancel.Token);
                    return new Dictionary<string, object> { ["job"] = job };
                }
                catch (Exception e)
                {
                    return MicError(e);
                }
                finally
                {
                    src.Dispose(); // микрофон свободен, пока идёт распознавание
                }
            }
        }

        /// <summary>
        /// </summary>
        public Dictionary<string, object> Cancel(string sid = null)
        {
            if (sid != null && sid != _activeSid)
                return new Dictionary<string, object> { ["ok"] = true, ["ignored"] = true };
            _cancel.Cancel();
            return new Dictionary<string, object> { ["ok"] = true };
        }

        /// <summary>
        /// </summary>
        public Dictionary<string, object> Result(string job, double timeout = 40.0)
        {
            JobRecord rec;
            lock (_jobsLock)
            {
                if (!_jobs.TryGetValue(job, out rec))
                    return new Dictionary<string, object> { ["error"] = "aborted", ["message"] = "Запись не найдена." };
            }

            if (!rec.Event.Wait(TimeSpan.FromSeconds(timeout)))
                return new Dictionary<string, object> { ["error"] = "network", ["message"] = "Распознавание речи не ответило вовремя." };

            lock (_jobsLock)
            {
                _jobs.Remove(job);
            }
            return rec.Result;
        }

        private void RunJob(string job, byte[] audio)
        {
            Dictionary<string, object> res;
            try
            {
                res = Transcribe(audio);
            }
            catch (Exception e)
            {
                res = new Dictionary<string, object> { ["error"] = "network", ["message"] = $"Ошибка распознавания: {e.Message}" };
            }
            lock (_jobsLock)
            {
                if (_jobs.TryGetValue(job, out var rec))
                {
                    rec.Result = res;
                    rec.Event.Set();
                }
            }
        }

        private static readonly string[] JunkPatterns = {
            "субтитр", "редактор субтитр", "корректор", "продолжение следует", "спасибо за просмотр",
            "подписывайтесь", "подпишись на канал", "dimatorzok", "thanks for watching", "amara.org", "игорь негода"
        };

        /// <summary>
        /// Отправляет аудио на Whisper и возвращает {text} или {error, message}.
        /// </summary>
        public Dictionary<string, object> Transcribe(byte[] audio)
        {
            if (_post == null)
                return new Dictionary<string, object> { ["error"] = "network", ["message"] = "Модуль микрофона не подключён к серверу." };

            var (url, model, key) = Config();
            if (string.IsNullOrEmpty(key))
                return new Dictionary<string, object> {
                    ["error"] = "service-not-allowed",
                    ["message"] = "Для голоса нужен ключ распознавания речи. Откройте «Настройки» (значок в трее) и впишите ключ Groq."
                };

            // Лимит Groq: 18 запросов в минуту
            double now = (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;
            lock (_calls)
            {
                while (_calls.Count > 0 && now - _calls.First.Value > 60)
                    _calls.RemoveFirst();
                if (_calls.Count >= MAX_PER_MIN)
                    return new Dictionary<string, object> { ["text"] = "" }; // лучше пропустить шум, чем получить 429
                _calls.AddLast(now);
            }

            var body = Multipart(new Dictionary<string, string> {
                ["model"] = model, ["language"] = "ru", ["temperature"] = "0", ["response_format"] = "verbose_json"
            }, "speech.wav", audio);

            (int code, string raw) = _post(url, body.Data, body.Headers);
            if (code >= 400)
            {
                string low = raw.ToLowerInvariant();
                if ((code == 401 || code == 403) && !raw.Contains("1010"))
                    return new Dictionary<string, object> {
                        ["error"] = "service-not-allowed",
                        ["message"] = "Сервис распознавания не принял ключ. Проверьте «Ключ распознавания речи» в настройках."
                    };
                if (raw.Contains("1010") || low.Contains("unsupported_country") || low.Contains("access denied"))
                    return new Dictionary<string, object> {
                        ["error"] = "network",
                        ["message"] = "Сервис распознавания речи недоступен из вашей сети. Включите VPN (режим TUN) или задайте прокси в настройках."
                    };
                if (code == 429)
                    return new Dictionary<string, object> { ["text"] = "" };
                if ((code == 400 || code == 404) && low.Contains("model"))
                    return new Dictionary<string, object> {
                        ["error"] = "service-not-allowed",
                        ["message"] = $"Модель распознавания не найдена: {model}. Проверьте имя в настройках."
                    };
                return new Dictionary<string, object> {
                    ["error"] = "network",
                    ["message"] = $"Сервис распознавания ответил HTTP {code}: {raw.Substring(0, Math.Min(160, raw.Length))}"
                };
            }

            try
            {
                using var doc = JsonDocument.Parse(raw);
                return new Dictionary<string, object> { ["text"] = CleanText(doc.RootElement) };
            }
            catch (JsonException)
            {
                return new Dictionary<string, object> {
                    ["error"] = "network",
                    ["message"] = $"Сервис распознавания вернул не JSON: {raw.Substring(0, Math.Min(120, raw.Length))}"
                };
            }
        }

        private (string Url, string Model, string Key) Config()
        {
            string url = SttUrl, model = SttModel, key = SttApiKey;
            if (string.IsNullOrEmpty(key))
            {
                // Если LLM и STT на одном хосте — используем LLM-ключ
                try
                {
                    var llmHost = new Uri(LlmUrl).Host;
                    var sttHost = new Uri(url).Host;
                    if (llmHost.Equals(sttHost, StringComparison.OrdinalIgnoreCase))
                        key = LlmApiKey;
                }
                catch { }
            }
            return (url, model, key);
        }

        private (byte[] Data, Dictionary<string, string> Headers) Multipart(Dictionary<string, string> fields, string filename, byte[] content)
        {
            string boundary = "----jarvis" + Guid.NewGuid().ToString("N");
            var sb = new StringBuilder();
            foreach (var (k, v) in fields)
            {
                sb.Append($"--{boundary}\r\nContent-Disposition: form-data; name=\"{k}\"\r\n\r\n{v}\r\n");
            }
            sb.Append($"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{filename}\"\r\nContent-Type: audio/wav\r\n\r\n");
            var header = Encoding.UTF8.GetBytes(sb.ToString());
            var footer = Encoding.UTF8.GetBytes($"--{boundary}--\r\n");

            using var ms = new MemoryStream();
            ms.Write(header, 0, header.Length);
            ms.Write(content, 0, content.Length);
            ms.Write(footer, 0, footer.Length);

            return (ms.ToArray(), new Dictionary<string, string> {
                ["Content-Type"] = $"multipart/form-data; boundary={boundary}",
                ["Accept"] = "application/json",
                ["User-Agent"] = UserAgent,
                ["Authorization"] = $"Bearer {Config().Key}"
            });
        }

        /// <summary>
        /// Достаёт текст и убирает «галлюцинации» Whisper на тишине и шуме.
        /// </summary>
        private string CleanText(JsonElement data)
        {
            string text = "";
            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("segments", out var segs) && segs.ValueKind == JsonValueKind.Array)
            {
                var parts = new List<string>();
                foreach (var s in segs.EnumerateArray())
                {
                    double noSpeech = s.TryGetProperty("no_speech_prob", out var nsp) ? nsp.GetDouble() : 0;
                    double avgLog = s.TryGetProperty("avg_logprob", out var alp) ? alp.GetDouble() : 0;
                    if (noSpeech > 0.6 && avgLog < -0.8) continue;
                    if (s.TryGetProperty("text", out var t)) parts.Add(t.GetString() ?? "");
                }
                text = string.Join("", parts);
            }
            else if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("text", out var txt))
            {
                text = txt.GetString() ?? "";
            }

            text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
            if (System.Text.RegularExpressions.Regex.Replace(text, @"[\W_]+", "").Length < 2)
                return "";
            if (JunkPatterns.Any(p => text.ToLowerInvariant().Contains(p)))
                return "";
            return text;
        }

        private static (int Code, string Text) DefaultPost(string url, byte[] body, Dictionary<string, string> headers)
        {
            using var client = new HttpClient();
            foreach (var h in headers) client.DefaultRequestHeaders.TryAddWithoutValidation(h.Key, h.Value);
            var content = new ByteArrayContent(body);
            content.Headers.Clear();
            foreach (var h in headers) content.Headers.TryAddWithoutValidation(h.Key, h.Value);
            var resp = client.PostAsync(url, content).GetAwaiter().GetResult();
            string text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            return ((int)resp.StatusCode, text);
        }

        private Dictionary<string, object> MicError(Exception e)
        {
            string text = e.ToString().ToLowerInvariant();
            if (e is DllNotFoundException || text.Contains("portaudio") && text.Contains("not found"))
                return new Dictionary<string, object> {
                    ["error"] = "audio-capture",
                    ["message"] = "Не найдена библиотека записи звука (NAudio). Установите её или пересоберите приложение через build.bat."
                };
            if (text.Contains("invalid input device") || text.Contains("no default input") || text.Contains("error querying device"))
                return new Dictionary<string, object> {
                    ["error"] = "audio-capture",
                    ["message"] = "Микрофон не найден. Подключите его и выберите в параметрах звука Windows устройством ввода по умолчанию."
                };
            if (text.Contains("permission") || text.Contains("access") || text.Contains("-9999") || text.Contains("unanticipated"))
                return new Dictionary<string, object> {
                    ["error"] = "not-allowed",
                    ["message"] = "Windows не даёт приложению доступ к микрофону. Откройте Параметры → Конфиденциальность → Микрофон и включите «Разрешить классическим приложениям доступ к микрофону»."
                };
            return new Dictionary<string, object> {
                ["error"] = "audio-capture",
                ["message"] = $"Не получилось включить микрофон: {e.Message.Substring(0, Math.Min(160, e.Message.Length))}"
            };
        }

        private void CleanupOldJobs()
        {
            double now = (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;
            var old = _jobs.Where(kv => now - kv.Value.Time > JOB_TTL_SEC).Select(kv => kv.Key).ToList();
            foreach (var k in old) _jobs.Remove(k);
        }

        public Dictionary<string, object> ApiListen(Dictionary<string, object> body)
        {
            double wait = Clamp(Convert.ToDouble(body.GetValueOrDefault("wait", 8.0)), 1, 120);
            double max = Clamp(Convert.ToDouble(body.GetValueOrDefault("max", 15.0)), 2, 30);
            return Listen(wait, max, sid: body.GetValueOrDefault("sid") as string);
        }

        public Dictionary<string, object> ApiResult(Dictionary<string, object> body)
        {
            return Result(Convert.ToString(body.GetValueOrDefault("job", "")));
        }

        public Dictionary<string, object> ApiCancel(Dictionary<string, object> body)
        {
            return Cancel(body.GetValueOrDefault("sid") as string);
        }

        public Dictionary<string, object> ApiInfo()
        {
            var (url, model, key) = Config();
            string mic = null;
            string err = null;
            try
            {
                mic = MicDeviceHelper.GetDefaultInputName();
                if (mic == null) err = "нет устройства ввода";
            }
            catch (Exception e)
            {
                err = e.Message.Substring(0, Math.Min(120, e.Message.Length));
            }
            return new Dictionary<string, object> {
                ["mic"] = mic, ["error"] = err, ["key"] = !string.IsNullOrEmpty(key),
                ["model"] = model, ["url"] = url
            };
        }

        public Dictionary<string, object> ApiTest(Dictionary<string, object> body)
        {
            double secs = Clamp(Convert.ToDouble(body.GetValueOrDefault("secs", 5.0)), 2, 10);
            _cancel.Cancel();
            lock (_lock)
            {
                _cancel = new CancellationTokenSource();
                var src = _sourceFactory.Create();
                try { src.Open(MicDeviceHelper.ResolveDevice(MicDevice)); }
                catch (Exception e)
                {
                    src.Dispose();
                    var r = MicError(e);
                    return new Dictionary<string, object> { ["ok"] = false, ["message"] = r["message"] };
                }

                var chunks = new List<byte[]>();
                var levels = new List<double>();
                DateTime t0 = DateTime.UtcNow;
                try
                {
                    while ((DateTime.UtcNow - t0).TotalSeconds < secs)
                    {
                        var blk = src.Read();
                        chunks.Add(blk);
                        levels.Add(AudioLevel.Rms(blk));
                    }
                }
                catch (Exception e)
                {
                    return new Dictionary<string, object> { ["ok"] = false, ["message"] = MicError(e)["message"] };
                }
                finally { src.Dispose(); }

                double peak = levels.Count > 0 ? levels.Max() : 0;
                double thr = Threshold;
                var result = new Dictionary<string, object> {
                    ["ok"] = true, ["peak"] = (int)peak, ["threshold"] = (int)thr, ["heard"] = peak > thr
                };
                if (peak <= thr)
                {
                    if (peak < 30)
                        result["message"] = "Микрофон почти ничего не слышит (тишина). Проверьте, что выбран правильный микрофон и он не выключен.";
                    else
                        result["message"] = $"Голос не пробился через порог ({(int)peak} при пороге {(int)thr}). Уменьшите порог в настройке «Чувствительность микрофона».";
                    return result;
                }
                var res = Transcribe(WavWriter.BuildWav(chunks.ToArray(), RATE, 1, 16));
                if (res.TryGetValue("text", out var text) && !string.IsNullOrEmpty(text as string))
                {
                    result["text"] = text;
                    result["message"] = $"Слышу вас. Распознано: «{text}»";
                }
                else if (res.ContainsKey("error"))
                {
                    result["message"] = $"Звук записан (уровень {(int)peak}), но распознать не удалось: {res["message"]}";
                }
                else
                {
                    result["message"] = $"Звук записан (уровень {(int)peak}), но слов не разобрать. Скажите фразу чётче.";
                }
                return result;
            }
        }

        public Dictionary<string, object> ApiDevices()
        {
            try
            {
                var devices = MicDeviceHelper.GetInputDevices();
                return new Dictionary<string, object> {
                    ["devices"] = devices.Select(d => d.Name).ToList()
                };
            }
            catch (Exception e)
            {
                return new Dictionary<string, object> {
                    ["devices"] = new List<string>(),
                    ["error"] = e.Message.Substring(0, Math.Min(160, e.Message.Length))
                };
            }
        }

        private static double Clamp(double v, double min, double max) => Math.Max(min, Math.Min(max, v));

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _cancel.Cancel();
            _cancel.Dispose();
        }

        private class JobRecord
        {
            public ManualResetEventSlim Event;
            public Dictionary<string, object> Result;
            public double Time;
        }
    }

    /// <summary>
    /// Интерфейс источника звука (для подмены в тестах).
    /// </summary>
    public interface IMicSource : IDisposable
    {
        void Open(int devNumber);
        byte[] Read();
    }

    public interface IMicSourceFactory
    {
        IMicSource Create();
    }

    public sealed class DefaultMicSourceFactory : IMicSourceFactory
    {
        public IMicSource Create() => new MicSourceAdapter();
    }

    internal sealed class MicSourceAdapter : IMicSource
    {
        private readonly MicSource _src = new MicSource();
        public void Open(int devNumber) => _src.Open(devNumber);
        public byte[] Read() => _src.Read();
        public void Dispose() => _src.Dispose();
    }
}
