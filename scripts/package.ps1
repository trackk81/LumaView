param([string]$InnoCompiler, [switch]$IncludeInstaller, [switch]$CleanPortable)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$runtimeFiles=@('mpv.exe','d3dcompiler_43.dll','SOURCE.json','mpv\fonts.conf')
foreach($name in $runtimeFiles) {
    $path=Join-Path $root ('video-runtime\'+$name)
    if (!(Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -eq 0) { throw "Missing HDR video runtime file: $name" }
}
$runtimeSource=Get-Content -LiteralPath (Join-Path $root 'video-runtime\SOURCE.json') -Raw | ConvertFrom-Json
if ((Get-FileHash -LiteralPath (Join-Path $root 'video-runtime\mpv.exe') -Algorithm SHA256).Hash -ine $runtimeSource.binary_sha256) { throw 'Bundled HDR video runtime checksum mismatch' }
$version = (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim()
$dist = Join-Path $root 'dist'
$payload = Join-Path $dist ("payload-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $payload | Out-Null
& (Join-Path $root 'build.ps1') -OutputDirectory $payload -IncludeLegacyLauncher:(!$CleanPortable)
Remove-Item -LiteralPath (Join-Path $payload 'AssemblyInfo.generated.cs')
$files = @('Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll','WebView2Loader.dll','README.md','LICENSE.txt','THIRD-PARTY-NOTICES.txt','VERSION')
foreach ($name in $files) { Copy-Item -LiteralPath (Join-Path $root $name) -Destination $payload }
foreach ($name in @('assets','codecs','licenses')) { Copy-Item -LiteralPath (Join-Path $root $name) -Destination $payload -Recurse }
$converterTarget=New-Item -ItemType Directory -Path (Join-Path $payload 'model-converter')
Copy-Item -LiteralPath (Join-Path $root 'model-converter\DollView.Convert.exe') -Destination $converterTarget.FullName
$videoTarget=Join-Path $payload 'video-runtime'
New-Item -ItemType Directory -Force -Path (Join-Path $videoTarget 'mpv') | Out-Null
foreach ($name in $runtimeFiles) { Copy-Item -LiteralPath (Join-Path $root ('video-runtime\'+$name)) -Destination (Join-Path $videoTarget $name) }
& (Join-Path $PSScriptRoot 'copy-model-runtime.ps1') -Source (Join-Path $root 'model-viewer') -Destination (Join-Path $payload 'model-viewer')
# Only application assets belong in either distribution. Never bundle local
# playback fixtures or downloaded reference/test videos, even if copied to assets.
foreach($file in Get-ChildItem -LiteralPath $payload -File -Recurse) {
    $relative=$file.FullName.Substring($payload.Length+1).Replace('\','/')
    if ($file.Extension -match '^(?i)\.(mp4|m4v|mov|mkv|webm|avi|wmv|mpg|mpeg|ts|m2ts)$' -or $relative -match '^(?i)(samples|tests|dependencies|HDR-tests|evidence)/') { throw "Test media is not distributable: $relative" }
}
$archiveName=if($CleanPortable){"DollView-$version-win-x64.zip"}else{"LumaView-$version-win-x64.zip"}
$portable=Join-Path $dist $archiveName
Compress-Archive -Path (Join-Path $payload '*') -DestinationPath $portable -Force
if ($IncludeInstaller) {
    if (!$InnoCompiler) {
        $candidates = @((Join-Path $root 'dependencies\inno\ISCC.exe'), "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 7\ISCC.exe")
        $InnoCompiler = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    }
    if (!$InnoCompiler) { throw 'Install Inno Setup 6.5+ or pass -InnoCompiler.' }
    $bootstrap = Join-Path $root 'installer\redist\MicrosoftEdgeWebview2Setup.exe'
    $sig = Get-AuthenticodeSignature -LiteralPath $bootstrap
    if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'Microsoft Corporation') { throw 'Invalid Microsoft WebView2 bootstrapper signature.' }
    & $InnoCompiler "/DAppVersion=$version" "/DPayloadDir=$payload" "/DOutputPath=$dist" (Join-Path $root 'installer\LumaView.iss')
    if ($LASTEXITCODE -ne 0) { throw 'Installer build failed' }
}
$releaseFiles = @($portable)
if ($IncludeInstaller) { $releaseFiles += Join-Path $dist "DollView-Setup-$version-x64.exe" }
$checksumName=if($CleanPortable){'DollView-SHA256SUMS.txt'}else{'SHA256SUMS.txt'}
$releaseFiles | ForEach-Object { $hash = Get-FileHash -LiteralPath $_ -Algorithm SHA256; $hash.Hash.ToLowerInvariant() + '  ' + [IO.Path]::GetFileName($_) } | Set-Content -LiteralPath (Join-Path $dist $checksumName) -Encoding ASCII
$payload | Set-Content -LiteralPath (Join-Path $dist 'latest-payload.txt') -Encoding UTF8
Write-Output "Release files: $dist"
