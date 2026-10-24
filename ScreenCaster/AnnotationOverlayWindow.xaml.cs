using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace ScreenCaster
{
    public enum AnnotationTool
    {
        Pointer,
        Pen,
        Highlighter,
        Text,
        Eraser
    }

    /// <summary>
    /// 가상 화면 전체를 덮는 투명 주석 레이어. 펜과 텍스트는 화면 캡처에 포함되고,
    /// 별도 도구 막대는 캡처 제외 처리된다.
    /// </summary>
    public partial class AnnotationOverlayWindow : Window
    {
        private const int GwlExStyle = -20;
        private const int WsExTransparent = 0x00000020;

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(nint hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(nint hWnd, int nIndex, int dwNewLong);

        private sealed class AnnotationHistoryItem
        {
            public Stroke? Stroke { get; init; }
            public UIElement? Element { get; init; }
        }

        private readonly Stack<AnnotationHistoryItem> _history = new();
        private AnnotationToolbarWindow? _toolbar;
        private AnnotationTool _tool = AnnotationTool.Pointer;
        private Color _selectedColor = Color.FromRgb(255, 77, 94);
        private double _thickness = 4;
        private TextBox? _activeTextBox;
        private nint _handle;
        private Int32Rect _boundsPx = Int32Rect.Empty;
        private Stroke? _liveStroke;
        private readonly Point[] _intermediatePoints = new Point[64];

        public event Action<bool>? ToolsVisibilityChanged;

        public AnnotationOverlayWindow()
        {
            InitializeComponent();

            // 펜/형광펜은 InkCanvas 기본 잉크(별도 스레드 렌더링)를 쓰지 않고 직접 그린다.
            // 투명(레이어드) 창에서는 별도 스레드 잉크가 화면·녹화에 바로 반영되지 않아
            // 선이 한참 뒤에 한꺼번에 나타나는 문제가 있었다.
            DrawingCanvas.UseCustomCursor = true;
            DrawingCanvas.MouseLeftButtonDown += DrawingCanvas_MouseLeftButtonDown;
            DrawingCanvas.MouseMove += DrawingCanvas_MouseMove;
            DrawingCanvas.MouseLeftButtonUp += DrawingCanvas_MouseLeftButtonUp;
            DrawingCanvas.LostMouseCapture += (_, _) => FinishLiveStroke();

            Left = SystemParameters.VirtualScreenLeft;
            Top = SystemParameters.VirtualScreenTop;
            Width = SystemParameters.VirtualScreenWidth;
            Height = SystemParameters.VirtualScreenHeight;

            SourceInitialized += (_, _) =>
            {
                _handle = new WindowInteropHelper(this).Handle;
                SetClickThrough(true);
            };

            Loaded += (_, _) =>
            {
                _toolbar = new AnnotationToolbarWindow(this);
                _toolbar.Show();
                SetTool(AnnotationTool.Pointer);
            };

            Closed += (_, _) =>
            {
                ToolsVisibilityChanged?.Invoke(false);
                _toolbar?.CloseFromOverlay();
                _toolbar = null;
            };
        }

        /// <summary>
        /// 주석 레이어를 녹화 영역 크기로 맞춘다(물리 픽셀 좌표).
        /// 투명(레이어드) 창은 매 프레임 창 전체를 다시 합성하므로, 모든 모니터를 덮으면
        /// 펜이 끊기고 녹화 캡처도 느려진다. 녹화되는 영역만 덮어 부담을 크게 줄인다.
        /// 이미 그린 내용은 화면상 같은 위치에 남도록 좌표를 옮긴다.
        /// </summary>
        public void SetCaptureBounds(int x, int y, int width, int height)
        {
            if (width <= 0 || height <= 0)
                return;

            var newBounds = new Int32Rect(x, y, width, height);
            if (newBounds.Equals(_boundsPx))
                return;

            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1;
            double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1;

            double oldLeft = _boundsPx.IsEmpty ? Left : _boundsPx.X / scaleX;
            double oldTop = _boundsPx.IsEmpty ? Top : _boundsPx.Y / scaleY;
            double newLeft = x / scaleX;
            double newTop = y / scaleY;
            double dx = oldLeft - newLeft;
            double dy = oldTop - newTop;

            if (Math.Abs(dx) > 0.01 || Math.Abs(dy) > 0.01)
            {
                if (DrawingCanvas.Strokes.Count > 0)
                    DrawingCanvas.Strokes.Transform(new Matrix(1, 0, 0, 1, dx, dy), false);

                foreach (UIElement child in DrawingCanvas.Children)
                {
                    double left = InkCanvas.GetLeft(child);
                    double top = InkCanvas.GetTop(child);
                    InkCanvas.SetLeft(child, (double.IsNaN(left) ? 0 : left) + dx);
                    InkCanvas.SetTop(child, (double.IsNaN(top) ? 0 : top) + dy);
                }
            }

            _boundsPx = newBounds;
            Left = newLeft;
            Top = newTop;
            Width = width / scaleX;
            Height = height / scaleY;
        }

        public void ShowTools()
        {
            if (!IsVisible)
                Show();

            if (_toolbar != null && !_toolbar.IsVisible)
                _toolbar.Show();

            _toolbar?.Activate();
            ToolsVisibilityChanged?.Invoke(true);
        }

        public void HideTools()
        {
            CommitActiveText();
            SetTool(AnnotationTool.Pointer);
            _toolbar?.Hide();
            Hide();
            ToolsVisibilityChanged?.Invoke(false);
        }

        public void ActivateTool(AnnotationTool tool)
        {
            SetTool(tool);
            _toolbar?.SelectTool(tool);
            _toolbar?.Activate();
        }

        public void SetTool(AnnotationTool tool)
        {
            FinishLiveStroke();
            CommitActiveText();
            _tool = tool;

            switch (tool)
            {
                case AnnotationTool.Pointer:
                    DrawingCanvas.EditingMode = InkCanvasEditingMode.None;
                    DrawingCanvas.Cursor = Cursors.Arrow;
                    SetClickThrough(true);
                    break;

                case AnnotationTool.Pen:
                    SetClickThrough(false);
                    DrawingCanvas.EditingMode = InkCanvasEditingMode.None;
                    DrawingCanvas.Cursor = Cursors.Pen;
                    ApplyDrawingAttributes(false);
                    ActivateOverlay();
                    break;

                case AnnotationTool.Highlighter:
                    SetClickThrough(false);
                    DrawingCanvas.EditingMode = InkCanvasEditingMode.None;
                    DrawingCanvas.Cursor = Cursors.Pen;
                    ApplyDrawingAttributes(true);
                    ActivateOverlay();
                    break;

                case AnnotationTool.Text:
                    SetClickThrough(false);
                    DrawingCanvas.EditingMode = InkCanvasEditingMode.None;
                    DrawingCanvas.Cursor = Cursors.IBeam;
                    ActivateOverlay();
                    break;

                case AnnotationTool.Eraser:
                    SetClickThrough(false);
                    DrawingCanvas.EditingMode = InkCanvasEditingMode.EraseByStroke;
                    DrawingCanvas.Cursor = Cursors.Cross;
                    ActivateOverlay();
                    break;
            }
        }

        public void SetColor(Color color)
        {
            _selectedColor = color;
            if (_tool == AnnotationTool.Pen || _tool == AnnotationTool.Highlighter)
            {
                ApplyDrawingAttributes(_tool == AnnotationTool.Highlighter);
            }
        }

        public void SetThickness(double thickness)
        {
            _thickness = Math.Max(2, thickness);
            if (_tool == AnnotationTool.Pen || _tool == AnnotationTool.Highlighter)
            {
                ApplyDrawingAttributes(_tool == AnnotationTool.Highlighter);
            }
        }

        public void Undo()
        {
            CommitActiveText();

            while (_history.Count > 0)
            {
                AnnotationHistoryItem item = _history.Pop();
                if (item.Stroke != null && DrawingCanvas.Strokes.Contains(item.Stroke))
                {
                    DrawingCanvas.Strokes.Remove(item.Stroke);
                    return;
                }

                if (item.Element != null && DrawingCanvas.Children.Contains(item.Element))
                {
                    DrawingCanvas.Children.Remove(item.Element);
                    return;
                }
            }
        }

        public void ClearAll()
        {
            _activeTextBox = null;
            DrawingCanvas.Strokes.Clear();
            DrawingCanvas.Children.Clear();
            _history.Clear();
        }

        private void ActivateOverlay()
        {
            Show();
            Activate();
            DrawingCanvas.Focus();
        }

        private void ApplyDrawingAttributes(bool highlighter)
        {
            double size = highlighter ? _thickness * 4 : _thickness;
            DrawingCanvas.DefaultDrawingAttributes = new DrawingAttributes
            {
                Color = _selectedColor,
                Width = size,
                Height = size,
                // 그리는 도중과 끝난 뒤 모양이 달라지지 않도록 곡선 보정을 끈다(끝날 때 선이 '튀는' 현상 방지).
                FitToCurve = false,
                IgnorePressure = true,
                IsHighlighter = highlighter,
                StylusTip = highlighter ? StylusTip.Rectangle : StylusTip.Ellipse
            };
        }

        private void SetClickThrough(bool enabled)
        {
            if (_handle == 0)
                return;

            int style = GetWindowLong(_handle, GwlExStyle);
            int updatedStyle = enabled
                ? style | WsExTransparent
                : style & ~WsExTransparent;

            if (updatedStyle != style)
            {
                SetWindowLong(_handle, GwlExStyle, updatedStyle);
            }
        }

        private bool IsDrawingTool => _tool == AnnotationTool.Pen || _tool == AnnotationTool.Highlighter;

        private void DrawingCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!IsDrawingTool)
                return;

            FinishLiveStroke();
            Point p = e.GetPosition(DrawingCanvas);
            var points = new StylusPointCollection { new StylusPoint(p.X, p.Y) };
            _liveStroke = new Stroke(points, DrawingCanvas.DefaultDrawingAttributes.Clone());
            DrawingCanvas.Strokes.Add(_liveStroke);
            DrawingCanvas.CaptureMouse();
            e.Handled = true;
        }

        private void DrawingCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (_liveStroke == null)
                return;

            if (e.LeftButton != MouseButtonState.Pressed)
            {
                FinishLiveStroke();
                return;
            }

            // 마우스가 빠르게 움직일 때 빠진 중간 좌표까지 가져와 선을 매끄럽게 만든다.
            int count = Mouse.GetIntermediatePoints(DrawingCanvas, _intermediatePoints);
            var added = new StylusPointCollection();
            StylusPoint last = _liveStroke.StylusPoints[^1];

            if (count > 0)
            {
                // GetIntermediatePoints는 최신 좌표가 앞에 오므로 오래된 것부터 추가한다.
                for (int i = count - 1; i >= 0; i--)
                    AddIfMoved(added, ref last, _intermediatePoints[i]);
            }
            else
            {
                AddIfMoved(added, ref last, e.GetPosition(DrawingCanvas));
            }

            if (added.Count > 0)
                _liveStroke.StylusPoints.Add(added);
        }

        private static void AddIfMoved(StylusPointCollection target, ref StylusPoint last, Point p)
        {
            double dx = p.X - last.X;
            double dy = p.Y - last.Y;
            if (dx * dx + dy * dy < 0.5)
                return;

            var sp = new StylusPoint(p.X, p.Y);
            target.Add(sp);
            last = sp;
        }

        private void DrawingCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_liveStroke == null)
                return;

            FinishLiveStroke();
            e.Handled = true;
        }

        private void FinishLiveStroke()
        {
            Stroke? stroke = _liveStroke;
            if (stroke == null)
                return;

            _liveStroke = null;
            if (DrawingCanvas.IsMouseCaptured)
                DrawingCanvas.ReleaseMouseCapture();

            // 클릭만 했을 때도 점이 보이도록 한다.
            if (stroke.StylusPoints.Count == 1)
            {
                StylusPoint p = stroke.StylusPoints[0];
                stroke.StylusPoints.Add(new StylusPoint(p.X + 0.1, p.Y + 0.1));
            }

            _history.Push(new AnnotationHistoryItem { Stroke = stroke });
        }

        private void DrawingCanvas_StrokeCollected(object sender, InkCanvasStrokeCollectedEventArgs e)
        {
            _history.Push(new AnnotationHistoryItem { Stroke = e.Stroke });
        }

        private void DrawingCanvas_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_tool != AnnotationTool.Text)
                return;

            if (FindParent<TextBox>(e.OriginalSource as DependencyObject) != null)
                return;

            CommitActiveText();
            CreateTextEditor(e.GetPosition(DrawingCanvas));
            e.Handled = true;
        }

        private void CreateTextEditor(Point position)
        {
            var editor = new TextBox
            {
                MinWidth = 180,
                MaxWidth = 620,
                MinHeight = 42,
                FontFamily = new FontFamily("Segoe UI"),
                FontSize = Math.Max(20, _thickness * 5),
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(_selectedColor),
                Background = new SolidColorBrush(Color.FromArgb(225, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(_selectedColor),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 4, 8, 4),
                TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = true,
                CaretBrush = new SolidColorBrush(_selectedColor)
            };

            editor.PreviewKeyDown += TextEditor_KeyDown;
            editor.LostKeyboardFocus += (_, _) => CommitActiveText();

            DrawingCanvas.Children.Add(editor);
            InkCanvas.SetLeft(editor, position.X);
            InkCanvas.SetTop(editor, position.Y);
            _activeTextBox = editor;

            editor.Focus();
            Keyboard.Focus(editor);
        }

        private void TextEditor_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                CancelActiveText();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Enter && Keyboard.Modifiers != ModifierKeys.Shift)
            {
                CommitActiveText();
                e.Handled = true;
            }
        }

        private void CommitActiveText()
        {
            TextBox? editor = _activeTextBox;
            if (editor == null)
                return;

            _activeTextBox = null;

            if (string.IsNullOrWhiteSpace(editor.Text))
            {
                DrawingCanvas.Children.Remove(editor);
                return;
            }

            editor.Text = editor.Text.Trim();
            editor.IsReadOnly = true;
            editor.IsHitTestVisible = false;
            editor.Focusable = false;
            editor.Background = Brushes.Transparent;
            editor.BorderThickness = new Thickness(0);
            editor.Padding = new Thickness(4);
            _history.Push(new AnnotationHistoryItem { Element = editor });
        }

        private void CancelActiveText()
        {
            TextBox? editor = _activeTextBox;
            _activeTextBox = null;
            if (editor != null)
            {
                DrawingCanvas.Children.Remove(editor);
            }
        }

        private static T? FindParent<T>(DependencyObject? child) where T : DependencyObject
        {
            while (child != null)
            {
                if (child is T target)
                    return target;

                child = VisualTreeHelper.GetParent(child);
            }

            return null;
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                ActivateTool(AnnotationTool.Pointer);
                e.Handled = true;
            }
            else if (e.Key == Key.Z && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                Undo();
                e.Handled = true;
            }
        }
    }
}
