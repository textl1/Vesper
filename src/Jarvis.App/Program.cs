using System;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace Jarvis.App
{
    internal static class Program
    {
        // второй экземпляр просит первый показать окно через именованное событие;
        // единственный экземпляр гарантирует именованный mutex (портов больше нет)
        internal static readonly EventWaitHandle ShowEvent =
            new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\VesperShow");

        private static Mutex _mutex;

        [STAThread]
        private static void Main(string[] args)
        {
            bool tray = args.Contains("--tray");
            bool restart = args.Contains("--restart");

            if (restart)
            {
                // ждём, пока старая копия завершится и освободит mutex
                for (int i = 0; i < 40 && MutexTaken(); i++) Thread.Sleep(300);
                _ = TryAcquireMutex();
            }
            else if (!TryAcquireMutex())
            {
                // уже работает: просим показать окно (в --tray ничего не показываем) и выходим
                if (!tray) { try { ShowEvent.Set(); } catch { } }
                return;
            }

            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(tray));
        }

        private static bool TryAcquireMutex()
        {
            try
            {
                _mutex = new Mutex(true, @"Local\VesperApp", out bool createdNew);
                return createdNew;
            }
            catch (AbandonedMutexException) { return true; }
        }

        private static bool MutexTaken()
        {
            try
            {
                using var m = Mutex.OpenExisting(@"Local\VesperApp");
                try { if (m.WaitOne(0)) { m.ReleaseMutex(); return false; } }
                catch (AbandonedMutexException) { return false; }
                return true;
            }
            catch (WaitHandleCannotBeOpenedException) { return false; }
        }
    }
}
