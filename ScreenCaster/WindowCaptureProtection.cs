using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ScreenCaster
{
    /// <summary>
    /// 녹화 제어용 창이 최종 캡처 영상에 포함되지 않도록 표시 친화도를 설정한다.
    /// Windows 10 2004 이상에서는 WDA_EXCLUDEFROMCAPTURE로 동작한다.
    /// </summary>
    internal static class WindowCaptureProtection
    {
        private const uint WdaNone = 0x00000000;
        private const uint WdaExcludeFromCapture = 0x00000011;

        [DllImport("user32.dll")]
        private static extern bool SetWindowDisplayAffinity(nint hWnd, uint dwAffinity);

        public static void ExcludeFromCapture(Window window)
        {
            void Apply()
            {
                nint handle = new WindowInteropHelper(window).Handle;
                if (handle != 0)
                {
                    SetWindowDisplayAffinity(handle, WdaExcludeFromCapture);
                }
            }

            if (new WindowInteropHelper(window).Handle != 0)
            {
                Apply();
            }
            else
            {
                window.SourceInitialized += (_, _) => Apply();
            }
        }

        /// <summary>
        /// ScreenCaster 자체를 사용자가 명시적으로 선택했을 때만 캡처 보호를 해제한다.
        /// </summary>
        public static void IncludeInCapture(Window window)
        {
            nint handle = new WindowInteropHelper(window).Handle;
            if (handle != 0)
                SetWindowDisplayAffinity(handle, WdaNone);
        }
    }
}
