using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Jarvis.Core.Features
{
    /// <summary>
    /// Нейросетевой голос Edge-TTS (голоса ru-RU-*Neural): текст → mp3 по WebSocket-протоколу Microsoft.
    /// откатывается на голос Windows (System.Speech).
    /// Голос: переменная VESPER_TTS (по умолчанию ru-RU-DmitryNeural; "off" — голос Windows).
    /// Клиентский токен эндпоинта берётся из переменной VESPER_EDGE_TOKEN (публичная константа
    /// веб-версии Edge из открытого edge-tts); без него синтез недоступен и работает голос Windows.
    /// </summary>
    public static class EdgeTts
    {
        public const string DefaultVoice = "ru-RU-DmitryNeural";
        private static readonly string ClientToken =
            (Environment.GetEnvironmentVariable("VESPER_EDGE_TOKEN") ?? "").Trim();
        private const string GecVersion = "1-143.0.3650.75";
        private static readonly HashSet<string> KnownVoices = new() { "ru-RU-DmitryNeural", "ru-RU-SvetlanaNeural" };

        /// <summary>Выбранный голос или "" если пользователь выбрал голос Windows.</summary>
        public static string Voice()
        {
            string v = (Environment.GetEnvironmentVariable("VESPER_TTS") ?? "").Trim();
            if (v.Length == 0) v = DefaultVoice;
            string low = v.ToLowerInvariant();
            if (low == "off" || low == "windows" || low == "0" || low == "нет") return "";
            if (KnownVoices.Contains(v)) return v;
            return System.Text.RegularExpressions.Regex.IsMatch(v, @"^[a-z]{2}-[A-Z]{2}-\w+Neural$") ? v : DefaultVoice;
        }

        public static (bool enabled, string? voice, string? reason) Info()
        {
            string v = Voice();
            if (v.Length == 0) return (false, null, "off");
            if (ClientToken.Length == 0) return (false, null, "no_token");
            return (true, v, null);
        }

        // кэш синтезированных фраз (как _tts_cache в Python, максимум ~30, вытеснение FIFO)
        private static readonly object CacheLock = new();
        private static readonly Dictionary<string, byte[]> Cache = new();
        private static readonly Queue<string> CacheOrder = new();

        /// <summary>Синтезирует mp3. null — голос отключён, нет токена или сервис недоступен (тогда голос Windows).</summary>
        public static byte[]? Synthesize(string text, double rate = 1.0)
        {
            text = System.Text.RegularExpressions.Regex.Replace(text ?? "", @"\s+", " ").Trim();
            if (text.Length > 900) text = text[..900];
            if (text.Length == 0) return null;
            string voice = Voice();
            if (voice.Length == 0 || ClientToken.Length == 0) return null;
            int pct = Math.Max(-50, Math.Min(100, (int)Math.Round((rate - 1) * 100)));
            string key = voice + "|" + pct + "|" + text;
            lock (CacheLock)
                if (Cache.TryGetValue(key, out var hit)) return hit;

            byte[]? data = null;
            string lastErr = "";
            for (int attempt = 0; attempt < 2 && data == null; attempt++)
            {
                try { data = SynthOnce(text, voice, pct); }
                catch (Exception e) { lastErr = e.GetType().Name + ": " + e.Message; }
                if (data == null) Thread.Sleep(400);
            }
            if (data == null || data.Length < 500)
            {
                Console.WriteLine("Vesper EdgeTTS: " + lastErr);
                return null;
            }
            lock (CacheLock)
            {
                if (Cache.Count > 30 && CacheOrder.Count > 0) Cache.Remove(CacheOrder.Dequeue());
                Cache[key] = data;
                CacheOrder.Enqueue(key);
            }
            return data;
        }

        private static string XmlEsc(string s) =>
            s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

        /// <summary>Sec-MS-GEC: SHA256 от округлённого до 5 минут FILETIME + токен (как в edge_tts).</summary>
        private static string SecMsGec(long skewSeconds)
        {
            long unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + skewSeconds;
            long rounded = unix - unix % 300;
            long ticks = (rounded + 11644473600L) * 10000000L;   // FILETIME: 100-нс интервалы с 1601 года
            byte[] hash = SHA256.HashData(Encoding.ASCII.GetBytes(ticks + ClientToken));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static byte[] SynthOnce(string text, string voice, int ratePct)
        {
            Exception? last = null;
            foreach (long skew in new long[] { 0, -300, 300, -600, 600 })
            {
                try { return SynthWithSkew(text, voice, ratePct, skew); }
                catch (Exception e) { last = e; }
            }
            throw last ?? new InvalidOperationException("EdgeTTS не ответил");
        }

        private static byte[] SynthWithSkew(string text, string voice, int ratePct, long skew)
        {
            string connId = Guid.NewGuid().ToString("N");
            string url = "wss://speech.platform.bing.com/consumer/speech/synthesize/readaloud/edge/v1" +
                         "?TrustedClientToken=" + ClientToken + "&ConnectionId=" + connId;
            using var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("Origin", "chrome-extension://jdiccldimpdaibmpdkjnbmckianbfold");
            ws.Options.SetRequestHeader("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36 Edg/143.0.0.0");
            ws.Options.SetRequestHeader("Sec-MS-GEC", SecMsGec(skew));
            ws.Options.SetRequestHeader("Sec-MS-GEC-Version", GecVersion);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            ws.ConnectAsync(new Uri(url), cts.Token).GetAwaiter().GetResult();

            string now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            string config = "{\"context\":{\"synthesis\":{\"audio\":{\"metadataoptions\":" +
                            "{\"sentenceBoundaryEnabled\":false,\"wordBoundaryEnabled\":false}," +
                            "\"outputFormat\":\"audio-24khz-48kbitrate-mono-mp3\"}}}}";
            SendText(ws, "Path: synthesis.context\r\nX-Timestamp:" + now + "\r\n" +
                         "Content-Type: application/json; charset=utf-8\r\n\r\n" + config, cts.Token);

            string rate = (ratePct >= 0 ? "+" : "") + ratePct + "%";
            string ssml = "<speak version=\"1.0\" xmlns=\"http://www.w3.org/2001/10/synthesis\" xml:lang=\"ru-RU\">" +
                          "<voice name=\"" + voice + "\"><prosody rate=\"" + rate + "\">" + XmlEsc(text) +
                          "</prosody></voice></speak>";
            SendText(ws, "Path: synthesis.ssml\r\nX-RequestId:" + Guid.NewGuid().ToString("N") + "\r\nX-Timestamp:" + now +
                         "\r\nContent-Type: application/ssml+xml\r\n\r\n" + ssml, cts.Token);

            var audio = new List<byte>();
            var buf = new byte[65536];
            while (true)
            {
                using var ms = new System.IO.MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = ws.ReceiveAsync(new ArraySegment<byte>(buf), cts.Token).GetAwaiter().GetResult();
                    if (r.MessageType == WebSocketMessageType.Close)
                        throw new InvalidOperationException("соединение закрыто сервисом голоса");
                    ms.Write(buf, 0, r.Count);
                } while (!r.EndOfMessage);

                byte[] frame = ms.ToArray();
                if (r.MessageType == WebSocketMessageType.Binary)
                {
                    int sep = IndexOf(frame, "\r\n\r\n");
                    if (sep >= 0) audio.AddRange(new ArraySegment<byte>(frame, sep + 4, frame.Length - sep - 4));
                    else audio.AddRange(frame);
                }
                else
                {
                    string txt = Encoding.UTF8.GetString(frame);
                    if (txt.Contains("turn.end")) break;
                }
            }
            try { ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None).GetAwaiter().GetResult(); } catch { }
            return audio.ToArray();
        }

        private static void SendText(ClientWebSocket ws, string s, CancellationToken ct) =>
            ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(s)), WebSocketMessageType.Text, true, ct)
              .GetAwaiter().GetResult();

        private static int IndexOf(byte[] data, string marker)
        {
            var m = Encoding.ASCII.GetBytes(marker);
            for (int i = 0; i + m.Length <= data.Length; i++)
            {
                bool ok = true;
                for (int j = 0; j < m.Length; j++) if (data[i + j] != m[j]) { ok = false; break; }
                if (ok) return i;
            }
            return -1;
        }
    }
}
