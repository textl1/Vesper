using System;

namespace Jarvis.Core.Timers
{
    /// <summary>
    /// </summary>
    public class AlertItem
    {
        public string Text { get; set; } = "";
        public string Kind { get; set; } = "";
        public double At { get; set; }
    }

    /// <summary>
    /// Активный таймер/будильник/напоминание.
    /// </summary>
    public class TimerItem
    {
        public int Id { get; set; }
        public string Kind { get; set; } = ""; // timer | alarm | reminder
        public double At { get; set; }
        public string Text { get; set; } = "";
        public System.Threading.Timer? Timer { get; set; }
    }
}
