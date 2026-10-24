using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace ScreenCaster
{
    /// <summary>
    /// FFmpeg ddagrab(Desktop Duplication)의 output_idx와 모니터 좌표를 맞추기 위해
    /// 기본 그래픽 어댑터(0번)에 연결된 모니터 목록을 DXGI에서 읽는다.
    /// ddagrab도 기본 어댑터의 출력 번호를 그대로 쓰므로 번호가 일치한다.
    /// </summary>
    internal static class DxgiOutputs
    {
        public readonly record struct OutputInfo(int Index, int Left, int Top, int Width, int Height);

        private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
        private const int RotationUnspecified = 0;
        private const int RotationIdentity = 1;

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DxgiOutputDesc
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DeviceName;
            public Rect DesktopCoordinates;
            public int AttachedToDesktop;
            public int Rotation;
            public nint Monitor;
        }

        // 아래 인터페이스는 vtable 순서를 맞추기 위해 호출하지 않는 메서드도 순서대로 선언한다.
        [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIFactory1
        {
            void SetPrivateData();
            void SetPrivateDataInterface();
            void GetPrivateData();
            void GetParent();
            void EnumAdapters();
            void MakeWindowAssociation();
            void GetWindowAssociation();
            void CreateSwapChain();
            void CreateSoftwareAdapter();
            [PreserveSig] int EnumAdapters1(uint adapter, out IDXGIAdapter1 ppAdapter);
            [PreserveSig] int IsCurrent();
        }

        [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIAdapter1
        {
            void SetPrivateData();
            void SetPrivateDataInterface();
            void GetPrivateData();
            void GetParent();
            [PreserveSig] int EnumOutputs(uint output, out IDXGIOutput ppOutput);
        }

        [ComImport, Guid("ae02eedb-c735-4690-8d52-5a8dc20213aa"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIOutput
        {
            void SetPrivateData();
            void SetPrivateDataInterface();
            void GetPrivateData();
            void GetParent();
            [PreserveSig] int GetDesc(out DxgiOutputDesc pDesc);
        }

        [DllImport("dxgi.dll")]
        private static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IDXGIFactory1 factory);

        /// <summary>기본 어댑터의 회전되지 않은 모니터 목록. 실패하면 빈 목록.</summary>
        public static List<OutputInfo> GetPrimaryAdapterOutputs()
        {
            var result = new List<OutputInfo>();
            IDXGIFactory1? factory = null;
            IDXGIAdapter1? adapter = null;

            try
            {
                Guid factoryId = typeof(IDXGIFactory1).GUID;
                if (CreateDXGIFactory1(ref factoryId, out factory) < 0 || factory == null)
                    return result;

                if (factory.EnumAdapters1(0, out adapter) < 0 || adapter == null)
                    return result;

                for (uint i = 0; i < 16; i++)
                {
                    int hr = adapter.EnumOutputs(i, out IDXGIOutput output);
                    if (hr == DxgiErrorNotFound || output == null)
                        break;

                    try
                    {
                        if (hr < 0 || output.GetDesc(out DxgiOutputDesc desc) < 0)
                            continue;

                        bool unrotated = desc.Rotation == RotationUnspecified || desc.Rotation == RotationIdentity;
                        if (desc.AttachedToDesktop != 0 && unrotated)
                        {
                            Rect r = desc.DesktopCoordinates;
                            result.Add(new OutputInfo((int)i, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top));
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(output);
                    }
                }
            }
            catch
            {
                result.Clear();
            }
            finally
            {
                if (adapter != null) Marshal.ReleaseComObject(adapter);
                if (factory != null) Marshal.ReleaseComObject(factory);
            }

            return result;
        }

        /// <summary>캡처 영역이 한 모니터 안에 완전히 들어가면 그 모니터를 돌려준다.</summary>
        public static OutputInfo? FindOutputContaining(int x, int y, int width, int height)
        {
            foreach (OutputInfo output in GetPrimaryAdapterOutputs())
            {
                if (x >= output.Left && y >= output.Top &&
                    x + width <= output.Left + output.Width &&
                    y + height <= output.Top + output.Height)
                {
                    return output;
                }
            }

            return null;
        }
    }
}
