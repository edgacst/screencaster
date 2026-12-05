using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ScreenCaster
{
    public partial class MainWindow : Window
    {
        private readonly FfmpegRecorder _recorder = new();
        private AppSettings _settings = AppSettings.Load();
        private CaptureRegion? _customRegion;
        private AnnotationOverlayWindow? _annotationOverlay;
        private bool _imageCaptureInProgress;
        private bool _mainWindowIncludedInRecording;
        private readonly DispatcherTimer _venysoundBannerTimer = new();
        private readonly DispatcherTimer _recordingTimer = new();
        private int _venysoundBannerMessageIndex;
        private TimeSpan _recordedElapsed;
        private DateTime _activeRecordingStartedUtc;
        private CancellationTokenSource? _startCountdownCts;
        private HwndSource? _hotkeySource;
        private bool _recordingOperationInProgress;
        private bool _restoringWebcamPreferences;
        private bool _webcamListLoading;
        private bool _webcamRefreshInProgress;

        private const int SmCxScreen = 0;
        private const int SmCyScreen = 1;
        private const int SmXVirtualScreen = 76;
        private const int SmYVirtualScreen = 77;
        private const int SmCxVirtualScreen = 78;
        private const int SmCyVirtualScreen = 79;
        private const int WmHotkey = 0x0312;
        private const int HotkeyCaptureImage = 0x5101;
        private const int HotkeyStartStop = 0x5102;
        private const int HotkeyPauseResume = 0x5103;
        private const uint ModNoRepeat = 0x4000;
        private const uint VkF8 = 0x77;
        private const uint VkF9 = 0x78;
        private const uint VkF10 = 0x79;

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterHotKey(nint hWnd, int id, uint modifiers, uint virtualKey);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnregisterHotKey(nint hWnd, int id);

        public MainWindow()
        {
            InitializeComponent();
            WindowCaptureProtection.ExcludeFromCapture(this);

            // 정보 탭의 버전은 실행 파일 버전(ScreenCaster.csproj의 <Version>)을 그대로 보여 준다.
            Version? appVersion = typeof(MainWindow).Assembly.GetName().Version;
            if (appVersion != null)
            {
                string versionText = $"{appVersion.Major}.{appVersion.Minor}.{appVersion.Build}";
                AppVersionText.Text = versionText;

                // 창 제목(작업 표시줄)과 상단 제목에 버전을 붙여 어떤 버전인지 바로 알 수 있게 한다.
                Title = $"ScreenCaster_{versionText}";
                AppTitleText.Text = $"ScreenCaster_{versionText}";
            }
            UpdateCaptureHint();

            string defaultDir = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            string defaultFile = $"{BuildRecordingFileName(_settings.RecordingFileNamePattern, DateTime.Now)}.mp4";
            OutputPathBox.Text = Path.Combine(defaultDir, defaultFile);

            _venysoundBannerTimer.Interval = TimeSpan.FromSeconds(4);
            _venysoundBannerTimer.Tick += VenysoundBannerTimer_Tick;
            _venysoundBannerTimer.Start();

            _recordingTimer.Interval = TimeSpan.FromMilliseconds(250);
            _recordingTimer.Tick += RecordingTimer_Tick;

            _recorder.LogReceived += OnLogReceived;
            _recorder.RecordingFailed += OnRecordingFailed;
            _recorder.MicLevelChanged += OnMicLevelChanged;

            RestoreWebcamPreferences();

            // 시작하고 잠시 뒤 새 버전이 있는지 조용히 확인한다(인터넷이 없으면 아무것도 하지 않음).
            Loaded += async (_, _) =>
            {
                // GPU 인코더 확인(최대 5초)을 미리 해 두어 첫 녹화 시작 때 창이 멈추지 않게 한다.
                _ = Task.Run(() => _recorder.WarmUp());

                await Task.Delay(TimeSpan.FromSeconds(3));
                await CheckForUpdatesAsync(userRequested: false);
            };

            Closing += (s, e) =>
            {
                _startCountdownCts?.Cancel();
                _recordingTimer.Stop();

                if (_recorder.IsRecording && !_recordingOperationInProgress)
                {
                    try { _recorder.StopRecording(); }
                    catch { /* 앱 종료 중 마무리 오류는 종료를 막지 않는다. */ }
                }

                _venysoundBannerTimer.Stop();
                RestoreMainWindowCaptureProtection();
                _annotationOverlay?.Close();
            };
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            nint handle = new WindowInteropHelper(this).Handle;
            _hotkeySource = HwndSource.FromHwnd(handle);
            _hotkeySource?.AddHook(HotkeyWindowProc);

            RegisterHotKey(handle, HotkeyCaptureImage, ModNoRepeat, VkF8);
            RegisterHotKey(handle, HotkeyStartStop, ModNoRepeat, VkF9);
            RegisterHotKey(handle, HotkeyPauseResume, ModNoRepeat, VkF10);
        }

        protected override void OnClosed(EventArgs e)
        {
            nint handle = new WindowInteropHelper(this).Handle;
            UnregisterHotKey(handle, HotkeyCaptureImage);
            UnregisterHotKey(handle, HotkeyStartStop);
            UnregisterHotKey(handle, HotkeyPauseResume);
            _hotkeySource?.RemoveHook(HotkeyWindowProc);
            _hotkeySource = null;

            base.OnClosed(e);
        }

        private nint HotkeyWindowProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
        {
            if (message != WmHotkey)
                return 0;

            handled = true;
            int hotkeyId = wParam.ToInt32();

            if (hotkeyId == HotkeyCaptureImage)
            {
                if (CaptureImageButton.IsEnabled && !_imageCaptureInProgress && _startCountdownCts == null)
                    CaptureImageButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            }
            else if (hotkeyId == HotkeyStartStop)
            {
                if (_startCountdownCts != null)
                {
                    _startCountdownCts.Cancel();
                }
                else if (_recorder.IsRecording)
                {
                    if (StopButton.IsEnabled && !_recordingOperationInProgress)
                        StopButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                }
                else if (StartButton.IsEnabled)
                {
                    StartButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                }
            }
            else if (hotkeyId == HotkeyPauseResume && PauseButton.IsEnabled && !_recordingOperationInProgress)
            {
                PauseButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            }

            return 0;
        }

        private void RecordingTimer_Tick(object? sender, EventArgs e)
        {
            if (!_recorder.IsRecording)
            {
                _recordingTimer.Stop();
                return;
            }

            UpdateRecordingTimeStatus();
        }

        private TimeSpan GetRecordedElapsed()
        {
            if (!_recorder.IsRecording || _recorder.IsPaused)
                return _recordedElapsed;

            return _recordedElapsed + (DateTime.UtcNow - _activeRecordingStartedUtc);
        }

        private static string FormatElapsed(TimeSpan elapsed)
        {
            int hours = Math.Max(0, (int)elapsed.TotalHours);
            return $"{hours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        }

        private void UpdateRecordingTimeStatus()
        {
            string elapsed = FormatElapsed(GetRecordedElapsed());
            long recordedBytes = _recorder.CurrentRecordedBytes;
            long remainingBytes = _recorder.RemainingDiskBytes;
            StatusDetailText.Text = $"{FormatBytes(recordedBytes)} · 여유 {FormatBytes(remainingBytes)}";
            StatusDetailText.Visibility = Visibility.Visible;

            if (_recorder.IsPaused)
            {
                StatusText.Text = $"일시정지 · {elapsed}";
                ApplyPausedStatusAppearance();
            }
            else
            {
                StatusText.Text = $"녹화 중 · {elapsed}";
                ApplyStatusAppearance(recording: true);
            }
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes <= 0)
                return "0 MB";

            const double gigabyte = 1024d * 1024d * 1024d;
            const double megabyte = 1024d * 1024d;
            return bytes >= gigabyte
                ? $"{bytes / gigabyte:0.0} GB"
                : $"{bytes / megabyte:0.0} MB";
        }

        private void VenysoundBannerTimer_Tick(object? sender, EventArgs e)
        {
            var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180));
            fadeOut.Completed += (_, _) =>
            {
                _venysoundBannerMessageIndex = (_venysoundBannerMessageIndex + 1) % 2;

                if (_venysoundBannerMessageIndex == 0)
                {
                    VenysoundBannerLine1.Text = "AI 음악 생성 사이트는";
                    VenysoundBannerLine2.Text = "www.venysound.com";
                }
                else
                {
                    VenysoundBannerLine1.Text = "내 목소리로 나의 음악을 만들자!!";
                    VenysoundBannerLine2.Text = "베니사운드에서~";
                }

                VenysoundBannerText.BeginAnimation(
                    OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
            };

            VenysoundBannerText.BeginAnimation(OpacityProperty, fadeOut);
        }

        private void VenysoundBanner_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "https://www.venysound.com",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show($"베니사운드 사이트를 열 수 없습니다.\n\n{ex.Message}", "사이트 열기 오류",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_recorder.IsRecording || _startCountdownCts != null)
                return;

            var audioDevices = AudioDeviceCombo.Items.OfType<AudioDevice>().ToList();
            if (audioDevices.Count == 0)
                audioDevices = _recorder.ListAudioDevices();

            var dialog = new SettingsWindow(_settings, audioDevices) { Owner = this };
            if (dialog.ShowDialog() != true)
                return;

            _settings = dialog.Result;
            try
            {
                _settings.Save();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"설정을 저장하지 못했습니다.\n\n{ex.Message}", "설정 저장 오류",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            string directory = Path.GetDirectoryName(OutputPathBox.Text)
                ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            OutputPathBox.Text = Path.Combine(directory,
                $"{BuildRecordingFileName(_settings.RecordingFileNamePattern, DateTime.Now)}.mp4");
            StatusText.Text = "설정 저장 완료";
            ApplyStatusAppearance(recording: false);
        }

        public static string BuildRecordingFileName(string? pattern, DateTime timestamp)
        {
            string value = string.IsNullOrWhiteSpace(pattern) ? "lecture_{date}_{time}" : pattern.Trim();
            value = value
                .Replace("{date}", timestamp.ToString("yyyyMMdd"), StringComparison.OrdinalIgnoreCase)
                .Replace("{time}", timestamp.ToString("HHmmss"), StringComparison.OrdinalIgnoreCase)
                .Replace("{yyyyMMdd}", timestamp.ToString("yyyyMMdd"), StringComparison.OrdinalIgnoreCase)
                .Replace("{HHmmss}", timestamp.ToString("HHmmss"), StringComparison.OrdinalIgnoreCase);

            char[] invalidCharacters = Path.GetInvalidFileNameChars();
            value = new string(value.Select(character => invalidCharacters.Contains(character) ? '_' : character).ToArray());
            value = value.Trim().TrimEnd('.');
            return string.IsNullOrWhiteSpace(value) ? $"lecture_{timestamp:yyyyMMdd_HHmmss}" : value;
        }

        private void OnMicLevelChanged(double levelPercent)
        {
            if (Dispatcher.HasShutdownStarted)
                return;

            Dispatcher.BeginInvoke(() => MicLevelMeter.Value = Math.Clamp(levelPercent, 0, 100));
        }

        private void OpenAnnotationButton_Click(object sender, RoutedEventArgs e)
        {
            bool showTools = OpenAnnotationButton.IsChecked == true;

            if (!showTools)
            {
                _annotationOverlay?.HideTools();
                UpdateAnnotationToggle(false);
                StatusText.Text = _recorder.IsRecording ? "녹화 중 · 주석 숨김" : "주석 도구 숨김";
                return;
            }

            if (_annotationOverlay == null)
            {
                var overlay = new AnnotationOverlayWindow();
                overlay.ToolsVisibilityChanged += visible => Dispatcher.BeginInvoke(() => UpdateAnnotationToggle(visible));
                overlay.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_annotationOverlay, overlay))
                        _annotationOverlay = null;

                    Dispatcher.BeginInvoke(() => UpdateAnnotationToggle(false));
                };

                _annotationOverlay = overlay;
            }

            UpdateAnnotationBounds();
            _annotationOverlay.ShowTools();
            UpdateAnnotationToggle(true);

            if (_recorder.IsRecording)
            {
                _annotationOverlay.ActivateTool(AnnotationTool.Pen);
                StatusText.Text = "펜 모드 · 화면에 그려보세요";
            }
            else
            {
                _annotationOverlay.ActivateTool(AnnotationTool.Pointer);
                StatusText.Text = "주석 도구 준비";
            }
        }

        /// <summary>
        /// 주석(펜) 레이어를 현재 녹화 대상 영역에만 깔아 그리기/캡처 부담을 줄인다.
        /// 영역을 아직 정하지 않았으면 주 모니터를 사용한다.
        /// </summary>
        private void UpdateAnnotationBounds()
        {
            if (_annotationOverlay == null)
                return;

            CaptureRegion bounds;
            if (AllDisplaysRadio.IsChecked == true)
            {
                bounds = GetAllDisplaysRegion();
            }
            else if (SpecificWindowRadio.IsChecked == true &&
                WindowCombo.SelectedItem is WindowInfo selectedWindow &&
                WindowEnumerator.TryGetWindowBounds(selectedWindow.Handle, out int x, out int y, out int w, out int h) &&
                w > 0 && h > 0)
            {
                bounds = new CaptureRegion { X = x, Y = y, Width = w, Height = h };
            }
            else if (RegionSelectRadio.IsChecked == true && _customRegion != null)
            {
                bounds = _customRegion;
            }
            else
            {
                bounds = GetPrimaryScreenRegion();
            }

            _annotationOverlay.SetCaptureBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        }

        private void UpdateAnnotationToggle(bool visible)
        {
            if (OpenAnnotationButton == null)
                return;

            OpenAnnotationButton.IsChecked = visible;
            OpenAnnotationButton.Content = visible ? "주석 숨기기" : "주석 도구";
        }

        private void OnLogReceived(string line)
        {
            // 제품 화면에는 FFmpeg 원문 로그를 노출하지 않고 디버그 출력으로만 남긴다.
            System.Diagnostics.Debug.WriteLine($"[ffmpeg] {line}");
        }

        private void OnRecordingFailed(string message)
        {
            if (Dispatcher.HasShutdownStarted)
                return;

            Dispatcher.BeginInvoke(() =>
            {
                _recordingTimer.Stop();
                _recordingOperationInProgress = false;
                _startCountdownCts?.Cancel();
                RestoreMainWindowCaptureProtection();
                SetRecordingControls(false);
                StatusText.Text = "녹화 오류";
                StatusText.ToolTip = null;
                ApplyStatusAppearance(recording: false, error: true);
                MessageBox.Show(message, "녹화가 중단되었습니다", MessageBoxButton.OK, MessageBoxImage.Error);
            });
        }

        private void BrowseButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog
            {
                Filter = "MP4 파일 (*.mp4)|*.mp4",
                FileName = Path.GetFileName(OutputPathBox.Text),
                InitialDirectory = Path.GetDirectoryName(OutputPathBox.Text)
            };

            if (dialog.ShowDialog() == true)
            {
                OutputPathBox.Text = dialog.FileName;
            }
        }

        private void IncludeAudioCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (AudioDeviceCombo == null)
                return;

            bool on = IncludeAudioCheck.IsChecked == true;
            AudioDeviceCombo.IsEnabled = on;
            SaveWebcamPreferences();

            if (on && AudioDeviceCombo.Items.Count == 0)
            {
                RefreshDevices();
            }
        }

        private void IncludeWebcamCheck_Changed(object sender, RoutedEventArgs e)
        {
            // 초기화 도중 이벤트가 미리 발생할 수 있어 null 체크로 방어
            if (WebcamDeviceCombo == null || RefreshWebcamButton == null || WebcamOptionsPanel == null)
                return;

            bool on = IncludeWebcamCheck.IsChecked == true;
            WebcamDeviceCombo.IsEnabled = on;
            RefreshWebcamButton.IsEnabled = on && !_webcamRefreshInProgress;
            WebcamSettingsButton.IsEnabled = on;
            WebcamOptionsPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

            SaveWebcamPreferences();

            if (on && WebcamDeviceCombo.Items.Count == 0)
            {
                RefreshWebcamDevices();
            }
        }

        private bool _updateCheckInProgress;

        private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
        {
            await CheckForUpdatesAsync(userRequested: true);
        }

        /// <summary>
        /// GitHub Releases에서 새 버전을 확인하고, 사용자가 동의하면 내려받아 설치한다.
        /// 녹화 중에는 설치하지 않는다.
        /// </summary>
        private async Task CheckForUpdatesAsync(bool userRequested)
        {
            if (_updateCheckInProgress)
                return;

            if (_recorder.IsRecording || _startCountdownCts != null || _recordingOperationInProgress)
            {
                if (userRequested)
                    MessageBox.Show("녹화가 끝난 뒤에 업데이트를 확인해주세요.", "업데이트");
                return;
            }

            _updateCheckInProgress = true;
            CheckUpdateButton.IsEnabled = false;
            try
            {
                UpdateInfo? update = await UpdateService.CheckAsync();
                if (update == null)
                {
                    if (userRequested)
                        MessageBox.Show($"최신 버전을 사용 중입니다. (현재 {UpdateService.CurrentVersion.ToString(3)})", "업데이트");
                    return;
                }

                string notes = update.Notes.Length > 600 ? update.Notes[..600] + "…" : update.Notes;
                string message = $"새 버전이 있습니다.\n\n현재 {UpdateService.CurrentVersion.ToString(3)}  →  새 버전 {update.Version.ToString(3)}" +
                    (string.IsNullOrWhiteSpace(notes) ? "" : $"\n\n변경 내용:\n{notes}") +
                    "\n\n지금 업데이트할까요? (설치가 끝나면 자동으로 다시 실행됩니다)";

                if (MessageBox.Show(message, "ScreenCaster 업데이트", MessageBoxButton.YesNo, MessageBoxImage.Information)
                    != MessageBoxResult.Yes)
                {
                    return;
                }

                if (_recorder.IsRecording || _startCountdownCts != null || _recordingOperationInProgress)
                {
                    MessageBox.Show("녹화가 끝난 뒤에 다시 시도해주세요.", "업데이트");
                    return;
                }

                var progress = new Progress<double>(p => StatusText.Text = $"업데이트 내려받는 중... {p:P0}");
                string installer = await UpdateService.DownloadAsync(update, progress);

                StatusText.Text = "업데이트 설치를 시작합니다...";
                UpdateService.StartInstaller(installer);
                Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                if (userRequested)
                    MessageBox.Show($"업데이트를 확인하지 못했습니다.\n\n{ex.Message}", "업데이트",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                _updateCheckInProgress = false;
                CheckUpdateButton.IsEnabled = true;
            }
        }

        private void RefreshWebcamButton_Click(object sender, RoutedEventArgs e)
        {
            RefreshWebcamDevices();
        }

        /// <summary>
        /// 카메라 드라이버의 설정 창(노출, 밝기, 저조도 보정 등)을 연다.
        /// 저가형 웹캠은 어두우면 노출을 늘리려고 초당 장수를 스스로 낮추므로(측정: 20fps, 어두울 때 9fps),
        /// 여기서 자동 노출/저조도 보정을 끄면 30fps에 가까워진다. 설정은 카메라 드라이버에 저장된다.
        /// </summary>
        private async void WebcamSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            if (WebcamDeviceCombo.SelectedItem is not VideoDevice device)
            {
                MessageBox.Show("먼저 웹캠을 선택해주세요.", "알림");
                return;
            }

            WebcamSettingsButton.IsEnabled = false;
            StatusText.Text = "카메라 설정 창을 여는 중... (창을 닫으면 적용됩니다)";
            try
            {
                await Task.Run(() => _recorder.ShowWebcamSettingsDialog(device));
                StatusText.Text = "카메라 설정을 적용했습니다";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"카메라 설정 창을 열지 못했습니다: {ex.Message}";
            }
            finally
            {
                WebcamSettingsButton.IsEnabled = IncludeWebcamCheck.IsEnabled && IncludeWebcamCheck.IsChecked == true;
            }
        }

        /// <summary>
        /// 웹캠 목록은 ffmpeg 조회에 수 초가 걸릴 수 있어 백그라운드에서 가져온다(창 멈춤 방지).
        /// 마지막으로 사용한 장치가 있으면 그 장치를 다시 선택한다.
        /// </summary>
        private async void RefreshWebcamDevices()
        {
            if (_webcamRefreshInProgress)
                return;

            _webcamRefreshInProgress = true;
            RefreshWebcamButton.IsEnabled = false;
            StatusText.Text = "웹캠 목록 조회 중...";

            try
            {
                var devices = await Task.Run(() => _recorder.ListVideoDevices());

                _webcamListLoading = true;
                try
                {
                    WebcamDeviceCombo.Items.Clear();
                    foreach (var d in devices)
                    {
                        WebcamDeviceCombo.Items.Add(d);
                    }

                    VideoDevice? saved =
                        devices.FirstOrDefault(d => !string.IsNullOrWhiteSpace(_settings.WebcamDevicePath) &&
                            string.Equals(d.DevicePath, _settings.WebcamDevicePath, StringComparison.OrdinalIgnoreCase)) ??
                        devices.FirstOrDefault(d => !string.IsNullOrWhiteSpace(_settings.WebcamDeviceName) &&
                            string.Equals(d.DisplayName, _settings.WebcamDeviceName, StringComparison.OrdinalIgnoreCase));

                    if (saved != null)
                        WebcamDeviceCombo.SelectedItem = saved;
                    else if (WebcamDeviceCombo.Items.Count > 0)
                        WebcamDeviceCombo.SelectedIndex = 0;
                }
                finally
                {
                    _webcamListLoading = false;
                }

                if (WebcamDeviceCombo.SelectedItem is VideoDevice selected)
                {
                    StatusText.Text = $"웹캠 {WebcamDeviceCombo.Items.Count}개 발견";
                    SaveWebcamPreferences();
                }
                else
                {
                    StatusText.Text = "웹캠을 찾지 못했습니다";
                }
            }
            catch (Exception ex)
            {
                StatusText.Text = $"웹캠 목록 조회 실패: {ex.Message}";
            }
            finally
            {
                _webcamRefreshInProgress = false;
                RefreshWebcamButton.IsEnabled = IncludeWebcamCheck.IsEnabled && IncludeWebcamCheck.IsChecked == true;
            }
        }

        /// <summary>저장된 웹캠 사용 여부/위치/크기를 메인 창에 복원한다.</summary>
        private void RestoreWebcamPreferences()
        {
            _restoringWebcamPreferences = true;
            try
            {
                // WebcamCorner 열거형 순서가 위치 콤보박스 항목 순서와 같다.
                int cornerIndex = (int)_settings.WebcamCorner;
                WebcamCornerCombo.SelectedIndex = cornerIndex is >= 0 and <= 3 ? cornerIndex : 0;
                WebcamSizeCombo.SelectedIndex = Math.Clamp(_settings.WebcamSizeIndex, 0, 2);
                IncludeWebcamCheck.IsChecked = _settings.IncludeWebcam;
                IncludeAudioCheck.IsChecked = _settings.IncludeMicrophone;
            }
            finally
            {
                _restoringWebcamPreferences = false;
            }

            WebcamCornerCombo.SelectionChanged += WebcamPreference_SelectionChanged;
            WebcamSizeCombo.SelectionChanged += WebcamPreference_SelectionChanged;
            WebcamDeviceCombo.SelectionChanged += WebcamDeviceCombo_SelectionChanged;
            AudioDeviceCombo.SelectionChanged += WebcamPreference_SelectionChanged;
        }

        private void WebcamPreference_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            SaveWebcamPreferences();
        }

        private void WebcamDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_webcamListLoading || WebcamDeviceCombo.SelectedItem is not VideoDevice)
                return;

            SaveWebcamPreferences();
        }

        private void SaveWebcamPreferences()
        {
            if (_restoringWebcamPreferences || _webcamListLoading)
                return;

            _settings.IncludeMicrophone = IncludeAudioCheck.IsChecked == true;
            if (AudioDeviceCombo.SelectedItem is AudioDevice microphone)
            {
                _settings.MicrophoneDevicePath = microphone.DevicePath;
                _settings.MicrophoneDeviceName = microphone.DisplayName;
            }

            _settings.IncludeWebcam = IncludeWebcamCheck.IsChecked == true;
            _settings.WebcamCorner = GetSelectedWebcamCorner();
            _settings.WebcamSizeIndex = Math.Clamp(WebcamSizeCombo.SelectedIndex, 0, 2);
            if (WebcamDeviceCombo.SelectedItem is VideoDevice device)
            {
                _settings.WebcamDevicePath = device.DevicePath;
                _settings.WebcamDeviceName = device.DisplayName;
            }

            try
            {
                _settings.Save();
            }
            catch
            {
                // 선택값 저장 실패는 녹화에 영향이 없으므로 조용히 넘어간다.
            }
        }

        private void CaptureSourceRadio_Changed(object sender, RoutedEventArgs e)
        {
            // XAML에서 IsChecked="True"로 설정된 라디오버튼은 InitializeComponent 도중에도
            // 이 이벤트를 미리 발생시킬 수 있는데, 그 시점엔 다른 컨트롤들이 아직
            // 필드에 연결되지 않았을 수 있어 null 체크로 방어한다.
            if (SpecificWindowRadio == null || RegionSelectRadio == null ||
                WindowSelectPanel == null || RegionSelectPanel == null || CaptureHintText == null)
                return;

            bool specificWindow = SpecificWindowRadio.IsChecked == true;
            bool regionSelect = RegionSelectRadio.IsChecked == true;

            WindowSelectPanel.Visibility = specificWindow ? Visibility.Visible : Visibility.Collapsed;
            RegionSelectPanel.Visibility = regionSelect ? Visibility.Visible : Visibility.Collapsed;
            UpdateCaptureHint();

            if (specificWindow && WindowCombo.Items.Count == 0)
            {
                RefreshWindows();
            }
        }

        private void UpdateCaptureHint()
        {
            if (CaptureHintText == null)
                return;

            if (FullScreenRadio.IsChecked == true)
            {
                CaptureHintText.Text = $"주 모니터 {GetSystemMetrics(SmCxScreen)} × {GetSystemMetrics(SmCyScreen)} · 부드러운 30fps 권장 설정";
            }
            else if (AllDisplaysRadio.IsChecked == true)
            {
                CaptureHintText.Text = $"모든 모니터 {GetSystemMetrics(SmCxVirtualScreen)} × {GetSystemMetrics(SmCyVirtualScreen)} · 해상도가 커지면 재생이 끊길 수 있습니다";
            }
            else if (SpecificWindowRadio.IsChecked == true)
            {
                CaptureHintText.Text = "선택한 창 크기로 녹화합니다";
            }
            else
            {
                CaptureHintText.Text = "선택한 영역만 녹화하여 시스템 부하를 줄입니다";
            }
        }

        private static CaptureRegion GetPrimaryScreenRegion()
        {
            return new CaptureRegion
            {
                X = 0,
                Y = 0,
                Width = GetSystemMetrics(SmCxScreen),
                Height = GetSystemMetrics(SmCyScreen)
            };
        }

        private static CaptureRegion GetAllDisplaysRegion()
        {
            return new CaptureRegion
            {
                X = GetSystemMetrics(SmXVirtualScreen),
                Y = GetSystemMetrics(SmYVirtualScreen),
                Width = GetSystemMetrics(SmCxVirtualScreen),
                Height = GetSystemMetrics(SmCyVirtualScreen)
            };
        }

        private bool TryGetSelectedCaptureRegion(bool imageCapture, out CaptureRegion? region)
        {
            region = null;

            if (FullScreenRadio.IsChecked == true)
            {
                region = GetPrimaryScreenRegion();
                return true;
            }

            if (AllDisplaysRadio.IsChecked == true)
            {
                // FFmpeg의 desktop 입력은 null일 때 모든 모니터를 캡처한다.
                // PNG 캡처는 실제 가상 화면 좌표가 필요하므로 영역을 명시한다.
                if (imageCapture)
                    region = GetAllDisplaysRegion();

                return true;
            }

            if (SpecificWindowRadio.IsChecked == true)
            {
                if (WindowCombo.SelectedItem is not WindowInfo selectedWindow)
                {
                    MessageBox.Show("캡처할 창을 선택해주세요.", "알림");
                    return false;
                }

                if (!WindowEnumerator.TryGetWindowBounds(selectedWindow.Handle, out int x, out int y, out int w, out int h))
                {
                    MessageBox.Show("선택한 창의 위치를 가져올 수 없습니다. 창이 최소화되어 있지 않은지 확인하고 '새로고침' 후 다시 시도해주세요.", "알림");
                    return false;
                }

                region = new CaptureRegion { X = x, Y = y, Width = w, Height = h };
                return true;
            }

            if (_customRegion == null)
            {
                MessageBox.Show("먼저 '영역 선택' 버튼으로 캡처할 영역을 드래그해서 선택해주세요.", "알림");
                return false;
            }

            region = _customRegion;
            return true;
        }

        private void RefreshWindowsButton_Click(object sender, RoutedEventArgs e)
        {
            RefreshWindows();
        }

        private void RefreshWindows()
        {
            StatusText.Text = "창 목록 조회 중...";
            WindowCombo.Items.Clear();

            nint mainWindowHandle = new WindowInteropHelper(this).Handle;
            var windows = WindowEnumerator.GetVisibleWindows(mainWindowHandle);
            foreach (var w in windows)
            {
                WindowCombo.Items.Add(w);
            }

            if (WindowCombo.Items.Count > 0)
            {
                WindowCombo.SelectedIndex = 0;
                StatusText.Text = $"창 {WindowCombo.Items.Count}개 발견";
            }
            else
            {
                StatusText.Text = "열려 있는 창을 찾지 못했습니다";
            }
        }

        private void SelectRegionButton_Click(object sender, RoutedEventArgs e)
        {
            // 오버레이가 뜨는 동안 메인 창이 가리지 않도록 잠깐 최소화
            WindowState previousState = WindowState;
            WindowState = WindowState.Minimized;

            System.Threading.Thread.Sleep(150);

            var overlay = new SelectionOverlayWindow();
            overlay.ShowDialog();

            WindowState = previousState;
            Activate();

            if (overlay.Cancelled)
            {
                StatusText.Text = "영역 선택이 취소되었습니다";
                return;
            }

            _customRegion = new CaptureRegion
            {
                X = overlay.SelectedX,
                Y = overlay.SelectedY,
                Width = overlay.SelectedWidth,
                Height = overlay.SelectedHeight
            };

            RegionStatusText.Text = $"선택됨: {_customRegion.Width} x {_customRegion.Height}  (위치 {_customRegion.X}, {_customRegion.Y})";
            RegionStatusText.Foreground = System.Windows.Media.Brushes.Black;
            StatusText.Text = "영역 선택 완료";
        }

        private void RefreshDevicesButton_Click(object sender, RoutedEventArgs e)
        {
            RefreshDevices();
        }

        private bool _audioRefreshInProgress;

        /// <summary>
        /// 마이크 목록을 백그라운드에서 가져온다(창 멈춤 방지).
        /// 마지막으로 쓴 마이크를 다시 고르고, 처음이면 '스테레오 믹스' 같은 PC 소리 장치가 아닌
        /// 실제 마이크를 우선 선택한다.
        /// </summary>
        private async void RefreshDevices()
        {
            if (_audioRefreshInProgress)
                return;

            _audioRefreshInProgress = true;
            RefreshDevicesButton.IsEnabled = false;
            StatusText.Text = "마이크 목록 조회 중...";

            try
            {
                var devices = await Task.Run(() => _recorder.ListAudioDevices());

                _webcamListLoading = true;
                try
                {
                    AudioDeviceCombo.Items.Clear();
                    foreach (var d in devices)
                    {
                        AudioDeviceCombo.Items.Add(d);
                    }

                    AudioDevice? pick =
                        devices.FirstOrDefault(d => !string.IsNullOrWhiteSpace(_settings.MicrophoneDevicePath) &&
                            string.Equals(d.DevicePath, _settings.MicrophoneDevicePath, StringComparison.OrdinalIgnoreCase)) ??
                        devices.FirstOrDefault(d => !string.IsNullOrWhiteSpace(_settings.MicrophoneDeviceName) &&
                            string.Equals(d.DisplayName, _settings.MicrophoneDeviceName, StringComparison.OrdinalIgnoreCase)) ??
                        devices.FirstOrDefault(d => !IsSystemAudioLike(d) && LooksLikeMicrophone(d)) ??
                        devices.FirstOrDefault(d => !IsSystemAudioLike(d)) ??
                        devices.FirstOrDefault();

                    if (pick != null)
                        AudioDeviceCombo.SelectedItem = pick;
                }
                finally
                {
                    _webcamListLoading = false;
                }

                if (AudioDeviceCombo.SelectedItem is AudioDevice)
                {
                    StatusText.Text = $"마이크 {AudioDeviceCombo.Items.Count}개 발견";
                    SaveWebcamPreferences();
                }
                else
                {
                    StatusText.Text = "마이크를 찾지 못했습니다 (ffmpeg 설치를 확인하세요)";
                }
            }
            catch (Exception ex)
            {
                StatusText.Text = $"마이크 목록 조회 실패: {ex.Message}";
            }
            finally
            {
                _audioRefreshInProgress = false;
                RefreshDevicesButton.IsEnabled = IncludeAudioCheck.IsEnabled;
            }
        }

        private bool IsSystemAudioLike(AudioDevice device)
        {
            string name = device.DisplayName;
            return name.Contains("스테레오 믹스", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Stereo Mix", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("What U Hear", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase);
        }

        private static bool LooksLikeMicrophone(AudioDevice device)
        {
            string name = device.DisplayName;
            return name.Contains("마이크", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Microphone", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Mic", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>드롭다운에서 고른 텍스트("240x180" 등)를 실제 폭/높이 값으로 변환</summary>
        private (int Width, int Height) GetSelectedWebcamSize()
        {
            int index = WebcamSizeCombo.SelectedIndex;
            return index switch
            {
                0 => (240, 180),
                2 => (480, 360),
                _ => (320, 240),
            };
        }

        private WebcamCorner GetSelectedWebcamCorner()
        {
            int index = WebcamCornerCombo.SelectedIndex;
            return index switch
            {
                1 => WebcamCorner.BottomLeft,
                2 => WebcamCorner.TopRight,
                3 => WebcamCorner.TopLeft,
                _ => WebcamCorner.BottomRight,
            };
        }

        private async void CaptureImageButton_Click(object sender, RoutedEventArgs e)
        {
            if (_imageCaptureInProgress)
                return;

            string picturesDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            if (string.IsNullOrWhiteSpace(picturesDirectory))
                picturesDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

            string captureDirectory = Path.Combine(picturesDirectory, "ScreenCaster");
            string outputPath = Path.Combine(captureDirectory, $"capture_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
            WindowState previousWindowState = WindowState;
            Exception? captureError = null;
            bool captureCancelled = false;

            _imageCaptureInProgress = true;
            CaptureImageButton.IsEnabled = false;
            StatusText.Text = "드래그해서 캡처 영역을 선택하세요";
            ApplyStatusAppearance(_recorder.IsRecording);

            try
            {
                Directory.CreateDirectory(captureDirectory);

                // 캡처 제어창은 선택 화면과 결과 이미지에 포함되지 않도록 숨긴다.
                // 주석 오버레이는 그대로 두어 사용자가 그린 내용도 이미지에 포함한다.
                Hide();
                await Task.Delay(150);

                var overlay = new SelectionOverlayWindow();
                overlay.ShowDialog();

                if (overlay.Cancelled)
                {
                    captureCancelled = true;
                }
                else
                {
                    var region = new CaptureRegion
                    {
                        X = overlay.SelectedX,
                        Y = overlay.SelectedY,
                        Width = overlay.SelectedWidth,
                        Height = overlay.SelectedHeight
                    };

                    // 선택 오버레이가 화면에서 완전히 사라진 다음 실제 픽셀을 저장한다.
                    await Task.Delay(100);
                    ScreenImageCapture.SavePng(outputPath, region);

                    if (_settings.CopyImageToClipboard)
                    {
                        using var imageStream = new FileStream(outputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                        var bitmap = new BitmapImage();
                        bitmap.BeginInit();
                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.StreamSource = imageStream;
                        bitmap.EndInit();
                        bitmap.Freeze();
                        Clipboard.SetImage(bitmap);
                    }
                }
            }
            catch (Exception ex)
            {
                captureError = ex;
                try
                {
                    if (File.Exists(outputPath))
                        File.Delete(outputPath);
                }
                catch
                {
                    // 실패 중 생성된 임시 파일 정리 오류는 원래 오류를 가리지 않는다.
                }
            }
            finally
            {
                if (!IsVisible)
                    Show();

                WindowState = previousWindowState;
                Activate();
                CaptureImageButton.IsEnabled = true;
                _imageCaptureInProgress = false;
            }

            if (captureCancelled)
            {
                StatusText.Text = _recorder.IsRecording ? "녹화 중 · 이미지 캡처 취소" : "이미지 캡처 취소";
                ApplyStatusAppearance(_recorder.IsRecording);
                return;
            }

            if (captureError != null)
            {
                StatusText.Text = _recorder.IsRecording ? "녹화 중 · 이미지 캡처 오류" : "이미지 캡처 오류";
                ApplyStatusAppearance(_recorder.IsRecording, error: !_recorder.IsRecording);
                MessageBox.Show($"이미지 캡처에 실패했습니다.\n\n{captureError.Message}", "이미지 캡처 오류",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            StatusText.Text = _recorder.IsRecording ? "녹화 중 · 이미지 저장 완료" : "PNG 이미지 저장 완료";
            ApplyStatusAppearance(_recorder.IsRecording);
            OpenSavedFileInExplorer(outputPath);
        }

        private async void StartButton_Click(object sender, RoutedEventArgs e)
        {
            if (_recorder.IsRecording || _startCountdownCts != null || _recordingOperationInProgress)
                return;

            string outputPath = OutputPathBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                MessageBox.Show("저장 위치를 입력해주세요.", "알림");
                return;
            }

            try
            {
                if (!string.Equals(Path.GetExtension(outputPath), ".mp4", StringComparison.OrdinalIgnoreCase))
                    outputPath = Path.ChangeExtension(outputPath, ".mp4");

                outputPath = Path.GetFullPath(outputPath);
                string? dir = Path.GetDirectoryName(outputPath);
                if (string.IsNullOrWhiteSpace(dir))
                    throw new InvalidOperationException("저장 폴더를 확인할 수 없습니다.");

                Directory.CreateDirectory(dir);
                OutputPathBox.Text = outputPath;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"저장 위치를 사용할 수 없습니다.\n\n{ex.Message}", "저장 위치 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (File.Exists(outputPath) &&
                MessageBox.Show("같은 이름의 파일이 이미 있습니다. 덮어쓰시겠습니까?",
                    "파일 덮어쓰기", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                return;
            }

            if (!TryGetSelectedCaptureRegion(imageCapture: false, out CaptureRegion? region))
                return;

            AudioDevice? audioDevice = null;
            if (IncludeAudioCheck.IsChecked == true)
            {
                if (AudioDeviceCombo.SelectedItem is not AudioDevice selectedAudio)
                {
                    MessageBox.Show("마이크를 포함하려면 사용할 마이크를 선택해주세요.", "알림");
                    return;
                }

                audioDevice = selectedAudio;
            }

            // PC 소리(음악·영상)는 '스테레오 믹스' 같은 장치 대신 기본 출력 장치에서 직접 녹음한다(WASAPI 루프백).
            // 그래서 마이크와 장치가 겹칠 일이 없다.
            AudioDevice? systemAudioDevice = null;

            WebcamOverlayOptions? webcamOptions = null;
            if (IncludeWebcamCheck.IsChecked == true)
            {
                if (WebcamDeviceCombo.SelectedItem is VideoDevice selectedWebcam)
                {
                    var (w, h) = GetSelectedWebcamSize();
                    webcamOptions = new WebcamOverlayOptions
                    {
                        Device = selectedWebcam,
                        Width = w,
                        Height = h,
                        Corner = GetSelectedWebcamCorner(),
                        Shape = _settings.WebcamShape
                    };
                }
                else
                {
                    MessageBox.Show("사용할 웹캠을 선택해주세요.", "알림");
                    return;
                }
            }

            bool recordThisWindow = SpecificWindowRadio.IsChecked == true &&
                WindowCombo.SelectedItem is WindowInfo { IsCurrentApplication: true };

            var countdownCts = new CancellationTokenSource();
            _startCountdownCts = countdownCts;
            SetRecordingControls(false);

            bool countdownCancelled = false;
            Exception? startError = null;

            // 카운트다운 동안 녹화 준비(인코더 확인, 웹캠 모드 조회)를 백그라운드에서 끝내 둔다.
            VideoDevice? warmUpWebcam = webcamOptions?.Device;
            Task warmUpTask = Task.Run(() => _recorder.WarmUp(warmUpWebcam));

            try
            {
                for (int remaining = Math.Max(0, _settings.CountdownSeconds); remaining >= 1; remaining--)
                {
                    StatusText.Text = $"{remaining}초 후 녹화 시작";
                    StartButton.Content = remaining.ToString();
                    ApplyCountdownStatusAppearance();
                    await Task.Delay(TimeSpan.FromSeconds(1), countdownCts.Token);
                }

                countdownCts.Token.ThrowIfCancellationRequested();

                if (recordThisWindow)
                {
                    WindowCaptureProtection.IncludeInCapture(this);
                    _mainWindowIncludedInRecording = true;
                }

                int? outputWidth = null;
                int? outputHeight = null;
                if (_settings.Resolution == VideoResolutionMode.FullHd1080)
                {
                    outputWidth = 1920;
                    outputHeight = 1080;
                }
                else if (_settings.Resolution == VideoResolutionMode.Hd720)
                {
                    outputWidth = 1280;
                    outputHeight = 720;
                }

                var videoOptions = new RecordingVideoOptions
                {
                    FrameRate = _settings.FrameRate,
                    OutputWidth = outputWidth,
                    OutputHeight = outputHeight,
                    Quality = _settings.Quality,
                    NoiseSuppression = _settings.NoiseSuppression,
                    CapturePcAudio = _settings.IncludeSystemAudio
                };

                await warmUpTask;
                countdownCts.Token.ThrowIfCancellationRequested();

                // ffmpeg 프로세스 실행 등은 UI 스레드 밖에서 처리해 시작 순간 창이 멈추지 않게 한다.
                await Task.Run(() =>
                    _recorder.StartRecording(outputPath, audioDevice, systemAudioDevice, region, webcamOptions, videoOptions));
                _recordedElapsed = TimeSpan.Zero;
                _activeRecordingStartedUtc = DateTime.UtcNow;
                StatusText.ToolTip = $"인코더: {_recorder.ActiveVideoEncoder}";
                _recordingTimer.Start();
                UpdateAnnotationBounds();
                if (_settings.MinimizeOnRecordingStart)
                    WindowState = WindowState.Minimized;
            }
            catch (OperationCanceledException)
            {
                countdownCancelled = true;
            }
            catch (Exception ex)
            {
                RestoreMainWindowCaptureProtection();
                startError = ex;
            }
            finally
            {
                if (ReferenceEquals(_startCountdownCts, countdownCts))
                    _startCountdownCts = null;

                countdownCts.Dispose();
                StartButton.Content = "녹화 시작";
                SetRecordingControls(_recorder.IsRecording);
            }

            if (_recorder.IsRecording)
            {
                UpdateRecordingTimeStatus();
                return;
            }

            if (countdownCancelled)
            {
                StatusText.Text = "녹화 시작 취소";
                StatusText.ToolTip = null;
                ApplyStatusAppearance(recording: false);
                return;
            }

            if (startError != null)
            {
                StatusText.Text = "녹화 시작 실패";
                StatusText.ToolTip = null;
                ApplyStatusAppearance(recording: false, error: true);
                MessageBox.Show($"녹화 시작 실패: {startError.Message}\n\nffmpeg.exe가 프로그램 폴더의 ffmpeg 폴더 안에 있는지, 또는 PATH에 등록되어 있는지 확인해주세요.", "오류");
            }
        }

        private async void PauseButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_recorder.IsRecording || _recordingOperationInProgress)
                return;

            _recordingOperationInProgress = true;
            PauseButton.IsEnabled = false;
            StopButton.IsEnabled = false;

            try
            {
                if (_recorder.IsPaused)
                {
                    await Task.Run(_recorder.ResumeRecording);
                    _activeRecordingStartedUtc = DateTime.UtcNow;
                }
                else
                {
                    DateTime segmentStartedUtc = _activeRecordingStartedUtc;
                    TimeSpan elapsedBeforeSegment = _recordedElapsed;
                    await Task.Run(_recorder.PauseRecording);
                    _recordedElapsed = elapsedBeforeSegment + (DateTime.UtcNow - segmentStartedUtc);
                }

                UpdateRecordingTimeStatus();
            }
            catch (Exception ex)
            {
                StatusText.Text = _recorder.IsPaused ? "일시정지 전환 오류" : "녹화 계속 오류";
                ApplyStatusAppearance(recording: true, error: true);
                MessageBox.Show($"일시정지 상태를 변경하지 못했습니다.\n\n{ex.Message}", "일시정지 오류",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                _recordingOperationInProgress = false;
                SetRecordingControls(_recorder.IsRecording);
                if (_recorder.IsRecording)
                    UpdateRecordingTimeStatus();
            }
        }

        private async void StopButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_recorder.IsRecording || _recordingOperationInProgress)
                return;

            string completedFilePath = OutputPathBox.Text.Trim();
            TimeSpan completedElapsed = GetRecordedElapsed();
            _recordedElapsed = completedElapsed;
            _recordingTimer.Stop();
            _recordingOperationInProgress = true;
            PauseButton.IsEnabled = false;
            StopButton.IsEnabled = false;
            StatusText.Text = "영상 마무리 중...";
            ApplyCountdownStatusAppearance();

            Exception? stopError = null;
            try
            {
                await Task.Run(_recorder.StopRecording);
            }
            catch (Exception ex)
            {
                stopError = ex;
            }

            RestoreMainWindowCaptureProtection();
            _recordingOperationInProgress = false;
            SetRecordingControls(false);

            if (stopError != null)
            {
                StatusText.Text = "영상 저장 오류";
                StatusText.ToolTip = null;
                ApplyStatusAppearance(recording: false, error: true);
                MessageBox.Show($"영상을 마무리하지 못했습니다.\n\n{stopError.Message}", "영상 저장 오류",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            StatusText.Text = $"녹화 완료 · {FormatElapsed(completedElapsed)}";
            StatusText.ToolTip = null;
            ApplyStatusAppearance(recording: false);

            string newDefault = Path.Combine(
                Path.GetDirectoryName(OutputPathBox.Text) ?? "",
                $"{BuildRecordingFileName(_settings.RecordingFileNamePattern, DateTime.Now)}.mp4");
            OutputPathBox.Text = newDefault;

            OpenSavedFileInExplorer(completedFilePath);
        }

        private void SetRecordingControls(bool recording)
        {
            ApplyStatusAppearance(recording);

            bool configurationEnabled = !recording && _startCountdownCts == null && !_recordingOperationInProgress;
            bool recordingActionEnabled = recording && !_recordingOperationInProgress;

            SettingsButton.IsEnabled = configurationEnabled;
            StartButton.IsEnabled = configurationEnabled;
            StopButton.IsEnabled = recordingActionEnabled;
            PauseButton.IsEnabled = recordingActionEnabled;
            PauseButton.IsChecked = recording && _recorder.IsPaused;
            PauseButton.Content = _recorder.IsPaused ? "계속하기" : "일시정지";
            CaptureImageButton.IsEnabled = _startCountdownCts == null && !_recordingOperationInProgress;
            OpenAnnotationButton.IsEnabled = _startCountdownCts == null && !_recordingOperationInProgress;
            OutputPathBox.IsEnabled = configurationEnabled;
            BrowseButton.IsEnabled = configurationEnabled;
            FullScreenRadio.IsEnabled = configurationEnabled;
            AllDisplaysRadio.IsEnabled = configurationEnabled;
            SpecificWindowRadio.IsEnabled = configurationEnabled;
            RegionSelectRadio.IsEnabled = configurationEnabled;
            WindowCombo.IsEnabled = configurationEnabled;
            RefreshWindowsButton.IsEnabled = configurationEnabled;
            SelectRegionButton.IsEnabled = configurationEnabled;
            IncludeWebcamCheck.IsEnabled = configurationEnabled;
            WebcamDeviceCombo.IsEnabled = configurationEnabled && IncludeWebcamCheck.IsChecked == true;
            RefreshWebcamButton.IsEnabled = configurationEnabled && IncludeWebcamCheck.IsChecked == true;
            WebcamSettingsButton.IsEnabled = configurationEnabled && IncludeWebcamCheck.IsChecked == true;
            WebcamCornerCombo.IsEnabled = configurationEnabled;
            WebcamSizeCombo.IsEnabled = configurationEnabled;
            IncludeAudioCheck.IsEnabled = configurationEnabled;
            AudioDeviceCombo.IsEnabled = configurationEnabled && IncludeAudioCheck.IsChecked == true;
            RefreshDevicesButton.IsEnabled = configurationEnabled;

            if (_annotationOverlay?.IsVisible == true)
            {
                _annotationOverlay.ActivateTool(recording ? AnnotationTool.Pen : AnnotationTool.Pointer);
            }
        }

        private void ApplyCountdownStatusAppearance()
        {
            StatusBadge.Background = new SolidColorBrush(Color.FromRgb(0xDB, 0xEA, 0xFE));
            StatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x93, 0xC5, 0xFD));
            StatusIndicator.Fill = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB));
            StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x1E, 0x3A, 0x8A));
            StatusText.FontWeight = FontWeights.Bold;
        }

        private void ApplyPausedStatusAppearance()
        {
            StatusBadge.Background = new SolidColorBrush(Color.FromRgb(0xE0, 0xF2, 0xFE));
            StatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x7D, 0xD3, 0xFC));
            StatusIndicator.Fill = new SolidColorBrush(Color.FromRgb(0x02, 0x84, 0xC7));
            StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x07, 0x59, 0x85));
            StatusText.FontWeight = FontWeights.Bold;
        }

        private void ApplyStatusAppearance(bool recording, bool error = false)
        {
            if (!recording)
            {
                StatusDetailText.Visibility = Visibility.Collapsed;
                StatusDetailText.Text = "";
                MicLevelMeter.Value = 0;
            }

            if (error)
            {
                StatusBadge.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xE4, 0xE6));
                StatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0xFD, 0xA4, 0xAF));
                StatusIndicator.Fill = new SolidColorBrush(Color.FromRgb(0xBE, 0x12, 0x3C));
                StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x88, 0x13, 0x37));
                StatusText.FontWeight = FontWeights.Bold;
                return;
            }

            if (recording)
            {
                StatusBadge.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF4, 0xC2));
                StatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
                StatusIndicator.Fill = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
                StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x7C, 0x2D, 0x12));
                StatusText.FontWeight = FontWeights.Bold;
                return;
            }

            StatusBadge.Background = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
            StatusBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(0x3A, 0xFF, 0xFF, 0xFF));
            StatusIndicator.Fill = new SolidColorBrush(Color.FromRgb(0x7E, 0xF0, 0xB8));
            StatusText.Foreground = Brushes.White;
            StatusText.FontWeight = FontWeights.SemiBold;
        }

        private void RestoreMainWindowCaptureProtection()
        {
            if (!_mainWindowIncludedInRecording)
                return;

            _mainWindowIncludedInRecording = false;
            WindowCaptureProtection.ExcludeFromCapture(this);
        }

        private static void OpenSavedFileInExplorer(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return;

            try
            {
                string fullPath = Path.GetFullPath(filePath);
                string? directory = Path.GetDirectoryName(fullPath);
                if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                    return;

                var startInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    UseShellExecute = true
                };

                if (File.Exists(fullPath))
                {
                    startInfo.ArgumentList.Add("/select,");
                    startInfo.ArgumentList.Add(fullPath);
                }
                else
                {
                    startInfo.ArgumentList.Add(directory);
                }

                System.Diagnostics.Process.Start(startInfo);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[explorer] 저장 폴더 열기 실패: {ex.Message}");
            }
        }
    }
}
