<#
.SYNOPSIS
    轻量便携打包：框架依赖版 ZIP（不含 .NET 运行时）。

.DESCRIPTION
    与 package-windows.ps1（完整安装器）的区别：
    - 仅按本机架构打包（默认 auto 检测）
    - 框架依赖发布，产物不含 .NET 运行时（目标机需 .NET Desktop Runtime 10）
    - 无 WiX / 无 .NET 8 运行时依赖，构建只需 .NET 10 SDK
    - 内核（Xray/sing-box）与地理规则优先复用 .v2rayn-windows-build\core-<arch> 缓存，
      缓存缺失或无效时才回退到 GitHub 官方 Release 下载
    - 产物为 ZIP，解压即用

.NOTES
    必须使用 pwsh (PowerShell 7+) 运行。产物含中文 README，脚本为 UTF-8（无 BOM）。

.EXAMPLE
    pwsh -NoProfile -File .\scripts\package-windows-portable.ps1
.EXAMPLE
    pwsh -NoProfile -File .\scripts\package-windows-portable.ps1 -RefreshCore
#>
[CmdletBinding()]
param(
    [ValidateSet('auto', 'x64', 'x86', 'arm64')]
    [string]$Arch = 'auto',
    [ValidateSet('wpf', 'desktop')]
    [string]$Flavor = 'wpf',
    [string]$Version,
    [string]$Output = 'dist',
    # 强制重新从 GitHub 下载内核与规则（忽略本地缓存）
    [switch]$RefreshCore
)

if ($PSVersionTable.PSVersion.Major -lt 7) {
    throw '此脚本需要 pwsh (PowerShell 7+) 运行（Windows PowerShell 5.1 会因编码问题解析失败）。'
}
if (-not $IsWindows) {
    throw '此脚本仅支持 Windows。'
}

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$script:Stage = 'Initialization'
trap {
    [Console]::Error.WriteLine("v2rayN portable packaging failed: $script:Stage")
    [Console]::Error.WriteLine($_.Exception.ToString())
    if ($_.ScriptStackTrace) { [Console]::Error.WriteLine($_.ScriptStackTrace) }
    break
}

function Run {
    param([string]$Exe, [string[]]$Arguments)
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw ('Command failed ({0}): {1} {2}' -f $LASTEXITCODE, $Exe, ($Arguments -join ' '))
    }
}

function Get-Machine([string]$File) {
    if (-not [System.IO.File]::Exists($File)) { throw "Missing executable: $File" }
    $stream = [System.IO.File]::OpenRead($File)
    try {
        $reader = [System.IO.BinaryReader]::new($stream)
        try {
            if ($reader.ReadUInt16() -ne 0x5A4D) { throw "Not a PE file: $File" }
            $stream.Position = 0x3C
            $offset = $reader.ReadInt32()
            if ($offset -lt 64 -or $offset -gt $stream.Length - 6) { throw "Invalid PE offset: $File" }
            $stream.Position = $offset
            if ($reader.ReadUInt32() -ne 0x4550) { throw "Invalid PE signature: $File" }
            return $reader.ReadUInt16()
        } finally { $reader.Dispose() }
    } finally { $stream.Dispose() }
}

function Assert-Machine([string]$File, [int]$Expected) {
    $actual = Get-Machine $File
    if ($actual -ne $Expected) {
        throw ('PE architecture mismatch: {0}, expected 0x{1:X4}, got 0x{2:X4}' -f $File, $Expected, $actual)
    }
}

function Download-File([string]$Url, [string]$Destination) {
    $headers = @{ 'User-Agent' = 'v2rayN-windows-packager'; 'Accept' = 'application/octet-stream' }
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        try {
            Invoke-WebRequest -Uri $Url -Headers $headers -MaximumRedirection 10 -OutFile $Destination -ErrorAction Stop
            if (-not (Test-Path -LiteralPath $Destination -PathType Leaf) -or (Get-Item -LiteralPath $Destination).Length -eq 0) {
                throw "Empty download: $Url"
            }
            return
        } catch {
            if ($attempt -eq 3) { throw }
            Start-Sleep -Seconds (2 * $attempt)
        }
    }
}

function Get-OfficialRelease([string]$Repository, [string]$Ref) {
    if ($Repository -notin @('XTLS/Xray-core', 'SagerNet/sing-box')) {
        throw "Unsupported upstream core repository: $Repository"
    }
    $headers = @{ 'User-Agent' = 'v2rayN-source-packager'; 'Accept' = 'application/vnd.github+json'; 'X-GitHub-Api-Version' = '2022-11-28' }
    if (-not [string]::IsNullOrWhiteSpace($env:GH_TOKEN)) {
        $headers['Authorization'] = "Bearer $env:GH_TOKEN"
    }
    $path = if ([string]::IsNullOrWhiteSpace($Ref)) {
        'releases/latest'
    } else {
        if ($Ref -notmatch '^v?[0-9][A-Za-z0-9._-]{0,100}$') { throw "Invalid core release tag: $Ref" }
        'releases/tags/' + [uri]::EscapeDataString($Ref)
    }
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repository/$path" -Headers $headers
    if (-not $release.tag_name -or -not $release.assets) {
        throw "No usable release assets returned by $Repository ($path)"
    }
    return $release
}

function Download-OfficialCore([object]$Release, [string]$Repository, [string]$AssetName, [string]$ExecutableName, [string]$Destination, [int]$Machine, [string[]]$ExtraFiles, [string]$Scratch) {
    $assetList = @($Release.assets | Where-Object { $_.name -ceq $AssetName })
    if ($assetList.Count -ne 1) {
        throw ("Expected exactly one official {0} asset {1} in release {2}; found {3}. Architecture substitution is forbidden." -f $Repository, $AssetName, $Release.tag_name, $assetList.Count)
    }
    $asset = $assetList[0]
    if (-not $asset.browser_download_url -or $asset.browser_download_url -notlike "https://github.com/$Repository/releases/download/*") {
        throw "Unexpected official download URL: $($asset.browser_download_url)"
    }
    $archive = Join-Path $Scratch $AssetName
    $unpack = Join-Path $Scratch ('unpacked-' + $ExecutableName.Replace('.exe', ''))
    New-Item -ItemType Directory -Force -Path $Scratch, $Destination | Out-Null
    if (Test-Path -LiteralPath $unpack) { Remove-Item -LiteralPath $unpack -Recurse -Force }
    Download-File ([string]$asset.browser_download_url) $archive
    if ($asset.digest -and ([string]$asset.digest) -match '^sha256:([A-Fa-f0-9]{64})$') {
        $expected = $Matches[1]
        $actual = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
        if ($actual -ine $expected) { throw "Release asset SHA256 mismatch: $AssetName" }
    }
    Expand-Archive -LiteralPath $archive -DestinationPath $unpack
    $main = @(Get-ChildItem -LiteralPath $unpack -File -Recurse -Filter $ExecutableName)
    if ($main.Count -ne 1) { throw "Expected one $ExecutableName in $AssetName; found $($main.Count)" }
    $destExe = Join-Path $Destination $ExecutableName
    Copy-Item -LiteralPath $main[0].FullName -Destination $destExe -Force
    Assert-Machine $destExe $Machine
    foreach ($extra in $ExtraFiles) {
        $found = @(Get-ChildItem -LiteralPath $unpack -File -Recurse -Filter $extra)
        if ($found.Count -gt 1) { throw "Ambiguous optional dependency $extra in $AssetName" }
        if ($found.Count -eq 1) {
            $dest = Join-Path $Destination $extra
            Copy-Item -LiteralPath $found[0].FullName -Destination $dest -Force
            if ($extra.EndsWith('.dll', [System.StringComparison]::OrdinalIgnoreCase)) { Assert-Machine $dest $Machine }
        }
    }
    $license = @(Get-ChildItem -LiteralPath $unpack -Recurse -File | Where-Object { $_.Name -match '^(LICENSE|COPYING)(\..+)?$' } | Select-Object -First 1)
    if ($license.Count -eq 1) {
        Copy-Item -LiteralPath $license[0].FullName -Destination (Join-Path $Destination 'LICENSE.txt') -Force
    }
    Write-Host ("Downloaded official {0} {1}: {2}; verified PE 0x{3:X4}" -f $Repository, $Release.tag_name, $AssetName, $Machine)
}

function Download-RuleAssets([string]$Target) {
    $srss = Join-Path $Target 'srss'
    New-Item -ItemType Directory -Force -Path $Target, $srss | Out-Null
    $rules = [ordered]@{
        'geosite.dat' = 'https://github.com/Loyalsoldier/V2ray-rules-dat/releases/latest/download/geosite.dat'
        'geoip.dat' = 'https://github.com/Loyalsoldier/V2ray-rules-dat/releases/latest/download/geoip.dat'
        'geoip-only-cn-private.dat' = 'https://raw.githubusercontent.com/Loyalsoldier/geoip/release/geoip-only-cn-private.dat'
        'Country.mmdb' = 'https://raw.githubusercontent.com/Loyalsoldier/geoip/release/Country.mmdb'
        'geoip.metadb' = 'https://github.com/MetaCubeX/meta-rules-dat/releases/latest/download/geoip.metadb'
    }
    foreach ($fileName in $rules.Keys) { Download-File $rules[$fileName] (Join-Path $Target $fileName) }
    foreach ($f in @('geoip-private.srs', 'geoip-cn.srs', 'geoip-facebook.srs', 'geoip-fastly.srs', 'geoip-google.srs', 'geoip-netflix.srs', 'geoip-telegram.srs', 'geoip-twitter.srs')) {
        Download-File "https://raw.githubusercontent.com/2dust/sing-box-rules/refs/heads/rule-set-geoip/$f" (Join-Path $srss $f)
    }
    foreach ($f in @('geosite-cn.srs', 'geosite-gfw.srs', 'geosite-google.srs', 'geosite-greatfire.srs', 'geosite-geolocation-cn.srs', 'geosite-category-ads-all.srs', 'geosite-private.srs')) {
        Download-File "https://raw.githubusercontent.com/2dust/sing-box-rules/refs/heads/rule-set-geosite/$f" (Join-Path $srss $f)
    }
}

function Test-CoreCache([string]$CacheDir, [int]$Machine) {
    foreach ($exe in @((Join-Path $CacheDir 'xray\xray.exe'), (Join-Path $CacheDir 'sing_box\sing-box.exe'))) {
        if (-not (Test-Path -LiteralPath $exe)) { return $false }
        try { Assert-Machine $exe $Machine } catch { return $false }
    }
    foreach ($f in @('geoip.dat', 'geosite.dat', 'geoip-only-cn-private.dat', 'Country.mmdb', 'geoip.metadb')) {
        if (-not (Test-Path -LiteralPath (Join-Path $CacheDir $f))) { return $false }
    }
    $srss = Join-Path $CacheDir 'srss'
    if (-not (Test-Path -LiteralPath $srss)) { return $false }
    $srsCount = @(Get-ChildItem -LiteralPath $srss -Filter '*.srs' -File -ErrorAction SilentlyContinue).Count
    return ($srsCount -ge 15)
}

$script:Stage = 'Repository checks'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$propsFile = Join-Path $root 'v2rayN\Directory.Build.props'
if (-not (Test-Path $propsFile)) { throw "Cannot find $propsFile. Put this script in the repository's scripts directory." }
if (-not (Test-Path (Join-Path $root 'LICENSE'))) { throw 'Missing GPL-3.0 LICENSE at the repository root.' }

if (-not $Version) {
    $props = Get-Content -LiteralPath $propsFile -Raw
    $m = [regex]::Match($props, '<Version>\s*(\d+\.\d+\.\d+)\s*</Version>')
    if (-not $m.Success) { throw 'Cannot detect v2rayN version from Directory.Build.props. Use -Version.' }
    $Version = $m.Groups[1].Value
}
if ($Version -notmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$') { throw "Version must be X.Y.Z (got $Version)" }

$script:Stage = 'Checking build tools'
if (-not (Get-Command 'dotnet' -ErrorAction SilentlyContinue)) { throw 'Required build tool not found: dotnet' }
$sdk = @(& dotnet --list-sdks)
if ($LASTEXITCODE -ne 0 -or -not ($sdk -match '^10\.')) { throw '.NET 10 SDK is required.' }

$script:Stage = 'Resolving target architecture'
if ($Arch -eq 'auto') {
    # PROCESSOR_ARCHITEW6432 处理 32 位进程跑在 64 位系统上的情况
    $raw = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
    $Arch = switch ($raw) {
        'AMD64' { 'x64' }
        'ARM64' { 'arm64' }
        'x86' { 'x86' }
        default { throw "Cannot detect local CPU architecture: $raw" }
    }
}
$archMap = @{
    x64 = @{ Rid = 'win-x64'; Machine = 0x8664; Suffix = '64' }
    x86 = @{ Rid = 'win-x86'; Machine = 0x014c; Suffix = '86' }
    arm64 = @{ Rid = 'win-arm64'; Machine = 0xaa64; Suffix = 'arm64' }
}
$map = $archMap[$Arch]
Write-Host "Target: $Flavor / $Arch ($($map.Rid)), version $Version"

$work = Join-Path $root '.v2rayn-windows-build'
$dist = if ([System.IO.Path]::IsPathRooted($Output)) { $Output } else { Join-Path $root $Output }
New-Item -ItemType Directory -Force -Path $work, $dist | Out-Null

# ---- 内核与规则（缓存优先） ----
$binSource = Join-Path $work "core-$Arch"
$script:Stage = "Preparing cores and rule assets for $Arch"
if ($RefreshCore) {
    Write-Host '-RefreshCore specified: re-downloading official cores and rules.'
    if (Test-Path -LiteralPath $binSource) { Remove-Item -LiteralPath $binSource -Recurse -Force }
}
if (Test-CoreCache $binSource $map.Machine) {
    Write-Host "Using cached cores and rules: $binSource"
} else {
    Write-Host 'Cache missing or invalid: downloading official cores and rules from GitHub.'
    if (Test-Path -LiteralPath $binSource) { Remove-Item -LiteralPath $binSource -Recurse -Force }
    $xrayDest = Join-Path $binSource 'xray'
    $singDest = Join-Path $binSource 'sing_box'
    New-Item -ItemType Directory -Force -Path $xrayDest, $singDest | Out-Null
    $coreScratch = Join-Path $work "downloads-$Arch"
    if (Test-Path -LiteralPath $coreScratch) { Remove-Item -LiteralPath $coreScratch -Recurse -Force }
    $xrayRelease = Get-OfficialRelease 'XTLS/Xray-core' $null
    $singRelease = Get-OfficialRelease 'SagerNet/sing-box' $null
    $singVersion = ([string]$singRelease.tag_name) -replace '^v', ''
    Write-Host "Official core releases: Xray $($xrayRelease.tag_name); sing-box $($singRelease.tag_name)"
    $xrayAsset = @{ x86 = 'Xray-windows-32.zip'; x64 = 'Xray-windows-64.zip'; arm64 = 'Xray-windows-arm64-v8a.zip' }[$Arch]
    $singSuffix = @{ x86 = '386'; x64 = 'amd64'; arm64 = 'arm64' }[$Arch]
    Download-OfficialCore $xrayRelease 'XTLS/Xray-core' $xrayAsset 'xray.exe' $xrayDest $map.Machine @('wintun.dll') (Join-Path $coreScratch 'xray')
    Download-OfficialCore $singRelease 'SagerNet/sing-box' "sing-box-$singVersion-windows-$singSuffix.zip" 'sing-box.exe' $singDest $map.Machine @('libcronet.dll') (Join-Path $coreScratch 'sing-box')
    Download-RuleAssets $binSource
}

# ---- 框架依赖发布 ----
$desktopSuffix = if ($Flavor -eq 'desktop') { '-desktop' } else { '' }
$stageName = "v2rayN-windows-$($map.Suffix)$desktopSuffix-portable"
$out = Join-Path $work $stageName
$script:Stage = "Publishing $Flavor $Arch (framework-dependent)"
if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force }
New-Item -ItemType Directory -Force -Path $out | Out-Null

$project = if ($Flavor -eq 'wpf') { 'v2rayN/v2rayN.Windows/v2rayN.Windows.csproj' } else { 'v2rayN/v2rayN.Desktop/v2rayN.Desktop.csproj' }

$originalLocation = Get-Location
try {
    Set-Location $root
    # 主程序（单文件来自 Directory.Build.props 的 Release 默认；显式关闭 SelfContained。
    # 注意：框架依赖单文件不支持 EnableCompressionInSingleFile（NETSDK1176），压缩交给外层 ZIP）
    Run 'dotnet' @(
        'publish', $project,
        '-c', 'Release',
        '-r', $map.Rid,
        '-p:SelfContained=false',
        '-p:EnableWindowsTargeting=true',
        '-o', $out
    )
    # 更新辅助工具（框架依赖下不支持 PublishTrimmed，NETSDK1102；单文件已足够小）
    Run 'dotnet' @(
        'publish', './v2rayN/AmazTool/AmazTool.csproj',
        '-c', 'Release',
        '-r', $map.Rid,
        '-p:SelfContained=false',
        '-p:EnableWindowsTargeting=true',
        '-o', $out
    )
    # CLI 控制工具（本次新增）
    Run 'dotnet' @(
        'publish', './v2rayN/v2rayn-cli/v2rayn-cli.csproj',
        '-c', 'Release',
        '-r', $map.Rid,
        '-p:SelfContained=false',
        '-p:EnableWindowsTargeting=true',
        '-o', $out
    )
    # 无人值守 daemon（v3：开机接管 / 登录 handoff，见 docs/cli-fork-spec.md §11）
    Run 'dotnet' @(
        'publish', './v2rayN/v2rayN.Daemon/v2rayN.Daemon.csproj',
        '-c', 'Release',
        '-r', $map.Rid,
        '-p:SelfContained=false',
        '-p:EnableWindowsTargeting=true',
        '-o', $out
    )
} finally { Set-Location $originalLocation }

$script:Stage = 'Validating publish output'
foreach ($exe in @('v2rayN.exe', 'AmazTool.exe', 'v2rayn-cli.exe', 'v2rayN.Daemon.exe')) {
    $p = Join-Path $out $exe
    if (-not (Test-Path -LiteralPath $p)) { throw "Publish output missing: $p" }
    Assert-Machine $p $map.Machine
}

# ---- 组装 ----
$script:Stage = 'Assembling portable layout'
$binDest = Join-Path $out 'bin'
New-Item -ItemType Directory -Force -Path $binDest | Out-Null
Copy-Item -Path (Join-Path $binSource '*') -Destination $binDest -Recurse -Force
foreach ($core in @('xray\xray.exe', 'sing_box\sing-box.exe')) {
    $corePath = Join-Path $binDest $core
    if (-not (Test-Path -LiteralPath $corePath)) { throw "Required native core missing: $corePath" }
    Assert-Machine $corePath $map.Machine
}
Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination (Join-Path $out 'LICENSE.txt') -Force

$readmePath = Join-Path $out 'README.txt'
$readmeText = @"
v2rayN Windows 便携版（框架依赖版，$Flavor / $Arch） 版本 $Version
============================================================

本包不包含 .NET 运行时。运行前请先安装：
  .NET Desktop Runtime 10.0 ($Arch)
  https://dotnet.microsoft.com/download/dotnet/10.0

安装运行时后，直接运行 v2rayN.exe。

命令行工具：
  v2rayn-cli.exe --help
  需在 GUI (v2rayN.exe) 运行时使用；退出码 3 表示 GUI 未启动。

无人值守 daemon（可选）：
  v2rayn-cli.exe daemon enable   # 管理员：注册开机接管（SYSTEM）+ 登录 handoff 计划任务
  v2rayn-cli.exe daemon status   # 查看任务/宿主/exe 状态
  重启后 daemon 先行接管代理与 Local API；用户登录后 handoff 自动拉起 GUI。
  详见 docs/cli-fork-spec.md §11。

内核说明：
  bin\xray\      Xray-core 官方二进制
  bin\sing_box\  sing-box 官方二进制
  bin\           地理规则数据（geoip/geosite 等）
  bin\srss\      sing-box rule-set
"@
[System.IO.File]::WriteAllText($readmePath, $readmeText, [System.Text.UTF8Encoding]::new($false))

# ---- 压缩 ----
$script:Stage = 'Compressing portable package'
$zip = Join-Path $dist "$stageName.zip"
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
Compress-Archive -LiteralPath $out -DestinationPath $zip -CompressionLevel Optimal

$zipSize = [Math]::Round((Get-Item -LiteralPath $zip).Length / 1MB, 1)
$outSize = [Math]::Round(((Get-ChildItem -LiteralPath $out -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB, 1)
Write-Host ''
Write-Host "Created: $zip ($zipSize MB compressed, $outSize MB extracted)"
Write-Host "Runtime requirement: .NET Desktop Runtime 10.0 ($Arch) on the target machine."
