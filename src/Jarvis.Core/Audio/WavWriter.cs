using System;
using System.IO;

namespace Jarvis.Core.Audio
{
    /// <summary>
    /// </summary>
    public static class WavWriter
    {
        public static byte[] BuildWav(byte[][] chunks, int rate = 16000, int channels = 1, int bitsPerSample = 16)
        {
            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms);

            int dataLength = 0;
            foreach (var c in chunks) dataLength += c.Length;

            // RIFF header
            writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + dataLength);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));

            // fmt chunk
            writer.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
            writer.Write(16);
            writer.Write((ushort)1); // PCM
            writer.Write((ushort)channels);
            writer.Write(rate);
            writer.Write(rate * channels * bitsPerSample / 8); // byte rate
            writer.Write((ushort)(channels * bitsPerSample / 8)); // block align
            writer.Write((ushort)bitsPerSample);

            // data chunk
            writer.Write(System.Text.Encoding.ASCII.GetBytes("data"));
            writer.Write(dataLength);
            foreach (var c in chunks) writer.Write(c);

            writer.Flush();
            return ms.ToArray();
        }
    }
}
