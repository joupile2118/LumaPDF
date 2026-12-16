param(
    [string]$TargetDir = (Join-Path (Split-Path -Parent $PSScriptRoot) "FeasibilityPoc\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\publish"),
    [string]$PfxPath = "",
    [string]$PfxPassword = "",
    [string]$CertThumbprint = "",
    [string]$TimestampServer = "http://timestamp.digicert.com",
    [switch]$CreateAndTrustLocalDevCert
)

$ErrorActionPreference = "Stop"

function Find-SignTool {
    $candidates = @()
    $repoTools = Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) ".tools\nuget\microsoft.windows.sdk.buildtools"
    if (Test-Path $repoTools) {
        $candidates += Get-ChildItem $repoTools -Recurse -Filter "signtool.exe" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '\\x64\\signtool\.exe$' } |
            Sort-Object FullName -Descending
    }
    $kits = "C:\Program Files (x86)\Windows Kits\10\bin"
    if (Test-Path $kits) {
        $candidates += Get-ChildItem $kits -Recurse -Filter "signtool.exe" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '\\x64\\signtool\.exe$' } |
            Sort-Object FullName -Descending
    }
    $first = $candidates | Select-Object -First 1
    if (-not $first) {
        throw "Could not find x64 signtool.exe in Windows SDK or NuGet build tools."
    }
    return $first.FullName
}

if (-not (Test-Path $TargetDir)) {
    throw "Target directory not found: $TargetDir"
}

$filesToSign = @("LumaPDF.exe", "LumaPDF.dll") |
    ForEach-Object { Join-Path $TargetDir $_ } |
    Where-Object { Test-Path $_ }

if ($filesToSign.Count -eq 0) {
    throw "No LumaPDF.exe or LumaPDF.dll found in $TargetDir"
}

$signtool = Find-SignTool
Write-Host "Using signtool: $signtool"

if ($CreateAndTrustLocalDevCert) {
    $existing = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert -ErrorAction SilentlyContinue |
        Where-Object { $_.Subject -eq "CN=Luma PDF Local Publisher" -and $_.NotAfter -gt (Get-Date).AddDays(30) } |
        Select-Object -First 1

    if (-not $existing) {
        Write-Host "Creating self-signed code-signing certificate in Cert:\CurrentUser\My..."
        $existing = New-SelfSignedCertificate `
            -Type CodeSigningCert `
            -Subject "CN=Luma PDF Local Publisher" `
            -KeyUsage DigitalSignature `
            -FriendlyName "Luma PDF Local Publisher" `
            -CertStoreLocation "Cert:\CurrentUser\My" `
            -NotAfter (Get-Date).AddYears(3)
    }

    $alreadyTrusted = Get-ChildItem Cert:\CurrentUser\Root -ErrorAction SilentlyContinue |
        Where-Object { $_.Thumbprint -eq $existing.Thumbprint } |
        Select-Object -First 1

    if (-not $alreadyTrusted) {
        $tmpCer = Join-Path $env:TEMP ("lumapdf-dev-" + $existing.Thumbprint + ".cer")
        try {
            Export-Certificate -Cert $existing -FilePath $tmpCer | Out-Null
            Write-Host "Adding certificate to CurrentUser Trusted Root (Windows will show a confirmation prompt)..."
            Import-Certificate -FilePath $tmpCer -CertStoreLocation "Cert:\CurrentUser\Root" | Out-Null
        }
        finally {
            if (Test-Path $tmpCer) { Remove-Item $tmpCer -Force -ErrorAction SilentlyContinue }
        }
    }

    $CertThumbprint = $existing.Thumbprint
}

foreach ($file in $filesToSign) {
    Write-Host "Signing $file..."
    if (-not [string]::IsNullOrWhiteSpace($PfxPath)) {
        $args = @("sign", "/fd", "SHA256", "/f", $PfxPath)
        if (-not [string]::IsNullOrWhiteSpace($PfxPassword)) {
            $args += @("/p", $PfxPassword)
        }
        if (-not [string]::IsNullOrWhiteSpace($TimestampServer)) {
            $args += @("/tr", $TimestampServer, "/td", "SHA256")
        }
        $args += $file
        & $signtool @args
    }
    elseif (-not [string]::IsNullOrWhiteSpace($CertThumbprint)) {
        $args = @("sign", "/fd", "SHA256", "/s", "My", "/sha1", $CertThumbprint, $file)
        & $signtool @args
    }
    else {
        throw "Specify -PfxPath, -CertThumbprint, or -CreateAndTrustLocalDevCert."
    }

    if ($LASTEXITCODE -ne 0) {
        throw "signtool failed on $file with exit code $LASTEXITCODE"
    }

    $sig = Get-AuthenticodeSignature $file
    Write-Host ("  {0}: Status={1}, Subject={2}" -f (Split-Path -Leaf $file), $sig.Status, $sig.SignerCertificate.Subject)
}
