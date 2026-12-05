param([Parameter(Mandatory=$true)][string]$AppPath,[switch]$CheckDownload)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$app=[IO.Path]::GetFullPath($AppPath)
$appRoot=Split-Path $app -Parent
$mpv=Join-Path $appRoot 'video-runtime\mpv.exe'
if (!(Test-Path -LiteralPath $mpv)) { throw 'Use a fully extracted build containing video-runtime.' }
$fixtures=Join-Path $root ('dist\video-fixtures-'+[guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixtures | Out-Null
foreach ($kind in 'sdr','hdr10','hlg') {
    $encode=if($kind -eq 'sdr') {
        '--ovc=libx264 --ovcopts=preset=ultrafast --oac=aac --audio-file=av://lavfi:sine=frequency=440:duration=12 --af=volume=0.01'
    } else {
        $transfer=if($kind -eq 'hdr10'){'smpte2084'}else{'arib-std-b67'}
        $gamma=if($kind -eq 'hdr10'){'pq'}else{'hlg'}
        "--no-audio --ovc=libx265 --ovcopts=preset=ultrafast,color_primaries=bt2020,color_trc=$transfer,colorspace=bt2020nc --vf=format=fmt=yuv420p10le:primaries=bt.2020:gamma=$gamma`:colormatrix=bt.2020-ncl"
    }
    $output=Join-Path $fixtures "$kind.mp4"
    $process=Start-Process -FilePath $mpv -ArgumentList "--no-config --terminal=yes --really-quiet $encode --of=mp4 --o=`"$output`" av://lavfi:testsrc2=size=640x360:rate=30:duration=12" -WindowStyle Hidden -Wait -PassThru -RedirectStandardOutput (Join-Path $fixtures "$kind.log") -RedirectStandardError (Join-Path $fixtures "$kind-error.log")
    if($process.ExitCode -ne 0 -or !(Test-Path -LiteralPath $output)){throw "Fixture generation failed: $kind"}
}
$compiler=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
# The runtime resolves from AppDomain.BaseDirectory, so compile beside the app.
$check=Join-Path $appRoot 'VideoFeatureChecks.exe'
& $compiler /nologo /target:exe /platform:x64 "/win32manifest:$root\app.manifest" "/out:$check" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll (Join-Path $root 'tests\VideoFeatureChecks.cs')
if($LASTEXITCODE -ne 0){throw 'Video feature check compilation failed'}
& $check $app $fixtures
if($LASTEXITCODE -ne 0){throw 'Video feature checks failed'}
if($CheckDownload){
    $recovery=Join-Path $fixtures 'VideoRuntimeChecks.exe'
    & $compiler /nologo /target:exe /platform:x64 "/out:$recovery" (Join-Path $root 'tests\VideoRuntimeChecks.cs')
    if($LASTEXITCODE -ne 0){throw 'Runtime check compilation failed'}
    & $recovery $app
    if($LASTEXITCODE -ne 0){throw 'Runtime recovery checks failed'}
}
