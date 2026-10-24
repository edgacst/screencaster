using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenCaster
{
    /// <summary>GitHub Releases에서 찾은 새 버전 정보.</summary>
    internal sealed record UpdateInfo(Version Version, string Tag, string AssetName, string DownloadUrl, long Size, string Notes);

    /// <summary>
    /// GitHub Releases(edgacst/screencaster)의 최신 릴리스를 확인하고, 설치 파일을 받아 조용히 설치한다.
    /// 릴리스에 "ScreenCaster_Setup_x.y.z_win-x64.exe" 파일이 첨부돼 있어야 한다(build-installer.ps1 -Publish가 만들어 준다).
    /// </summary>
    internal static class UpdateService
    {
        public const string Owner = "edgacst";
        public const string Repo = "screencaster";

        private static readonly string AllowedDownloadPrefix =
            $"https://github.com/{Owner}/{Repo}/releases/download/";

        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ScreenCaster-Updater");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return client;
        }

        public static Version CurrentVersion
        {
            get
            {
                Version v = typeof(UpdateService).Assembly.GetName().Version ?? new Version(0, 0, 0);
                return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
            }
        }

        /// <summary>새 버전이 있으면 정보를, 없거나 확인할 수 없으면 null을 돌려준다.</summary>
        public static async Task<UpdateInfo?> CheckAsync(CancellationToken cancellationToken = default)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{Owner}/{Repo}/releases/latest");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));

            using HttpResponseMessage response = await Http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null; // 릴리스가 아직 없으면 404

            string json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("draft", out JsonElement draft) && draft.ValueKind == JsonValueKind.True)
                return null;
            if (root.TryGetProperty("prerelease", out JsonElement pre) && pre.ValueKind == JsonValueKind.True)
                return null;

            string tag = root.TryGetProperty("tag_name", out JsonElement tagEl) ? tagEl.GetString() ?? "" : "";
            if (!TryParseVersion(tag, out Version latest) || latest <= CurrentVersion)
                return null;

            if (!root.TryGetProperty("assets", out JsonElement assets) || assets.ValueKind != JsonValueKind.Array)
                return null;

            foreach (JsonElement asset in assets.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";
                string url = asset.TryGetProperty("browser_download_url", out JsonElement u) ? u.GetString() ?? "" : "";
                long size = asset.TryGetProperty("size", out JsonElement s) && s.TryGetInt64(out long sz) ? sz : 0;

                bool isSetup = name.StartsWith("ScreenCaster_Setup_", StringComparison.OrdinalIgnoreCase) &&
                               name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
                // 이 저장소의 릴리스 파일만 받는다.
                if (isSetup && url.StartsWith(AllowedDownloadPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    string notes = root.TryGetProperty("body", out JsonElement b) ? b.GetString() ?? "" : "";
                    return new UpdateInfo(latest, tag, name, url, size, notes.Trim());
                }
            }

            return null;
        }

        /// <summary>설치 파일을 임시 폴더로 내려받는다. progress는 0~1.</summary>
        public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<double>? progress,
            CancellationToken cancellationToken = default)
        {
            string directory = Path.Combine(Path.GetTempPath(), "ScreenCaster-Update");
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, Path.GetFileName(info.AssetName));
            string partial = path + ".part";

            using (HttpResponseMessage response = await Http.GetAsync(info.DownloadUrl,
                       HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                long total = response.Content.Headers.ContentLength ?? info.Size;

                await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using (var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    long received = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        received += read;
                        if (total > 0)
                            progress?.Report(Math.Min(1.0, (double)received / total));
                    }

                    if (info.Size > 0 && received != info.Size)
                        throw new IOException("내려받은 파일 크기가 맞지 않습니다. 다시 시도해주세요.");
                }
            }

            File.Move(partial, path, overwrite: true);
            return path;
        }

        /// <summary>
        /// 설치 프로그램을 조용히 실행한다. 호출한 뒤 앱은 바로 종료해야 한다.
        /// 설치가 끝나면 설치 프로그램이 ScreenCaster를 다시 실행한다(installer/ScreenCaster.iss의 [Run]).
        /// </summary>
        public static void StartInstaller(string installerPath)
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS",
                UseShellExecute = true
            });
        }

        private static bool TryParseVersion(string tag, out Version version)
        {
            string text = tag.Trim().TrimStart('v', 'V');
            if (Version.TryParse(text, out Version? parsed))
            {
                version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build));
                return true;
            }

            version = new Version(0, 0, 0);
            return false;
        }
    }
}
