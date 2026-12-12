using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using Jarvis.Core.Ai;
using Jarvis.Core.Commands;
using Jarvis.Core.Features;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Jarvis.App
{
    public sealed class MainForm : Form
    {
        private readonly PlusFeatures _plus = new();
        private readonly LocalServer _server;
        private readonly WebView2 _wv = new();
        private const string AppUrl = "http://127.0.0.1:5000/jarvis-local.html?app=1";
        private readonly bool _startHidden;

        private readonly double _scale;              // GetDpiForSystem()/96
        private readonly int _winWlog, _winHlog;     // логические точка-окна
        private int _ox, _oy;                        // смещение в логических px (island_prefs.json)
        private double _lastShapeW = 172;            // последняя ширина острова, CSS px (для слежения за курсором: >420 — открыт)
        private bool _prefHidegames = true, _prefHidecap, _prefIndic = true, _prefHotkeys = true;

        private Point _dragStartPhys;
        private bool _dragging;

        private NotifyIcon _tray;
        private ToolStripMenuItem _trayAutoItem;
        private bool _quit;
        private bool _trayHidden;                    // спрятано крестиком/стартом --tray (показывается из трея/хоткеев)
        private bool _fsHidden;                      // спрятано из-за полноэкранной игры
        private bool? _capsPrev;
        private string _langPrev;
        private int _watchTick;
        private DateTime _showGraceUntil;              // после явного показа не прятать из-за игр N секунд
        private int _ilogN;

        private void Ilog(string msg)
        {
            try
            {
                if (++_ilogN > 5000) return;
                File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "island.log"),
                    DateTime.Now.ToString("HH:mm:ss ") + msg + "\n");
            }
            catch { }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MONITORINFO { public int CbSize; public RECT RcMonitor; public RECT RcWork; public uint Flags; }

        [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
        [DllImport("user32.dll", SetLastError = true)] private static extern int SetWindowRgn(IntPtr h, IntPtr rgn, bool redraw);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int x0, int y0, int x1, int y1, int w, int h);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
        [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr h, uint a);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref uint val, int size);
        [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr h, int id);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point pt);
        [DllImport("user32.dll")] private static extern short GetKeyState(int vk);
        [DllImport("user32.dll")] private static extern IntPtr GetKeyboardLayout(uint threadId);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int idx);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT rc);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool GetMonitorInfo(IntPtr h, ref MONITORINFO mi);

        private const int WM_HOTKEY = 0x0312;
        private static readonly Dictionary<long, string> LangNames = new()
        {
            { 0x419, "RU" }, { 0x409, "EN" }, { 0x809, "EN" }, { 0x422, "UK" },
            { 0x407, "DE" }, { 0x40C, "FR" }, { 0x40A, "ES" }, { 0x415, "PL" }, { 0x41F, "TR" }
        };

        private const string BridgeShim = @"
window.__wv2 = 1;
(function () {
  var send = function (api, args) { try { window.chrome.webview.postMessage({ api: api, args: args || [] }); } catch (e) {} };
  window.pywebview = { api: {
    setShape: function (vw, l, t, w, h, r) { send('setShape', [vw, l, t, w, h, r]); return Promise.resolve(true); },
    setSize: function (w, h) { return Promise.resolve(true); },
    hostSize: function (w, h, t, r, settled) { send('hostSize', [w, h, t, r, settled ? 1 : 0]); return Promise.resolve(true); },
    setPrefs: function (d) { send('setPrefs', [d]); return Promise.resolve(true); },
    dragStart: function () { send('dragStart', []); return Promise.resolve(true); },
    dragBy: function (x, y) { send('dragBy', [x, y]); return Promise.resolve(true); },
    dragEnd: function () { send('dragEnd', []); return Promise.resolve(true); },
    resetPos: function () { send('resetPos', []); return Promise.resolve(true); },
    pickFile: function () { return new Promise(function (res) { var id = (window.__pickId = (window.__pickId || 0) + 1); window.__pickRes = window.__pickRes || {}; window.__pickRes[id] = res; send('pickFile', [id]); }); }
  } };
  window.__pickDone = function (id, p) { var r = window.__pickRes && window.__pickRes[id]; if (r) { delete window.__pickRes[id]; r(p || ''); } };
  window.addEventListener('DOMContentLoaded', function () { window.dispatchEvent(new Event('pywebviewready')); });
})();";

        public MainForm(bool startHidden = false)
        {
            _startHidden = startHidden;
            _trayHidden = startHidden;
            _scale = GetDpiForSystem() / 96.0;
            PrefsLoad();

            var b = Screen.PrimaryScreen.Bounds;
            double sw = b.Width / _scale, sh = b.Height / _scale;                 // логический экран
            _winWlog = (int)Math.Min(1060, sw);
            _winHlog = (int)Math.Min(800, Math.Max(200, sh - 30));
            int pw = Math.Max(100, (int)Math.Round(_winWlog * _scale));
            int ph = Math.Max(40, (int)Math.Round(_winHlog * _scale));
            Size = new Size(Math.Min(pw, b.Width), Math.Min(ph, b.Height));        // фиксированное окно, размер на лету не меняется
            StartPosition = FormStartPosition.Manual;
            Location = PhysPos();

            FormBorderStyle = FormBorderStyle.None;
            TopMost = true;
            var key = Color.FromArgb(1, 2, 3);                                     // "#010203": как background_color в pywebview (transparent=True) и в первой C#-версии
            BackColor = key;
            TransparencyKey = key;                                                   // colorkey-слой: SetWindowRgn не перезаливает текстуру окна — нет мерцания WebView2 при раскрытии (Opacity<1 давал alpha-layered и дёрганье)
            ShowInTaskbar = false;
            Text = "Vesper";
            _showGraceUntil = DateTime.Now.AddSeconds(5);                            // при старте не прятаться из-за полноэкранного фона

            _wv.Dock = DockStyle.Fill;
            _wv.DefaultBackgroundColor = Color.Transparent;
            _wv.CoreWebView2InitializationCompleted += async (s, e) =>
            {
                if (!e.IsSuccess) return;
                var core = _wv.CoreWebView2;
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.PermissionRequested += (ps, pe) =>
                {
                    if (pe.PermissionKind == CoreWebView2PermissionKind.Microphone)
                    {
                        var pd = pe.GetDeferral();
                        pe.State = CoreWebView2PermissionState.Allow;
                        pd.Complete();
                    }
                };
                core.WebMessageReceived += OnWebMessage;
                await core.AddScriptToExecuteOnDocumentCreatedAsync(BridgeShim);
                _wv.Source = new Uri(AppUrl);
            };
            _wv.NavigationCompleted += async (s, e) =>
            {
                if (!e.IsSuccess)
                {
                    await Task.Delay(1500);
                    _wv.Source = new Uri(AppUrl);
                }
            };
            Controls.Add(_wv);

            SettingsStore.ApplyKeys();
            var ai = new AiIntentClient(SettingsStore.Get("LLM_API_KEY"));
            CommandHandler.SetAi(ai);

            _server = new LocalServer(_plus, ai)
            {
                OnShow = () => BeginInvoke(new Action(() => { ShowIsland(); Js("window.islandOpen && window.islandOpen()"); }))
            };

            // слежение за курсором (глаза) — 50 мс; Caps/раскладка/игры — 250 мс
            var cursorTimer = new System.Windows.Forms.Timer { Interval = 50 };
            cursorTimer.Tick += (s, e) => CursorTick();
            cursorTimer.Start();
            var watchTimer = new System.Windows.Forms.Timer { Interval = 250 };
            watchTimer.Tick += (s, e) => WatchTick();
            watchTimer.Start();

            SetupTray();

            var showThread = new System.Threading.Thread(() =>
            {
                while (true)
                {
                    try { Program.ShowEvent.WaitOne(); }
                    catch { return; }
                    try { BeginInvoke(new Action(() => { ShowIsland(); Js("window.islandOpen && window.islandOpen()"); })); } catch { return; }
                }
            }) { IsBackground = true };
            showThread.Start();

            Load += (s, e) =>
            {
                try { _server.Start(); } catch { }
                _ = _wv.EnsureCoreWebView2Async(null);
                if (_startHidden) Hide();
            };
            FormClosing += (s, e) =>
            {
                if (!_quit && _tray != null) { e.Cancel = true; _trayHidden = true; Hide(); return; }  // крестик/Alt+F4 — в трей
                _server.Stop();
                _tray?.Dispose();
            };
        }

        private Point PhysPos()
        {
            var b = Screen.PrimaryScreen.Bounds;
            double sw = b.Width / _scale;
            int lx = (int)((sw - _winWlog) / 2) + _ox;
            lx = Math.Max(-_winWlog + 200, Math.Min(lx, (int)sw - 200));
            int ly = Math.Max(0, Math.Min(_oy, (int)(b.Height / _scale) - 100));
            return new Point(b.X + (int)Math.Round(lx * _scale), b.Y + (int)Math.Round(ly * _scale));
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // гарантия старта: позиция по prefs (по умолчанию — сверху по центру), регион-капсула до первого setShape от страницы
            Location = PhysPos();
            TopMost = true;
            if (_tray != null) _tray.Visible = true;
            ApplyRegionPhys(DefaultShapePhys(), (int)Math.Round(34 * _scale));
            if (!_startHidden)
            {
                _trayHidden = false; _fsHidden = false;
                _showGraceUntil = DateTime.Now.AddSeconds(5);
                ApplyVisibility();
            }
            Ilog($"старт: экран={Screen.PrimaryScreen.Bounds} scale={_scale:F2} окно={Width}x{Height} loc={Location} ox={_ox} oy={_oy}");
        }

        private Rectangle DefaultShapePhys()
        {
            int wpx = (int)Math.Round(178 * _scale), hpx = (int)Math.Round(39 * _scale);
            return new Rectangle((Width - wpx) / 2, (int)Math.Round(4 * _scale), wpx, hpx);
        }

        private void ApplyRegionPhys(Rectangle r, int radiusPhys)
        {
            int d = Math.Min(2 * radiusPhys, Math.Min(r.Width, r.Height));
            if (d < 2) d = 2;
            IntPtr rgn = CreateRoundRectRgn(r.X, r.Y, r.Right + 1, r.Bottom + 1, d, d);
            if (rgn == IntPtr.Zero) return;
            if (SetWindowRgn(Handle, rgn, true) == 0) DeleteObject(rgn);
        }

        private string PrefsPath() => Path.Combine(AppContext.BaseDirectory, "island_prefs.json");

        private void PrefsLoad()
        {
            try
            {
                if (!File.Exists(PrefsPath())) return;
                using var doc = JsonDocument.Parse(File.ReadAllText(PrefsPath()));
                var r = doc.RootElement;
                bool Get(string k, bool def) => r.TryGetProperty(k, out var v) ? v.GetBoolean() : def;
                int GetI(string k) => r.TryGetProperty(k, out var v) && v.TryGetInt32(out var i) ? i : 0;
                _ox = GetI("ox"); _oy = GetI("oy");
                if (_ox > 10000 || _ox < -10000 || _oy > 10000 || _oy < -1000) { _ox = 0; _oy = 0; }   // мусорный файл — сверху по центру
                _prefHidegames = Get("hidegames", true); _prefHidecap = Get("hidecap", false);
                _prefIndic = Get("indic", true); _prefHotkeys = Get("hotkeys", true);
            }
            catch { }
        }

        private void PrefsSave()
        {
            try
            {
                File.WriteAllText(PrefsPath(), JsonSerializer.Serialize(new
                {
                    ox = _ox, oy = _oy, hidegames = _prefHidegames, hidecap = _prefHidecap, indic = _prefIndic, hotkeys = _prefHotkeys
                }));
            }
            catch { }
        }

        private void SetShape(double vw, double left, double top, double w, double h, double r)
        {
            _lastShapeW = w;
            if (vw <= 0 || w <= 0 || h <= 0) return;
            double sc = Width / vw;                                                // реальный масштаб: физ. px на CSS-px (DPI + зум автоматически)
            int x0 = (int)Math.Round(left * sc), y0 = (int)Math.Round(top * sc);
            int x1 = (int)Math.Round((left + w) * sc), y1 = (int)Math.Round((top + h) * sc);
            var rect = new Rectangle(x0, y0, Math.Max(1, x1 - x0), Math.Max(1, y1 - y0));
            ApplyRegionPhys(rect, (int)Math.Round(Math.Max(2.0, r) * sc));
            if (_ilogN < 6) Ilog($"setShape vw={vw:F0} l={left:F0} t={top:F0} w={w:F0} h={h:F0} r={r:F0} -> rect={rect}");
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try                                                                 // _island_glass: без слюды/скругления/цветной рамки Windows
            {
                uint v38 = 1, v33 = 1, v34 = 0xFFFFFFFE;
                DwmSetWindowAttribute(Handle, 38, ref v38, 4);
                DwmSetWindowAttribute(Handle, 33, ref v33, 4);
                DwmSetWindowAttribute(Handle, 34, ref v34, 4);
            }
            catch { }
            try { SetWindowDisplayAffinity(Handle, _prefHidecap ? 0x11u : 0u); } catch { }
            // глобальные хоткеи (_hotkey_loop): 1=Alt+Space cmdbar, 2=Ctrl+Alt+S снимок, 3=Ctrl+Alt+T OCR, 4=Ctrl+Alt+V буфер
            RegisterHotKey(Handle, 1, 0x4001, 0x20);
            RegisterHotKey(Handle, 2, 0x4003, 0x53);
            RegisterHotKey(Handle, 3, 0x4003, 0x54);
            RegisterHotKey(Handle, 4, 0x4003, 0x56);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            for (int i = 1; i <= 4; i++) { try { UnregisterHotKey(Handle, i); } catch { } }
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && _prefHotkeys)
            {
                try { HotkeyAction((int)m.WParam); } catch { }
                return;
            }
            base.WndProc(ref m);
        }

        private void HotkeyAction(int id)
        {
            switch (id)
            {
                case 1: // Alt+Space — командная строка (_hk_action cmdbar)
                    ShowIsland();
                    SetForegroundWindow(Handle);
                    Js("window.__cmdbar && window.__cmdbar()");
                    break;
                case 4: // Ctrl+Alt+V — история буфера
                    ShowIsland();
                    Js("window.islandView && window.islandView('clip')");
                    break;
                case 2: ScreenHotkey(false); break;   // Ctrl+Alt+S — снимок области
                case 3: ScreenHotkey(true); break;    // Ctrl+Alt+T — текст с экрана
            }
        }

        private void ScreenHotkey(bool ocr)
        {
            _ = Task.Run(async () =>
            {
                string msg;
                try
                {
                    string reqBody = $"{{\"mode\":\"area\",\"ocr\":{(ocr ? "true" : "false")}}}";
                    var resp = await Task.Run(() => _server.Dispatch("POST", "/api/screen", reqBody));
                    string json = Encoding.UTF8.GetString(resp.Body);
                    using var doc = JsonDocument.Parse(json);
                    var r = doc.RootElement;
                    bool ok = r.TryGetProperty("ok", out var o) && o.GetBoolean();
                    bool cancel = r.TryGetProperty("cancel", out var c) && c.GetBoolean();
                    if (cancel) return;
                    string err = r.TryGetProperty("error", out var er) ? er.GetString() ?? "" : "";
                    msg = ok ? (ocr ? "Текст скопирован в буфер обмена" : "Снимок сохранён в папку Изображения, сэр") : (string.IsNullOrEmpty(err) ? "Не получилось" : err);
                }
                catch (Exception ex) { msg = "Не получилось: " + ex.GetType().Name; }
                BeginInvoke(new Action(() => Js($"window.islandNotice && window.islandNotice({JsonSerializer.Serialize(msg)})")));
            });
        }

        private (int, int)? _curKey;

        private void CursorTick()
        {
            try
            {
                if (_lastShapeW > 420 || !Visible) return;                        // остров раскрыт — глазам курсор не нужен
                if (!GetCursorPos(out var pt)) return;
                var b = Screen.PrimaryScreen.Bounds;
                double rx = pt.X / _scale - (Location.X - b.X) / _scale;
                double ry = pt.Y / _scale - (Location.Y - b.Y) / _scale;
                var key = ((int)rx / 3, (int)ry / 3);
                if (_curKey == key) return;
                _curKey = key;
                Js($"window.__cur && window.__cur({rx:F0},{ry:F0})");
            }
            catch { }
        }

        private void WatchTick()
        {
            try
            {
                _watchTick++;
                bool caps = (GetKeyState(0x14) & 1) != 0;
                IntPtr fg = GetForegroundWindow();
                uint tid = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
                long lid = (tid != 0 ? GetKeyboardLayout(tid).ToInt64() : 0) & 0xFFFF;
                string lang = LangNames.TryGetValue(lid, out var ln) ? ln : lid.ToString("X4");
                if (_capsPrev != null && _prefIndic && !_fsHidden)
                {
                    if (caps != _capsPrev.Value) Js($"window.__ind && window.__ind('caps',{(caps ? 1 : 0)})");
                    else if (lang != _langPrev) Js($"window.__ind && window.__ind('lang',{JsonSerializer.Serialize(lang)})");
                }
                _capsPrev = caps; _langPrev = lang;
            }
            catch { }
            if (_watchTick % 4 == 0)
            {
                try
                {
                    bool fs = _prefHidegames && DateTime.Now > _showGraceUntil && FullscreenApp();
                    if (fs != _fsHidden) { _fsHidden = fs; ApplyVisibility(); }
                }
                catch { }
            }
        }

        private bool FullscreenApp()
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == Handle) return false;
            GetWindowThreadProcessId(fg, out uint pid);
            if (pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id) return false;
            var cls = new StringBuilder(128);
            GetClassName(fg, cls, 128);
            string c = cls.ToString();
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd") return false;
            if ((GetWindowLong(fg, -16) & unchecked((int)0xC00000)) != 0) return false;   // есть заголовок — окно обычное
            if (!GetWindowRect(fg, out var rc)) return false;
            var mi = new MONITORINFO { CbSize = Marshal.SizeOf<MONITORINFO>() };
            IntPtr mon = MonitorFromWindow(fg, 2);
            if (mon == IntPtr.Zero || !GetMonitorInfo(mon, ref mi)) return false;
            var m = mi.RcMonitor;
            return rc.Left <= m.Left && rc.Top <= m.Top && rc.Right >= m.Right && rc.Bottom >= m.Bottom;
        }

        private void ApplyVisibility()
        {
            if (_tray != null && !_tray.Visible) _tray.Visible = true;                // значок не должен пропадать
            bool show = !_trayHidden && !_fsHidden;
            if (show) { if (!Visible) ShowWindow(Handle, 4); }                       // SW_SHOWNOACTIVATE — без захвата фокуса
            else if (Visible) Hide();
        }

        private void ShowIsland()
        {
            _trayHidden = false;
            _fsHidden = false;                                                       // явный показ (трей/хоткей) побеждает автоскрытие в играх
            _showGraceUntil = DateTime.Now.AddSeconds(3);
            ApplyVisibility();
            if (!Visible) ShowWindow(Handle, 4);
        }

        private void Js(string code)
        {
            try { _ = _wv.ExecuteScriptAsync(code); } catch { }
        }

        private static Icon MakeTrayIcon()
        {
            try
            {
                using var bmp = new Bitmap(64, 64);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    var ring = new Pen(Color.FromArgb(39, 199, 255), 4);
                    g.FillEllipse(new SolidBrush(Color.FromArgb(12, 18, 30)), 3, 3, 58, 58);
                    g.DrawEllipse(ring, 3, 3, 58, 58);
                    g.DrawEllipse(new Pen(Color.FromArgb(39, 199, 255), 3), 20, 20, 24, 24);
                    g.FillEllipse(new SolidBrush(Color.FromArgb(39, 199, 255)), 27, 27, 10, 10);
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
            catch { return SystemIcons.Application; }
        }

        private const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

        private bool AutostartOn()
        {
            try { using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue("Vesper") != null; }
            catch { return false; }
        }

        private void ToggleAutostart()
        {
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, true);
                if (k == null) return;
                if (AutostartOn()) { k.DeleteValue("Vesper", false); k.DeleteValue("Jarvis", false); }
                else k.SetValue("Vesper", $"\"{Application.ExecutablePath}\" --tray");
                if (_trayAutoItem != null) _trayAutoItem.Checked = AutostartOn();
            }
            catch { }
        }

        private void SetupTray()
        {
            var menu = new ContextMenuStrip();
            var openItem = new ToolStripMenuItem("Открыть Веспера", null, (s, e) => { ShowIsland(); Js("window.islandOpen && window.islandOpen()"); });
            menu.Items.Add(openItem);
            menu.Items.Add(new ToolStripMenuItem("Настройки", null, (s, e) =>
            {
                ShowIsland();
                Js("window.openJarvisSettings && window.openJarvisSettings()");
            }));
            _trayAutoItem = new ToolStripMenuItem("Запускать вместе с Windows", null, (s, e) => ToggleAutostart()) { Checked = AutostartOn(), CheckOnClick = false };
            menu.Items.Add(_trayAutoItem);
            menu.Items.Add(new ToolStripMenuItem("Папка с данными", null, (s, e) =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{AppContext.BaseDirectory}\"") { UseShellExecute = true }); } catch { }
            }));
            menu.Items.Add(new ToolStripMenuItem("Перезапустить", null, (s, e) =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Application.ExecutablePath, "--restart") { UseShellExecute = true }); } catch { }
                QuitApp();
            }));
            menu.Items.Add(new ToolStripMenuItem("Выход", null, (s, e) => QuitApp()));

            _tray = new NotifyIcon
            {
                Icon = MakeTrayIcon(),
                Text = "Веспер",
                ContextMenuStrip = menu,
                Visible = true
            };
            _tray.DoubleClick += (s, e) => { ShowIsland(); Js("window.islandOpen && window.islandOpen()"); };
        }

        private void QuitApp()
        {
            _quit = true;
            _tray?.Dispose(); _tray = null;
            Close();
        }

        private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                using var doc = JsonDocument.Parse(e.WebMessageAsJson);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.String)
                {
                    using var inner = JsonDocument.Parse(root.GetString() ?? "{}");
                    HandleApi(inner.RootElement);
                    return;
                }
                HandleApi(root);
            }
            catch { /* битое сообщение от страницы окно не ломает */ }
        }

        private void HandleApi(JsonElement root)
        {
            string api = root.TryGetProperty("api", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : "";
            if (!root.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Array) return;
            double Num(int i) => args.GetArrayLength() > i && args[i].TryGetDouble(out var v) ? v : 0;
            switch (api)
            {
                case "setShape": SetShape(Num(0), Num(1), Num(2), Num(3), Num(4), Num(5)); break;
                case "hostSize": break;                                              // размер окна больше не меняется (как setSize в Python)
                case "setPrefs":
                    if (args.GetArrayLength() > 0 && args[0].ValueKind == JsonValueKind.Object)
                    {
                        var d = args[0];
                        bool oldCap = _prefHidecap;
                        if (d.TryGetProperty("hidegames", out var v1)) _prefHidegames = v1.GetBoolean();
                        if (d.TryGetProperty("hidecap", out var v2)) _prefHidecap = v2.GetBoolean();
                        if (d.TryGetProperty("indic", out var v3)) _prefIndic = v3.GetBoolean();
                        if (d.TryGetProperty("hotkeys", out var v4)) _prefHotkeys = v4.GetBoolean();
                        if (oldCap != _prefHidecap) { try { SetWindowDisplayAffinity(Handle, _prefHidecap ? 0x11u : 0u); } catch { } }
                        PrefsSave();
                    }
                    break;
                case "pickFile":
                    int id = (int)Num(0);
                    string picked = "";
                    try
                    {
                        using var dlg = new OpenFileDialog
                        {
                            Filter = "Программы и ярлыки (*.exe;*.lnk;*.url;*.bat)|*.exe;*.lnk;*.url;*.bat|Все файлы (*.*)|*.*",
                            Multiselect = false
                        };
                        if (dlg.ShowDialog() == DialogResult.OK) picked = dlg.FileName;
                    }
                    catch { }
                    Js($"window.__pickDone && window.__pickDone({id},{JsonSerializer.Serialize(picked)})");
                    break;
                case "dragStart": _dragStartPhys = Location; _dragging = true; break;
                case "dragBy":
                    if (_dragging)
                    {
                        var b = Screen.PrimaryScreen.Bounds;
                        double sw = b.Width / _scale, sh = b.Height / _scale;
                        int lx = (int)Math.Round((_dragStartPhys.X - b.X) / _scale + Num(0));
                        int ly = (int)Math.Round((_dragStartPhys.Y - b.Y) / _scale + Num(1));
                        lx = Math.Max(-_winWlog + 200, Math.Min(lx, (int)sw - 200));
                        ly = Math.Max(0, Math.Min(ly, (int)sh - 100));
                        Location = new Point(b.X + (int)Math.Round(lx * _scale), b.Y + (int)Math.Round(ly * _scale));
                    }
                    break;
                case "dragEnd":
                    _dragging = false;
                    {
                        var b = Screen.PrimaryScreen.Bounds;
                        double sw = b.Width / _scale;
                        _ox = (int)Math.Round((Location.X - b.X) / _scale - (sw - _winWlog) / 2);
                        _oy = (int)Math.Round((Location.Y - b.Y) / _scale);
                        PrefsSave();
                    }
                    break;
                case "resetPos":
                    _ox = 0; _oy = 0; PrefsSave();
                    Location = PhysPos();
                    break;
            }
        }
    }
}
