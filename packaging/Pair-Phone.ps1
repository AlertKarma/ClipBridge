param(
    [switch]$SelfTest,
    [switch]$NoWindow,
    [string]$HelperPath,
    [int]$PreferredPort = 54321,
    [int]$WaitSeconds = 1800
)

$ErrorActionPreference = 'Stop'
$script:Utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$script:AdbServerPort = 5037

function Write-Info([string]$Text) { Write-Host "[重新配对] $Text" }
function Write-Warn([string]$Text) { Write-Host "[重新配对] $Text" -ForegroundColor Yellow }
function Write-Err([string]$Text) { Write-Host "[重新配对] $Text" -ForegroundColor Red }

function Find-Helper {
    if ($HelperPath -and (Test-Path -LiteralPath $HelperPath)) { return (Resolve-Path -LiteralPath $HelperPath).Path }
    if ($env:CLIPBRIDGE_PAIRING_EXE -and (Test-Path -LiteralPath $env:CLIPBRIDGE_PAIRING_EXE)) { return $env:CLIPBRIDGE_PAIRING_EXE }
    $candidate = Join-Path $PSScriptRoot 'ClipBridge.Pairing.exe'
    if (Test-Path -LiteralPath $candidate) { return $candidate }
    return $null
}

function Test-PairHelperRunning {
    $p = Get-Process -Name 'ClipBridge.Pairing' -ErrorAction SilentlyContinue
    return ($null -ne $p -and @($p).Count -gt 0)
}

function Test-PortOccupied([int]$Port) {
    $listener = $null
    try {
        $listener = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, $Port)
        $listener.Start()
        return $false
    } catch {
        return $true
    } finally {
        if ($listener) { try { $listener.Stop() } catch { } }
    }
}

function Wait-PortReleased([int]$Port, [int]$TimeoutMs = 5000) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $TimeoutMs) {
        if (-not (Test-PortOccupied $Port)) { return $true }
        Start-Sleep -Milliseconds 100
    }
    return (-not (Test-PortOccupied $Port))
}

function Find-Adb {
    if ($env:CLIPBRIDGE_ADB -and (Test-Path -LiteralPath $env:CLIPBRIDGE_ADB)) { return $env:CLIPBRIDGE_ADB }
    $cmd = Get-Command 'adb.exe' -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $candidates = @()
    if ($env:LOCALAPPDATA) { $candidates += (Join-Path $env:LOCALAPPDATA 'Android\Sdk\platform-tools\adb.exe') }
    if ($env:ANDROID_HOME) { $candidates += (Join-Path $env:ANDROID_HOME 'platform-tools\adb.exe') }
    if ($env:ANDROID_SDK_ROOT) { $candidates += (Join-Path $env:ANDROID_SDK_ROOT 'platform-tools\adb.exe') }
    foreach ($drive in [System.IO.DriveInfo]::GetDrives()) {
        if ($drive.DriveType -eq [System.IO.DriveType]::Fixed) {
            $candidates += (Join-Path $drive.RootDirectory.FullName 'platform-tools\adb.exe')
        }
    }
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate)) { return $candidate }
    }
    return $null
}

function Get-AdbServerPorts {
    $ports = New-Object System.Collections.Generic.List[int]
    $ports.Add(5037)
    if ($env:ANDROID_ADB_SERVER_PORT -match '^\d+$') {
        $n = [int]$env:ANDROID_ADB_SERVER_PORT
        if (-not $ports.Contains($n)) { $ports.Add($n) }
    }
    try {
        # Other tools (for example bundled Android emulators) may run their own
        # adb server on a non-default port and hold exclusive USB access to the
        # real phone. Talk to that server instead of failing on port 5037.
        $procs = Get-CimInstance -ClassName Win32_Process -Filter "Name='adb.exe'" -ErrorAction SilentlyContinue
        foreach ($p in @($procs)) {
            if ($p.CommandLine -match '-L\s+tcp:(\d+)\s+fork-server') {
                $n = [int]$Matches[1]
                if (-not $ports.Contains($n)) { $ports.Add($n) }
            }
        }
    } catch { }
    return $ports.ToArray()
}

function Get-AdbDevice([string]$Adb) {
    $script:AdbServerPort = 5037
    $candidates = @()
    foreach ($serverPort in @(Get-AdbServerPorts)) {
        try {
            $output = if ($serverPort -eq 5037) { & $Adb devices -l 2>$null } else { & $Adb -P $serverPort devices -l 2>$null }
            if ($LASTEXITCODE -ne 0) { continue }
            foreach ($line in @($output)) {
                if ($line -match '^\s*(\S+)\s+device(\s|$)') {
                    $serial = $Matches[1]
                    $candidates += [pscustomobject]@{ Serial = $serial; ServerPort = $serverPort }
                }
            }
        } catch { }
    }
    if ($candidates.Count -eq 0) { return $null }
    if ($env:CLIPBRIDGE_ADB_SERIAL) {
        $explicit = $candidates | Where-Object { $_.Serial -eq $env:CLIPBRIDGE_ADB_SERIAL } | Select-Object -First 1
        if ($explicit) { $script:AdbServerPort = $explicit.ServerPort; return $explicit.Serial }
    }
    foreach ($candidate in $candidates) {
        if ($candidate.Serial -match '^emulator-') { continue }
        try {
            if ($candidate.ServerPort -eq 5037) {
                $qemu = (& $Adb -s $candidate.Serial shell getprop ro.kernel.qemu 2>$null | Out-String).Trim()
            } else {
                $qemu = (& $Adb -P $candidate.ServerPort -s $candidate.Serial shell getprop ro.kernel.qemu 2>$null | Out-String).Trim()
            }
            if ($qemu -eq '1' -or $qemu -match '^1\r?$') { continue }
            $script:AdbServerPort = $candidate.ServerPort
            return $candidate.Serial
        } catch {
            $script:AdbServerPort = $candidate.ServerPort
            return $candidate.Serial
        }
    }
    # Never silently bind to an emulator: that would make the QR point at the
    # emulator's loopback instead of the real phone.
    return $null
}

function Get-LanIPv4 {
    $result = @()
    try {
        $addrs = [System.Net.Dns]::GetHostAddresses([System.Net.Dns]::GetHostName())
        foreach ($a in $addrs) {
            if ($a.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetwork) {
                $s = $a.IPAddressToString
                if ($s -ne '127.0.0.1' -and -not $s.StartsWith('169.254.')) { $result += $s }
            }
        }
    } catch { }
    if ($result.Count -eq 0) {
        try {
            $ips = Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { $_.IPAddress -ne '127.0.0.1' -and -not $_.IPAddress.StartsWith('169.254.') }
            foreach ($ip in @($ips)) { $result += $ip.IPAddress }
        } catch { }
    }
    if ($result.Count -gt 0) { return $result[0] }
    return $null
}

function Read-PairStatus([string]$RuntimeDir) {
    $path = Join-Path $RuntimeDir 'status.json'
    try {
        if (-not (Test-Path -LiteralPath $path)) { return $null }
        $share = [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete
        $fs = [System.IO.FileStream]::new($path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, $share)
        try {
            $sr = [System.IO.StreamReader]::new($fs, [System.Text.Encoding]::UTF8)
            $text = $sr.ReadToEnd()
            $sr.Dispose()
        } finally { $fs.Dispose() }
        return ($text | ConvertFrom-Json)
    } catch { return $null }
}

function Wait-PairStatus([string]$RuntimeDir, [string]$State, [int]$TimeoutMs = 10000) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $TimeoutMs) {
        $st = Read-PairStatus $RuntimeDir
        if ($st -and $st.state -eq $State) { return $st }
        Start-Sleep -Milliseconds 80
    }
    return $null
}

function Add-AdbReverse([string]$Adb, [string]$Serial, [int]$Port) {
    $serverArgs = @()
    if ($script:AdbServerPort -ne 5037) { $serverArgs = @('-P', [string]$script:AdbServerPort) }
    $out = & $Adb @serverArgs -s $Serial reverse ("tcp:" + $Port) ("tcp:" + $Port) 2>&1
    if ($LASTEXITCODE -ne 0) { throw "adb reverse 失败：$out" }
    return $true
}

function Remove-AdbReverse([string]$Adb, [string]$Serial, [int]$Port) {
    if (-not $Adb -or -not $Serial -or $Port -le 0) { return }
    try {
        $serverArgs = @()
        if ($script:AdbServerPort -ne 5037) { $serverArgs = @('-P', [string]$script:AdbServerPort) }
        & $Adb @serverArgs -s $Serial reverse --remove ("tcp:" + $Port) 2>&1 | Out-Null
    } catch { }
}

function Remove-PairRuntime([string]$RuntimeDir) {
    if (-not $RuntimeDir) { return }
    try { if (Test-Path -LiteralPath $RuntimeDir) { Remove-Item -LiteralPath $RuntimeDir -Recurse -Force -ErrorAction SilentlyContinue } } catch { }
}

function Stop-PairHelperProcess($Process, [string]$RuntimeDir, [int]$WaitMs = 3000) {
    if (-not $Process) { return }
    if (-not $Process.HasExited) {
        try { [System.IO.File]::WriteAllText((Join-Path $RuntimeDir 'stop'), 'stop', $script:Utf8NoBom) } catch { }
        $exited = $false
        try { $exited = $Process.WaitForExit($WaitMs) } catch { $exited = $false }
        if (-not $exited) {
            try { Stop-Process -Id $Process.Id -Force -ErrorAction SilentlyContinue } catch { }
            try { [void]$Process.WaitForExit(2000) } catch { }
        }
    }
}

function Invoke-PairCleanup($Process, [string]$RuntimeDir, [int]$Port, [string]$Adb, [string]$Serial, [bool]$AddedReverse) {
    Stop-PairHelperProcess $Process $RuntimeDir
    if ($AddedReverse) { Remove-AdbReverse $Adb $Serial $Port }
    Remove-PairRuntime $RuntimeDir
    if ($Port -gt 0) {
        $released = Wait-PortReleased $Port 5000
        if (-not $released) { Write-Warn "端口 $Port 仍被占用，请关闭残留的配对助手进程。" }
    }
}

function Invoke-SelfTest {
    $failures = 0
    function Assert([bool]$Condition, [string]$Name) {
        if ($Condition) { Write-Host "PASS $Name" }
        else { Write-Host "FAIL $Name" -ForegroundColor Red; $script:SelfTestFailures++ }
    }
    $script:SelfTestFailures = 0
    $helper = Find-Helper
    Assert ($null -ne $helper) 'helper exe located'

    $configPath = Join-Path $env:APPDATA 'ClipBridge\config.bin'
    $statePath = Join-Path $env:LOCALAPPDATA 'ClipBridge\state.bin'
    $configBefore = if (Test-Path -LiteralPath $configPath) { (Get-FileHash -LiteralPath $configPath -Algorithm SHA256).Hash } else { 'missing' }
    $stateBefore = if (Test-Path -LiteralPath $statePath) { (Get-FileHash -LiteralPath $statePath -Algorithm SHA256).Hash } else { 'missing' }

    $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('ClipBridge-Pair-SelfTest-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
    $fakeAdb = Join-Path $tempRoot 'adb.cmd'
    $adbLog = Join-Path $tempRoot 'adb.log'
    $fakeAdbContent = "@echo off`r`necho %*>>`"$adbLog`"`r`nif `"%1`"==`"devices`" (echo List of devices attached & echo selftest-serial`tdevice) `r`nexit /b 0`r`n"
    [System.IO.File]::WriteAllText($fakeAdb, $fakeAdbContent, [System.Text.Encoding]::ASCII)

    $proc = $null
    $runtimeDir = Join-Path ([System.IO.Path]::GetTempPath()) ('ClipBridge-Pair-' + [Guid]::NewGuid().ToString('N'))
    $occupiedPort = 0
    $blocker = $null
    $addedReverse = $false
    try {
        $serial = Get-AdbDevice $fakeAdb
        Assert ($serial -eq 'selftest-serial') 'fake adb device detected'
        $addedReverse = Add-AdbReverse $fakeAdb $serial 54321
        Assert $addedReverse 'adb reverse add succeeds'
        Remove-AdbReverse $fakeAdb $serial 54321
        $adbText = Get-Content -LiteralPath $adbLog -Raw
        Assert ($adbText -match '-s selftest-serial reverse tcp:54321 tcp:54321') 'adb reverse add command recorded'
        Assert ($adbText -match '-s selftest-serial reverse --remove tcp:54321') 'adb reverse remove command recorded'
        $addedReverse = $false

        # Occupy a free port to force helper fallback.
        $probe = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, 0)
        $probe.Start()
        $occupiedPort = $probe.LocalEndpoint.Port
        $blocker = $probe
        Assert (Test-PortOccupied $occupiedPort) 'occupied port detected'

        $argLine = '--runtime-dir "' + $runtimeDir + '" --port ' + $occupiedPort + ' --wait-arm --no-window'
        $proc = Start-Process -FilePath $helper -ArgumentList $argLine -PassThru
        $prepared = Wait-PairStatus $runtimeDir 'prepared' 10000
        Assert ($null -ne $prepared) 'helper prepared status'
        $chosen = if ($prepared) { [int]$prepared.port } else { 0 }
        Assert ($chosen -gt 0 -and $chosen -ne $occupiedPort) 'helper selected a different free port on conflict'
        [System.IO.File]::WriteAllText((Join-Path $runtimeDir 'arm'), 'arm', $script:Utf8NoBom)
        $waiting = Wait-PairStatus $runtimeDir 'waiting' 5000
        Assert ($null -ne $waiting) 'helper waiting status after arm'
        Assert (Test-Path -LiteralPath (Join-Path $runtimeDir 'pair-qr.png')) 'qr png generated offline'

        Invoke-PairCleanup $proc $runtimeDir $chosen $fakeAdb '' $false
        Assert (-not (Test-Path -LiteralPath $runtimeDir)) 'runtime files cleaned after exit'
        Assert (-not (Test-PortOccupied $chosen)) 'chosen port released after exit'
        $proc = $null
    } catch {
        Write-Host "FAIL selftest exception :: $($_.Exception.Message)" -ForegroundColor Red
        $script:SelfTestFailures++
    } finally {
        if ($blocker) { try { $blocker.Stop() } catch { } }
        Invoke-PairCleanup $proc $runtimeDir $occupiedPort '' '' $false
        Remove-PairRuntime $tempRoot
    }

    $configAfter = if (Test-Path -LiteralPath $configPath) { (Get-FileHash -LiteralPath $configPath -Algorithm SHA256).Hash } else { 'missing' }
    $stateAfter = if (Test-Path -LiteralPath $statePath) { (Get-FileHash -LiteralPath $statePath -Algorithm SHA256).Hash } else { 'missing' }
    Assert ($configBefore -eq $configAfter) 'config.bin unchanged'
    Assert ($stateBefore -eq $stateAfter) 'state.bin unchanged'

    if ($script:SelfTestFailures -eq 0) {
        Write-Host 'SELFTEST SUMMARY passed'
        return 0
    }
    Write-Host "SELFTEST SUMMARY failed=$($script:SelfTestFailures)"
    return 1
}

if ($SelfTest) {
    $rc = Invoke-SelfTest
    exit $rc
}

$helper = Find-Helper
if (-not $helper) {
    Write-Err '未找到 ClipBridge.Pairing.exe，请确认它与 Pair-Phone.cmd 位于同一目录。'
    exit 2
}
if (Test-PairHelperRunning) {
    Write-Err '检测到已有一个配对助手在运行，请先关闭该窗口后再重新配对。'
    exit 4
}
if (Test-PortOccupied $PreferredPort) {
    Write-Warn "端口 $PreferredPort 已被占用，配对助手会自动选择空闲端口。"
}

$adb = Find-Adb
$serial = if ($adb) { Get-AdbDevice $adb } else { $null }
$mode = 'lan'
$lanIp = $null
if ($serial) {
    $mode = 'adb'
    Write-Info "检测到 ADB 设备：$serial，将使用 adb reverse 方式连接手机。"
} else {
    $lanIp = Get-LanIPv4
    if (-not $lanIp) {
        Write-Err '未检测到 ADB 设备，也未找到本机局域网 IPv4 地址。请连接 USB 并开启 USB 调试，或连接 Wi-Fi 后重试。'
        exit 5
    }
    Write-Info "未检测到可用的 ADB 设备，将使用本机局域网地址：$lanIp"
    Write-Info '如果 Windows 弹出防火墙提示，请允许“专用网络”访问；仅本次配对期间使用。'
}

$runtimeDir = Join-Path ([System.IO.Path]::GetTempPath()) ('ClipBridge-Pair-' + [Guid]::NewGuid().ToString('N'))
$port = 0
$addedReverse = $false
$proc = $null
$exitCode = 0
try {
    New-Item -ItemType Directory -Path $runtimeDir -Force | Out-Null
    $argLine = '--runtime-dir "' + $runtimeDir + '" --port ' + $PreferredPort + ' --wait-arm'
    if ($mode -eq 'lan') { $argLine += ' --bind any --host "' + $lanIp + '"' }
    if ($NoWindow) { $argLine += ' --no-window' }
    $proc = Start-Process -FilePath $helper -ArgumentList $argLine -PassThru

    $prepared = Wait-PairStatus $runtimeDir 'prepared' 12000
    if (-not $prepared) {
        if ($proc.HasExited) { throw "配对助手启动失败（退出码 $($proc.ExitCode)）。" }
        throw '配对助手启动超时，请检查是否有安全软件拦截。'
    }
    $port = [int]$prepared.port
    if ($port -ne $PreferredPort) { Write-Info "配对助手已自动改用空闲端口：$port" }

    if ($mode -eq 'adb') {
        $addedReverse = Add-AdbReverse $adb $serial $port
    }
    [System.IO.File]::WriteAllText((Join-Path $runtimeDir 'arm'), 'arm', $script:Utf8NoBom)
    $waiting = Wait-PairStatus $runtimeDir 'waiting' 5000
    if (-not $waiting) { throw '配对助手未能进入等待扫码状态。' }

    Write-Info "配对地址已就绪（端口 $port）。二维码窗口已打开，正在等待手机扫码…"
    $pairedPrinted = $false
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        if ($proc.HasExited) {
            if (-not $pairedPrinted) { throw "配对助手提前退出（退出码 $($proc.ExitCode)）。" }
            break
        }
        $st = Read-PairStatus $runtimeDir
        if ($st -and $st.state -eq 'paired' -and -not $pairedPrinted) {
            $pairedPrinted = $true
            Write-Info '配对成功，可按任意键退出'
            Write-Info '请在二维码窗口按任意键或点击关闭窗口结束；结束后会自动清理临时文件、监听端口和 adb reverse。'
        }
        if ($pairedPrinted) {
            # Helper window handles the any-key exit; also allow key press in this console.
            try {
                if ([Console]::KeyAvailable) {
                    [void][Console]::ReadKey($true)
                    Stop-PairHelperProcess $proc $runtimeDir
                    break
                }
            } catch { }
        }
        if ($sw.Elapsed.TotalSeconds -gt $WaitSeconds) { throw '等待扫码超时，已停止配对助手。' }
        Start-Sleep -Milliseconds 150
    }
    if ($pairedPrinted) { Write-Info '重新配对已完成；WebDAV 地址、账号和同步组保持不变。' }
} catch {
    Write-Err $_.Exception.Message
    $exitCode = 1
} finally {
    Invoke-PairCleanup $proc $runtimeDir $port $adb $serial $addedReverse
    if ($port -gt 0 -and -not (Test-PortOccupied $port)) { Write-Info "已清理临时二维码/状态文件与 adb reverse，端口 $port 已释放。" }
    else { Write-Info '已清理临时二维码/状态文件与 adb reverse。' }
}
exit $exitCode