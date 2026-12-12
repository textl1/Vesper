using System;
using System.Threading;
using System.Threading.Tasks;

namespace Jarvis.Core.Audio
{
    /// <summary>
    /// </summary>
    public class TranscriptionResult
    {
        public string Text { get; set; }
        public string Error { get; set; }
        public string Model { get; set; }
    }
}