<#
    build-docs-index.ps1
    --------------------
    Downloads the official Autodesk ObjectARX 2026 (ENU) table of contents and
    generates a local, greppable index of the documentation set.

    Source: https://help.autodesk.com/view/OARX/2026/ENU/
            https://help.autodesk.com/view/OARX/2026/ENU/data/toctree.json

    Outputs (docs/autocad-2026/):
      objectarx-toc.csv              - every page, flat (searchable)
      managed-net-dev-guide.md       - Managed .NET Developer's Guide tree
      objectarx-dev-guide.md         - ObjectARX (C++) Developer's Guide tree
      managed-net-reference-index.md - .NET namespaces -> types
      namespaces.csv                 - namespace inventory
#>
[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9_-]+$')]
    [string]$Lang    = 'ENU',
    [ValidatePattern('^[0-9]+$')]
    [string]$Version = '2026',
    [string]$OutDir  = '',
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

function Write-Utf8NoBom([string]$path, [string]$text) {
    $temp = $path + '.' + [guid]::NewGuid().ToString('N').Substring(0, 8) + '.tmp'
    try {
        [System.IO.File]::WriteAllText($temp, $text, $utf8NoBom)
        if ([System.IO.File]::Exists($path)) {
            [System.IO.File]::Replace($temp, $path, [NullString]::Value)
        }
        else {
            [System.IO.File]::Move($temp, $path)
        }
    }
    finally {
        if ([System.IO.File]::Exists($temp)) {
            Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue
        }
    }
}

$scriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
if (-not $OutDir) { $OutDir = Join-Path $scriptDir '..\docs\autocad-2026' }
$OutDir = [System.IO.Path]::GetFullPath($OutDir)

$baseUrl = "https://help.autodesk.com/view/OARX/$Version/$Lang"
$tocUrl  = "$baseUrl/data/toctree.json"

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$rawPath = Join-Path $OutDir '_toctree.raw.json'

function Get-TocRaw([bool]$forceDownload) {
    if ($forceDownload -or -not (Test-Path -LiteralPath $rawPath -PathType Leaf)) {
        $tmpRaw = $rawPath + '.tmp'
        Write-Host "Downloading $tocUrl ..."
        Invoke-WebRequest -Uri $tocUrl -OutFile $tmpRaw -UseBasicParsing -TimeoutSec 60
        $null = [System.IO.File]::ReadAllText($tmpRaw) | ConvertFrom-Json
        if ([System.IO.File]::Exists($rawPath)) {
            [System.IO.File]::Replace($tmpRaw, $rawPath, [NullString]::Value)
        }
        else {
            [System.IO.File]::Move($tmpRaw, $rawPath)
        }
    }
    Write-Host ("TOC size: {0:n0} bytes" -f (Get-Item -LiteralPath $rawPath).Length)
    return ([System.IO.File]::ReadAllText($rawPath) | ConvertFrom-Json)
}

try {
    $toc = Get-TocRaw ([bool]$Force)
}
catch {
    if (-not $Force) {
        Write-Host "[WARN] Cached TOC failed to parse ($($_.Exception.Message)); re-downloading..."
        $toc = Get-TocRaw $true
    }
    else {
        throw
    }
}

# --- helpers ---------------------------------------------------------------
function Get-ViewerUrl([object]$Node) {
    $idProp = $Node.PSObject.Properties['id']
    if ($idProp -and $idProp.Value) { return "$baseUrl/?guid=$($idProp.Value)" }
    $lnProp = $Node.PSObject.Properties['ln']
    if ($lnProp -and $lnProp.Value) { return "https://help.autodesk.com$($lnProp.Value)" }
    return $baseUrl
}

function Get-PageCount([object]$Node) {
    $chProp = $Node.PSObject.Properties['children']
    if (-not $chProp -or -not $chProp.Value) { return 0 }
    $n = 0
    foreach ($c in $chProp.Value) { $n += 1 + (Get-PageCount $c) }
    return $n
}

function New-TreeMarkdown {
    param(
        [object[]]$Roots,
        [string]$Header,
        [string]$Path,
        [int]$MaxDepth = 99
    )

    $script:sb = [System.Text.StringBuilder]::new()
    function Add-Node([object]$n, [int]$depth, [int]$maxDepth) {
        $pad   = '    ' * $depth
        $ttlProp = $n.PSObject.Properties['ttl']
        $title = if ($ttlProp -and $ttlProp.Value) { $ttlProp.Value } else { '(untitled)' }
        $url   = Get-ViewerUrl $n
        $pages = Get-PageCount $n
        $note  = if ($pages -gt 0 -and $depth -le 1) { "  _($pages pages)_" } else { '' }
        [void]$script:sb.AppendLine("$pad- [$title]($url)$note")
        $chProp = $n.PSObject.Properties['children']
        if ($chProp -and $chProp.Value -and $depth -lt $maxDepth) {
            foreach ($c in $chProp.Value) { Add-Node $c ($depth + 1) $maxDepth }
        }
    }

    [void]$script:sb.AppendLine($Header)
    foreach ($r in $Roots) { Add-Node $r 0 $MaxDepth }
    [void]$script:sb.AppendLine()
    [void]$script:sb.AppendLine("_Generated $(Get-Date -Format 'yyyy-MM-dd HH:mm') from $tocUrl._")

    $text = $script:sb.ToString()
    Write-Utf8NoBom $Path $text
    $lineCount = ($text.TrimEnd("`r", "`n") -split "`r?`n").Count
    Write-Host ("  -> {0} ({1:n0} lines)" -f (Split-Path $Path -Leaf), $lineCount)
}

# --- locate the ObjectARX book --------------------------------------------
$book = @($toc.books | Where-Object { $_.id -eq 'OARX-Header_id' }) | Select-Object -First 1
if (-not $book) { throw 'ObjectARX book not found in TOC.' }

$netDev   = @($book.children | Where-Object { $_.ttl -like '*Managed .NET Developer*' }) | Select-Object -First 1
$devGuide = @($book.children | Where-Object { $_.ttl -like 'ObjectARX: Developer*' }) | Select-Object -First 1
$netRef   = @($book.children | Where-Object { $_.ttl -like '*Managed .NET Reference*' }) | Select-Object -First 1

# --- 1. flat CSV of everything -------------------------------------------
Write-Host 'Building flat CSV index...'
$rows = [System.Collections.Generic.List[object]]::new()
function Add-Rows([object]$n, [int]$depth, [string]$parent, [string]$chapter) {
    $ttlProp = $n.PSObject.Properties['ttl']
    $idProp = $n.PSObject.Properties['id']
    $lnProp = $n.PSObject.Properties['ln']
    $chProp = $n.PSObject.Properties['children']
    $title = if ($ttlProp -and $ttlProp.Value) { $ttlProp.Value } else { '(untitled)' }
    $rows.Add([pscustomobject]@{
        Book   = $chapter
        Depth  = $depth
        Title  = $title
        Id     = if ($idProp) { $idProp.Value } else { $null }
        Url    = (Get-ViewerUrl $n)
        Source = if ($lnProp) { $lnProp.Value } else { $null }
        Parent = $parent
    })
    if ($chProp -and $chProp.Value) { foreach ($c in $chProp.Value) { Add-Rows $c ($depth + 1) $title $chapter } }
}
foreach ($c in $book.children) {
    $ttlProp = $c.PSObject.Properties['ttl']
    $chapterName = if ($ttlProp -and $ttlProp.Value) { $ttlProp.Value } else { '(untitled)' }
    Add-Rows $c 0 '' $chapterName
}
$tocCsvText = ($rows | ConvertTo-Csv -NoTypeInformation) -join "`r`n"
if ($tocCsvText.Length -gt 0) { $tocCsvText += "`r`n" }
Write-Utf8NoBom (Join-Path $OutDir 'objectarx-toc.csv') $tocCsvText
Write-Host ("  -> objectarx-toc.csv ({0:n0} rows)" -f $rows.Count)

# --- 2. Managed .NET Developer's Guide -----------------------------------
if ($netDev) {
    $header = @(
        "# Managed .NET Developer's Guide (AutoCAD $Version)"
        ''
        "Source: $baseUrl/?guid=GUID-C3F3C736-40CF-44A0-9210-55F6A939B6F2"
        ''
        'Auto-generated outline of every page in the Managed .NET Developer''s Guide.'
        ''
    ) -join "`r`n"
    New-TreeMarkdown -Roots $netDev.children -Header $header -Path (Join-Path $OutDir 'managed-net-dev-guide.md') -MaxDepth 4
}

# --- 3. ObjectARX (C++) Developer's Guide --------------------------------
if ($devGuide) {
    $header = @(
        "# ObjectARX Developer's Guide (C++, AutoCAD $Version)"
        ''
        "Source: $baseUrl/?guid=GUID-265AADB3-FB89-4D34-AA9D-6ADF70FF7D4B"
        ''
        'Auto-generated outline (2 levels) of the native ObjectARX Developer''s Guide.'
        ''
    ) -join "`r`n"
    New-TreeMarkdown -Roots $devGuide.children -Header $header -Path (Join-Path $OutDir 'objectarx-dev-guide.md') -MaxDepth 2
}

# --- 4. Managed .NET reference index (namespaces -> types) ----------------
if ($netRef) {
    Write-Host 'Building Managed .NET reference index...'
    $sb2 = [System.Text.StringBuilder]::new()
    [void]$sb2.AppendLine("# Managed .NET Reference Guide - Namespaces and Types (AutoCAD $Version)")
    [void]$sb2.AppendLine()
    [void]$sb2.AppendLine("Source: $baseUrl/?guid=OARX-ManagedRefGuide-ObjectARX_Reference_Guide")
    [void]$sb2.AppendLine()
    [void]$sb2.AppendLine('Every managed namespace with its top-level types. Use `objectarx-toc.csv` for members.')
    [void]$sb2.AppendLine()
    foreach ($ns in $netRef.children) {
        if ($ns.ttl -notlike '*Namespace*') { continue }
        $nsChildren = $ns.PSObject.Properties['children']
        $types = if ($nsChildren -and $nsChildren.Value) { @($nsChildren.Value).Count } else { 0 }
        [void]$sb2.AppendLine("## [$($ns.ttl)]($(Get-ViewerUrl $ns))")
        [void]$sb2.AppendLine()
        [void]$sb2.AppendLine("_$(Get-PageCount $ns) pages, $types top-level types._")
        [void]$sb2.AppendLine()
        if ($nsChildren -and $nsChildren.Value) {
            foreach ($t in $nsChildren.Value) {
                [void]$sb2.AppendLine("- [$($t.ttl)]($(Get-ViewerUrl $t))")
            }
        }
        [void]$sb2.AppendLine()
    }
    Write-Utf8NoBom (Join-Path $OutDir 'managed-net-reference-index.md') $sb2.ToString()
    Write-Host '  -> managed-net-reference-index.md'
}

# --- 5. namespace inventory ---------------------------------------------
Write-Host 'Building namespace inventory...'
$inv = [System.Collections.Generic.List[object]]::new()
if ($netRef -and $netRef.children) {
    foreach ($c in $netRef.children) {
        if ($c.ttl -like '*Namespace*') {
            $chProp = $c.PSObject.Properties['children']
            $inv.Add([pscustomobject]@{
                Namespace = ($c.ttl -replace '\s+Namespace$', '')
                Pages     = (1 + (Get-PageCount $c))
                TopLevel  = if ($chProp -and $chProp.Value) { @($chProp.Value).Count } else { 0 }
                Url       = (Get-ViewerUrl $c)
            })
        }
    }
}
$invCsvText = ($inv | Sort-Object Pages -Descending | ConvertTo-Csv -NoTypeInformation) -join "`r`n"
if ($invCsvText.Length -gt 0) { $invCsvText += "`r`n" }
Write-Utf8NoBom (Join-Path $OutDir 'namespaces.csv') $invCsvText
Write-Host ("  -> namespaces.csv ({0} namespaces)" -f $inv.Count)

Write-Host ''
Write-Host 'Done. Outputs in:' $OutDir
