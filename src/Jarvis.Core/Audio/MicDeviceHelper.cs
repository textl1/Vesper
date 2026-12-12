using System;
using System.Collections.Generic;
using NAudio.CoreAudioApi;

namespace Jarvis.Core.Audio
{
    /// <summary>
    /// Возвращает микрофоны одного (основного) звукового интерфейса Windows, без повторов
    /// и без «Переназначения звуков».
    /// </summary>
    public static class MicDeviceHelper
    {
        public static List<(int Index, string Name)> GetInputDevices()
        {
            var result = new List<(int, string)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
                int index = 0;
                foreach (var device in devices)
                {
                    string name = device.FriendlyName?.Trim() ?? "";
                    if (string.IsNullOrEmpty(name)) continue;
                    if (seen.Contains(name)) continue;
                    if (name.ToLowerInvariant().Contains("переназначение")) continue;
                    if (name.ToLowerInvariant().Contains("sound mapper")) continue;

                    seen.Add(name);
                    result.Add((index, name));
                    index++;
                }
            }
            catch
            {
                // Если CoreAudio недоступен, возвращаем пустой список
            }

            return result;
        }

        /// <summary>
        /// Разрешает устройство по номеру или названию. Пустая строка — микрофон Windows по умолчанию.
        /// Возвращает индекс устройства или -1 (по умолчанию).
        /// </summary>
        public static int ResolveDevice(string want)
        {
            if (string.IsNullOrWhiteSpace(want))
                return -1;

            want = want.Trim();
            if (int.TryParse(want, out int number))
                return number;

            string low = want.ToLowerInvariant();
            var devices = GetInputDevices();

            // Полное совпадение
            foreach (var (_, name) in devices)
                if (name.Equals(want, StringComparison.OrdinalIgnoreCase))
                    return devices.FindIndex(d => d.Name == name);

            // Начало названия
            foreach (var (_, name) in devices)
                if (name.ToLowerInvariant().StartsWith(low))
                    return devices.FindIndex(d => d.Name == name);

            // Подстрока
            foreach (var (_, name) in devices)
                if (name.ToLowerInvariant().Contains(low))
                    return devices.FindIndex(d => d.Name == name);

            return -1;
        }

        /// <summary>
        /// Имя устройства ввода по умолчанию (для диагностики).
        /// </summary>
        public static string GetDefaultInputName()
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
                return device?.FriendlyName;
            }
            catch
            {
                return null;
            }
        }
    }
}
