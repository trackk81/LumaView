$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$tools = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$tools) { throw 'Visual Studio x64 C++ build tools are required to rebuild DollView.GpuFlow.dll.' }

$kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
$fxc = Get-ChildItem -LiteralPath $kits -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
    Sort-Object { [version]$_.Name } -Descending | ForEach-Object { Join-Path $_.FullName 'x64\fxc.exe' } |
    Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (!$fxc) {
    $fallback = Join-Path $kits 'x64\fxc.exe'
    if (Test-Path -LiteralPath $fallback) { $fxc = $fallback }
}
if (!$fxc) { throw 'Windows SDK fxc.exe is required to compile HLSL compute shaders.' }

$root = Split-Path $PSScriptRoot -Parent
$build = Join-Path $root ('dist\gpuflow-build-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $build | Out-Null

$hlsl = Join-Path $PSScriptRoot 'flow.hlsl'
$shaders = @(
    @{ Entry = 'CS_LumaLevel0';   Header = 'cs_luma0.h';  Var = 'g_CS_LumaLevel0' },
    @{ Entry = 'CS_DownsampleLuma'; Header = 'cs_down.h'; Var = 'g_CS_DownsampleLuma' },
    @{ Entry = 'CS_BuildFeature'; Header = 'cs_feat.h';   Var = 'g_CS_BuildFeature' },
    @{ Entry = 'CS_SceneCut';     Header = 'cs_scene.h';  Var = 'g_CS_SceneCut' },
    @{ Entry = 'CS_FlowSearch';   Header = 'cs_search.h'; Var = 'g_CS_FlowSearch' },
    @{ Entry = 'CS_FlowSmooth';    Header = 'cs_smooth.h';   Var = 'g_CS_FlowSmooth' },
    @{ Entry = 'CS_FlowRefineLK';  Header = 'cs_lk.h';       Var = 'g_CS_FlowRefineLK' },
    @{ Entry = 'CS_MidpointFlow';  Header = 'cs_mid.h';      Var = 'g_CS_MidpointFlow' },
    @{ Entry = 'CS_MidpointSmooth';Header = 'cs_midsm.h';    Var = 'g_CS_MidpointSmooth' },
    @{ Entry = 'CS_WarpPlane';     Header = 'cs_warp.h';     Var = 'g_CS_WarpPlane' },
    @{ Entry = 'CS_NvofPrepare';   Header = 'cs_nvprep.h';   Var = 'g_CS_NvofPrepare' },
    @{ Entry = 'CS_SceneCutLuma';  Header = 'cs_nvscene.h';  Var = 'g_CS_SceneCutLuma' },
    @{ Entry = 'CS_NvofMidpoint';  Header = 'cs_nvmid.h';    Var = 'g_CS_NvofMidpoint' }
)

Push-Location $build
try {
    foreach ($s in $shaders) {
        $outHeader = Join-Path $build $s.Header
        & $fxc /nologo /T cs_5_0 /O3 /E $s.Entry /Vn $s.Var /Fh $outHeader $hlsl
        if ($LASTEXITCODE -ne 0) { throw "HLSL compile failed for $($s.Entry)" }
    }

    $dev = Join-Path $tools 'Common7\Tools\VsDevCmd.bat'
    $src = Join-Path $PSScriptRoot 'gpuflow.cpp'
    $def = Join-Path $PSScriptRoot 'gpuflow.def'
    $command = 'call "' + $dev + '" -no_logo -arch=x64 -host_arch=x64 && cl.exe /nologo /std:c++17 /O2 /W4 /EHsc /MT /LD /DUNICODE /D_UNICODE /I"' + $build + '" /I"' + $PSScriptRoot + '" "' + $src + '" /link /Brepro /DEF:"' + $def + '" /OUT:DollView.GpuFlow.dll d3d11.lib dxgi.lib'
    & $env:ComSpec /d /c $command
    if ($LASTEXITCODE -ne 0) { throw 'DollView.GpuFlow.dll build failed' }
    Copy-Item -LiteralPath (Join-Path $build 'DollView.GpuFlow.dll') -Destination $PSScriptRoot -Force
    $size = (Get-Item -LiteralPath (Join-Path $PSScriptRoot 'DollView.GpuFlow.dll')).Length
    Write-Output "Built DollView.GpuFlow.dll ($size bytes)"
} finally {
    Pop-Location
    try { Remove-Item -LiteralPath $build -Recurse -Force -ErrorAction SilentlyContinue } catch {}
}
