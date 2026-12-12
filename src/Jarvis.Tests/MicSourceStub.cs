using System;
using Jarvis.Core.Audio;

namespace Jarvis.Tests
{
    /// <summary>
    /// Заглушка источника звука для тестов.
    /// Первые QuietBlocks блоков — тихие (уровень QuietLevel), далее — громкие (LoudLevel).
    /// Так имитируется «тишина → начало речи», как в реальном сценарии.
    /// </summary>
    public sealed class StubMicSource : IMicSource
    {
        private readonly double _quietLevel;
        private readonly double _loudLevel;
        private readonly int _quietBlocks;
        private int _blocksRead;

        public StubMicSource(double quietLevel = 50.0, double loudLevel = 3000.0, int quietBlocks = 10)
        {
            _quietLevel = quietLevel;
            _loudLevel = loudLevel;
            _quietBlocks = quietBlocks;
        }

        public int BlocksRead => _blocksRead;

        public void Open(int devNumber) { }

        public byte[] Read()
        {
            _blocksRead++;
            double level = _blocksRead <= _quietBlocks ? _quietLevel : _loudLevel;
            return GenerateBlock(level);
        }

        private static byte[] GenerateBlock(double rms)
        {
            var block = new byte[JarvisMicrophone.BLOCK * 2];
            // Синус с нужной амплитудой: RMS = amp / sqrt(2)
            double amp = rms * Math.Sqrt(2);
            for (int i = 0; i < JarvisMicrophone.BLOCK; i++)
            {
                double v = amp * Math.Sin(2 * Math.PI * 440 * i / JarvisMicrophone.RATE);
                short s = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, v));
                block[i * 2] = (byte)(s & 0xFF);
                block[i * 2 + 1] = (byte)(s >> 8);
            }
            return block;
        }

        public void Dispose() { }
    }

    public sealed class StubMicSourceFactory : IMicSourceFactory
    {
        private readonly double _quiet, _loud;
        private readonly int _quietBlocks;
        public StubMicSourceFactory(double quiet = 50.0, double loud = 3000.0, int quietBlocks = 10)
        {
            _quiet = quiet; _loud = loud; _quietBlocks = quietBlocks;
        }
        public IMicSource Create() => new StubMicSource(_quiet, _loud, _quietBlocks);
    }
}
