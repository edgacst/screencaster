using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ScreenCaster
{
    public partial class AnnotationToolbarWindow : Window
    {
        private readonly AnnotationOverlayWindow _overlay;
        private readonly Dictionary<AnnotationTool, Button> _toolButtons;
        private bool _closingFromOverlay;

        public AnnotationToolbarWindow(AnnotationOverlayWindow overlay)
        {
            _overlay = overlay;
            InitializeComponent();

            _toolButtons = new Dictionary<AnnotationTool, Button>
            {
                [AnnotationTool.Pointer] = PointerButton,
                [AnnotationTool.Pen] = PenButton,
                [AnnotationTool.Highlighter] = HighlighterButton,
                [AnnotationTool.Text] = TextButton,
                [AnnotationTool.Eraser] = EraserButton
            };

            Rect workArea = SystemParameters.WorkArea;
            Left = workArea.Left + (workArea.Width - Width) / 2;
            Top = workArea.Top + 18;

            WindowCaptureProtection.ExcludeFromCapture(this);
            SelectTool(AnnotationTool.Pointer);
        }

        public void SelectTool(AnnotationTool tool)
        {
            foreach ((AnnotationTool _, Button button) in _toolButtons)
            {
                button.Background = Brushes.Transparent;
                button.Foreground = new SolidColorBrush(Color.FromRgb(216, 220, 236));
            }

            Button selected = _toolButtons[tool];
            selected.Background = new SolidColorBrush(Color.FromRgb(73, 75, 174));
            selected.Foreground = Brushes.White;
        }

        public void CloseFromOverlay()
        {
            _closingFromOverlay = true;
            Close();
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            base.OnClosing(e);
            if (!_closingFromOverlay && _overlay.IsVisible)
            {
                _overlay.Close();
            }
        }

        private void ToolButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button ||
                !Enum.TryParse(button.Tag?.ToString(), out AnnotationTool tool))
                return;

            _overlay.ActivateTool(tool);
        }

        private void ColorButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not string colorText)
                return;

            if (ColorConverter.ConvertFromString(colorText) is Color color)
            {
                _overlay.SetColor(color);
            }
        }

        private void ThicknessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            _overlay.SetThickness(e.NewValue);
        }

        private void UndoButton_Click(object sender, RoutedEventArgs e)
        {
            _overlay.Undo();
        }

        private void ClearButton_Click(object sender, RoutedEventArgs e)
        {
            _overlay.ClearAll();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            _overlay.HideTools();
        }

        private void DragHandle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                DragMove();
            }
        }
    }
}
