using System;
using System.IO;
using System.Text.Json;

namespace ScreenCaster
{
    public enum VideoResolutionMode
    {
        Original,
        FullHd1080,
        Hd720
    }

    public enum RecordingQuality
    {
        Economy,
        Standard,
        High
    }

    public enum WebcamShape
    {
        Rectangle,
        Circle
    }

    public sealed class AppSettings
    {
        public VideoResolutionMode Resolution { get; set; } = VideoResolutionMode.Original;
        public int FrameRate { get; set; } = 30;
        public RecordingQuality Quality { get; set; } = RecordingQuality.Standard;
        public bool IncludeSystemAudio { get; set; }
        public string SystemAudioDevicePath { get; set; } = "";
        public string SystemAudioDeviceName { get; set; } = "";
        public bool NoiseSuppression { get; set; }
        public WebcamShape WebcamShape { get; set; } = WebcamShape.Rectangle;

        // 메인 창의 마이크 선택값. 강의 녹화 기본값은 마이크 포함.
        public bool IncludeMicrophone { get; set; } = true;
        public string MicrophoneDevicePath { get; set; } = "";
        public string MicrophoneDeviceName { get; set; } = "";

        // 메인 창의 웹캠 선택값. 앱을 다시 켜도 마지막 선택을 그대로 복원한다.
        public bool IncludeWebcam { get; set; }
        public string WebcamDevicePath { get; set; } = "";
        public string WebcamDeviceName { get; set; } = "";
        public WebcamCorner WebcamCorner { get; set; } = WebcamCorner.BottomRight;
        /// <summary>0 = 작게(240×180), 1 = 보통(320×240), 2 = 크게(480×360)</summary>
        public int WebcamSizeIndex { get; set; } = 1;

        public bool CopyImageToClipboard { get; set; } = true;
        public bool MinimizeOnRecordingStart { get; set; }
        public int CountdownSeconds { get; set; } = 3;
        public string RecordingFileNamePattern { get; set; } = "lecture_{date}_{time}";

        private static string SettingsDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenCaster");

        private static string SettingsPath => Path.Combine(SettingsDirectory, "settings.json");

        public static AppSettings Load()
        {
            try
            {
                if (!File.Exists(SettingsPath))
                    return new AppSettings();

                string json = File.ReadAllText(SettingsPath);
                AppSettings? settings = JsonSerializer.Deserialize<AppSettings>(json);
                return settings ?? new AppSettings();
            }
            catch
            {
                return new AppSettings();
            }
        }

        public void Save()
        {
            Directory.CreateDirectory(SettingsDirectory);
            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }

        public AppSettings Clone() => new()
        {
            Resolution = Resolution,
            FrameRate = FrameRate,
            Quality = Quality,
            IncludeSystemAudio = IncludeSystemAudio,
            SystemAudioDevicePath = SystemAudioDevicePath,
            SystemAudioDeviceName = SystemAudioDeviceName,
            NoiseSuppression = NoiseSuppression,
            WebcamShape = WebcamShape,
            IncludeMicrophone = IncludeMicrophone,
            MicrophoneDevicePath = MicrophoneDevicePath,
            MicrophoneDeviceName = MicrophoneDeviceName,
            IncludeWebcam = IncludeWebcam,
            WebcamDevicePath = WebcamDevicePath,
            WebcamDeviceName = WebcamDeviceName,
            WebcamCorner = WebcamCorner,
            WebcamSizeIndex = WebcamSizeIndex,
            CopyImageToClipboard = CopyImageToClipboard,
            MinimizeOnRecordingStart = MinimizeOnRecordingStart,
            CountdownSeconds = CountdownSeconds,
            RecordingFileNamePattern = RecordingFileNamePattern
        };
    }
}
