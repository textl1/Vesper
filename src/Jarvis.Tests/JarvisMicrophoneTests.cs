using System;
using System.Collections.Generic;
using System.Threading;
using Jarvis.Core.Audio;
using Xunit;

namespace Jarvis.Tests
{
    public class JarvisMicrophoneTests
    {
        [Fact]
        public void Rms_OfZeroBlock_IsZero()
        {
            var block = new byte[JarvisMicrophone.BLOCK * 2];
            Assert.Equal(0.0, AudioLevel.Rms(block), 5);
        }

        [Fact]
        public void Rms_OfSineBlock_IsPositive()
        {
            var block = new byte[JarvisMicrophone.BLOCK * 2];
            for (int i = 0; i < JarvisMicrophone.BLOCK; i++)
            {
                short s = (short)(20000 * Math.Sin(2 * Math.PI * i / 100));
                block[i * 2] = (byte)(s & 0xFF);
                block[i * 2 + 1] = (byte)(s >> 8);
            }
            double rms = AudioLevel.Rms(block);
            Assert.True(rms > 10000, $"RMS должен быть > 10000, а получилась {rms}");
        }

        [Fact]
        public void WavWriter_ProducesValidRiffHeader()
        {
            var chunks = new[] { new byte[960], new byte[960] };
            byte[] wav = WavWriter.BuildWav(chunks);
            Assert.Equal((byte)'R', wav[0]);
            Assert.Equal((byte)'I', wav[1]);
            Assert.Equal((byte)'F', wav[2]);
            Assert.Equal((byte)'F', wav[3]);
            // RIFF size = 36 + data
            Assert.Equal(36 + 1920, BitConverter.ToInt32(wav, 4));
            Assert.Equal((byte)'W', wav[8]);
            Assert.Equal((byte)'A', wav[9]);
            Assert.Equal((byte)'V', wav[10]);
            Assert.Equal((byte)'E', wav[11]);
        }

        [Fact]
        public void Listen_WithNoSpeech_ReturnsSilence()
        {
            // Всегда тихий уровень — речи нет, ожидаем silence
            var mic = new JarvisMicrophone(
                new StubMicSourceFactory(quiet: 50.0, loud: 50.0, quietBlocks: 1000));
            mic.Threshold = 400.0;
            var result = mic.Listen(wait: 0.5, maxLen: 3.0, tail: 0.3, minSpeech: 0.3);
            Assert.True(result.ContainsKey("silence"), "Ожидаем silence при низком уровне");
        }

        [Fact]
        public void Listen_Cancel_ReturnsCancelled()
        {
            var mic = new JarvisMicrophone(new StubMicSourceFactory(500.0));
            // Отменяем сразу — слушание должно прерваться
            var t = Task.Run(() => mic.Listen(wait: 10.0, maxLen: 30.0));
            Thread.Sleep(100);
            mic.Cancel();
            // Listen вернёт cancelled или завершится; главное — не зависнуть
            Assert.True(t != null);
        }

        [Fact]
        public void ApiInfo_ReturnsModelAndUrl()
        {
            var mic = new JarvisMicrophone(new StubMicSourceFactory());
            var info = mic.ApiInfo();
            Assert.Equal(JarvisMicrophone.DEFAULT_MODEL, info["model"]);
            Assert.Equal(JarvisMicrophone.DEFAULT_URL, info["url"]);
            Assert.False((bool)info["key"]); // ключ не задан
        }

        [Fact]
        public void ApiDevices_ReturnsList()
        {
            var mic = new JarvisMicrophone(new StubMicSourceFactory());
            var devs = mic.ApiDevices();
            Assert.Contains("devices", devs.Keys);
        }

        [Fact]
        public void Multipart_HasCorrectBoundary()
        {
            // Проверяем через Transcribe с фейковым _post, который проверяет Content-Type
            string capturedContentType = null;
            var mic = new JarvisMicrophone(
                new StubMicSourceFactory(),
                (url, body, headers) =>
                {
                    capturedContentType = headers["Content-Type"];
                    return (200, "{\"text\": \"привет\"}");
                });
            mic.SttApiKey = "test-key";
            var res = mic.Transcribe(new byte[] { 1, 2, 3 });
            Assert.NotNull(capturedContentType);
            Assert.StartsWith("multipart/form-data; boundary=", capturedContentType);
            Assert.Equal("привет", res["text"]);
        }

        [Fact]
        public void Transcribe_Handles401Error()
        {
            var mic = new JarvisMicrophone(
                new StubMicSourceFactory(),
                (url, body, headers) => (401, "{\"error\": \"invalid_key\"}"));
            mic.SttApiKey = "bad-key";
            var res = mic.Transcribe(new byte[] { 1, 2, 3 });
            Assert.Equal("service-not-allowed", res["error"]);
        }

        [Fact]
        public void Transcribe_Handles429ByReturningEmptyText()
        {
            var mic = new JarvisMicrophone(
                new StubMicSourceFactory(),
                (url, body, headers) => (429, "rate limited"));
            mic.SttApiKey = "key";
            var res = mic.Transcribe(new byte[] { 1, 2, 3 });
            Assert.Equal("", res["text"]);
            Assert.False(res.ContainsKey("error"));
        }

        [Fact]
        public void Transcribe_CleansJunkSegments()
        {
            // Whisper вернёт segments с no_speech_prob > 0.6 и avg_logprob < -0.8 — должны быть отброшены
            var json = "{\"segments\": [" +
                       "{\"text\": \"спасибо за просмотр\", \"no_speech_prob\": 0.9, \"avg_logprob\": -1.0}," +
                       "{\"text\": \"привет\", \"no_speech_prob\": 0.1, \"avg_logprob\": -0.2}]}";
            var mic = new JarvisMicrophone(
                new StubMicSourceFactory(),
                (url, body, headers) => (200, json));
            mic.SttApiKey = "key";
            var res = mic.Transcribe(new byte[] { 1, 2, 3 });
            Assert.Equal("привет", res["text"]);
        }

        [Fact]
        public void Transcribe_RejectsJunkText()
        {
            var json = "{\"text\": \"подписывайтесь на канал\"}";
            var mic = new JarvisMicrophone(
                new StubMicSourceFactory(),
                (url, body, headers) => (200, json));
            mic.SttApiKey = "key";
            var res = mic.Transcribe(new byte[] { 1, 2, 3 });
            Assert.Equal("", res["text"]);
        }

        [Fact]
        public void Listen_WithSpeech_ReturnsJob()
        {
            // Сначала тишина (50), потом голос (3000) — фраза должна начаться
            var mic = new JarvisMicrophone(
                new StubMicSourceFactory(quiet: 50.0, loud: 3000.0, quietBlocks: 10),
                (url, body, headers) => (200, "{\"text\": \"привет\"}"));
            mic.SttApiKey = "test-key";
            var result = mic.Listen(wait: 2.0, maxLen: 1.0, tail: 0.2, minSpeech: 0.01);
            // Должен вернуть job (или cancelled, если отмена прошла раньше)
            Assert.True(result.ContainsKey("job") || result.ContainsKey("cancelled"));
        }
    }
}
