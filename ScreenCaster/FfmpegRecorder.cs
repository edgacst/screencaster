using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ScreenCaster
{
    /// <summary>
    /// 마이크(오디오) 장치 하나를 나타낸다.
    /// DisplayName은 화면 표시용(한글 등 콘솔 인코딩에 따라 깨질 수 있음),
    /// DevicePath는 실제 ffmpeg에 넘길 때 쓰는 값으로 영문/숫자 ID라 절대 깨지지 않는다.
    /// </summary>
    public class AudioDevice
    {
        public string DisplayName { get; set; } = "";
        public string DevicePath { get; set; } = "";
        public override string ToString() => DisplayName;
    }

    /// <summary>
    /// 웹캠 등 dshow 비디오 장치 하나를 나타낸다. AudioDevice와 동일한 이유로
    /// DevicePath(Alternative name)를 실제 선택 값으로 사용한다.
    /// </summary>
    public class VideoDevice
    {
        public string DisplayName { get; set; } = "";
        public string DevicePath { get; set; } = "";
        public override string ToString() => DisplayName;
    }

    /// <summary>
    /// 웹캠이 지원하는 캡처 모드 하나(dshow -list_options 결과).
    /// PixelFormat(비압축)과 Codec(mjpeg 등) 중 하나만 값이 있다.
    /// </summary>
    public class WebcamCaptureMode
    {
        public int Width { get; set; }
        public int Height { get; set; }
        public double MaxFps { get; set; }
        public string? PixelFormat { get; set; }
        public string? Codec { get; set; }
        public bool IsRaw => !string.IsNullOrEmpty(PixelFormat);

        public override string ToString() =>
            $"{Width}x{Height} {(IsRaw ? PixelFormat : Codec)} {MaxFps.ToString("0.#", CultureInfo.InvariantCulture)}fps";
    }

    /// <summary>
    /// 웹캠 PIP를 화면의 어느 모서리에 놓을지.
    /// </summary>
    public enum WebcamCorner
    {
        BottomRight,
        BottomLeft,
        TopRight,
        TopLeft
    }

    /// <summary>
    /// 웹캠 오버레이(PIP) 설정.
    /// </summary>
    public class WebcamOverlayOptions
    {
        public VideoDevice Device { get; set; } = new();
        public int Width { get; set; } = 320;
        public int Height { get; set; } = 240;
        public WebcamCorner Corner { get; set; } = WebcamCorner.BottomRight;
        public WebcamShape Shape { get; set; } = WebcamShape.Rectangle;
        public int Margin { get; set; } = 20;
    }

    public class RecordingVideoOptions
    {
        public int FrameRate { get; set; } = 30;
        public int? OutputWidth { get; set; }
        public int? OutputHeight { get; set; }
        public RecordingQuality Quality { get; set; } = RecordingQuality.Standard;
        public bool NoiseSuppression { get; set; }
        /// <summary>PC에서 재생되는 소리를 기본 출력 장치에서 직접 녹음(WASAPI 루프백).</summary>
        public bool CapturePcAudio { get; set; }
        /// <summary>PC 소리 기본 음량 배율(1 = 원래 크기).</summary>
        public double PcAudioVolume { get; set; } = 0.7;
        /// <summary>마이크로 말하는 동안 PC 소리를 자동으로 줄인다.</summary>
        public bool DuckPcAudioWhileSpeaking { get; set; } = true;
    }

    /// <summary>
    /// 특정 창만 캡처할 때 사용할 화면상 좌표 영역.
    /// </summary>
    public class CaptureRegion
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    /// <summary>
    /// ffmpeg.exe 프로세스를 실행/제어해서 화면(+웹캠 PIP, +마이크)을 mp4로 녹화하는 클래스.
    /// gdigrab(화면) + dshow(웹캠/마이크) 입력을 libx264로 인코딩해서 로컬 파일로 저장한다.
    /// </summary>
    public class FfmpegRecorder
    {
        private static readonly object EncoderProbeLock = new();
        private static bool? _nvencAvailable;

        private readonly object _processLock = new();
        private readonly object _webcamModeLock = new();
        private readonly object _logFileLock = new();
        private StreamWriter? _logFile;

        /// <summary>마지막 녹화의 ffmpeg 전체 로그. 오류 원인 확인용.</summary>
        public static string LogFilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenCaster", "ffmpeg-last.log");
        private readonly Dictionary<string, List<WebcamCaptureMode>> _webcamModeCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> _recentErrorLines = new();
        private readonly List<string> _segmentPaths = new();
        private Process? _process;
        private bool _stopRequested;
        private bool _sessionActive;
        private bool _isPaused;
        private string? _sessionDirectory;
        private string? _finalOutputPath;
        private string? _ffmpegPath;
        private string? _recordingArguments;
        private string? _fallbackArguments;
        private DateTime _segmentStartedUtc;
        private const string ScreenInputToken = "{SCREEN_INPUT}";
        private const string ScreenSourceToken = "{SCREEN_SRC}";
        private const string PcAudioToken = "{PC_AUDIO_INPUT}";
        private PcAudioLoopback? _pcAudio;
        private int _segmentIndex;

        public bool IsRecording
        {
            get
            {
                lock (_processLock)
                {
                    return _sessionActive;
                }
            }
        }

        public bool IsPaused
        {
            get
            {
                lock (_processLock)
                {
                    return _sessionActive && _isPaused;
                }
            }
        }

        public string ActiveVideoEncoder { get; private set; } = "";

        public long CurrentRecordedBytes
        {
            get
            {
                List<string> paths;
                lock (_processLock)
                {
                    paths = _segmentPaths.ToList();
                }

                long total = 0;
                foreach (string path in paths)
                {
                    try
                    {
                        if (File.Exists(path))
                            total += new FileInfo(path).Length;
                    }
                    catch { /* 파일이 갱신되는 순간의 조회 오류는 다음 표시 주기에 재시도 */ }
                }
                return total;
            }
        }

        public long RemainingDiskBytes
        {
            get
            {
                string? outputPath;
                lock (_processLock)
                {
                    outputPath = _finalOutputPath;
                }

                try
                {
                    string? root = string.IsNullOrWhiteSpace(outputPath) ? null : Path.GetPathRoot(outputPath);
                    return string.IsNullOrWhiteSpace(root) ? 0 : new DriveInfo(root).AvailableFreeSpace;
                }
                catch
                {
                    return 0;
                }
            }
        }

        public event Action<string>? LogReceived;
        public event Action<string>? RecordingFailed;
        public event Action<double>? MicLevelChanged;

        /// <summary>
        /// ffmpeg.exe 경로를 찾는다. exe와 같은 폴더의 ffmpeg 폴더 -> PATH 순으로 탐색.
        /// </summary>
        public static string ResolveFfmpegPath()
        {
            string localCandidate = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg", "ffmpeg.exe");
            if (File.Exists(localCandidate))
                return localCandidate;

            // PATH 환경변수에 등록되어 있으면 그냥 파일명만 반환해도 동작함
            return "ffmpeg.exe";
        }

        /// <summary>
        /// dshow 장치 목록(오디오 또는 비디오)을 공통으로 파싱하는 내부 헬퍼.
        /// </summary>
        private readonly object _deviceListLock = new();
        private string? _deviceListOutput;
        private DateTime _deviceListFetchedUtc;

        /// <summary>
        /// 오디오·비디오 장치는 ffmpeg 한 번 실행으로 함께 나오므로, 그 결과를 잠깐(3초) 공유한다.
        /// 앱 시작 시 마이크·웹캠 목록을 동시에 조회해도 ffmpeg는 한 번만 실행된다.
        /// </summary>
        private string GetDshowDeviceListOutput()
        {
            lock (_deviceListLock)
            {
                if (_deviceListOutput != null && DateTime.UtcNow - _deviceListFetchedUtc < TimeSpan.FromSeconds(3))
                    return _deviceListOutput;

                var psi = new ProcessStartInfo
                {
                    FileName = ResolveFfmpegPath(),
                    Arguments = "-hide_banner -list_devices true -f dshow -i dummy",
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardErrorEncoding = Encoding.UTF8
                };

                using var proc = Process.Start(psi);
                if (proc == null)
                    return "";

                string output = proc.StandardError.ReadToEnd();
                proc.WaitForExit(5000);

                _deviceListOutput = output;
                _deviceListFetchedUtc = DateTime.UtcNow;
                return output;
            }
        }

        private List<(string DisplayName, string DevicePath)> ListDshowDevices(string tag)
        {
            var devices = new List<(string, string)>();

            try
            {
                string output = GetDshowDeviceListOutput();
                var lines = output.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (!line.Contains(tag) || line.Contains("Alternative name"))
                        continue;

                    var nameMatch = Regex.Match(line, "\"(.+?)\"\\s*" + Regex.Escape(tag));
                    if (!nameMatch.Success) continue;

                    string displayName = nameMatch.Groups[1].Value;
                    string devicePath = displayName; // 못 찾으면 이름으로라도 시도

                    if (i + 1 < lines.Length)
                    {
                        string nextLine = lines[i + 1].Trim();
                        var altMatch = Regex.Match(nextLine, "Alternative name \"(.+?)\"");
                        if (altMatch.Success)
                        {
                            devicePath = altMatch.Groups[1].Value;
                        }
                    }

                    devices.Add((displayName, devicePath));
                }
            }
            catch (Exception ex)
            {
                LogReceived?.Invoke($"장치 목록 조회 실패: {ex.Message}");
            }

            return devices;
        }

        /// <summary>
        /// dshow 오디오 장치(마이크) 목록을 가져온다.
        /// </summary>
        public List<AudioDevice> ListAudioDevices()
        {
            var result = new List<AudioDevice>();
            foreach (var (name, path) in ListDshowDevices("(audio)"))
            {
                result.Add(new AudioDevice { DisplayName = name, DevicePath = path });
            }
            return result;
        }

        /// <summary>
        /// dshow 비디오 장치(웹캠) 목록을 가져온다.
        /// </summary>
        public List<VideoDevice> ListVideoDevices()
        {
            var result = new List<VideoDevice>();
            foreach (var (name, path) in ListDshowDevices("(video)"))
            {
                result.Add(new VideoDevice { DisplayName = name, DevicePath = path });
            }
            return result;
        }

        /// <summary>
        /// 카메라 드라이버의 속성 창을 띄운다(사용자가 닫을 때까지 대기). 녹화 중에는 호출하지 않는다.
        /// </summary>
        public void ShowWebcamSettingsDialog(VideoDevice device)
        {
            var psi = new ProcessStartInfo
            {
                FileName = ResolveFfmpegPath(),
                Arguments = $"-hide_banner -f dshow -show_video_device_dialog true -i video=\"{device.DevicePath}\" -frames:v 1 -f null -",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg를 실행하지 못했습니다.");
            proc.StandardError.ReadToEnd();
            proc.WaitForExit(10 * 60 * 1000);
        }

        /// <summary>
        /// 웹캠이 지원하는 캡처 모드 목록을 가져온다. 장치당 한 번만 ffmpeg로 조회하고 캐시한다.
        /// 조회에 1초 안팎이 걸리므로 UI에서는 백그라운드로 미리 호출해 두는 것이 좋다.
        /// </summary>
        public List<WebcamCaptureMode> GetVideoModes(VideoDevice device)
        {
            if (string.IsNullOrWhiteSpace(device.DevicePath))
                return new List<WebcamCaptureMode>();

            lock (_webcamModeLock)
            {
                if (_webcamModeCache.TryGetValue(device.DevicePath, out var cached))
                    return cached;
            }

            var modes = new List<WebcamCaptureMode>();
            var psi = new ProcessStartInfo
            {
                FileName = ResolveFfmpegPath(),
                Arguments = $"-hide_banner -f dshow -list_options true -i video=\"{device.DevicePath}\"",
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardErrorEncoding = Encoding.UTF8
            };

            try
            {
                using var proc = Process.Start(psi);
                if (proc == null) return modes;

                string output = proc.StandardError.ReadToEnd();
                proc.WaitForExit(5000);

                var pattern = new Regex(
                    @"(?:pixel_format=(?<pix>\S+)|vcodec=(?<codec>\S+))\s+min s=\d+x\d+ fps=[\d.]+\s+max s=(?<w>\d+)x(?<h>\d+) fps=(?<fps>[\d.]+)");

                foreach (Match m in pattern.Matches(output))
                {
                    string? pix = m.Groups["pix"].Success ? m.Groups["pix"].Value : null;
                    string? codec = m.Groups["codec"].Success ? m.Groups["codec"].Value : null;

                    // h264 등 디코딩 지연이 큰 압축 포맷은 PIP 용도로 쓰지 않는다.
                    if (codec != null && !codec.Equals("mjpeg", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!double.TryParse(m.Groups["fps"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double fps))
                        continue;

                    var mode = new WebcamCaptureMode
                    {
                        Width = int.Parse(m.Groups["w"].Value, CultureInfo.InvariantCulture),
                        Height = int.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture),
                        MaxFps = fps,
                        PixelFormat = pix,
                        Codec = codec
                    };

                    bool duplicate = modes.Any(x => x.Width == mode.Width && x.Height == mode.Height &&
                        x.PixelFormat == mode.PixelFormat && x.Codec == mode.Codec && x.MaxFps >= mode.MaxFps);
                    if (!duplicate)
                        modes.Add(mode);
                }
            }
            catch (Exception ex)
            {
                LogReceived?.Invoke($"웹캠 모드 조회 실패: {ex.Message}");
            }

            // 조회에 실패한 경우(빈 목록)도 캐시해 같은 장치를 반복해서 열지 않는다.
            // 빈 목록이면 장치 기본 모드로 녹화한다.
            lock (_webcamModeLock)
            {
                _webcamModeCache[device.DevicePath] = modes;
            }

            return modes;
        }

        /// <summary>
        /// PIP에 필요한 크기 이상이면서 목표 fps를 낼 수 있는 가장 가벼운 캡처 모드를 고른다.
        /// 같은 해상도라면 디코딩이 필요 없는 비압축 포맷을 우선한다.
        /// </summary>
        public static WebcamCaptureMode? ChooseWebcamMode(IReadOnlyList<WebcamCaptureMode> modes, int requiredHeight, int targetFps)
        {
            if (modes.Count == 0)
                return null;

            int minHeight = Math.Max(requiredHeight, 360);
            var fpsCapable = modes.Where(x => x.MaxFps + 0.5 >= targetFps).ToList();

            if (fpsCapable.Count > 0)
            {
                var bigEnough = fpsCapable.Where(x => x.Height >= minHeight).ToList();
                if (bigEnough.Count > 0)
                {
                    return bigEnough
                        .OrderBy(x => (long)x.Width * x.Height)
                        .ThenBy(x => x.IsRaw ? 0 : 1)
                        .First();
                }

                return fpsCapable
                    .OrderByDescending(x => (long)x.Width * x.Height)
                    .ThenBy(x => x.IsRaw ? 0 : 1)
                    .First();
            }

            return modes
                .OrderByDescending(x => x.MaxFps)
                .ThenByDescending(x => (long)x.Width * x.Height)
                .First();
        }

        /// <summary>
        /// 녹화를 시작한다.
        /// </summary>
        /// <param name="outputPath">저장할 mp4 파일 경로</param>
        /// <param name="audioDevice">녹음할 마이크 (null이면 오디오 없이 녹화)</param>
        /// <param name="systemAudioDevice">PC 재생 소리를 제공하는 루프백 오디오 장치</param>
        /// <param name="region">캡처할 화면 영역 (null이면 전체화면 녹화)</param>
        /// <param name="webcam">웹캠 오버레이 설정 (null이면 웹캠 없이 녹화)</param>
        /// <param name="videoOptions">해상도, 프레임, 품질 및 잡음 제거 설정</param>
        public void StartRecording(string outputPath, AudioDevice? audioDevice, AudioDevice? systemAudioDevice = null,
            CaptureRegion? region = null, WebcamOverlayOptions? webcam = null, RecordingVideoOptions? videoOptions = null)
        {
            if (IsRecording)
                throw new InvalidOperationException("이미 녹화 중입니다.");

            videoOptions ??= new RecordingVideoOptions();
            int framerate = videoOptions.FrameRate >= 60 ? 60 : 30;
            string ffmpegPath = ResolveFfmpegPath();
            string videoEncoderArguments = GetVideoEncoderArguments(ffmpegPath, videoOptions.Quality);
            var args = new StringBuilder();

            // 입력 0: 화면(desktop)
            // 기본은 Desktop Duplication(ddagrab): GPU에서 화면을 바로 가져와 30/60fps를 안정적으로 낸다.
            // gdigrab(BitBlt)은 투명 창(펜 레이어)이 있으면 초당 몇 장밖에 못 가져와 영상이 끊긴다.
            // ddagrab은 한 모니터 안의 영역만 가능하므로, 그 외(모든 모니터 등)는 gdigrab을 쓴다.
            string gdigrabInput;
            string? ddagrabFilter = null;
            if (region == null)
            {
                gdigrabInput = $"-thread_queue_size 1024 -f gdigrab -framerate {framerate} -i desktop ";
            }
            else
            {
                // libx264(yuv420p)는 가로/세로가 반드시 짝수여야 하므로 홀수면 1px 줄인다.
                int evenWidth = region.Width % 2 == 0 ? region.Width : region.Width - 1;
                int evenHeight = region.Height % 2 == 0 ? region.Height : region.Height - 1;
                gdigrabInput = $"-thread_queue_size 1024 -f gdigrab -framerate {framerate} -offset_x {region.X} -offset_y {region.Y} -video_size {evenWidth}x{evenHeight} -i desktop ";

                var output = DxgiOutputs.FindOutputContaining(region.X, region.Y, evenWidth, evenHeight);
                if (output.HasValue)
                {
                    var o = output.Value;
                    // 중요: ddagrab을 '-f lavfi -i' 입력으로 넣으면 웹캠·마이크 입력과 시간 맞추기 과정에서
                    // 화면을 제때 읽지 못해 초당 1장 이하로 떨어진다(실측: 240장 중 18장).
                    // filter_complex 안의 소스 필터로 넣으면 다른 입력과 상관없이 30fps를 유지한다(실측: 240장 중 236장).
                    ddagrabFilter = $"ddagrab=output_idx={o.Index}:framerate={framerate}:" +
                        $"video_size={evenWidth}x{evenHeight}:offset_x={region.X - o.Left}:offset_y={region.Y - o.Top}:draw_mouse=1," +
                        "hwdownload,format=bgra";
                }
            }
            args.Append("-y " + ScreenInputToken);
            int desktopIndex = 0;
            int nextIndex = 1;

            // 입력 1(있다면): 웹캠
            int? webcamIndex = null;
            if (webcam != null && !string.IsNullOrWhiteSpace(webcam.Device.DevicePath))
            {
                int webcamFrameRate = Math.Min(framerate, 30);
                int requiredHeight = webcam.Shape == WebcamShape.Circle
                    ? Math.Min(webcam.Width, webcam.Height)
                    : webcam.Height;

                string webcamFormat = "";
                WebcamCaptureMode? mode = null;
                if (webcam.Device.DisplayName.Equals("USB2.0 PC CAMERA", StringComparison.OrdinalIgnoreCase))
                {
                    // 30fps가 실제로 확인된 웹캠은 장치 조회 없이 검증된 모드를 그대로 쓴다.
                    // (저가형 UVC 카메라는 연속으로 열고 닫으면 USB 재연결이 일어날 수 있다.)
                    webcamFormat = "-video_size 640x480 -pixel_format yuyv422 ";
                }
                else
                {
                    // 그 외 장치는 실제 지원 모드 중 PIP 크기와 fps에 맞는 가장 가벼운 모드를 고른다.
                    mode = ChooseWebcamMode(GetVideoModes(webcam.Device), requiredHeight, webcamFrameRate);
                }

                if (mode != null)
                {
                    webcamFormat = mode.IsRaw
                        ? $"-video_size {mode.Width}x{mode.Height} -pixel_format {mode.PixelFormat} "
                        : $"-video_size {mode.Width}x{mode.Height} -vcodec {mode.Codec} ";
                    if (mode.MaxFps + 0.5 < webcamFrameRate)
                        webcamFrameRate = Math.Max(1, (int)Math.Floor(mode.MaxFps + 0.01));
                    LogReceived?.Invoke($"웹캠 캡처 모드: {mode}");
                }

                args.Append($"-thread_queue_size 128 -rtbufsize 256M -f dshow {webcamFormat}-framerate {webcamFrameRate} -i video=\"{webcam.Device.DevicePath}\" ");
                webcamIndex = nextIndex++;
            }

            // 입력 2(있다면): 마이크
            int? microphoneIndex = null;
            if (audioDevice != null && !string.IsNullOrWhiteSpace(audioDevice.DevicePath))
            {
                // audio_buffer_size: dshow 기본 버퍼(약 0.5초)만큼 목소리가 화면·웹캠보다 늦게 기록되던 것을 50ms로 줄인다.
                args.Append($"-thread_queue_size 1024 -f dshow -audio_buffer_size 50 -i audio=\"{audioDevice.DevicePath}\" ");
                microphoneIndex = nextIndex++;
            }

            // Windows가 제공하는 스테레오 믹스/What U Hear 같은 루프백 장치는
            // 마이크와 별도의 dshow 입력으로 받아 두 소리를 독립적으로 켜고 끈다.
            int? systemAudioIndex = null;
            if (systemAudioDevice != null && !string.IsNullOrWhiteSpace(systemAudioDevice.DevicePath))
            {
                args.Append($"-thread_queue_size 1024 -f dshow -i audio=\"{systemAudioDevice.DevicePath}\" ");
                systemAudioIndex = nextIndex++;
            }
            else if (videoOptions.CapturePcAudio)
            {
                // 실제 입력 인자는 구간(세그먼트)마다 새 파이프를 만들면서 채운다.
                args.Append(PcAudioToken);
                systemAudioIndex = nextIndex++;
            }

            var filters = new List<string>();
            string videoMap = desktopIndex.ToString();
            string? audioMap = null;

            string baseVideoChain = $"{ScreenSourceToken}setpts=PTS-STARTPTS,fps={framerate}";
            if (videoOptions.OutputWidth.HasValue && videoOptions.OutputHeight.HasValue)
            {
                int outputWidth = videoOptions.OutputWidth.Value;
                int outputHeight = videoOptions.OutputHeight.Value;
                baseVideoChain += $",scale={outputWidth}:{outputHeight}:force_original_aspect_ratio=decrease," +
                    $"pad={outputWidth}:{outputHeight}:(ow-iw)/2:(oh-ih)/2:black";
            }

            // 웹캠이 있으면 filter_complex로 화면 위에 웹캠을 겹친다.
            if (webcamIndex.HasValue)
            {
                int w = webcam!.Width % 2 == 0 ? webcam.Width : webcam.Width - 1;
                int h = webcam.Height % 2 == 0 ? webcam.Height : webcam.Height - 1;
                int m = webcam.Margin;

                if (webcam.Shape == WebcamShape.Circle)
                {
                    int circleSize = Math.Min(w, h);
                    w = circleSize;
                    h = circleSize;
                }

                string posExpr = webcam.Corner switch
                {
                    WebcamCorner.TopLeft => $"{m}:{m}",
                    WebcamCorner.TopRight => $"W-w-{m}:{m}",
                    WebcamCorner.BottomLeft => $"{m}:H-h-{m}",
                    _ => $"W-w-{m}:H-h-{m}" // BottomRight(기본)
                };

                filters.Add($"{baseVideoChain}[base]");

                // 1) 원본 비율을 유지한 채 가운데를 목표 비율로 잘라낸 뒤 축소한다(찌그러짐 방지).
                //    작은 크기로 줄이기 전에 잘라야 scale 연산량도 줄어든다.
                // 2) 웹캠은 자기 fps(최대 30) 그대로 두고, overlay가 마지막 프레임을 재사용해 화면 fps에 맞춘다.
                string webcamChain = $"[{webcamIndex}:v]setpts=PTS-STARTPTS," +
                    $"crop='min(iw,ih*{w}/{h})':'min(ih,iw*{h}/{w})'," +
                    $"scale={w}:{h}:flags=bilinear";

                if (webcam.Shape == WebcamShape.Circle)
                {
                    // 원형 마스크는 한 장만 미리 계산하고(alphamerge가 마지막 프레임을 계속 재사용),
                    // 매 프레임 픽셀 단위 geq 계산을 하지 않는다. 가장자리는 살짝 흐려 계단 현상을 줄인다.
                    filters.Add($"color=c=black:s={w}x{h}:r=1:d=1,format=gray," +
                        "geq=lum='if(lte((X-W/2+0.5)*(X-W/2+0.5)+(Y-H/2+0.5)*(Y-H/2+0.5),(W/2-1)*(W/2-1)),255,0)'," +
                        "gblur=sigma=0.8[wcmask]");
                    filters.Add($"{webcamChain},format=yuva420p[wcsrc]");
                    filters.Add("[wcsrc][wcmask]alphamerge[wc]");
                }
                else
                {
                    filters.Add($"{webcamChain}[wc]");
                }

                filters.Add($"[base][wc]overlay={posExpr}:format=auto[vout]");
                videoMap = "[vout]";
            }
            else
            {
                // 화면 소스를 항상 필터 그래프로 통과시킨다(ddagrab 소스 필터 방식과 구조를 같게 유지).
                filters.Add($"{baseVideoChain}[vout]");
                videoMap = "[vout]";
            }

            // 소리 처리는 화면 처리와 별도의 필터 그래프로 돌린다.
            // 한 그래프에 같이 두면 마이크 자동 음량(dynaudnorm)의 0.5초 미리받기 때문에
            // 화면 캡처가 소리를 기다리며 멈춰 초당 2~3장만 찍힌다(실측).
            var audioFilters = new List<string>();

            // PC 소리는 장치마다 채널 수(5.1 등)와 샘플레이트가 달라서 스테레오 48kHz로 맞추고,
            // 소리가 끊긴 구간이 있어도 시간이 밀리지 않게 aresample로 보정한다.
            string? systemAudioLabel = null;
            if (systemAudioIndex.HasValue)
            {
                audioFilters.Add($"[{systemAudioIndex}:a]aresample=async=1000:first_pts=0," +
                    "aformat=sample_fmts=fltp:sample_rates=48000:channel_layouts=stereo," +
                    $"volume={videoOptions.PcAudioVolume.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}[sysout]");
                systemAudioLabel = "[sysout]";
            }

            if (microphoneIndex.HasValue)
            {
                // 마이크 소리를 녹화 시간축에 맞추고(끊김·밀림 보정), 48kHz 모노로 맞춘다.
                // 라인 입력은 스테레오로 들어오지만 마이크는 한쪽 채널에만 실리는 경우가 많아
                // 모노로 합쳐 양쪽 귀에서 가운데로 들리게 한다.
                string micFilter = $"[{microphoneIndex}:a]aresample=async=1000:first_pts=0," +
                    "aformat=sample_fmts=fltp:sample_rates=48000:channel_layouts=mono,";
                if (videoOptions.NoiseSuppression)
                {
                    // nf는 '이보다 작은 소리는 잡음'으로 보는 기준이다. 예전 값 -25dB는 실제 잡음(약 -68dB)보다
                    // 훨씬 높아 작은 목소리(자음·말끝)까지 12dB 깎아 소리가 뭉개졌다(실측 -50.7dB → -62.7dB).
                    // -70dB에서는 목소리는 그대로 두고 배경 잡음만 약 12dB 줄어든다.
                    micFilter += "highpass=f=80,lowpass=f=12000,afftdn=nf=-70,";
                }

                // 마이크 입력이 작아도(라인 입력 등) 목소리가 일정한 크기로 들리도록 자동으로 키운다.
                // speechnorm은 미리받기(지연)가 없어 화면 녹화를 기다리게 하지 않는다.
                // (dynaudnorm은 0.5초 미리받기 때문에 화면이 초당 2~3장으로 끊겼다 - 실측)
                // 측정: 목소리 -32dB → -13dB, 쉬는 구간 잡음 -75dB → -69dB.
                // speechnorm은 쉬는 구간의 배경 잡음까지 최대 12배(+21dB) 키워 말 사이에 '쉬익' 소리가
                // 커졌다 작아졌다 했다(실측: 라인 입력 무음 -68dB → -45dB). 그래서 앞에 게이트를 두어
                // 약 -50dB(0.003)보다 작은 소리는 최대 24dB까지 줄인다. 작은 목소리(-49~-53dB)도 그대로 통과한다.
                // 측정(SB X-Fi 라인 입력): 쉬는 구간 -45dB → -69dB, 목소리 크기는 변화 없음.
                micFilter += "agate=threshold=0.003:ratio=4:range=0.06:attack=5:release=250,";
                micFilter += "speechnorm=e=12:r=0.0001:l=1:p=0.9";

                // 실시간 마이크 미터용 RMS 레벨은 별도 가지에서 4800샘플(48kHz 기준 0.1초)마다 한 번만 계산한다.
                // 예전처럼 본 경로에서 매 오디오 프레임마다 출력하면 초당 약 47번(로그 약 94줄) 출력되어
                // 로그 파싱·파일 쓰기·UI 갱신 부담이 컸다(실측: 5초에 235회 → 50회).
                const string micMeterChain =
                    "asetnsamples=n=4800:p=0,astats=metadata=1:reset=1," +
                    "ametadata=print:key=lavfi.astats.Overall.RMS_level,anullsink";

                if (systemAudioLabel != null)
                {
                    // 말하는 동안에는 음악(PC 소리)을 자동으로 줄이고(덕킹), 말을 멈추면 다시 키운다.
                    // 측정 기준: 목소리 약 -15dB, 말하는 중 음악 약 -32dB, 쉬는 동안 음악 약 -22dB.
                    audioFilters.Add(micFilter + ",asplit=3[micmix][mickey][micmeter]");
                    audioFilters.Add("[micmeter]" + micMeterChain);
                    string mixInput = systemAudioLabel;
                    if (videoOptions.DuckPcAudioWhileSpeaking)
                    {
                        audioFilters.Add($"{systemAudioLabel}[mickey]sidechaincompress=threshold=0.08:ratio=3:attack=20:release=600[sysduck]");
                        mixInput = "[sysduck]";
                    }
                    else
                    {
                        audioFilters.Add("[mickey]anullsink");
                    }

                    // normalize=0: 두 소리를 합칠 때 각각의 음량을 절반으로 줄이지 않는다. 끝에서 리미터로 찢어짐 방지.
                    audioFilters.Add($"[micmix]{mixInput}amix=inputs=2:duration=longest:dropout_transition=2:normalize=0," +
                        "aformat=sample_rates=48000:channel_layouts=stereo,alimiter=limit=0.95:level=disabled[aout]");
                    audioMap = "[aout]";
                }
                else
                {
                    audioFilters.Add(micFilter + ",asplit=2[micout][micmeter]");
                    audioFilters.Add("[micmeter]" + micMeterChain);
                    audioMap = "[micout]";
                }
            }
            else if (systemAudioLabel != null)
            {
                audioMap = systemAudioLabel;
            }

            if (filters.Count > 0)
            {
                args.Append($"-filter_complex \"{string.Join(";", filters)}\" ");
                if (audioFilters.Count > 0)
                    args.Append($"-filter_complex \"{string.Join(";", audioFilters)}\" ");
                args.Append($"-map \"{videoMap}\" ");
                if (!string.IsNullOrWhiteSpace(audioMap))
                    args.Append($"-map \"{audioMap}\" ");
            }
            else
            {
                args.Append($"-map {desktopIndex}:v ");
                if (!string.IsNullOrWhiteSpace(audioMap))
                    args.Append($"-map {audioMap} ");
            }

            // NVIDIA NVENC를 사용할 수 있으면 GPU로 인코딩하고, 그렇지 않으면
            // 모든 PC에서 동작하는 CPU(libx264) 인코더로 자동 전환한다.
            args.Append($"{videoEncoderArguments} -pix_fmt yuv420p -r {framerate} -fps_mode cfr ");
            if (microphoneIndex.HasValue || systemAudioIndex.HasValue) args.Append("-c:a aac -b:a 160k ");

            string fullOutputPath = Path.GetFullPath(outputPath);
            string sessionDirectory = Path.Combine(
                Path.GetTempPath(), "ScreenCaster", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(sessionDirectory);

            lock (_processLock)
            {
                _sessionActive = true;
                _isPaused = false;
                _sessionDirectory = sessionDirectory;
                _finalOutputPath = fullOutputPath;
                _ffmpegPath = ffmpegPath;
                string template = args.ToString();
                string gdigrabArguments = template
                    .Replace(ScreenInputToken, gdigrabInput)
                    .Replace(ScreenSourceToken, $"[{desktopIndex}:v]");

                if (ddagrabFilter != null)
                {
                    // ddagrab은 입력이 아니라 필터 그래프 안에서 화면을 만들므로, 화면 입력을 빼고
                    // 나머지 입력 번호([1:v] → [0:v] 등)를 하나씩 앞당긴다.
                    string ddaArguments = template
                        .Replace(ScreenInputToken, "")
                        .Replace(ScreenSourceToken, ddagrabFilter + ",");
                    ddaArguments = Regex.Replace(ddaArguments, @"\[(\d+):([av])\]",
                        m => $"[{int.Parse(m.Groups[1].Value) - 1}:{m.Groups[2].Value}]");
                    _recordingArguments = ddaArguments;
                    _fallbackArguments = gdigrabArguments;
                }
                else
                {
                    _recordingArguments = gdigrabArguments;
                    _fallbackArguments = null;
                }
                _segmentIndex = 0;
                _segmentPaths.Clear();
            }

            OpenLogFile(_recordingArguments ?? "");

            try
            {
                StartNextSegment();
                LogReceived?.Invoke($"비디오 인코더: {ActiveVideoEncoder}");
                LogReceived?.Invoke(ddagrabFilter != null ? "화면 캡처: Desktop Duplication(ddagrab, 필터 소스)" : "화면 캡처: gdigrab");
            }
            catch
            {
                ResetSession(deleteTemporaryFiles: true);
                throw;
            }
        }

        private void StartNextSegment()
        {
            string ffmpegPath;
            string arguments;
            string segmentPath;

            lock (_processLock)
            {
                if (!_sessionActive || string.IsNullOrWhiteSpace(_sessionDirectory) ||
                    string.IsNullOrWhiteSpace(_ffmpegPath) || string.IsNullOrWhiteSpace(_recordingArguments))
                {
                    throw new InvalidOperationException("녹화 세션이 준비되지 않았습니다.");
                }

                ffmpegPath = _ffmpegPath;
                arguments = _recordingArguments;
                _pcAudio?.Dispose();
                _pcAudio = null;
                segmentPath = Path.Combine(_sessionDirectory, $"segment_{_segmentIndex++:D4}.mp4");
            }

            if (arguments.Contains(PcAudioToken))
            {
                string pcInput;
                try
                {
                    var loopback = PcAudioLoopback.Start();
                    loopback.Log += message => { WriteLogLine(message); LogReceived?.Invoke(message); };
                    lock (_processLock) { _pcAudio = loopback; }
                    pcInput = loopback.FfmpegInputArguments;
                    WriteLogLine($"PC 소리(WASAPI 루프백): {loopback.Format.SampleRate}Hz {loopback.Format.Channels}ch {loopback.FfmpegSampleFormat}");
                }
                catch (Exception ex)
                {
                    // 출력 장치가 없는 등 루프백을 열 수 없으면 무음으로 대체해 녹화는 계속한다.
                    WriteLogLine($"PC 소리 녹음을 시작하지 못해 무음으로 대체: {ex.Message}");
                    pcInput = "-f lavfi -i anullsrc=r=48000:cl=stereo ";
                }
                arguments = arguments.Replace(PcAudioToken, pcInput);
            }

            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = $"{arguments}\"{segmentPath}\"",
                RedirectStandardInput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardErrorEncoding = Encoding.UTF8
            };

            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null)
                    return;

                // 마이크 미터 출력(초당 약 20줄)은 레벨만 읽고 로그 파일·오류 기록에는 남기지 않는다.
                if (IsMeterLine(e.Data))
                {
                    TryReportMicrophoneLevel(e.Data);
                    return;
                }

                WriteLogLine(e.Data);
                RememberErrorLine(e.Data);
                LogReceived?.Invoke(e.Data);
            };
            process.Exited += Process_Exited;

            lock (_processLock)
            {
                _stopRequested = false;
                _segmentStartedUtc = DateTime.UtcNow;
                _process = process;
                _recentErrorLines.Clear();
                _segmentPaths.Add(segmentPath);
            }

            try
            {
                process.Start();
                process.BeginErrorReadLine();
            }
            catch
            {
                lock (_processLock)
                {
                    if (ReferenceEquals(_process, process))
                        _process = null;
                    _segmentPaths.Remove(segmentPath);
                }

                process.Dispose();
                throw;
            }
        }

        private string GetVideoEncoderArguments(string ffmpegPath, RecordingQuality quality)
        {
            (int cq, string nvencPreset, int crf, string x264Preset) = quality switch
            {
                RecordingQuality.Economy => (27, "p3", 27, "veryfast"),
                RecordingQuality.High => (16, "p5", 16, "fast"),
                _ => (20, "p4", 20, "ultrafast")
            };

            if (CanUseNvenc(ffmpegPath))
            {
                ActiveVideoEncoder = "NVIDIA NVENC";
                return $"-c:v h264_nvenc -preset {nvencPreset} -tune hq -rc vbr -cq {cq} -b:v 0";
            }

            ActiveVideoEncoder = "CPU x264";
            return $"-c:v libx264 -preset {x264Preset} -crf {crf}";
        }

        /// <summary>
        /// 녹화 시작 때 걸리던 준비 작업(GPU 인코더 확인 최대 5초, 웹캠 모드 조회 약 1초)을
        /// 미리 백그라운드에서 해 둔다. 결과는 캐시되므로 녹화 시작이 바로 진행된다.
        /// </summary>
        public void WarmUp(VideoDevice? webcam = null)
        {
            try { CanUseNvenc(ResolveFfmpegPath()); } catch { /* 녹화 시작 때 다시 확인 */ }

            if (webcam != null && !string.IsNullOrWhiteSpace(webcam.DevicePath) &&
                !webcam.DisplayName.Equals("USB2.0 PC CAMERA", StringComparison.OrdinalIgnoreCase))
            {
                try { GetVideoModes(webcam); } catch { /* 녹화 시작 때 다시 조회 */ }
            }
        }

        private static bool CanUseNvenc(string ffmpegPath)
        {
            lock (EncoderProbeLock)
            {
                if (_nvencAvailable.HasValue)
                    return _nvencAvailable.Value;

                var probeInfo = new ProcessStartInfo
                {
                    FileName = ffmpegPath,
                    Arguments = "-hide_banner -loglevel quiet -f lavfi -i color=c=black:s=64x64:r=1 -frames:v 1 -c:v h264_nvenc -f null NUL",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                try
                {
                    using var probe = Process.Start(probeInfo);
                    if (probe == null)
                    {
                        _nvencAvailable = false;
                        return false;
                    }

                    if (!probe.WaitForExit(5000))
                    {
                        probe.Kill(entireProcessTree: true);
                        probe.WaitForExit();
                        _nvencAvailable = false;
                        return false;
                    }

                    _nvencAvailable = probe.ExitCode == 0;
                }
                catch
                {
                    _nvencAvailable = false;
                }

                return _nvencAvailable.Value;
            }
        }

        private void RememberErrorLine(string line)
        {
            lock (_processLock)
            {
                _recentErrorLines.Enqueue(line);
                while (_recentErrorLines.Count > 20)
                    _recentErrorLines.Dequeue();
            }
        }

        private static readonly Regex MicLevelRegex = new(
            @"lavfi\.astats\.Overall\.RMS_level=(-?(?:inf|\d+(?:\.\d+)?))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>ametadata=print가 내는 줄(레벨 값 줄과 "frame:… pts:…" 머리 줄)인지.</summary>
        private static bool IsMeterLine(string line) =>
            line.Contains("Parsed_ametadata_", StringComparison.Ordinal);

        private void TryReportMicrophoneLevel(string line)
        {
            if (!line.Contains("RMS_level=", StringComparison.Ordinal))
                return;

            Match match = MicLevelRegex.Match(line);
            if (!match.Success)
                return;

            string valueText = match.Groups[1].Value;
            double level = 0;
            if (!valueText.Equals("-inf", StringComparison.OrdinalIgnoreCase) &&
                double.TryParse(valueText, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double decibels))
            {
                level = Math.Clamp((decibels + 90.0) / 70.0 * 100.0, 0, 100);
            }

            MicLevelChanged?.Invoke(level);
        }

        private void Process_Exited(object? sender, EventArgs e)
        {
            if (sender is not Process process)
                return;

            bool expectedStop;
            string? fallbackArguments = null;
            string? failedSegmentPath = null;
            lock (_processLock)
            {
                if (!ReferenceEquals(_process, process))
                    return;

                expectedStop = _stopRequested;
                if (expectedStop)
                    return;

                _process = null;

                // ddagrab이 시작 직후 실패하면(드라이버/원격 데스크톱 등) gdigrab으로 자동 전환해 다시 시작한다.
                if (_fallbackArguments != null && _sessionActive &&
                    (DateTime.UtcNow - _segmentStartedUtc).TotalSeconds < 10)
                {
                    fallbackArguments = _fallbackArguments;
                    _fallbackArguments = null;
                    _recordingArguments = fallbackArguments;
                    if (_segmentPaths.Count > 0)
                    {
                        failedSegmentPath = _segmentPaths[^1];
                        _segmentPaths.RemoveAt(_segmentPaths.Count - 1);
                    }
                }
                else
                {
                    _sessionActive = false;
                    _isPaused = false;
                }
            }

            if (fallbackArguments != null)
            {
                string reason = GetFailureDetails();
                try { process.Dispose(); } catch { /* 무시 */ }
                try { if (failedSegmentPath != null && File.Exists(failedSegmentPath)) File.Delete(failedSegmentPath); } catch { /* 무시 */ }

                WriteLogLine($"=== ddagrab 실패 → gdigrab으로 전환: {reason} ===");
                WriteLogLine($"ffmpeg {fallbackArguments}");
                LogReceived?.Invoke("ddagrab 실패, gdigrab으로 전환");

                try
                {
                    StartNextSegment();
                    return;
                }
                catch (Exception ex)
                {
                    lock (_processLock)
                    {
                        _sessionActive = false;
                        _isPaused = false;
                    }
                    ResetSession(deleteTemporaryFiles: true);
                    RecordingFailed?.Invoke($"녹화를 시작하지 못했습니다.\n\n{ex.Message}");
                    return;
                }
            }

            int exitCode;
            try
            {
                exitCode = process.ExitCode;
            }
            catch
            {
                exitCode = -1;
            }

            string details = GetFailureDetails();
            try { process.Dispose(); } catch { /* 종료 정리 실패는 무시 */ }

            string message = exitCode == 0
                ? "녹화 프로세스가 예상보다 일찍 종료되었습니다."
                : $"FFmpeg가 오류 코드 {exitCode}로 종료되었습니다.";

            if (!string.IsNullOrWhiteSpace(details))
                message += $"\n\n{details}";

            ResetSession(deleteTemporaryFiles: true);
            RecordingFailed?.Invoke(message);
        }

        private void OpenLogFile(string arguments)
        {
            lock (_logFileLock)
            {
                try
                {
                    _logFile?.Dispose();
                    Directory.CreateDirectory(Path.GetDirectoryName(LogFilePath)!);
                    var stream = new FileStream(LogFilePath, FileMode.Create, FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete);
                    _logFile = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
                    _logFile.WriteLine($"=== ScreenCaster ffmpeg 로그 — {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===");
                    _logFile.WriteLine($"ffmpeg {arguments}");
                    _logFile.WriteLine($"output: {_finalOutputPath}");
                }
                catch
                {
                    _logFile = null; // 로그 저장 실패는 녹화를 막지 않는다.
                }
            }
        }

        private void WriteLogLine(string line)
        {
            lock (_logFileLock)
            {
                try { _logFile?.WriteLine(line); }
                catch { /* 무시 */ }
            }
        }

        private string GetFailureDetails()
        {
            lock (_processLock)
            {
                // "Error opening input files" 같은 마지막 줄만으로는 원인을 알 수 없으므로
                // 어떤 장치(dshow/gdigrab)가 왜 실패했는지 보이도록 관련 줄을 최대 3개까지 보여준다.
                var picked = new List<string>();
                foreach (string raw in _recentErrorLines.Reverse())
                {
                    string line = raw.Trim();
                    bool relevant =
                        line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("could not", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("cannot", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("outside", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("dshow", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("gdigrab", StringComparison.OrdinalIgnoreCase);
                    if (relevant && !picked.Contains(line))
                        picked.Add(line);
                    if (picked.Count >= 3)
                        break;
                }

                if (picked.Count == 0)
                    return _recentErrorLines.Count > 0 ? _recentErrorLines.Last().Trim() : "";

                picked.Reverse();
                return string.Join("\n", picked);
            }
        }

        public void PauseRecording()
        {
            lock (_processLock)
            {
                if (!_sessionActive)
                    throw new InvalidOperationException("녹화 중이 아닙니다.");
                if (_isPaused)
                    return;

                _isPaused = true;
            }

            try
            {
                StopActiveSegment();
            }
            catch
            {
                lock (_processLock)
                {
                    _isPaused = false;
                }
                throw;
            }
        }

        public void ResumeRecording()
        {
            lock (_processLock)
            {
                if (!_sessionActive)
                    throw new InvalidOperationException("녹화 중이 아닙니다.");
                if (!_isPaused)
                    return;

                _isPaused = false;
            }

            try
            {
                StartNextSegment();
            }
            catch
            {
                lock (_processLock)
                {
                    _isPaused = true;
                }
                throw;
            }
        }

        /// <summary>
        /// 현재 구간을 안전하게 닫고, 일시정지로 나뉜 구간들을 하나의 MP4로 합친다.
        /// </summary>
        public void StopRecording()
        {
            lock (_processLock)
            {
                if (!_sessionActive)
                    return;

                _isPaused = false;
            }

            try
            {
                StopActiveSegment();
                FinalizeSegments();
            }
            finally
            {
                ResetSession(deleteTemporaryFiles: true);
            }
        }

        private void StopActiveSegment()
        {
            Process? process;
            lock (_processLock)
            {
                process = _process;
                if (process == null)
                    return;

                _stopRequested = true;
            }

            Exception? stopError = null;
            try
            {
                if (!process.HasExited)
                {
                    process.StandardInput.Write("q");
                    process.StandardInput.Flush();

                    if (!process.WaitForExit(7000))
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit();
                    }
                }
            }
            catch (Exception ex)
            {
                stopError = ex;
                try { process.Kill(entireProcessTree: true); } catch { /* 무시 */ }
            }
            finally
            {
                lock (_processLock)
                {
                    if (ReferenceEquals(_process, process))
                        _process = null;
                    _stopRequested = false;
                }

                process.Dispose();
            }

            if (stopError != null)
                throw new InvalidOperationException("녹화 구간을 마무리하지 못했습니다.", stopError);
        }

        private void FinalizeSegments()
        {
            string ffmpegPath;
            string finalOutputPath;
            string sessionDirectory;
            List<string> segments;

            lock (_processLock)
            {
                ffmpegPath = _ffmpegPath ?? throw new InvalidOperationException("FFmpeg 경로가 없습니다.");
                finalOutputPath = _finalOutputPath ?? throw new InvalidOperationException("저장 경로가 없습니다.");
                sessionDirectory = _sessionDirectory ?? throw new InvalidOperationException("임시 녹화 폴더가 없습니다.");
                segments = _segmentPaths
                    .Where(path => File.Exists(path) && new FileInfo(path).Length > 0)
                    .ToList();
            }

            if (segments.Count == 0)
                throw new InvalidOperationException("저장할 녹화 구간이 없습니다.");

            string? outputDirectory = Path.GetDirectoryName(finalOutputPath);
            if (!string.IsNullOrWhiteSpace(outputDirectory))
                Directory.CreateDirectory(outputDirectory);

            if (segments.Count == 1)
            {
                File.Move(segments[0], finalOutputPath, overwrite: true);
                return;
            }

            string concatListPath = Path.Combine(sessionDirectory, "segments.txt");
            var listContent = new StringBuilder();
            foreach (string segment in segments)
            {
                string escapedPath = segment.Replace('\\', '/').Replace("'", "'\\''");
                listContent.AppendLine($"file '{escapedPath}'");
            }
            File.WriteAllText(concatListPath, listContent.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("concat");
            psi.ArgumentList.Add("-safe");
            psi.ArgumentList.Add("0");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(concatListPath);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("copy");
            psi.ArgumentList.Add("-movflags");
            psi.ArgumentList.Add("+faststart");
            psi.ArgumentList.Add(finalOutputPath);

            using var concatProcess = Process.Start(psi)
                ?? throw new InvalidOperationException("녹화 구간 합치기를 시작할 수 없습니다.");
            string errorOutput = concatProcess.StandardError.ReadToEnd();
            concatProcess.WaitForExit();

            if (concatProcess.ExitCode != 0 || !File.Exists(finalOutputPath))
            {
                throw new InvalidOperationException(
                    $"녹화 구간 합치기에 실패했습니다.{Environment.NewLine}{errorOutput.Trim()}");
            }
        }

        private void ResetSession(bool deleteTemporaryFiles)
        {
            string? sessionDirectory;
            lock (_processLock)
            {
                sessionDirectory = _sessionDirectory;
                _sessionActive = false;
                _isPaused = false;
                _sessionDirectory = null;
                _finalOutputPath = null;
                _ffmpegPath = null;
                _recordingArguments = null;
                _fallbackArguments = null;
                _pcAudio?.Dispose();
                _pcAudio = null;
                _segmentIndex = 0;
                _segmentPaths.Clear();
                _recentErrorLines.Clear();
            }

            if (deleteTemporaryFiles && !string.IsNullOrWhiteSpace(sessionDirectory))
            {
                try
                {
                    if (Directory.Exists(sessionDirectory))
                        Directory.Delete(sessionDirectory, recursive: true);
                }
                catch (Exception ex)
                {
                    LogReceived?.Invoke($"임시 녹화 파일 정리 실패: {ex.Message}");
                }
            }
        }
    }
}
