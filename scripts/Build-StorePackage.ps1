param(
    [string]$IdentityName = "",
    [string]$Publisher = "",
    [string]$PublisherDisplayName = "",
    [string]$Version = "",
    [string[]]$Architectures = @("x64"),
    [switch]$Clean
)

$ErrorActionPreference = "Continue"
$repoRoot = Split-Path -Parent $PSScriptRoot
$projPath = Join-Path $repoRoot "FeasibilityPoc\FeasibilityPoc.csproj"
$manifestPath = Join-Path $repoRoot "FeasibilityPoc\Package.appxmanifest"
$toolsDir = "C:\Users\XSGS-\Documents\deepseek-harness\default-workspace\.tools"

if (Test-Path (Join-Path $toolsDir "dotnet\dotnet.exe")) {
    $env:DOTNET_ROOT = "$toolsDir\dotnet"
    $env:PATH = "$toolsDir\dotnet;$env:PATH"
    $env:DOTNET_CLI_HOME = "$toolsDir\dotnet-home"
    $env:NUGET_PACKAGES = "$toolsDir\nuget"
    $env:NUGET_HTTP_CACHE_PATH = "$toolsDir\http-cache"
    $env:NUGET_PLUGINS_CACHE_PATH = "$toolsDir\tmp\nuget-plugins"
    $env:NUGET_SCRATCH = "$toolsDir\tmp\nuget-scratch"
    $env:TEMP = "$toolsDir\tmp"
    $env:TMP = "$toolsDir\tmp"
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
}

if (-not (Test-Path $manifestPath)) {
    throw "Package.appxmanifest not found at $manifestPath"
}

function Save-XmlFormatted([xml]$doc, [string]$path) {
    $settings = New-Object System.Xml.XmlWriterSettings
    $settings.Encoding = New-Object System.Text.UTF8Encoding($false)
    $settings.Indent = $true
    $settings.IndentChars = "  "
    $settings.NewLineChars = "`r`n"
    $writer = [System.Xml.XmlWriter]::Create($path, $settings)
    try {
        $doc.Save($writer)
    }
    finally {
        $writer.Dispose()
    }
}

function Set-ManifestProcessorArchitecture([string]$path, [string]$archValue) {
    [xml]$doc = Get-Content $path -Raw -Encoding UTF8
    $nsMgr = New-Object System.Xml.XmlNamespaceManager($doc.NameTable)
    $nsMgr.AddNamespace("m", "http://schemas.microsoft.com/appx/manifest/foundation/windows10")
    $node = $doc.SelectSingleNode("/m:Package/m:Identity", $nsMgr)
    if ($node -ne $null) {
        $node.SetAttribute("ProcessorArchitecture", $archValue)
        Save-XmlFormatted $doc $path
    }
}

# Optional manifest update from Partner Center identity details
if (-not [string]::IsNullOrWhiteSpace($IdentityName) -or
    -not [string]::IsNullOrWhiteSpace($Publisher) -or
    -not [string]::IsNullOrWhiteSpace($PublisherDisplayName) -or
    -not [string]::IsNullOrWhiteSpace($Version)) {

    [xml]$xml = Get-Content $manifestPath -Raw -Encoding UTF8
    $ns = New-Object System.Xml.XmlNamespaceManager($xml.NameTable)
    $ns.AddNamespace("m", "http://schemas.microsoft.com/appx/manifest/foundation/windows10")

    $identityNode = $xml.SelectSingleNode("/m:Package/m:Identity", $ns)
    if ($identityNode -ne $null) {
        if (-not [string]::IsNullOrWhiteSpace($IdentityName)) {
            $identityNode.SetAttribute("Name", $IdentityName)
        }
        if (-not [string]::IsNullOrWhiteSpace($Publisher)) {
            $identityNode.SetAttribute("Publisher", $Publisher)
        }
        if (-not [string]::IsNullOrWhiteSpace($Version)) {
            $identityNode.SetAttribute("Version", $Version)
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($PublisherDisplayName)) {
        $pubDispNode = $xml.SelectSingleNode("/m:Package/m:Properties/m:PublisherDisplayName", $ns)
        if ($pubDispNode -ne $null) {
            $pubDispNode.InnerText = $PublisherDisplayName
        }
    }

    Save-XmlFormatted $xml $manifestPath
    Write-Host "Updated Package.appxmanifest identity metadata."
}

[xml]$xmlVer = Get-Content $manifestPath -Raw -Encoding UTF8
$nsVer = New-Object System.Xml.XmlNamespaceManager($xmlVer.NameTable)
$nsVer.AddNamespace("m", "http://schemas.microsoft.com/appx/manifest/foundation/windows10")
$verStr = $xmlVer.SelectSingleNode("/m:Package/m:Identity", $nsVer).GetAttribute("Version")

if ($Clean) {
    $pkgRoot = Join-Path $repoRoot "FeasibilityPoc\AppPackages"
    if (Test-Path $pkgRoot) { Remove-Item $pkgRoot -Recurse -Force }
}

$storeOutDir = Join-Path $repoRoot "FeasibilityPoc\AppPackages\LumaPDF_${verStr}_Store"
New-Item -ItemType Directory -Path $storeOutDir -Force | Out-Null

if ($Architectures.Count -eq 1 -and $Architectures[0] -match ',') {
    $Architectures = @($Architectures[0] -split ',' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
}

$producedPackages = @()

try {
    foreach ($arch in $Architectures) {
        $archNorm = $arch.Trim().ToLowerInvariant()
        $msbuildPlatform = switch ($archNorm) {
            "x64" { "x64" }
            "arm64" { "ARM64" }
            "x86" { "x86" }
            default { throw "Unsupported architecture '$arch'. Supported: x64, arm64, x86." }
        }
        $rid = "win-$archNorm"

        Set-ManifestProcessorArchitecture $manifestPath $archNorm

        Write-Host "=== Restoring NuGet packages for $msbuildPlatform ($rid) ==="
        dotnet restore $projPath -p:Platform=$msbuildPlatform -r $rid
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet restore ($msbuildPlatform, $rid) failed with exit code $LASTEXITCODE"
        }

        Write-Host "=== Building MSIX Store package for $msbuildPlatform ($rid) ==="
        dotnet publish $projPath -c Release -p:Platform=$msbuildPlatform -p:RuntimeIdentifier=$rid -p:BuildStorePackage=true --no-restore
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish (BuildStorePackage=true, $msbuildPlatform) failed with exit code $LASTEXITCODE"
        }

        $latestMsix = Get-ChildItem (Join-Path $repoRoot "FeasibilityPoc\AppPackages") -Recurse -Filter "*.msix" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -notlike "*_Store\*" -and ($_.FullName -like "*_$archNorm*" -or $_.Name -like "*_$archNorm*") } |
            Sort-Object LastWriteTime -Descending |
            Select-Object -First 1

        if (-not $latestMsix) {
            $latestMsix = Get-ChildItem (Join-Path $repoRoot "FeasibilityPoc\bin") -Recurse -Filter "*.msix" -ErrorAction SilentlyContinue |
                Where-Object { $_.FullName -like "*$rid*" -or $_.Name -like "*$archNorm*" } |
                Sort-Object LastWriteTime -Descending |
                Select-Object -First 1
        }

        if (-not $latestMsix) {
            throw "Could not locate generated .msix for architecture '$archNorm'."
        }

        $destMsix = Join-Path $storeOutDir "LumaPDF_${verStr}_${archNorm}.msix"
        Copy-Item $latestMsix.FullName -Destination $destMsix -Force
        $producedPackages += (Get-Item $destMsix)
    }

    if ($producedPackages.Count -gt 1) {
        $makeAppx = Get-ChildItem "$toolsDir\nuget\microsoft.windows.sdk.buildtools" -Recurse -Filter "makeappx.exe" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -like "*\x64\*" } |
            Select-Object -First 1

        if (-not $makeAppx) {
            throw "makeappx.exe not found under $toolsDir\nuget\microsoft.windows.sdk.buildtools"
        }

        $stageDir = Join-Path $storeOutDir "bundle_stage"
        if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
        New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

        foreach ($pkg in $producedPackages) {
            Copy-Item $pkg.FullName -Destination (Join-Path $stageDir $pkg.Name) -Force
        }

        $archSuffix = ($Architectures | ForEach-Object { $_.Trim().ToLowerInvariant() }) -join "_"
        $bundlePath = Join-Path $storeOutDir "LumaPDF_${verStr}_${archSuffix}.msixbundle"
        & $makeAppx.FullName bundle /d $stageDir /p $bundlePath /bv $verStr /o
        if ($LASTEXITCODE -ne 0) {
            throw "makeappx bundle failed with exit code $LASTEXITCODE"
        }
        Remove-Item $stageDir -Recurse -Force
        Write-Host "Created multi-arch bundle: $bundlePath"
    }
}
finally {
    Set-ManifestProcessorArchitecture $manifestPath "x64"
}

Write-Host "=== Store Packaging Artifacts ($storeOutDir) ==="
Get-ChildItem $storeOutDir -File |
    Sort-Object LastWriteTime -Descending |
    Select-Object Name, @{Name="MB";Expression={[Math]::Round($_.Length / 1MB, 2)}}, LastWriteTime, FullName |
    Format-Table -AutoSize
