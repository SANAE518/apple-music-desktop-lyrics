<#
.SYNOPSIS
  Builds the standalone Windows x64 single-file AppleMusicLyrics.exe (v1.6.1) with embedded
  frontend assets, multi-resolution icon, PE metadata, Authenticode signature, and SHA256SUMS.txt.
  Does NOT use UPX or any third-party executable packers (prevents Defender heuristic false positives).
#>
param(
    [switch]$SkipSign,
    [string]$PfxPath = "",
    [string]$PfxPassword = ""
)

$ErrorActionPreference = 'Stop'
$env:PATH = ($env:PATH -replace '"', '')
$root = Split-Path -Parent $PSScriptRoot
$frontendDir = Join-Path $root 'frontend'
$hostDir = Join-Path $root 'host'
$wwwrootDir = Join-Path $hostDir 'wwwroot'
$zipPath = Join-Path $hostDir 'Assets\wwwroot.zip'
$distDir = Join-Path $root 'dist'

Write-Host '[1/4] Building React + TypeScript frontend...' -ForegroundColor Cyan
Push-Location $frontendDir
try {
    & npm.cmd run copy-dict
    & npm.cmd run build
    if ($LASTEXITCODE -ne 0) { throw 'Frontend build failed' }
} finally {
    Pop-Location
}

Write-Host '[2/4] Packing frontend assets into embedded wwwroot.zip...' -ForegroundColor Cyan
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($wwwrootDir, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)

Write-Host '[3/4] Publishing standalone Windows x64 single-file executable (no UPX)...' -ForegroundColor Cyan
if (Test-Path $distDir) { Remove-Item $distDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $distDir | Out-Null

Push-Location $hostDir
try {
    & dotnet publish -c Release -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:EmbedWwwRootZip=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $distDir
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
} finally {
    Pop-Location
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
}

# Remove any extraneous non-exe files if generated
Get-ChildItem $distDir -File | Where-Object { $_.Name -ne 'AppleMusicLyrics.exe' } | Remove-Item -Force -ErrorAction SilentlyContinue

$exePath = Join-Path $distDir 'AppleMusicLyrics.exe'
if (-not (Test-Path $exePath)) { throw "Expected single-file output missing: $exePath" }

$sizeMb = [Math]::Round((Get-Item $exePath).Length / 1MB, 2)
Write-Host "[3/4] Published single-file exe: $exePath ($sizeMb MB)" -ForegroundColor Green

$rootExePath = Join-Path $root 'AppleMusicLyrics.exe'
Get-Process -Name 'AppleMusicLyrics' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

if (-not $SkipSign) {
    Write-Host '[4/4] Signing executable with SHA-256 Authenticode & generating SHA256SUMS.txt...' -ForegroundColor Cyan
    & (Join-Path $PSScriptRoot 'sign-exe.ps1') -ExePath $exePath -PfxPath $PfxPath -PfxPassword $PfxPassword
} else {
    $hash = (Get-FileHash -Path $exePath -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  AppleMusicLyrics.exe" | Set-Content -Path (Join-Path $distDir 'SHA256SUMS.txt') -Encoding ASCII
}

Copy-Item -Path $exePath -Destination $rootExePath -Force

# Generate GitHub Releases latest.json manifest for auto-update loop
$csprojXml = [xml](Get-Content (Join-Path $hostDir 'AppleMusicLyrics.csproj'))
$appVer = ($csprojXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
if (-not $appVer) { $appVer = '1.6.1' }
$finalHash = (Get-FileHash -Path $exePath -Algorithm SHA256).Hash.ToLowerInvariant()
$downloadUrl = "https://github.com/SANAE518/apple-music-desktop-lyrics/releases/download/v$appVer/AppleMusicLyrics.exe"
$manifestObj = [ordered]@{
    version      = $appVer
    notes        = "1.6.1 更新 (v$appVer)：新增自定义歌词来源（AMLL 逐字默认首选）、对齐方式新增「镜像」、顶栏新增「重置窗口和文本位置大小」、新增详细更新内容本地查看入口与关于页作者头像语音彩蛋，优化了部分显示效果，修复了部分bug"
    pub_date     = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    url          = $downloadUrl
    sha256       = $finalHash
    release_page = "https://github.com/SANAE518/apple-music-desktop-lyrics/releases/tag/v$appVer"
    platforms    = [ordered]@{
        'windows-x86_64' = [ordered]@{
            url    = $downloadUrl
            sha256 = $finalHash
        }
    }
}
$manifestObj | ConvertTo-Json -Depth 4 | Set-Content -Path (Join-Path $distDir 'latest.json') -Encoding UTF8
Write-Host "Generated update manifest: $(Join-Path $distDir 'latest.json') (v$appVer)" -ForegroundColor Cyan

Write-Host "Release package ready in: $distDir and $rootExePath" -ForegroundColor Green
