using System;

namespace Jarvis.Core.Audio
{
    /// <summary>
    /// </summary>
    public static class AudioLevel
    {
        public static double Rms(byte[] block)
        {
            if (block == null || block.Length < 2) return 0.0;
            int n = block.Length / 2;
            double sum = 0;
            for (int i = 0; i < n; i++)
            {
                short v = (short)(block[i * 2] | (block[i * 2 + 1] << 8));
                sum += v * v;
            }
            return Math.Sqrt(sum / n);
        }
    }
}
