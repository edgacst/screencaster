using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace ScreenCaster
{
    /// <summary>
    /// 특정 창 하나를 나타낸다. Title은 ffmpeg gdigrab의 title= 옵션에 그대로 사용된다.
    /// </summary>
    public class WindowInfo
    {
        public string Title { get; set; } = "";
        public nint Handle { get; set; }
        public bool IsCurrentApplication { get; set; }
        public override string ToString() => IsCurrentApplication ? $"{Title} (현재 앱)" : Title;
    }

    /// <summary>
    /// Windows API(EnumWindows)를 사용해 현재 화면에 떠 있는 창 목록을 가져온다.
    /// </summary>
    public static class WindowEnumerator
    {
        private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

        [DllImport("user32.dll")]
        private static extern int GetWindowTextLength(nint hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(nint hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(nint hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(nint hWnd);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(nint hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(nint hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern nint GetShellWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

        private const int SwRestore = 9;

        /// <summary>선택한 창을 복원하고 화면 앞으로 가져온다.</summary>
        public static bool TryActivateWindow(nint hWnd)
        {
            if (!IsWindow(hWnd))
                return false;

            if (IsIconic(hWnd))
                ShowWindow(hWnd, SwRestore);

            return SetForegroundWindow(hWnd);
        }

        /// <summary>
        /// 창의 실제 화면상 위치/크기를 가져온다. 최소화된 창이거나 크기를
        /// 구할 수 없으면 false를 반환한다.
        /// </summary>
        public static bool TryGetWindowBounds(nint hWnd, out int x, out int y, out int width, out int height)
        {
            x = y = width = height = 0;

            if (IsIconic(hWnd)) return false; // 최소화된 창

            if (!GetWindowRect(hWnd, out RECT r)) return false;

            x = r.Left;
            y = r.Top;
            width = r.Right - r.Left;
            height = r.Bottom - r.Top;

            return width > 0 && height > 0;
        }

        /// <summary>
        /// 제목이 있고 화면에 보이는 창들만 골라서 반환한다.
        /// 현재 ScreenCaster 메인 창은 목록 첫 번째에 표시하고, 주석 도구처럼 같은
        /// 프로세스의 다른 보조 창은 목록에서 제외한다.
        /// </summary>
        public static List<WindowInfo> GetVisibleWindows(nint currentAppMainWindowHandle)
        {
            var result = new List<WindowInfo>();
            nint shellWindow = GetShellWindow();

            EnumWindows((hWnd, _) =>
            {
                if (hWnd == shellWindow) return true;
                if (!IsWindowVisible(hWnd)) return true;

                int length = GetWindowTextLength(hWnd);
                if (length == 0) return true;

                var builder = new StringBuilder(length + 1);
                GetWindowText(hWnd, builder, builder.Capacity);
                string title = builder.ToString().Trim();

                if (string.IsNullOrEmpty(title)) return true;

                GetWindowThreadProcessId(hWnd, out uint processId);
                bool isCurrentApplication = processId == (uint)Environment.ProcessId;
                if (isCurrentApplication && hWnd != currentAppMainWindowHandle)
                    return true;

                var info = new WindowInfo
                {
                    Title = title,
                    Handle = hWnd,
                    IsCurrentApplication = isCurrentApplication
                };

                if (isCurrentApplication)
                    result.Insert(0, info);
                else
                    result.Add(info);

                return true;
            }, 0);

            return result;
        }
    }
}
