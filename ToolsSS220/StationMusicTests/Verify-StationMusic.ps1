param([string] $DotNet = "dotnet", [switch] $EncoderOnly)
$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$temp = Join-Path ([IO.Path]::GetTempPath()) ("ss14-mp3-" + [Guid]::NewGuid().ToString("N"))
[IO.Directory]::CreateDirectory($temp) | Out-Null
$dotnetRoot = Split-Path (Get-Command $DotNet).Source
$sdk = Get-ChildItem (Join-Path $dotnetRoot "sdk") -Directory | Where-Object Name -Like "10.*" | Sort-Object { [version] $_.Name } -Descending | Select-Object -First 1
$pack = Get-ChildItem (Join-Path $dotnetRoot "packs\Microsoft.NETCore.App.Ref") -Directory | Where-Object Name -Like "10.*" | Sort-Object { [version] $_.Name } -Descending | Select-Object -First 1
$csc = Join-Path $sdk.FullName "Roslyn\bincore\csc.dll"
$bcl = @(Get-ChildItem (Join-Path $pack.FullName "ref\net10.0") -Filter *.dll | ForEach-Object { "/r:$($_.FullName)" })
$client = Join-Path $root "bin\Content.Client"
$refs = @("Robust.Client","Robust.Shared","Robust.Shared.Maths","Content.Shared","Content.Client","JetBrains.Annotations","Linguini.Bundle","Linguini.Syntax","Lidgren.Network") | ForEach-Object { $p=Join-Path $client "$_.dll"; if (Test-Path $p) { "/r:$p" } }
$refs += "/r:$(Join-Path $root 'bin\Content.Server\Content.Server.dll')"
$refs += "/r:$(Join-Path $root 'bin\Content.Server\Robust.Server.dll')"
$src = @((Join-Path $root "Content.Client\GlobalUsings.cs"), (Join-Path $root "Content.Shared\SS220\CCVars\CCVars220.StationMusic.cs"))
$src += @("Content.Client","Content.Shared","Content.Server") | ForEach-Object { Get-ChildItem (Join-Path $root "$_\SS220\StationMusic") -Filter *.cs | ForEach-Object FullName }
$src += Join-Path $root 'Content.Server\Audio\Jukebox\JukeboxSystem.cs'
$src += Join-Path $root 'Content.Client\Audio\Jukebox\JukeboxBoundUserInterface.cs'
$src += Join-Path $root 'Content.Client\Audio\Jukebox\JukeboxMenu.xaml.cs'
$uiNames = Join-Path $temp "JukeboxGeneratedNames.cs"
@'
using Robust.Client.UserInterface.Controls;
namespace Content.Client.Audio.Jukebox;
public sealed partial class JukeboxMenu
{
    private ItemList MusicList => default!;
    private Button PlayButton => default!;
    private Button StopButton => default!;
    public Button ChooseMp3Button => default!;
    private Slider PlaybackSlider => default!;
    private Slider VolumeSlider => default!;
    private Label DurationLabel => default!;
    private Label SongName => default!;
}
'@ | Set-Content -Encoding utf8 $uiNames
$src += $uiNames
if (!$EncoderOnly) {
    & $DotNet $csc /nologo /nullable:enable /warnaserror+ /nowarn:0436 /warnaserror-:0618 /target:library "/out:$temp\Smoke.dll" @bcl @refs @src
    if ($LASTEXITCODE -ne 0) { throw "Feature compilation failed." }
}
$fixture = Join-Path $temp "silence.mp3"
& ffmpeg -v error -f lavfi -i anullsrc=r=32000:cl=stereo -t 12.25 -threads 1 -c:a libmp3lame -b:a 320k $fixture
if ($LASTEXITCODE -ne 0) { throw "Could not generate silent fixture." }
$stub = Join-Path $temp "TestGlobals.cs"
@"
global using System;
namespace Robust.Shared.Serialization { internal sealed class NetSerializableAttribute : Attribute {} }
namespace Robust.Shared.Map { public readonly record struct NetCoordinates; }
namespace Content.Shared.SS220.StationMusic { public abstract class EntityEventArgs {} public readonly record struct NetEntity; }
"@ | Set-Content -Encoding utf8 $stub
$test = Join-Path $temp "StationMusicEncoderTest.dll"
& $DotNet $csc /nologo /nullable:enable /warnaserror+ /target:exe "/out:$test" @bcl $stub (Join-Path $root "Content.Shared\SS220\StationMusic\StationMusicBuffer.cs") (Join-Path $root "Content.Shared\SS220\StationMusic\StationMusicProtocol.cs") (Join-Path $root "Content.Shared\SS220\StationMusic\StationMusicFile.cs") (Join-Path $root "Content.Server\SS220\StationMusic\StationMusicEncoder.cs") (Join-Path $PSScriptRoot "Program.cs")
if ($LASTEXITCODE -ne 0) { throw "Could not compile encoder test." }
'{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}' | Set-Content -Encoding utf8 (Join-Path $temp "StationMusicEncoderTest.runtimeconfig.json")
$tooLong = Join-Path $temp "long-silence.mp3"
& ffmpeg -v error -f lavfi -i anullsrc=r=8000:cl=mono -t 303 -threads 1 -c:a libmp3lame -b:a 8k $tooLong
if ($LASTEXITCODE -ne 0) { throw "Could not generate duration fixture." }
& $DotNet $test $fixture $tooLong
if ($LASTEXITCODE -ne 0) { throw "Encoder smoke test failed." }
[xml] $menu = Get-Content (Join-Path $root "Content.Client\Audio\Jukebox\JukeboxMenu.xaml") -Raw
if (!$menu.SelectSingleNode("//*[@Name='ChooseMp3Button']")) { throw "Jukebox MP3 button is missing." }
[xml] $escape = Get-Content (Join-Path $root "Content.Client\Options\UI\EscapeMenu.xaml") -Raw
if ($escape.SelectSingleNode("//*[@Name='StationMusicButton']")) { throw "Obsolete Escape menu button remains." }
Write-Host "MP3 menu XML and encoder tests passed."
if (!$EncoderOnly) { Write-Host "Targeted client and server source compilation passed." }
