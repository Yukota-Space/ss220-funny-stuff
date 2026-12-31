$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$temp = Join-Path ([IO.Path]::GetTempPath()) ("ss14-roundsnapshot-" + [Guid]::NewGuid().ToString("N"))
[IO.Directory]::CreateDirectory($temp) | Out-Null
$dotnetRoot = Split-Path (Get-Command dotnet).Source
$sdk = Get-ChildItem (Join-Path $dotnetRoot "sdk") -Directory | Where-Object Name -Like "10.*" | Sort-Object { [version] $_.Name } -Descending | Select-Object -First 1
$pack = Get-ChildItem (Join-Path $dotnetRoot "packs\Microsoft.NETCore.App.Ref") -Directory | Where-Object Name -Like "10.*" | Sort-Object { [version] $_.Name } -Descending | Select-Object -First 1
$csc = Join-Path $sdk.FullName "Roslyn\bincore\csc.dll"
$refs = Get-ChildItem (Join-Path $pack.FullName "ref\net10.0") -Filter *.dll | ForEach-Object { "/r:$($_.FullName)" }
$exe = Join-Path $temp "ArchiveTests.dll"
& dotnet $csc /nologo /nullable:enable /warnaserror+ /target:exe "/out:$exe" @refs (Join-Path $PSScriptRoot "ArchiveTests.cs") (Join-Path $root "Content.Server\SS220\RoundSnapshots\RoundSnapshotArchive.cs")
if ($LASTEXITCODE -ne 0) { throw "Archive compilation failed." }
[IO.File]::WriteAllText((Join-Path $temp "ArchiveTests.runtimeconfig.json"), '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}')
& dotnet $exe $temp
if ($LASTEXITCODE -ne 0) { throw "Archive verification failed." }
