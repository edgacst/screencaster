using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace ScreenCaster
{
    /// <summary>
    /// 현재 화면에 보이는 픽셀을 지정한 좌표 영역만큼 PNG로 저장한다.
    /// CAPTUREBLT를 사용해 주석처럼 투명한 레이어 창도 결과에 포함한다.
    /// </summary>
    internal static class ScreenImageCapture
    {
        private const int SrcCopy = 0x00CC0020;
        private const int CaptureBlt = 0x40000000;

        [DllImport("user32.dll")]
        private static extern nint GetDC(nint hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(nint hWnd, nint hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern nint CreateCompatibleDC(nint hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern nint CreateCompatibleBitmap(nint hdc, int width, int height);

        [DllImport("gdi32.dll")]
        private static extern nint SelectObject(nint hdc, nint hObject);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool BitBlt(nint hdcDestination, int xDestination, int yDestination,
            int width, int height, nint hdcSource, int xSource, int ySource, int rasterOperation);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(nint hObject);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(nint hdc);

        public static void SavePng(string outputPath, CaptureRegion region)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
            ArgumentNullException.ThrowIfNull(region);

            if (region.Width <= 0 || region.Height <= 0)
                throw new ArgumentOutOfRangeException(nameof(region), "캡처 영역의 크기가 올바르지 않습니다.");

            nint screenDc = GetDC(0);
            if (screenDc == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "화면 장치 컨텍스트를 열 수 없습니다.");

            nint memoryDc = 0;
            nint bitmap = 0;
            nint previousBitmap = 0;

            try
            {
                memoryDc = CreateCompatibleDC(screenDc);
                if (memoryDc == 0)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "이미지 버퍼를 만들 수 없습니다.");

                bitmap = CreateCompatibleBitmap(screenDc, region.Width, region.Height);
                if (bitmap == 0)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "이미지 비트맵을 만들 수 없습니다.");

                previousBitmap = SelectObject(memoryDc, bitmap);

                if (!BitBlt(memoryDc, 0, 0, region.Width, region.Height,
                        screenDc, region.X, region.Y, SrcCopy | CaptureBlt))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "화면 픽셀을 복사할 수 없습니다.");
                }

                BitmapSource source = Imaging.CreateBitmapSourceFromHBitmap(
                    bitmap, nint.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(source));

                using var stream = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                encoder.Save(stream);
            }
            finally
            {
                if (previousBitmap != 0 && memoryDc != 0)
                    SelectObject(memoryDc, previousBitmap);

                if (bitmap != 0)
                    DeleteObject(bitmap);

                if (memoryDc != 0)
                    DeleteDC(memoryDc);

                ReleaseDC(0, screenDc);
            }
        }
    }
}
