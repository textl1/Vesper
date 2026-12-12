using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Jarvis.Core.Timers
{
    /// <summary>
    /// </summary>
    public sealed class TimerService
    {
        private readonly object _alertLock = new object();
        private readonly List<AlertItem> _alerts = new List<AlertItem>();
        private readonly List<TimerItem> _timers = new List<TimerItem>();
        private int _tid = 0;

        public delegate void BeepHandler();
        public event BeepHandler? OnBeep;

        public List<AlertItem> PopAlerts()
        {
            lock (_alertLock)
            {
                var outList = _alerts.ToList();
                _alerts.Clear();
                return outList;
            }
        }

        private void Fire(int tid)
        {
            AlertItem? item = null;
            lock (_alertLock)
            {
                var found = _timers.FirstOrDefault(x => x.Id == tid);
                if (found == null) return;
                _timers.Remove(found);
                item = new AlertItem {
                    Text = found.Text,
                    Kind = found.Kind,
                    At = (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds
                };
                _alerts.Add(item);
            }
            OnBeep?.Invoke();
        }

        /// <summary>Добавляет таймер. Возвращает созданный элемент.</summary>
        public TimerItem AddTimer(string kind, double seconds, string text)
        {
            int tid = Interlocked.Increment(ref _tid);
            var timer = new System.Threading.Timer(_ => Fire(tid), null,
                TimeSpan.FromMilliseconds(Math.Max(seconds, 0.5) * 1000), Timeout.InfiniteTimeSpan);
            var item = new TimerItem {
                Id = tid, Kind = kind,
                At = (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds + seconds,
                Text = text, Timer = timer
            };
            lock (_alertLock) _timers.Add(item);
            return item;
        }

        /// <summary>Отменяет все таймеры указанного типа. Возвращает количество отменённых.</summary>
        public int CancelTimers(string kind)
        {
            int n = 0;
            lock (_alertLock)
            {
                foreach (var item in _timers.Where(x => x.Kind == kind).ToList())
                {
                    item.Timer?.Dispose();
                    _timers.Remove(item);
                    n++;
                }
            }
            return n;
        }

        /// <summary>Список активных таймеров (для диагностики).</summary>
        public List<TimerItem> Active => _timers.OrderBy(x => x.At).ToList();
    }
}
