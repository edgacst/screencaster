using System.Text;
using System.Windows;

namespace ScreenCaster
{
    public partial class App : Application
    {
        public App()
        {
            // ffmpeg가 콘솔에 출력하는 한글(코드페이지 949)을 올바르게 읽기 위해
            // .NET 기본 인코딩 목록에 레거시 코드페이지를 등록한다.
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }
    }
}
