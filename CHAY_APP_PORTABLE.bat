@echo off
setlocal DisableDelayedExpansion
title ControlPhone Portable
set "CP_LAUNCHER=%~f0"
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -Command "$ErrorActionPreference='Stop'; $s=[IO.File]::ReadAllText($env:CP_LAUNCHER); $p=($s -split '(?m)^:POWERSHELL_PAYLOAD\r?$',2)[1]; & ([ScriptBlock]::Create($p))"
set "CP_RC=%ERRORLEVEL%"
if not "%CP_RC%"=="0" (
    echo.
    echo ControlPhone could not start. See vendor\launcher.log for details.
    pause
)
exit /b %CP_RC%

:POWERSHELL_PAYLOAD
# Self-contained launcher for Windows 10/11 x64, PowerShell 5.1+.
# No global software installation, administrator rights, or Node.js required.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = Split-Path -Parent $env:CP_LAUNCHER
Set-Location -LiteralPath $root
$vendor = Join-Path $root 'vendor'
$dist = Join-Path $root 'dist'
$out = Join-Path $dist 'ControlPhone'
$exe = Join-Path $out 'ControlPhone.exe'
$projectDir = Join-Path $root 'native\ControlPhone'
$project = Join-Path $projectDir 'ControlPhone.csproj'
$setup = Join-Path $root 'tools\setup.js'
$stamp = Join-Path $out '.portable-build.json'
$log = Join-Path $vendor 'launcher.log'
$stage = $null
$backup = $null
$mutex = $null
$locked = $false
$transcript = $false
$rc = 0

function Step([string]$Message) { Write-Host "[ControlPhone] $Message" }
function Ensure-Dir([string]$Path) {
    [void](New-Item -ItemType Directory -Path $Path -Force)
}
function Test-NonemptyFile([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $false }
    return ((Get-Item -LiteralPath $Path).Length -gt 0)
}
function Get-TextHash([string]$Value) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        return ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($Value)))).Replace('-','')
    } finally { $sha.Dispose() }
}
function Get-Relative([string]$Base, [string]$Path) {
    return $Path.Substring($Base.Length).TrimStart([char]'\',[char]'/')
}
function Get-SourceFingerprint {
    # Only inputs to the native build; do not count generated bin/obj files.
    $files = @(
        Get-ChildItem -LiteralPath $projectDir -Recurse -File |
            Where-Object { (Get-Relative $projectDir $_.FullName) -notmatch '(^|[\\/])(bin|obj|\.vs)([\\/]|$)' -and $_.Name -notlike '*.user' }
        Get-ChildItem -LiteralPath (Join-Path $root 'public\js\lang') -File -Filter '*.js'
        Get-Item -LiteralPath $setup
        Get-Item -LiteralPath (Join-Path $root 'native\keyboard\ControlPhoneKeyboard.apk')
        Get-Item -LiteralPath (Join-Path $root 'native\recovery\cprec-arm')
        Get-Item -LiteralPath (Join-Path $root 'native\recovery\cprec-arm64')
        foreach ($dir in @($root, (Join-Path $root 'native'))) {
            foreach ($name in @('Directory.Build.props','Directory.Build.targets','Directory.Packages.props','NuGet.Config','nuget.config','global.json')) {
                $path = Join-Path $dir $name
                if (Test-Path -LiteralPath $path -PathType Leaf) { Get-Item -LiteralPath $path }
            }
        }
    )
    $lines = @(
        $files | Sort-Object FullName -Unique | ForEach-Object {
            $rel = Get-Relative $root $_.FullName
            $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
            "$rel|$hash"
        }
    )
    return (Get-TextHash ("portable-build-v1" + [Environment]::NewLine + ($lines -join [Environment]::NewLine)))
}
function Test-BuiltApp([string]$Fingerprint) {
    if (-not (Test-NonemptyFile $exe) -or -not (Test-NonemptyFile $stamp)) { return $false }
    try {
        $m = Get-Content -LiteralPath $stamp -Raw | ConvertFrom-Json
        if ($m.schema -ne 1 -or $m.source -ne $Fingerprint -or @($m.files).Count -lt 10) { return $false }
        foreach ($f in $m.files) {
            if ([IO.Path]::IsPathRooted($f.path) -or $f.path -match '(^|[\\/])\.\.([\\/]|$)') { return $false }
            $p = Join-Path $out $f.path
            if (-not (Test-Path -LiteralPath $p -PathType Leaf)) { return $false }
            if ((Get-Item -LiteralPath $p).Length -ne [long]$f.size) { return $false }
        }
        return $true
    } catch { return $false }
}
function Get-Download([string]$Url, [string]$Zip, [string]$Hash, [string]$Algorithm) {
    if ($Url -notmatch '^https://') { throw 'Refusing a non-HTTPS download.' }
    Step "Downloading $Url"
    $part = "$Zip.part"
    try {
        if (Test-Path -LiteralPath $part) { Remove-Item -LiteralPath $part -Force }
        $curl = Get-Command curl.exe -ErrorAction SilentlyContinue
        if ($curl) {
            & $curl.Source -fL --retry 3 --connect-timeout 30 --output $part $Url
            if ($LASTEXITCODE -ne 0) { throw "Download failed (curl exit $LASTEXITCODE)." }
        } else {
            Invoke-WebRequest -UseBasicParsing -Uri $Url -OutFile $part
        }
        $actual = (Get-FileHash -LiteralPath $part -Algorithm $Algorithm).Hash
        if ($actual -ne $Hash) { throw "$Algorithm checksum mismatch; downloaded file rejected." }
        Move-Item -LiteralPath $part -Destination $Zip -Force
    } finally {
        if (Test-Path -LiteralPath $part) { Remove-Item -LiteralPath $part -Force }
    }
}
function Test-Scrcpy([string]$Dir) {
    foreach ($name in @('scrcpy-server','scrcpy.exe','adb.exe','AdbWinApi.dll','AdbWinUsbApi.dll','SDL3.dll','libusb-1.0.dll','scrcpy.png','disconnected.png','LICENSE.txt')) {
        if (-not (Test-NonemptyFile (Join-Path $Dir $name))) { return $false }
    }
    foreach ($pattern in @('avcodec-*.dll','avutil-*.dll','swresample-*.dll','avformat-*.dll')) {
        $matches = @(Get-ChildItem -LiteralPath $Dir -Filter $pattern -File -ErrorAction SilentlyContinue | Where-Object Length -gt 0)
        if ($matches.Count -eq 0) { return $false }
    }
    return $true
}
function Ensure-Scrcpy {
    # Use the upstream setup.js as the source of truth for protocol version and checksum.
    $js = Get-Content -LiteralPath $setup -Raw
    $v = [regex]::Match($js, "const\s+VERSION\s*=\s*'(?<v>v[0-9.]+)'")
    $h = [regex]::Match($js, "const\s+SHA256\s*=\s*'(?<h>[a-fA-F0-9]{64})'")
    if (-not $v.Success -or -not $h.Success) { throw 'Cannot read scrcpy version/checksum from tools/setup.js.' }
    $version = $v.Groups['v'].Value
    $name = "scrcpy-win64-$version"
    $target = Join-Path $vendor $name
    if (Test-Scrcpy $target) { Step "scrcpy $version is ready."; return }
    $zip = Join-Path $vendor "$name.zip"
    $tmp = Join-Path $vendor ('.scrcpy-' + [guid]::NewGuid().ToString('N'))
    try {
        Get-Download "https://github.com/Genymobile/scrcpy/releases/download/$version/$name.zip" $zip $h.Groups['h'].Value 'SHA256'
        Expand-Archive -LiteralPath $zip -DestinationPath $tmp -Force
        $new = Join-Path $tmp $name
        if (-not (Test-Scrcpy $new)) { throw 'scrcpy archive is missing required files.' }
        if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Recurse -Force }
        Move-Item -LiteralPath $new -Destination $target
    } finally {
        if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
        if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force }
    }
}
function Test-Sdk([string]$Dotnet, [int]$Major) {
    if (-not (Test-NonemptyFile $Dotnet)) { return $false }
    try {
        $versions = @(& $Dotnet --list-sdks 2>$null)
        if ($LASTEXITCODE -ne 0) { return $false }
        $hasSdk = @($versions | Where-Object { $_ -match '^(\d+)\.\d+\.\d+\s+\[' -and [int]$Matches[1] -ge $Major }).Count -gt 0
        if (-not $hasSdk) { return $false }
        $active = @(& $Dotnet --version 2>$null)
        return ($LASTEXITCODE -eq 0 -and @($active | Where-Object { $_ -match '^(\d+)\.\d+\.\d+' -and [int]$Matches[1] -ge $Major }).Count -gt 0)
    } catch { return $false }
}
function Ensure-Sdk {
    $xml = [xml](Get-Content -LiteralPath $project -Raw)
    $tfm = @($xml.Project.PropertyGroup | ForEach-Object { $_.TargetFramework } | Where-Object { $_ })[0]
    if ($tfm -notmatch '^net(\d+)\.(\d+)-windows') { throw "Unsupported target framework: $tfm" }
    $major = [int]$Matches[1]
    $channel = "$($Matches[1]).$($Matches[2])"
    $sdkDir = Join-Path $vendor "dotnet\$channel"
    $local = Join-Path $sdkDir 'dotnet.exe'
    if (Test-Sdk $local $major) { return $local }
    # Reuse an already-installed compatible x64 SDK, if available.
    $programFiles64 = $env:ProgramW6432
    if (-not $programFiles64) { $programFiles64 = $env:ProgramFiles }
    $global = Join-Path $programFiles64 'dotnet\dotnet.exe'
    if (Test-Sdk $global $major) { return $global }
    Step "Preparing portable .NET SDK $channel..."
    $meta = Invoke-RestMethod -Uri "https://builds.dotnet.microsoft.com/dotnet/release-metadata/$channel/releases.json"
    $latest = $meta.'latest-sdk'
    $asset = @(
        foreach ($release in $meta.releases) {
            foreach ($sdk in @($release.sdk) + @($release.sdks)) {
                if ($sdk -and $sdk.version -eq $latest) {
                    $sdk.files | Where-Object { $_.rid -eq 'win-x64' -and $_.name -eq 'dotnet-sdk-win-x64.zip' }
                }
            }
        }
    ) | Select-Object -First 1
    if (-not $asset -or $asset.hash -notmatch '^[a-fA-F0-9]{128}$') { throw 'No verified Windows x64 SDK ZIP in Microsoft release metadata.' }
    $zip = Join-Path $vendor "dotnet-sdk-$latest-win-x64.zip"
    $tmp = Join-Path $vendor ('.sdk-' + [guid]::NewGuid().ToString('N'))
    try {
        Get-Download $asset.url $zip $asset.hash 'SHA512'
        Expand-Archive -LiteralPath $zip -DestinationPath $tmp -Force
        if (-not (Test-Sdk (Join-Path $tmp 'dotnet.exe') $major)) { throw 'Portable .NET SDK did not pass the version check.' }
        Ensure-Dir (Split-Path -Parent $sdkDir)
        if (Test-Path -LiteralPath $sdkDir) { Remove-Item -LiteralPath $sdkDir -Recurse -Force }
        Move-Item -LiteralPath $tmp -Destination $sdkDir
        return $local
    } finally {
        if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
        if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force }
    }
}
function Test-AppRunning {
    foreach ($proc in @(Get-Process -Name ControlPhone -ErrorAction SilentlyContinue)) {
        try { if ($proc.Path -eq $exe) { return $true } } catch {}
    }
    return $false
}
function Start-ControlPhone {
    Step 'Opening ControlPhone...'
    Start-Process -FilePath $exe -WorkingDirectory $out
}

try {
    if (-not [Environment]::Is64BitOperatingSystem) { throw 'Windows x64 is required.' }
    if (-not (Test-NonemptyFile $project) -or -not (Test-NonemptyFile $setup)) { throw 'Place this launcher in the root of the complete Android_ControlPhone source repository.' }
    $mutex = [Threading.Mutex]::new($false, ('Local\ControlPhoneLauncher-' + (Get-TextHash $root.ToLowerInvariant()).Substring(0,24)))
    try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (-not $locked) { Step 'Another launcher is already running.'; exit 0 }
    if (Test-AppRunning) { Step 'ControlPhone is already running.'; exit 0 }
    Ensure-Dir $vendor
    Ensure-Dir $dist
    try { Start-Transcript -Path $log -Append | Out-Null; $transcript = $true } catch {}
    $fingerprint = Get-SourceFingerprint
    if (Test-BuiltApp $fingerprint) {
        Step 'Existing build is complete and up to date. No downloads or rebuild.'
        Start-ControlPhone
    } else {
        Step 'First launch, missing runtime files, or source changed.'
        # Use TLS 1.2+ on Windows PowerShell 5.1; no permanent system changes.
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        $env:DOTNET_CLI_HOME = Join-Path $vendor 'dotnet-home'
        $env:NUGET_PACKAGES = Join-Path $vendor 'nuget-packages'
        $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
        $env:DOTNET_NOLOGO = '1'
        $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
        $env:DOTNET_MULTILEVEL_LOOKUP = '0'
        Ensure-Dir $env:DOTNET_CLI_HOME
        Ensure-Dir $env:NUGET_PACKAGES
        Ensure-Scrcpy
        $dotnet = Ensure-Sdk
        $env:DOTNET_ROOT = Split-Path -Parent $dotnet
        $env:DOTNET_ROOT_X64 = $env:DOTNET_ROOT
        $stage = Join-Path $dist ('.publish-' + [guid]::NewGuid().ToString('N'))
        Step 'Building Windows portable application...'
        & $dotnet publish $project -c Release -r win-x64 --self-contained true -o $stage
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)." }
        foreach ($name in @('ControlPhone.exe','ControlPhone.dll','ControlPhone.runtimeconfig.json','ControlPhone.deps.json','coreclr.dll','scrcpy-server','adb\adb.exe','scrcpy\scrcpy.exe','ControlPhoneKeyboard.apk','recovery\cprec-arm64','recovery\cprec-arm')) {
            if (-not (Test-NonemptyFile (Join-Path $stage $name))) { throw "Build output is incomplete: $name" }
        }
        foreach ($pattern in @('avcodec-*.dll','avutil-*.dll','swresample-*.dll')) {
            if (@(Get-ChildItem -LiteralPath $stage -Filter $pattern -File | Where-Object Length -gt 0).Count -eq 0) { throw "Build output is incomplete: $pattern" }
        }
        $manifest = @{
            schema = 1
            source = $fingerprint
            files = @(Get-ChildItem -LiteralPath $stage -Recurse -File | ForEach-Object {
                @{ path = (Get-Relative $stage $_.FullName); size = $_.Length }
            })
        }
        $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $stage '.portable-build.json') -Encoding UTF8
        # Do not touch root data. Preserve portable app data and screenshots on rebuild.
        if (Test-Path -LiteralPath $out) {
            foreach ($name in @('data','screenshots')) {
                $old = Join-Path $out $name
                if (Test-Path -LiteralPath $old -PathType Container) {
                    Copy-Item -LiteralPath $old -Destination $stage -Recurse -Force
                }
            }
            $backup = Join-Path $dist ('.previous-' + [guid]::NewGuid().ToString('N'))
            Move-Item -LiteralPath $out -Destination $backup
        }
        try {
            Move-Item -LiteralPath $stage -Destination $out
            $stage = $null
            if (-not (Test-BuiltApp $fingerprint)) { throw 'Published application failed the file manifest check.' }
        } catch {
            if ($backup -and (Test-Path -LiteralPath $backup)) {
                if (Test-Path -LiteralPath $out) {
                    $failed = Join-Path $dist ('.failed-' + [guid]::NewGuid().ToString('N'))
                    Move-Item -LiteralPath $out -Destination $failed
                }
                Move-Item -LiteralPath $backup -Destination $out
                $backup = $null
            }
            throw
        }
        if ($backup -and (Test-Path -LiteralPath $backup)) {
            try { Remove-Item -LiteralPath $backup -Recurse -Force; $backup = $null }
            catch { Step "Old build retained at $backup" }
        }
        Step 'Portable application is ready.'
        Start-ControlPhone
    }
} catch {
    Write-Host ("[ERROR] " + $_.Exception.Message) -ForegroundColor Red
    if ($_.ScriptStackTrace) { Write-Host $_.ScriptStackTrace }
    if ($backup -and (Test-Path -LiteralPath $backup)) { Write-Host "Previous build retained at: $backup" }
    $rc = 1
} finally {
    if ($stage -and (Test-Path -LiteralPath $stage)) {
        Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ($transcript) { Stop-Transcript | Out-Null }
    if ($locked -and $mutex) { $mutex.ReleaseMutex() }
    if ($mutex) { $mutex.Dispose() }
}
exit $rc
