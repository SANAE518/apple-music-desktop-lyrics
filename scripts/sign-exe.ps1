<#
.SYNOPSIS
  Signs AppleMusicLyrics.exe using SHA-256 Authenticode with an RFC 3161 timestamp
  (http://timestamp.digicert.com) and generates SHA256SUMS.txt.

.DESCRIPTION
  - Supports external PFX certificates (SignPath / Azure Trusted Signing / EV cert) via -PfxPath.
  - When -PfxPath is omitted, creates or reuses a local CodeSigningCert in Cert:\CurrentUser\My
    and signs with SHA-256 + RFC 3161 DigiCert timestamp.
  - Pass -TrustLocally to also install the public certificate into the Trusted Root & TrustedPublisher
    stores (non-interactive when run elevated as Administrator; prompts once under standard user).
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$ExePath,
    [string]$PfxPath = "",
    [string]$PfxPassword = "",
    [string]$TimestampUrl = "http://timestamp.digicert.com",
    [string]$CertSubject = "CN=AppleMusicLyrics Local Code Signing",
    [switch]$TrustLocally
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $ExePath)) {
    throw "Target executable not found: $ExePath"
}
$resolvedExe = (Resolve-Path -LiteralPath $ExePath).Path

$cert = $null
if (-not [string]::IsNullOrWhiteSpace($PfxPath)) {
    if (-not (Test-Path -LiteralPath $PfxPath)) {
        throw "PFX file not found: $PfxPath"
    }
    $secPass = ConvertTo-SecureString -String $PfxPassword -AsPlainText -Force
    $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2(
        (Resolve-Path -LiteralPath $PfxPath).Path,
        $secPass,
        [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::Exportable
    )
} else {
    $cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert -ErrorAction SilentlyContinue |
        Where-Object { $_.Subject -eq $CertSubject -and $_.NotAfter -gt (Get-Date).AddDays(7) } |
        Sort-Object NotAfter -Descending |
        Select-Object -First 1

    if (-not $cert) {
        Write-Host "[Sign] Creating local self-signed CodeSigningCert: $CertSubject" -ForegroundColor Cyan
        $cert = New-SelfSignedCertificate `
            -Type CodeSigningCert `
            -Subject $CertSubject `
            -CertStoreLocation 'Cert:\CurrentUser\My' `
            -KeyAlgorithm RSA `
            -KeyLength 2048 `
            -HashAlgorithm SHA256 `
            -NotAfter (Get-Date).AddYears(5)
    }

    if ($TrustLocally) {
        $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
            [Security.Principal.WindowsBuiltInRole]::Administrator
        )
        $scope = if ($isAdmin) { 'LocalMachine' } else { 'CurrentUser' }
        $tmpCer = Join-Path $env:TEMP "AppleMusicLyrics_CodeSign_Pub.cer"
        try {
            Export-Certificate -Cert $cert -FilePath $tmpCer -Force | Out-Null
            foreach ($storeName in @('Root', 'TrustedPublisher')) {
                $existing = Get-ChildItem "Cert:\$scope\$storeName" -ErrorAction SilentlyContinue |
                    Where-Object { $_.Thumbprint -eq $cert.Thumbprint }
                if (-not $existing) {
                    Write-Host "[Sign] Importing public certificate into Cert:\$scope\$storeName..." -ForegroundColor Cyan
                    $store = New-Object System.Security.Cryptography.X509Certificates.X509Store($storeName, $scope)
                    $store.Open('ReadWrite')
                    $store.Add((New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($tmpCer)))
                    $store.Close()
                }
            }
        } finally {
            if (Test-Path $tmpCer) { Remove-Item $tmpCer -Force -ErrorAction SilentlyContinue }
        }
    }
}

# Prefer Windows SDK signtool.exe if present; otherwise use native PowerShell Set-AuthenticodeSignature
$signtool = Get-Command signtool.exe -ErrorAction SilentlyContinue
if (-not $signtool) {
    $sdkTool = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin\*\x64\signtool.exe' -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending |
        Select-Object -First 1
    if ($sdkTool) { $signtool = $sdkTool.FullName }
} else {
    $signtool = $signtool.Source
}

$signedOk = $false
if ($signtool -and [string]::IsNullOrWhiteSpace($PfxPath)) {
    Write-Host "[Sign] Signing with signtool.exe (SHA-256 + RFC 3161 timestamp)..." -ForegroundColor Cyan
    & $signtool sign /fd SHA256 /sha1 $cert.Thumbprint /tr $TimestampUrl /td SHA256 $resolvedExe
    if ($LASTEXITCODE -eq 0) {
        $signedOk = $true
    } else {
        Write-Host "[Sign] signtool timestamp returned $LASTEXITCODE; retrying without remote timestamp..." -ForegroundColor Yellow
        & $signtool sign /fd SHA256 /sha1 $cert.Thumbprint $resolvedExe
        if ($LASTEXITCODE -eq 0) { $signedOk = $true }
    }
}

if (-not $signedOk) {
    Write-Host "[Sign] Signing with PowerShell Set-AuthenticodeSignature (SHA-256 + RFC 3161)..." -ForegroundColor Cyan
    $sig = Set-AuthenticodeSignature -FilePath $resolvedExe -Certificate $cert -HashAlgorithm SHA256 -TimestampServer $TimestampUrl
    if ($sig.Status -eq 'UnknownError' -or -not $sig.SignerCertificate) {
        Write-Host "[Sign] Timestamp server unavailable; signing locally with SHA-256..." -ForegroundColor Yellow
        $sig = Set-AuthenticodeSignature -FilePath $resolvedExe -Certificate $cert -HashAlgorithm SHA256
    }
}

$verify = Get-AuthenticodeSignature -FilePath $resolvedExe
Write-Host "[Sign] Signature Status: $($verify.Status) | Signer: $($verify.SignerCertificate.Subject) | TimeStamper: $($verify.TimeStamperCertificate.Subject)" -ForegroundColor Green

$hash = (Get-FileHash -Path $resolvedExe -Algorithm SHA256).Hash.ToLowerInvariant()
$fileName = Split-Path -Leaf $resolvedExe
$sumPath = Join-Path (Split-Path -Parent $resolvedExe) 'SHA256SUMS.txt'
"$hash  $fileName" | Set-Content -Path $sumPath -Encoding ASCII
Write-Host "[Sign] SHA-256: $hash -> $sumPath" -ForegroundColor Green
