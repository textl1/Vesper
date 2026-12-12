using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Jarvis.Core.Windows
{
    /// <summary>
    /// </summary>
    public static class SystemControl
    {
        [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
        private const int KEYEVENTF_KEYUP = 0x0002;

        /// <summary>Устанавливает громкость 0-100. Возвращает true, если точно (через Core Audio API).</summary>
        public static bool SetVolume(int pct)
        {
            pct = Math.Max(0, Math.Min(100, pct));
            try
            {
                // Попытка через Core Audio API (нужен COM-интерфейс IAudioEndpointVolume)
                if (CoreAudio.SetMasterVolume(pct / 100.0f))
                    return true;
            }
            catch { }

            // Запасной способ: сбрасываем звук в ноль и поднимаем клавишей (шаг 2%)
            Input.Press("voldown", 50);
            Input.Press("volup", pct / 2);
            return false;
        }

        /// <summary>Устанавливает яркость экрана 0-100 (ноутбуки). Возвращает true при успехе.</summary>
        public static bool SetBrightness(int pct)
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return false;
            try
            {
                string cmd = $"(Get-WmiObject -Namespace root/WMI -Class WmiMonitorBrightnessMethods).WmiSetBrightness(1,{Math.Max(0, Math.Min(100, pct))})";
                var psi = new ProcessStartInfo("powershell", $"-NoProfile -Command \"{cmd}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                var r = Process.Start(psi);
                r?.WaitForExit(20000);
                return r?.ExitCode == 0;
            }
            catch { return false; }
        }

        /// <summary>Звуковой сигнал из 3 писков (в фоне).</summary>
        public static void BeepAsync()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return;
            new System.Threading.Thread(() => {
                try
                {
                    for (int i = 0; i < 3; i++)
                    {
                        Console.Beep(1000, 250);
                        System.Threading.Thread.Sleep(100);
                    }
                }
                catch { }
            }) { IsBackground = true }.Start();
        }
    }

    /// <summary>
    /// Реализация через COM IAudioEndpointVolume.
    /// </summary>
    internal static class CoreAudio
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] private class MMDeviceEnumerator { }
        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            int NotUsed();
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        }
        [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice { [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, out IAudioEndpointVolume volume); }
        [Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolume
        {
            [PreserveSig] int RegisterControlChangeNotify(IntPtr pNotify);
            [PreserveSig] int UnregisterControlChangeNotify(IntPtr pNotify);
            [PreserveSig] int GetChannelCount(out int channelCount);
            [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, IntPtr pguidEventContext);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, IntPtr pguidEventContext);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }

        private static readonly Guid IID_IAudioEndpointVolume = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");

        public static bool SetMasterVolume(float level)
        {
            try
            {
                var enumerator = new MMDeviceEnumerator() as IMMDeviceEnumerator;
                if (enumerator == null) return false;
                int hr = enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eConsole */, out IMMDevice device);
                if (hr != 0 || device == null) return false;
                Guid iid = IID_IAudioEndpointVolume;
                hr = device.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out IAudioEndpointVolume volume);
                if (hr != 0 || volume == null) return false;
                volume.SetMasterVolumeLevelScalar(level, IntPtr.Zero);
                if (level > 0) volume.SetMute(false, IntPtr.Zero);
                return true;
            }
            catch { return false; }
        }
    }
}
