using System;
using System.Collections.Generic;
using System.Linq;
using NAudio.CoreAudioApi;

namespace Jarvis.Core.Audio
{
    /// <summary>
    /// Утилиты для работы с аудиоустройствами.
    /// </summary>
    public static class AudioDeviceHelper
    {
        /// <summary>
        /// Устанавливает громкость 0-100 на устройстве вывода по умолчанию
        /// (NAudio, MMDeviceEnumerator.GetDefaultAudioEndpoint(Render, Multimedia) → MasterVolumeLevelScalar).
        /// </summary>
        public static bool SetMasterVolume(int pct)
        {
            try
            {
                float level = Math.Max(0f, Math.Min(1f, pct / 100f));
                using var enumerator = new MMDeviceEnumerator();
                using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                device.AudioEndpointVolume.MasterVolumeLevelScalar = level;
                return true;
            }
            catch { return false; }
        }
        /// <summary>
        /// Возвращает список всех устройств ввода (микрофонов).
        /// </summary>
        public static List<AudioDeviceInfo> GetInputDevices()
        {
            var devices = new List<AudioDeviceInfo>();

            // Используем NAudio для перечисления устройств
            using (var enumerator = new NAudio.Wave.WaveInEvent())
            {
                int deviceCount = NAudio.Wave.WaveInEvent.DeviceCount;

                for (int i = 0; i < deviceCount; i++)
                {
                    try
                    {
                        var caps = NAudio.Wave.WaveInEvent.GetCapabilities(i);
                        if (caps.Channels > 0) // Это устройство ввода
                        {
                            devices.Add(new AudioDeviceInfo
                            {
                                Index = i,
                                Name = caps.ProductName
                            });
                        }
                    }
                    catch
                    {
                        // Пропускаем устройства, которые вызывают ошибки
                    }
                }
            }

            return devices;
        }

        /// <summary>
        /// Возвращает имя устройства по умолчанию (или null, если нет).
        /// </summary>
        public static string GetDefaultInputDevice()
        {
            try
            {
                using (var waveIn = new NAudio.Wave.WaveInEvent())
                {
                    var caps = NAudio.Wave.WaveInEvent.GetCapabilities(waveIn.DeviceNumber);
                    return caps.ProductName;
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Возвращает true, если найден микрофон.
        /// </summary>
        public static bool HasInputDevice()
        {
            return GetInputDevices().Count > 0;
        }
    }
}