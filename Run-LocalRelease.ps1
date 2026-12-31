[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9_]+$')][string]$Map = 'Saltern',
    [ValidatePattern('^[A-Za-z0-9_]+$')][string]$Preset = 'Extended',
    [switch]$DirectIP, [switch]$ServerOnly, [switch]$CinematicLighting
)

$ErrorActionPreference = 'Stop'
$mutex = [System.Threading.Mutex]::new($false, 'Local\SS220-LocalRelease-Launcher')
$owned = $false
try {
    try { $owned = $mutex.WaitOne(0) } catch [System.Threading.AbandonedMutexException] { $owned = $true }
    if (!$owned) { throw 'Another local release launcher is still starting.' }
    $root = $PSScriptRoot
    $server = Join-Path $root 'bin\Content.Server\Content.Server.exe'
    $client = Join-Path $root 'bin\Content.Client\Content.Client.exe'
    foreach ($exe in @($server, $client)) {
        if (!(Test-Path -LiteralPath $exe -PathType Leaf)) {
            throw "Release executable not found: $exe"
        }
    }

    $busy = @(Get-Process -Name 'Content.Server','Content.Client' -ErrorAction SilentlyContinue)
    if ($busy.Count -gt 0) {
        $details = ($busy | ForEach-Object { "$($_.ProcessName):$($_.Id)" }) -join ', '
        throw "SS14 is already running ($details). Close the existing game normally before launching another local instance."
    }

    $port = 1212
    $listeners = [System.Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveUdpListeners()
    if ($listeners | Where-Object Port -EQ $port) {
        throw "UDP port $port is already in use. No processes were started."
    }

    if ($DirectIP -and ([System.Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() | Where-Object Port -EQ $port)) {
        throw "TCP port $port is already in use. Direct IP requires both TCP and UDP."
    }

    $local = Join-Path $env:LOCALAPPDATA 'SS220-LocalRelease'
    $dataName = if ($DirectIP) { 'direct-ip-data' } else { 'data' }
    $data = Join-Path $local $dataName
    $run = Join-Path $local ("logs\{0}-{1}" -f (Get-Date -Format 'yyyyMMdd-HHmmss'), $PID)
    New-Item -ItemType Directory -Path $data,$run -Force | Out-Null
    $serverLog = Join-Path $run 'server.log'
    $serverErr = Join-Path $run 'server.err.log'
    $clientLog = Join-Path $run 'client.log'
    $clientErr = Join-Path $run 'client.err.log'

    $bindAddress = if ($DirectIP) { '0.0.0.0' } else { '127.0.0.1' }
    $statusEnabled = if ($DirectIP) { 'true' } else { 'false' }
    $authMode = if ($DirectIP) { 1 } else { 2 }
    $localAdmin = if ($DirectIP) { 'false' } else { 'true' }

    $serverArgs = @(
        '--data-dir', ('"{0}"' -f $data),
        '--cvar', 'config.presets=',
        '--cvar', 'config.preset_development=false',
        '--cvar', 'config.preset_debug=false',
        '--cvar', "net.bindto=$bindAddress",
        '--cvar', 'net.port=1212',
        '--cvar', 'net.upnp=false',
        '--cvar', "status.enabled=$statusEnabled",
        '--cvar', 'hub.advertise=false',
        '--cvar', "auth.mode=$authMode",
        '--cvar', "console.loginlocal=$localAdmin",
        '--cvar', 'database.engine=sqlite',
        '--cvar', 'game.hostname=SS220-Local',
        '--cvar', 'game.dummyticker=false',
        '--cvar', 'game.lobbyenabled=true',
        '--cvar', 'game.lobbyduration=150',
        '--cvar', "game.defaultpreset=$Preset",
        '--cvar', "game.map=$Map",
        '--cvar', 'procgen.preload=false',
        '--cvar', 'shuttle.preload_grids=false'
    )

    if ($DirectIP) {
        $serverArgs += @('--cvar', 'status.bind=*:1212', '--cvar', 'status.connectaddress=', '--cvar', 'build.fork_id=ss220-funny-stuff-experimental-cla', '--cvar', 'acz.blob_compress_level=3', '--cvar', 'acz.manifest_compress_level=3')
        Write-Host 'Direct IP enabled: TCP/UDP 1212; hub advertisement disabled; authentication required.'
    }

    $serverProcess = Start-Process -FilePath $server -WorkingDirectory (Split-Path $server) -ArgumentList $serverArgs -WindowStyle Hidden -RedirectStandardOutput $serverLog -RedirectStandardError $serverErr -PassThru
    Write-Host "Local server PID $($serverProcess.Id). Waiting for readiness..."

    $deadline = (Get-Date).AddMinutes(4)
    $ready = $false
    do {
        Start-Sleep -Seconds 2
        $serverProcess.Refresh()
        if ($serverProcess.HasExited) {
            throw "Server exited ($($serverProcess.ExitCode)). See $serverLog and $serverErr."
        }
        if (Test-Path -LiteralPath $serverLog) {
            $ready = [bool](Select-String -LiteralPath $serverLog -Pattern 'Server Version .* -> Ready|Server -> Ready' -Quiet -ErrorAction SilentlyContinue)
        }
    } while (!$ready -and (Get-Date) -lt $deadline)

    if (!$ready) {
        throw "Server PID $($serverProcess.Id) is still running, but readiness was not confirmed. See $serverLog."
    }

    if ($DirectIP) {
        $status = Invoke-RestMethod -Uri 'http://127.0.0.1:1212/status' -TimeoutSec 15
        if (!$status.name) { throw 'Direct IP status did not return a server name.' }
        Write-Host 'Direct IP HTTP status is available. Preparing launcher client manifest...'
        $info = Invoke-RestMethod -Uri 'http://127.0.0.1:1212/info' -TimeoutSec 600
        if (!$info.build -or !$info.build.acz -or !$info.build.engine_version -or !$info.build.manifest_hash) {
            throw "The server is running, but its ACZ client manifest is unavailable. See $serverLog."
        }
        Write-Host "Direct IP ready: engine $($info.build.engine_version), manifest $($info.build.manifest_hash)"
    }

    if ($ServerOnly) {
        Write-Host "Server PID $($serverProcess.Id); logs: $run"
        return
    }

    $lightingEnabled = if ($CinematicLighting) { 'true' } else { 'false' }
    $clientArgs = @('--self-contained', '--cvar', "lighting_postprocess.enabled=$lightingEnabled")
    $clientProcess = Start-Process -FilePath $client -WorkingDirectory (Split-Path $client) -ArgumentList $clientArgs -RedirectStandardOutput $clientLog -RedirectStandardError $clientErr -PassThru
    Write-Host "Client PID $($clientProcess.Id). Use Direct Connect: 127.0.0.1:1212"
    Write-Host "Logs: $run"
} finally {
    if ($owned) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
