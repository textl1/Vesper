using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Jarvis.Core.Windows
{
    /// <summary>
    /// </summary>
    public static class WindowsApi
    {
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool LockWorkStation();
        [DllImport("user32.dll")] private static extern IntPtr SendMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern int GetWindowTextLengthW(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        /// <summary>Сворачивание/разворачивание окон. Возвращает ответ или null, если это не команда про окна.</summary>
        public static string? WindowsReply(string t)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(t, @"(сверни|свернуть|разверни|развернуть|верни окна|покажи рабочий стол|убери (все )?окна)"))
                return null;
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
                return "Управление окнами работает только в Windows, сэр.";

            try
            {
                if (System.Text.RegularExpressions.Regex.IsMatch(t, @"разверни|развернуть") &&
                    System.Text.RegularExpressions.Regex.IsMatch(t, @"окно\b|на весь экран"))
                {
                    ShowWindow(GetForegroundWindow(), 3); // SW_MAXIMIZE
                    return "Разворачиваю окно.";
                }
                if (System.Text.RegularExpressions.Regex.IsMatch(t, @"разверни|развернуть|верни окна"))
                {
                    Input.Press("win+shift+m");
                    return "Возвращаю окна.";
                }
                if (System.Text.RegularExpressions.Regex.IsMatch(t, @"все|всё|рабочий стол|убери|окна\b"))
                {
                    Input.Press("win+d");
                    return "Сворачиваю все окна.";
                }
                ShowWindow(GetForegroundWindow(), 6); // SW_MINIMIZE
                return "Сворачиваю окно.";
            }
            catch (Exception e)
            {
                return $"Не получилось управлять окнами: {e.Message}";
            }
        }

        /// <summary>Заголовок активного окна (для проверки «это YouTube?»).</summary>
        public static string ActiveTitle()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return "";
            try
            {
                IntPtr h = GetForegroundWindow();
                int n = GetWindowTextLengthW(h);
                var buf = new StringBuilder(n + 1);
                GetWindowTextW(h, buf, n + 1);
                return buf.ToString();
            }
            catch { return ""; }
        }

        /// <summary>Блокировка, сон, выключение монитора с задержкой.</summary>
        public static void SystemAction(string kind, double delaySec = 3.0)
        {
            new System.Threading.Thread(() => {
                System.Threading.Thread.Sleep(TimeSpan.FromSeconds(delaySec));
                try
                {
                    if (kind == "lock") LockWorkStation();
                    else if (kind == "sleep")
                        System.Diagnostics.Process.Start("rundll32.exe", "powrprof.dll,SetSuspendState 0,1,0");
                    else if (kind == "monitor_off")
                        SendMessageW((IntPtr)0xFFFF, 0x0112, (IntPtr)0xF170, (IntPtr)2);
                }
                catch { }
            }) { IsBackground = true }.Start();
        }
    }
}
