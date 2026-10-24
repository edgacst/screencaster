param(
    [string]$Configuration = "Release",
    [string]$RuntimeIdentifier = "win-x64",
    [string]$FfmpegPath = "",
    # -Publish: 만든 설치 파일을 GitHub Releases(edgacst/screencaster)에 올린다. 앱의 자동 업데이트가 이 릴리스를 확인한다.
    [switch]$Publish,
    [string]$ReleaseNotes = ""
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$sourceRoot = [System.IO.Path]::GetFullPath($PSScriptRoot)
$projectPath = Join-Path $sourceRoot "ScreenCaster\ScreenCaster.csproj"
$artifactsRoot = Join-Path $sourceRoot "artifacts"
$publishDir = Join-Path $artifactsRoot "publish\$RuntimeIdentifier"
$distDir = Join-Path $sourceRoot "dist"
$installerScript = Join-Path $sourceRoot "installer\ScreenCaster.iss"
$noticesSource = Join-Path $sourceRoot "legal\THIRD-PARTY-NOTICES.txt"

# 버전은 ScreenCaster.csproj의 <Version> 한 곳에서만 관리한다.
$version = (Select-Xml -Path $projectPath -XPath "//Version").Node.InnerText.Trim()
if ([string]::IsNullOrWhiteSpace($version)) { throw "ScreenCaster.csproj에서 버전을 읽지 못했습니다." }
Write-Output "VERSION=$version"

function Assert-WorkspacePath([string]$path) {
    $fullPath = [System.IO.Path]::GetFullPath($path)
    $rootWithSeparator = $sourceRoot.TrimEnd('\') + '\'
    if (-not $fullPath.StartsWith($rootWithSeparator, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "작업 폴더 밖의 경로는 정리할 수 없습니다: $fullPath"
    }
}

Assert-WorkspacePath $artifactsRoot
Assert-WorkspacePath $distDir

if (Test-Path -LiteralPath $artifactsRoot) {
    Remove-Item -LiteralPath $artifactsRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $publishDir -Force | Out-Null
New-Item -ItemType Directory -Path $distDir -Force | Out-Null

& dotnet publish $projectPath `
    -c $Configuration `
    -r $RuntimeIdentifier `
    --self-contained true `
    -o $publishDir `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish 실패 (종료 코드: $LASTEXITCODE)"
}

if ([string]::IsNullOrWhiteSpace($FfmpegPath)) {
    $chocolateyRoot = if ($env:ChocolateyInstall) { $env:ChocolateyInstall } else { "C:\ProgramData\chocolatey" }
    $ffmpegToolsRoot = Join-Path $chocolateyRoot "lib\ffmpeg\tools"
    if (Test-Path -LiteralPath $ffmpegToolsRoot) {
        $FfmpegPath = Get-ChildItem -LiteralPath $ffmpegToolsRoot -Recurse -Filter "ffmpeg.exe" |
            Sort-Object Length -Descending |
            Select-Object -First 1 -ExpandProperty FullName
    }
}

if ([string]::IsNullOrWhiteSpace($FfmpegPath) -or -not (Test-Path -LiteralPath $FfmpegPath)) {
    throw "배포할 FFmpeg 실행 파일을 찾지 못했습니다. -FfmpegPath를 지정하세요."
}

$ffmpegHome = Split-Path -Parent (Split-Path -Parent $FfmpegPath)
$ffmpegLicense = Join-Path $ffmpegHome "LICENSE"
$ffmpegReadme = Join-Path $ffmpegHome "README.txt"
if (-not (Test-Path -LiteralPath $ffmpegLicense) -or -not (Test-Path -LiteralPath $ffmpegReadme)) {
    throw "FFmpeg LICENSE 또는 README를 찾지 못했습니다: $ffmpegHome"
}

$publishFfmpegDir = Join-Path $publishDir "ffmpeg"
$publishLicenseDir = Join-Path $publishDir "licenses\FFmpeg"
New-Item -ItemType Directory -Path $publishFfmpegDir -Force | Out-Null
New-Item -ItemType Directory -Path $publishLicenseDir -Force | Out-Null
Copy-Item -LiteralPath $FfmpegPath -Destination (Join-Path $publishFfmpegDir "ffmpeg.exe") -Force
Copy-Item -LiteralPath $ffmpegLicense -Destination (Join-Path $publishLicenseDir "LICENSE.txt") -Force
Copy-Item -LiteralPath $ffmpegReadme -Destination (Join-Path $publishLicenseDir "README.txt") -Force
Copy-Item -LiteralPath $noticesSource -Destination (Join-Path $publishDir "THIRD-PARTY-NOTICES.txt") -Force

$innoCandidates = @(
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe",
    "C:\Program Files (x86)\Inno Setup 7\ISCC.exe",
    "C:\Program Files\Inno Setup 7\ISCC.exe"
)
$innoCompiler = $innoCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $innoCompiler) {
    throw "Inno Setup Compiler(ISCC.exe)를 찾지 못했습니다."
}

& $innoCompiler "/DMyAppVersion=$version" $installerScript
if ($LASTEXITCODE -ne 0) {
    throw "설치 프로그램 생성 실패 (종료 코드: $LASTEXITCODE)"
}

$portablePath = Join-Path $distDir "ScreenCaster_Portable_${version}_win-x64.zip"
if (Test-Path -LiteralPath $portablePath) {
    Remove-Item -LiteralPath $portablePath -Force
}
Compress-Archive -Path (Join-Path $publishDir "*") -DestinationPath $portablePath -CompressionLevel Optimal

$setupPath = Join-Path $distDir "ScreenCaster_Setup_${version}_win-x64.exe"
if (-not (Test-Path -LiteralPath $setupPath)) {
    throw "완성된 설치 파일을 찾지 못했습니다: $setupPath"
}

Write-Output "SETUP=$setupPath"

if ($Publish) {
    $gh = Get-Command gh -ErrorAction SilentlyContinue
    if (-not $gh) {
        throw "GitHub CLI(gh)를 찾지 못했습니다. https://cli.github.com 에서 설치한 뒤 'gh auth login'으로 로그인하세요."
    }

    $tag = "v$version"
    $notes = if ([string]::IsNullOrWhiteSpace($ReleaseNotes)) { "ScreenCaster $version" } else { $ReleaseNotes }

    # 릴리스가 없으면 gh가 오류 메시지를 내므로, 이 확인 동안만 오류로 멈추지 않게 한다.
    $previousPreference = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    & gh release view $tag --repo "edgacst/screencaster" 2>&1 | Out-Null
    $releaseExists = ($LASTEXITCODE -eq 0)
    $ErrorActionPreference = $previousPreference

    if ($releaseExists) {
        # 같은 버전 릴리스가 이미 있으면 설치 파일만 교체한다.
        & gh release upload $tag $setupPath $portablePath --repo "edgacst/screencaster" --clobber
    }
    else {
        & gh release create $tag $setupPath $portablePath --repo "edgacst/screencaster" --title "ScreenCaster $version" --notes $notes
    }
    if ($LASTEXITCODE -ne 0) {
        throw "GitHub 릴리스 업로드 실패 (종료 코드: $LASTEXITCODE). 'gh auth login'으로 로그인했는지 확인하세요."
    }
    Write-Output "RELEASE=https://github.com/edgacst/screencaster/releases/tag/$tag"
}
Write-Output "PORTABLE=$portablePath"
Write-Output "PUBLISH=$publishDir"
