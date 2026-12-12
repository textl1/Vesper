using System;
using System.Threading;
using System.Threading.Tasks;

namespace Jarvis.Core.Audio
{
    /// <summary>
    /// </summary>
    public class AudioRecord
    {
        public byte[] Data { get; set; }
        public int SampleRate { get; set; }
        public int Channels { get; set; }
        public int BitsPerSample { get; set; }
    }
}