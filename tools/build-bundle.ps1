# build-bundle.ps1 - package the AutoCAD 2026 Autoloader .bundle
#
# Creates dist\AEC_Batch_Data_Haravester.bundle with PackageContents.xml, the plug-in DLL,
# Core DLL, README.md, and harvest.config.example.json. Validates XML structure, version parity,
# and zero bundled Autodesk SDK assemblies (ac*mgd.dll).
#
# Usage:
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\build-bundle.ps1
#   ... -Configuration Release [-SignCertThumbprint <sha1>] [-TimestampUrl <url>]
#   ... -SelfTest   (runs offline in %TEMP% without AutoCAD DLLs)
#
# Exit codes: 0 = bundle built (or self-test passed), 1 = validation or signing error.

[CmdletBinding()]
param(
    [string] $Root,
    [string] $Configuration = 'Release',
    [string] $OutputDir,
    [string] $SignCertThumbprint,
    [string] $TimestampUrl = 'http://timestamp.digicert.com',
    [string[]] $ForbiddenPatterns = @('ac*mgd*.dll', 'AdWindows*.dll', 'Aec*.dll'),
    [switch] $SelfTest
)

$ErrorActionPreference = 'Stop'

if (-not $Root) { $Root = Split-Path -Parent $PSScriptRoot }
$Root = [System.IO.Path]::GetFullPath($Root)

function Get-ProjectVersion([string] $csprojPath) {
    $raw = [System.IO.File]::ReadAllText($csprojPath)
    $m = [regex]::Match($raw, '<Version>([^<]+)</Version>')
    if (-not $m.Success) { throw "Missing <Version> in $csprojPath" }
    return $m.Groups[1].Value.Trim()
}

function Invoke-SignTool([string[]] $Files, [string] $Thumbprint, [string] $TsUrl) {
    $cmd = Get-Command 'signtool.exe' -ErrorAction SilentlyContinue
    if (-not $cmd) {
        $sdkBin = 'C:\Program Files (x86)\Windows Kits\10\bin'
        if (Test-Path -LiteralPath $sdkBin -PathType Container) {
            $found = Get-ChildItem -LiteralPath $sdkBin -Filter 'signtool.exe' -Recurse -File -ErrorAction SilentlyContinue |
                Where-Object { $_.FullName -match '\\x64\\' } |
                Sort-Object FullName -Descending | Select-Object -First 1
            if ($found) { $cmd = $found.FullName }
        }
    }
    if (-not $cmd) { throw 'signtool.exe not found on PATH or Windows Kits 10 bin.' }
    $tool = if ($cmd -is [string]) { $cmd } else { $cmd.Source }

    foreach ($file in $Files) {
        $args = @('sign', '/fd', 'SHA256', '/sha1', $Thumbprint)
        if ($TsUrl) { $args += @('/tr', $TsUrl, '/td', 'SHA256') }
        $args += $file
        & $tool @args
        if ($LASTEXITCODE -ne 0) { throw "signtool failed on $file (exit $LASTEXITCODE)" }
    }
}

function Build-BundlePackage(
    [string] $SourceRoot,
    [string] $PluginBinDir,
    [string] $BundleRoot,
    [string] $ExpectedVersion,
    [string] $CertThumbprint,
    [string] $TsUrl,
    [string[]] $Forbidden) {

    $manifestSrc = Join-Path $SourceRoot 'packaging\PackageContents.xml'
    if (-not (Test-Path -LiteralPath $manifestSrc -PathType Leaf)) {
        throw "Missing packaging manifest: $manifestSrc"
    }

    $xmlDoc = New-Object System.Xml.XmlDocument
    $xmlDoc.Load($manifestSrc)
    $pkgNode = $xmlDoc.ApplicationPackage
    if ($null -eq $pkgNode) { throw 'Invalid PackageContents.xml: missing <ApplicationPackage> root.' }

    $appVersion = [string]$pkgNode.GetAttribute('AppVersion')
    if ($appVersion -ne $ExpectedVersion) {
        throw "PackageContents.xml AppVersion '$appVersion' does not match project Version '$ExpectedVersion'."
    }

    $pluginDll = Join-Path $PluginBinDir 'AEC_Batch_Data_Haravester.dll'
    $coreDll = Join-Path $PluginBinDir 'AEC_Batch_Data_Haravester.Core.dll'
    foreach ($req in @($pluginDll, $coreDll)) {
        if (-not (Test-Path -LiteralPath $req -PathType Leaf)) {
            throw "Required build artifact missing: $req"
        }
    }

    if (Test-Path -LiteralPath $BundleRoot) {
        Remove-Item -LiteralPath $BundleRoot -Recurse -Force
    }

    $contentsDir = Join-Path $BundleRoot 'Contents\2026'
    [void][System.IO.Directory]::CreateDirectory($contentsDir)

    Copy-Item -LiteralPath $manifestSrc -Destination (Join-Path $BundleRoot 'PackageContents.xml') -Force
    Copy-Item -LiteralPath $pluginDll -Destination (Join-Path $contentsDir 'AEC_Batch_Data_Haravester.dll') -Force
    Copy-Item -LiteralPath $coreDll -Destination (Join-Path $contentsDir 'AEC_Batch_Data_Haravester.Core.dll') -Force

    foreach ($extra in @('README.md', 'harvest.config.example.json')) {
        $extraSrc = Join-Path $SourceRoot $extra
        if (Test-Path -LiteralPath $extraSrc -PathType Leaf) {
            Copy-Item -LiteralPath $extraSrc -Destination (Join-Path $BundleRoot $extra) -Force
        }
    }

    $depsSrc = Join-Path $PluginBinDir 'AEC_Batch_Data_Haravester.deps.json'
    if (Test-Path -LiteralPath $depsSrc -PathType Leaf) {
        Copy-Item -LiteralPath $depsSrc -Destination (Join-Path $contentsDir 'AEC_Batch_Data_Haravester.deps.json') -Force
    }

    foreach ($file in @(Get-ChildItem -LiteralPath $contentsDir -File)) {
        if ($file.Name -ieq 'AEC_Batch_Data_Haravester.dll' -or $file.Name -ieq 'AEC_Batch_Data_Haravester.Core.dll') {
            continue
        }
        foreach ($pattern in $Forbidden) {
            if ($file.Name -like $pattern) {
                throw "Forbidden Autodesk/system assembly in bundle: $($file.Name)"
            }
        }
    }

    if ($CertThumbprint) {
        Invoke-SignTool -Files @(
            (Join-Path $contentsDir 'AEC_Batch_Data_Haravester.dll'),
            (Join-Path $contentsDir 'AEC_Batch_Data_Haravester.Core.dll')
        ) -Thumbprint $CertThumbprint -TsUrl $TsUrl
    }
}

# ------------------------------------------------------------------ self-test
if ($SelfTest) {
    $failures = 0
    function Assert([bool] $condition, [string] $what) {
        if ($condition) { Write-Host "  ok    $what" }
        else { Write-Host "  FAIL  $what" -ForegroundColor Red; $script:failures++ }
    }

    $scratch = Join-Path $env:TEMP ('aec-bundle-test-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    try {
        $mockBin = Join-Path $scratch 'bin'
        $mockBundle = Join-Path $scratch 'AEC_Batch_Data_Haravester.bundle'
        [void][System.IO.Directory]::CreateDirectory($mockBin)
        [System.IO.File]::WriteAllBytes((Join-Path $mockBin 'AEC_Batch_Data_Haravester.dll'), @(0x4D, 0x5A))
        [System.IO.File]::WriteAllBytes((Join-Path $mockBin 'AEC_Batch_Data_Haravester.Core.dll'), @(0x4D, 0x5A))

        $expectedVer = Get-ProjectVersion (Join-Path $Root 'AEC_Batch_Data_Haravester.Core\AEC_Batch_Data_Haravester.Core.csproj')
        Build-BundlePackage -SourceRoot $Root -PluginBinDir $mockBin -BundleRoot $mockBundle `
            -ExpectedVersion $expectedVer -CertThumbprint '' -TsUrl '' -Forbidden $ForbiddenPatterns

        Assert (Test-Path -LiteralPath (Join-Path $mockBundle 'PackageContents.xml') -PathType Leaf) 'PackageContents.xml packaged'
        Assert (Test-Path -LiteralPath (Join-Path $mockBundle 'Contents\2026\AEC_Batch_Data_Haravester.dll') -PathType Leaf) 'plug-in DLL packaged'
        Assert (Test-Path -LiteralPath (Join-Path $mockBundle 'Contents\2026\AEC_Batch_Data_Haravester.Core.dll') -PathType Leaf) 'Core DLL packaged'
        Assert (Test-Path -LiteralPath (Join-Path $mockBundle 'harvest.config.example.json') -PathType Leaf) 'config example packaged'

        $xmlTest = New-Object System.Xml.XmlDocument
        $xmlTest.Load((Join-Path $mockBundle 'PackageContents.xml'))
        Assert ($xmlTest.ApplicationPackage.GetAttribute('AppVersion') -eq $expectedVer) "AppVersion matches $expectedVer"

        $mismatchCaught = $false
        try {
            Build-BundlePackage -SourceRoot $Root -PluginBinDir $mockBin -BundleRoot $mockBundle `
                -ExpectedVersion '9.9.9' -CertThumbprint '' -TsUrl '' -Forbidden $ForbiddenPatterns
        }
        catch {
            $mismatchCaught = $true
        }
        Assert $mismatchCaught 'version mismatch is rejected'
    }
    finally {
        Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue
    }

    Write-Host ''
    if ($failures -gt 0) { Write-Host "[FAIL] $failures bundle rule(s) broken"; exit 1 }
    Write-Host '[OK] bundle packaging rules hold'
    exit 0
}

# ------------------------------------------------------------------ package
$coreVer = Get-ProjectVersion (Join-Path $Root 'AEC_Batch_Data_Haravester.Core\AEC_Batch_Data_Haravester.Core.csproj')
$pluginVer = Get-ProjectVersion (Join-Path $Root 'AEC_Batch_Data_Haravester\AEC_Batch_Data_Haravester.csproj')
if ($coreVer -ne $pluginVer) {
    Write-Host "[FAIL] Version mismatch: Core=$coreVer, Plugin=$pluginVer" -ForegroundColor Red
    exit 1
}

$binDir = Join-Path $Root ("AEC_Batch_Data_Haravester\bin\$Configuration\net10.0-windows")
if (-not $OutputDir) {
    $OutputDir = Join-Path $Root 'dist\AEC_Batch_Data_Haravester.bundle'
}
else {
    $OutputDir = [System.IO.Path]::GetFullPath($OutputDir)
}

Build-BundlePackage -SourceRoot $Root -PluginBinDir $binDir -BundleRoot $OutputDir `
    -ExpectedVersion $coreVer -CertThumbprint $SignCertThumbprint -TsUrl $TimestampUrl -Forbidden $ForbiddenPatterns

Write-Host "[OK] Bundle created at $OutputDir (version $coreVer)"
exit 0
