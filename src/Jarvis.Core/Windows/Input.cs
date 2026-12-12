using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Jarvis.Core.Windows
{
    /// <summary>
    /// </summary>
    public static class Input
    {
        private const int KEYEVENTF_EXTENDEDKEY = 0x0001;
        private const int KEYEVENTF_KEYUP = 0x0002;
        private const int KEYEVENTF_UNICODE = 0x0004;

        private const int MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const int MOUSEEVENTF_LEFTUP = 0x0004;
        private const int MOUSEEVENTF_RIGHTDOWN = 0x0008;
        private const int MOUSEEVENTF_RIGHTUP = 0x0010;
        private const int MOUSEEVENTF_WHEEL = 0x0800;

        private static readonly HashSet<int> ExtendedKeys = new HashSet<int> {
            0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0x5B
        };

        private static readonly Dictionary<string, int> VkMap = new Dictionary<string, int> {
            ["ctrl"]=0x11, ["shift"]=0x10, ["alt"]=0x12, ["win"]=0x5B, ["esc"]=0x1B, ["tab"]=0x09,
            ["enter"]=0x0D, ["space"]=0x20, ["delete"]=0x2E, ["left"]=0x25, ["up"]=0x26, ["right"]=0x27, ["down"]=0x28,
            ["."]=0xBE, ["f4"]=0x73, ["f5"]=0x74, ["f11"]=0x7A,
            ["volmute"]=0xAD, ["voldown"]=0xAE, ["volup"]=0xAF, ["next"]=0xB0, ["prev"]=0xB1, ["playpause"]=0xB3,
            ["backspace"]=0x08, ["home"]=0x24, ["end"]=0x23, ["pageup"]=0x21, ["pagedown"]=0x22, [","]=0xBC,
            ["prtsc"]=0x2C, ["plus"]=0xBB, ["minus"]=0xBD, ["/"]=0xBF
        };

        private static int Vk(string k)
        {
            if (VkMap.TryGetValue(k, out int v)) return v;
            var m = System.Text.RegularExpressions.Regex.Match(k, @"^f(\d{1,2})$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success)
            {
                int n = int.Parse(m.Groups[1].Value);
                if (n >= 1 && n <= 12) return 0x6F + n;
            }
            return char.ToUpperInvariant(k[0]);
        }

        [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
        [DllImport("user32.dll")] private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);
        [DllImport("user32.dll")] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [StructLayout(LayoutKind.Sequential)] private struct INPUT
        {
            public uint type; public InputUnion u;
        }
        [StructLayout(LayoutKind.Explicit)] private struct InputUnion
        {
            [FieldOffset(0)] public KEYBDINPUT ki;
        }
        [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT
        {
            public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public UIntPtr dwExtraInfo;
        }

        /// <summary>Нажимает сочетание клавиш, например «ctrl+shift+t».</summary>
        public static void Press(string combo, int times = 1)
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return;
            int[] vks = combo.Split('+').Select(Vk).ToArray();
            for (int t = 0; t < times; t++)
            {
                foreach (int vk in vks)
                    keybd_event((byte)vk, 0, (uint)(ExtendedKeys.Contains(vk) ? KEYEVENTF_EXTENDEDKEY : 0), UIntPtr.Zero);
                for (int i = vks.Length - 1; i >= 0; i--)
                    keybd_event((byte)vks[i], 0, (uint)(ExtendedKeys.Contains(vks[i]) ? KEYEVENTF_EXTENDEDKEY : 0) | KEYEVENTF_KEYUP, UIntPtr.Zero);
                Thread.Sleep(30);
            }
        }

        /// <summary>Вводит любой текст (в том числе русский) через SendInput с KEYEVENTF_UNICODE.</summary>
        public static void TypeText(string text)
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return;
            foreach (char ch in text)
            {
                if (ch == '\r' || ch == '\n') { Press("enter"); continue; }
                ushort code = ch;
                var inputs = new INPUT[2];
                inputs[0] = new INPUT { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = code, dwFlags = KEYEVENTF_UNICODE } } };
                inputs[1] = new INPUT { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = code, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } } };
                SendInput(2, inputs, Marshal.SizeOf<INPUT>());
                Thread.Sleep(4);
            }
        }

        /// <summary>Клик мыши: left, right, double.</summary>
        public static void MouseClick(string kind)
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return;
            uint down, up;
            int times = 1;
            if (kind == "right") { down = MOUSEEVENTF_RIGHTDOWN; up = MOUSEEVENTF_RIGHTUP; }
            else { down = MOUSEEVENTF_LEFTDOWN; up = MOUSEEVENTF_LEFTUP; }
            if (kind == "double") times = 2;

            for (int i = 0; i < times; i++)
            {
                mouse_event(down, 0, 0, 0, UIntPtr.Zero);
                mouse_event(up, 0, 0, 0, UIntPtr.Zero);
                Thread.Sleep(60);
            }
        }

        /// <summary>Прокрутка мыши. Положительное число — вверх, отрицательное — вниз.</summary>
        public static void MouseScroll(int notches)
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return;
            int step = notches > 0 ? 120 : -120;
            for (int i = 0; i < Math.Abs(notches); i++)
            {
                mouse_event(MOUSEEVENTF_WHEEL, 0, 0, (uint)step, UIntPtr.Zero);
                Thread.Sleep(20);
            }
        }
    }
}
