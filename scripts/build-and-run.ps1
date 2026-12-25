$ErrorActionPreference = 'Stop'
$env:PATH = ($env:PATH -replace '"', '')
$root = Split-Path -Parent $PSScriptRoot

Write-Host '[1/3] Building React + TypeScript + AMLL frontend...' -ForegroundColor Cyan
Push-Location (Join-Path $root 'frontend')
try {
    & npm.cmd run copy-dict
    & npm.cmd run build
    if ($LASTEXITCODE -ne 0) { throw "Frontend build failed" }
} finally {
    Pop-Location
}

Write-Host '[2/3] Building .NET 10 Desktop Host...' -ForegroundColor Cyan
Push-Location (Join-Path $root 'host')
try {
    & dotnet build -c Release
    if ($LASTEXITCODE -ne 0) { throw "Host build failed" }
} finally {
    Pop-Location
}

$exe = Join-Path $root 'host\bin\Release\net10.0-windows10.0.19041.0\AppleMusicLyrics.exe'
Write-Host "[3/3] Launching $exe" -ForegroundColor Green
Start-Process -FilePath $exe
