[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9_]+$')][string]$Map = 'Saltern',
    [ValidatePattern('^[A-Za-z0-9_]+$')][string]$Preset = 'Extended',
    [switch]$CinematicLighting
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

    $local = Join-Path $env:LOCALAPPDATA 'SS220-LocalRelease'
    $data = Join-Path $local 'data'
    $run = Join-Path $local ("logs\{0}-{1}" -f (Get-Date -Format 'yyyyMMdd-HHmmss'), $PID)
    New-Item -ItemType Directory -Path $data,$run -Force | Out-Null
    $serverLog = Join-Path $run 'server.log'
    $serverErr = Join-Path $run 'server.err.log'
    $clientLog = Join-Path $run 'client.log'
    $clientErr = Join-Path $run 'client.err.log'

    $serverArgs = @(
        '--data-dir', ('"{0}"' -f $data),
        '--cvar', 'config.presets=',
        '--cvar', 'config.preset_development=false',
        '--cvar', 'config.preset_debug=false',
        '--cvar', 'net.bindto=127.0.0.1',
        '--cvar', 'net.port=1212',
        '--cvar', 'net.upnp=false',
        '--cvar', 'status.enabled=false',
        '--cvar', 'hub.advertise=false',
        '--cvar', 'auth.mode=2',
        '--cvar', 'console.loginlocal=true',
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

    $lightingEnabled = if ($CinematicLighting) { 'true' } else { 'false' }
    $clientArgs = @('--self-contained', '--cvar', "lighting_postprocess.enabled=$lightingEnabled")
    $clientProcess = Start-Process -FilePath $client -WorkingDirectory (Split-Path $client) -ArgumentList $clientArgs -RedirectStandardOutput $clientLog -RedirectStandardError $clientErr -PassThru
    Write-Host "Client PID $($clientProcess.Id). Use Direct Connect: 127.0.0.1:1212"
    Write-Host "Logs: $run"
} finally {
    if ($owned) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
