param(
    [Parameter(Mandatory=$true)][string]$AppPath,
    [string]$RuntimeRoot,
    [switch]$CheckDownload
)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$app=[IO.Path]::GetFullPath($AppPath)
$appRoot=Split-Path $app -Parent
$mpv=Join-Path $appRoot 'video-runtime\mpv.exe'
if (!(Test-Path -LiteralPath $mpv)) { throw 'Use a build containing video-runtime\mpv.exe.' }
$fixtures=Join-Path $root ('dist\interp-fixtures-'+[guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixtures | Out-Null

foreach ($kind in 'sdr','hdr10') {
    $encode=if($kind -eq 'sdr') {
        '--no-audio --ovc=libx264 --ovcopts=preset=ultrafast'
    } else {
        '--no-audio --ovc=libx265 --ovcopts=preset=ultrafast,color_primaries=bt2020,color_trc=smpte2084,colorspace=bt2020nc --vf=format=fmt=yuv420p10le:primaries=bt.2020:gamma=pq:colormatrix=bt.2020-ncl'
    }
    $output=Join-Path $fixtures "$kind.mp4"
    $psi=New-Object Diagnostics.ProcessStartInfo($mpv, "--no-config --idle=no --terminal=no --really-quiet $encode --of=mp4 --o=`"$output`" av://lavfi:testsrc2=size=640x360:rate=30:duration=15")
    $psi.UseShellExecute=$false; $psi.CreateNoWindow=$true; $psi.WorkingDirectory=(Split-Path $mpv -Parent)
    $p=[Diagnostics.Process]::Start($psi)
    if (!$p.WaitForExit(30000)) { try { $p.Kill() } catch {}; throw "Fixture generation timed out: $kind" }
    if ($p.ExitCode -ne 0 -or !(Test-Path -LiteralPath $output)) { throw "Fixture generation failed: $kind" }
}

$compiler=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$check=Join-Path $appRoot 'InterpolationChecks.exe'
& $compiler /nologo /target:exe /platform:x64 "/win32manifest:$root\app.manifest" "/out:$check" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Web.Extensions.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll (Join-Path $root 'tests\InterpolationChecks.cs')
if ($LASTEXITCODE -ne 0) { throw 'Interpolation check compilation failed' }

$runArgs=@($app, $fixtures)
if ($RuntimeRoot) { $runArgs+=$RuntimeRoot } else { $runArgs+="" }
if ($CheckDownload) { $runArgs+='--download' }
& $check @runArgs
if ($LASTEXITCODE -ne 0) { throw 'Interpolation checks failed' }
