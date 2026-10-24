using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;

namespace ScreenCaster
{
    /// <summary>
    /// 전체 화면을 반투명하게 덮고, 사용자가 마우스로 드래그한 사각형 영역의
    /// 실제 화면 픽셀 좌표(SelectedX/Y/Width/Height)를 계산해주는 오버레이 창.
    /// ShowDialog()로 띄우고, 닫힌 후 Cancelled 값을 확인해서 사용한다.
    /// </summary>
    public partial class SelectionOverlayWindow : Window
    {
        private Point _startPoint;
        private bool _isSelecting;

        public bool Cancelled { get; private set; } = true;
        public int SelectedX { get; private set; }
        public int SelectedY { get; private set; }
        public int SelectedWidth { get; private set; }
        public int SelectedHeight { get; private set; }

        public SelectionOverlayWindow()
        {
            InitializeComponent();

            // 모든 모니터를 합친 가상 화면 전체를 덮는다.
            Left = SystemParameters.VirtualScreenLeft;
            Top = SystemParameters.VirtualScreenTop;
            Width = SystemParameters.VirtualScreenWidth;
            Height = SystemParameters.VirtualScreenHeight;
        }

        private void Canvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _startPoint = e.GetPosition(OverlayCanvas);
            _isSelecting = true;

            SelectionRect.Visibility = Visibility.Visible;
            Canvas.SetLeft(SelectionRect, _startPoint.X);
            Canvas.SetTop(SelectionRect, _startPoint.Y);
            SelectionRect.Width = 0;
            SelectionRect.Height = 0;

            OverlayCanvas.CaptureMouse();
        }

        private void Canvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_isSelecting) return;

            var pos = e.GetPosition(OverlayCanvas);
            double x = Math.Min(pos.X, _startPoint.X);
            double y = Math.Min(pos.Y, _startPoint.Y);
            double w = Math.Abs(pos.X - _startPoint.X);
            double h = Math.Abs(pos.Y - _startPoint.Y);

            Canvas.SetLeft(SelectionRect, x);
            Canvas.SetTop(SelectionRect, y);
            SelectionRect.Width = w;
            SelectionRect.Height = h;
        }

        private void Canvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isSelecting) return;
            _isSelecting = false;
            OverlayCanvas.ReleaseMouseCapture();

            double localX = Canvas.GetLeft(SelectionRect);
            double localY = Canvas.GetTop(SelectionRect);
            double w = SelectionRect.Width;
            double h = SelectionRect.Height;

            if (w < 10 || h < 10)
            {
                // 너무 작게 선택하면 실수로 클릭한 것으로 보고 취소 처리
                Cancelled = true;
                Close();
                return;
            }

            // WPF 좌표는 DPI 배율이 적용된 논리 단위(96 DPI 기준)이고,
            // gdigrab은 실제 화면 픽셀 좌표를 요구하므로 DPI 배율을 곱해 변환한다.
            double dpiX = 1.0, dpiY = 1.0;
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget != null)
            {
                dpiX = source.CompositionTarget.TransformToDevice.M11;
                dpiY = source.CompositionTarget.TransformToDevice.M22;
            }

            SelectedX = (int)Math.Round((Left + localX) * dpiX);
            SelectedY = (int)Math.Round((Top + localY) * dpiY);
            SelectedWidth = (int)Math.Round(w * dpiX);
            SelectedHeight = (int)Math.Round(h * dpiY);
            Cancelled = false;

            Close();
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                Cancelled = true;
                Close();
            }
        }
    }
}
