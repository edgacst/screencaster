using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace ScreenCaster
{
    public partial class SettingsWindow : Window
    {
        private readonly List<AudioDevice> _audioDevices;
        public AppSettings Result { get; }

        public SettingsWindow(AppSettings settings, IEnumerable<AudioDevice> audioDevices)
        {
            InitializeComponent();
            Result = settings.Clone();
            _audioDevices = audioDevices.ToList();

            ResolutionCombo.SelectedIndex = Result.Resolution switch
            {
                VideoResolutionMode.FullHd1080 => 1,
                VideoResolutionMode.Hd720 => 2,
                _ => 0
            };
            FrameRateCombo.SelectedIndex = Result.FrameRate >= 60 ? 1 : 0;
            QualityCombo.SelectedIndex = Result.Quality switch
            {
                RecordingQuality.Economy => 0,
                RecordingQuality.High => 2,
                _ => 1
            };
            SystemAudioCheck.IsChecked = Result.IncludeSystemAudio;
            NoiseSuppressionCheck.IsChecked = Result.NoiseSuppression;
            WebcamShapeCombo.SelectedIndex = Result.WebcamShape == WebcamShape.Circle ? 1 : 0;
            ClipboardCheck.IsChecked = Result.CopyImageToClipboard;
            MinimizeOnStartCheck.IsChecked = Result.MinimizeOnRecordingStart;
            CountdownCombo.SelectedIndex = Result.CountdownSeconds switch { 0 => 0, 5 => 2, _ => 1 };
            FileNamePatternBox.Text = string.IsNullOrWhiteSpace(Result.RecordingFileNamePattern)
                ? "lecture_{date}_{time}"
                : Result.RecordingFileNamePattern;

            foreach (AudioDevice device in _audioDevices)
                SystemAudioDeviceCombo.Items.Add(device);

            int selectedDeviceIndex = _audioDevices.FindIndex(device =>
                string.Equals(device.DevicePath, Result.SystemAudioDevicePath, StringComparison.OrdinalIgnoreCase));
            if (selectedDeviceIndex < 0)
            {
                selectedDeviceIndex = _audioDevices.FindIndex(device => IsLikelySystemAudioDevice(device.DisplayName));
            }
            if (selectedDeviceIndex < 0 && _audioDevices.Count > 0)
                selectedDeviceIndex = 0;

            SystemAudioDeviceCombo.SelectedIndex = selectedDeviceIndex;

            // PC 소리는 이제 기본 출력 장치에서 자동으로 녹음하므로 장치를 고를 필요가 없다.
            SystemAudioCheck.Content = "PC 소리 포함";
            SystemAudioDeviceCombo.Visibility = Visibility.Collapsed;
            UpdateSystemAudioState();
            UpdateFileNamePreview();
        }

        private static bool IsLikelySystemAudioDevice(string name)
        {
            string[] keywords = { "스테레오 믹스", "stereo mix", "what u hear", "wave out", "loopback", "루프백" };
            return keywords.Any(keyword => name.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        private void SystemAudioCheck_Changed(object sender, RoutedEventArgs e) => UpdateSystemAudioState();

        private void UpdateSystemAudioState()
        {
            if (SystemAudioDeviceCombo == null || SystemAudioHint == null)
                return;

            SystemAudioHint.Text = "PC에서 재생되는 음악·영상 소리를 지금 소리가 나오는 스피커/헤드폰에서 그대로 녹음합니다. " +
                "마이크는 메인 화면의 '마이크 포함'에서 따로 고릅니다.";
        }

        private void FileNamePatternBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
            => UpdateFileNamePreview();

        private void UpdateFileNamePreview()
        {
            if (FileNamePatternBox == null || FileNamePreviewText == null)
                return;

            string preview = MainWindow.BuildRecordingFileName(FileNamePatternBox.Text, DateTime.Now);
            FileNamePreviewText.Text = $"미리보기: {preview}.mp4";
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            Result.Resolution = ResolutionCombo.SelectedIndex switch
            {
                1 => VideoResolutionMode.FullHd1080,
                2 => VideoResolutionMode.Hd720,
                _ => VideoResolutionMode.Original
            };
            Result.FrameRate = FrameRateCombo.SelectedIndex == 1 ? 60 : 30;
            Result.Quality = QualityCombo.SelectedIndex switch
            {
                0 => RecordingQuality.Economy,
                2 => RecordingQuality.High,
                _ => RecordingQuality.Standard
            };
            Result.IncludeSystemAudio = SystemAudioCheck.IsChecked == true;
            if (SystemAudioDeviceCombo.SelectedItem is AudioDevice systemAudio)
            {
                Result.SystemAudioDevicePath = systemAudio.DevicePath;
                Result.SystemAudioDeviceName = systemAudio.DisplayName;
            }
            Result.NoiseSuppression = NoiseSuppressionCheck.IsChecked == true;
            Result.WebcamShape = WebcamShapeCombo.SelectedIndex == 1 ? WebcamShape.Circle : WebcamShape.Rectangle;
            Result.CopyImageToClipboard = ClipboardCheck.IsChecked == true;
            Result.MinimizeOnRecordingStart = MinimizeOnStartCheck.IsChecked == true;
            Result.CountdownSeconds = CountdownCombo.SelectedIndex switch { 0 => 0, 2 => 5, _ => 3 };
            Result.RecordingFileNamePattern = string.IsNullOrWhiteSpace(FileNamePatternBox.Text)
                ? "lecture_{date}_{time}"
                : FileNamePatternBox.Text.Trim();

            DialogResult = true;
        }
    }
}
