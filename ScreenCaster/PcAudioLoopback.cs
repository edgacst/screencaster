using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace ScreenCaster
{
    /// <summary>
    /// PC에서 재생되는 소리(음악, 영상 등)를 지금 소리가 나오는 기본 출력 장치에서 그대로 가져와
    /// (WASAPI 루프백) 이름 있는 파이프로 ffmpeg에 넘긴다.
    /// '스테레오 믹스'처럼 사운드카드마다 다른 녹음 장치를 고를 필요가 없다.
    ///
    /// WASAPI 루프백은 아무 소리도 재생되지 않을 때 데이터를 보내지 않으므로,
    /// 실제 경과 시간만큼 무음을 채워 넣어 영상과 소리의 시간이 어긋나지 않게 한다.
    /// </summary>
    internal sealed class PcAudioLoopback : IDisposable
    {
        private readonly WasapiLoopbackCapture _capture;
        private readonly NamedPipeServerStream _pipe;
        private readonly ConcurrentQueue<byte[]> _queue = new();
        private readonly AutoResetEvent _dataReady = new(false);
        private readonly Thread _writer;
        private volatile bool _stopping;
        private int _disposed;

        public string PipePath { get; }
        public WaveFormat Format { get; }
        public event Action<string>? Log;

        private PcAudioLoopback()
        {
            _capture = new WasapiLoopbackCapture();
            Format = _capture.WaveFormat;

            string name = $"screencaster_pc_audio_{Guid.NewGuid():N}";
            PipePath = $@"\\.\pipe\{name}";
            _pipe = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
                PipeOptions.None, 0, 1 << 20);

            _capture.DataAvailable += (_, e) =>
            {
                if (_stopping || e.BytesRecorded <= 0)
                    return;

                var chunk = new byte[e.BytesRecorded];
                Buffer.BlockCopy(e.Buffer, 0, chunk, 0, e.BytesRecorded);
                _queue.Enqueue(chunk);
                try { _dataReady.Set(); } catch (ObjectDisposedException) { /* 종료 중 */ }
            };

            _writer = new Thread(WriterLoop) { IsBackground = true, Name = "PC audio loopback" };
        }

        /// <summary>파이프를 열고 ffmpeg가 연결하기를 기다리는 백그라운드 작업을 시작한다.</summary>
        public static PcAudioLoopback Start()
        {
            var loopback = new PcAudioLoopback();
            loopback._writer.Start();
            return loopback;
        }

        /// <summary>ffmpeg 원시 오디오 입력 형식(-f) 이름.</summary>
        public string FfmpegSampleFormat
        {
            get
            {
                bool isFloat = Format.Encoding == WaveFormatEncoding.IeeeFloat ||
                    (Format is WaveFormatExtensible ext && ext.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71"));

                if (isFloat)
                    return Format.BitsPerSample == 64 ? "f64le" : "f32le";

                return Format.BitsPerSample switch
                {
                    16 => "s16le",
                    24 => "s24le",
                    32 => "s32le",
                    _ => "s16le"
                };
            }
        }

        /// <summary>ffmpeg 입력 인자(파이프 경로 포함).</summary>
        public string FfmpegInputArguments =>
            $"-thread_queue_size 1024 -f {FfmpegSampleFormat} -ar {Format.SampleRate} -ac {Format.Channels} -i \"{PipePath}\" ";

        private void WriterLoop()
        {
            try
            {
                _pipe.WaitForConnection();
                if (_stopping)
                    return;

                _capture.StartRecording();

                int blockAlign = Math.Max(1, Format.BlockAlign);
                long bytesPerSecond = Format.AverageBytesPerSecond;
                long padThreshold = bytesPerSecond * 60 / 1000;   // 60ms 이상 비면 무음으로 채움
                long written = 0;
                var clock = Stopwatch.StartNew();
                byte[] silence = new byte[bytesPerSecond / 5 / blockAlign * blockAlign]; // 최대 200ms씩

                while (!_stopping)
                {
                    _dataReady.WaitOne(10);

                    while (_queue.TryDequeue(out byte[]? chunk))
                    {
                        _pipe.Write(chunk, 0, chunk.Length);
                        written += chunk.Length;
                    }

                    long expected = (long)(clock.Elapsed.TotalSeconds * bytesPerSecond);
                    long missing = expected - written;
                    if (missing > padThreshold && _queue.IsEmpty)
                    {
                        missing -= missing % blockAlign;
                        while (missing > 0 && !_stopping)
                        {
                            int count = (int)Math.Min(missing, silence.Length);
                            _pipe.Write(silence, 0, count);
                            written += count;
                            missing -= count;
                        }
                    }
                }
            }
            catch (IOException)
            {
                // ffmpeg가 종료(녹화 중지/일시정지)하면 파이프가 끊긴다. 정상 종료.
            }
            catch (ObjectDisposedException)
            {
                // Dispose 중 대기 해제.
            }
            catch (Exception ex)
            {
                Log?.Invoke($"PC 소리 녹음 오류: {ex.Message}");
            }
            finally
            {
                _stopping = true;
                try { _capture.StopRecording(); } catch { /* 무시 */ }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            _stopping = true;
            _dataReady.Set();
            try { _pipe.Dispose(); } catch { /* 무시 */ }
            try { _capture.StopRecording(); } catch { /* 무시 */ }
            if (Thread.CurrentThread != _writer)
                _writer.Join(1000);
            try { _capture.Dispose(); } catch { /* 무시 */ }
            _dataReady.Dispose();
        }
    }
}
