using System;
using NAudio.Wave;

namespace Jarvis.Core.Audio
{
    /// <summary>
    /// В тестах подменяется через IMicSourceFactory.
    /// </summary>
    public sealed class MicSource : IDisposable
    {
        private WaveInEvent _waveIn;
        private readonly object _lock = new object();
        private byte[] _latestBlock;
        private bool _dataReady;
        private Exception _openError;

        public int Rate { get; } = 16000;
        public int Block { get; } = 480; // 30 мс при 16 кГц

        /// <summary>
        /// Открывает микрофон. devNumber &lt; 0 — устройство Windows по умолчанию.
        /// </summary>
        public void Open(int devNumber = -1)
        {
            lock (_lock)
            {
                _waveIn = new WaveInEvent
                {
                    DeviceNumber = devNumber >= 0 ? devNumber : 0,
                    WaveFormat = new WaveFormat(Rate, 16, 1),
                    BufferMilliseconds = 30
                };
                _waveIn.DataAvailable += OnDataAvailable;
                _waveIn.RecordingStopped += OnRecordingStopped;
                _waveIn.StartRecording();
            }
        }

        /// <summary>
        /// Читает один блок 30 мс (960 байт). Ждёт поступления данных.
        /// </summary>
        public byte[] Read()
        {
            lock (_lock)
            {
                while (!_dataReady)
                {
                    if (_openError != null)
                        throw _openError;
                    System.Threading.Monitor.Wait(_lock, TimeSpan.FromMilliseconds(100));
                }
                var data = _latestBlock;
                _dataReady = false;
                return data;
            }
        }

        private void OnDataAvailable(object sender, WaveInEventArgs e)
        {
            lock (_lock)
            {
                var data = new byte[e.BytesRecorded];
                Array.Copy(e.Buffer, data, e.BytesRecorded);
                _latestBlock = data;
                _dataReady = true;
                System.Threading.Monitor.Pulse(_lock);
            }
        }

        private void OnRecordingStopped(object sender, StoppedEventArgs e)
        {
            lock (_lock)
            {
                _openError = e.Exception;
                System.Threading.Monitor.Pulse(_lock);
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_waveIn != null)
                {
                    try { _waveIn.StopRecording(); } catch { }
                    _waveIn.DataAvailable -= OnDataAvailable;
                    _waveIn.RecordingStopped -= OnRecordingStopped;
                    _waveIn.Dispose();
                    _waveIn = null;
                }
                _dataReady = false;
            }
        }
    }
}
