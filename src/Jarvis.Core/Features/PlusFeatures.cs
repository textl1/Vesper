using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Jarvis.Core.Features;

/// <summary>
/// Дополнительные возможности: озвучка (PowerShell/SAPI), JSON-память, таймер учёбы.
/// Самодостаточный класс, без зависимостей от остального проекта.
/// </summary>
public sealed class PlusFeatures
{
    private readonly string _memoryPath;
    private readonly Dictionary<string, string> _memory = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _studyCts;

    public PlusFeatures(string? memoryPath = null)
    {
        _memoryPath = memoryPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Vesper", "memory.json");
        LoadMemory();
    }

    /// <summary>Синтез нейроголосом для /api/tts (mp3 или null — панель тогда говорит голосом Windows).</summary>
    public byte[]? EdgeSynth(string text, double rate = 1.0) => EdgeTts.Synthesize(text, rate);

    /// <summary>Состояние нейроголоса для /api/tts/info.</summary>
    public (bool enabled, string? voice, string? reason) EdgeInfo() => EdgeTts.Info();

    public void Speak(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        // сначала нейросетевой голос (если настроен и сервис ответил), иначе — System.Speech
        try
        {
            byte[]? mp3 = EdgeTts.Synthesize(text);
            if (mp3 != null && PlayMp3(mp3)) return;
        }
        catch { /* ниже — запасной голос Windows */ }

        var safe = text.Replace("\r\n", " ").Replace("\n", " ").Replace("'", "''");
        var script =
            "Add-Type -AssemblyName System.Speech; " +
            "$s = New-Object System.Speech.Synthesis.SpeechSynthesizer; " +
            "$s.Speak('" + safe + "'); $s.Dispose()";

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{script}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var p = Process.Start(psi);
            p?.WaitForExit();
        }
        catch { /* без звука — молча */ }
    }

    public Task SpeakAsync(string text) => Task.Run(() => Speak(text));

    /// <summary>Проигрывает mp3 через NAudio. false — не удалось (вызывающий уйдёт в SAPI).</summary>
    private static bool PlayMp3(byte[] mp3)
    {
        try
        {
            using var ms = new MemoryStream(mp3);
            using var reader = new NAudio.Wave.Mp3FileReader(ms);
            using var wo = new NAudio.Wave.WaveOutEvent();
            wo.Init(reader);
            wo.Play();
            while (wo.PlaybackState == NAudio.Wave.PlaybackState.Playing)
                Thread.Sleep(50);
            return true;
        }
        catch { return false; }
    }

    public void Remember(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        _memory[key] = value ?? string.Empty;
        SaveMemory();
    }

    public string? Recall(string key) =>
        _memory.TryGetValue(key, out var value) ? value : null;

    /// <summary>Вся память целиком (для панели).</summary>
    public Dictionary<string, string> RecallAll() => new(_memory);

    public bool Forget(string key)
    {
        if (!_memory.Remove(key)) return false;
        SaveMemory();
        return true;
    }

    private void LoadMemory()
    {
        _memory.Clear();
        if (!File.Exists(_memoryPath)) return;
        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(
                File.ReadAllText(_memoryPath));
            if (dict != null)
                foreach (var kv in dict) _memory[kv.Key] = kv.Value ?? string.Empty;
        }
        catch { /* битый файл — начинаем с чистой памяти */ }
    }

    private void SaveMemory()
    {
        try
        {
            var dir = Path.GetDirectoryName(_memoryPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_memoryPath,
                JsonSerializer.Serialize(_memory, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* диск недоступен — молча */ }
    }

    public event Action? StudyFinished;

    public void StartStudyTimer(int minutes, Action? onFinished = null)
    {
        if (minutes <= 0) throw new ArgumentOutOfRangeException(nameof(minutes));
        StopStudyTimer();

        var cts = new CancellationTokenSource();
        _studyCts = cts;

        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(minutes), cts.Token);
                onFinished?.Invoke();
                StudyFinished?.Invoke();
            }
            catch (TaskCanceledException) { /* таймер остановлен */ }
        }, cts.Token);
    }

    public void StopStudyTimer()
    {
        _studyCts?.Cancel();
        _studyCts?.Dispose();
        _studyCts = null;
    }
}
