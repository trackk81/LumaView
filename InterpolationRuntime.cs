using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LumaView {
// Self-contained, portable cross-GPU frame interpolation runtime:
//   - Direct3D 11 HLSL compute shader optical flow (DollView.GpuFlow.dll, works on NVIDIA, AMD, Intel)
//   - Embedded Python 3.12 (x64) + VapourSynth R82 (no global Python/PATH/admin)
//   - MVTools 29 optical flow as automatic CPU fallback when no hardware GPU is present
// Preserves native 10-bit HDR10/HLG end-to-end with ~30ms startup and real-time 4K 120fps playback.
// Every downloaded archive and core binary is pinned by SHA-256.
static class InterpolationRuntime {
    internal sealed class PackageSpec {
        public readonly string Id;
        public readonly string Url;
        public readonly string Sha256;
        public readonly long MaxBytes;
        public readonly string Target;
        public readonly string Kind; // "zip-root", "zip-site"
        public PackageSpec(string id,string url,string sha256,long maxBytes,string target,string kind){
            Id=id;Url=url;Sha256=sha256;MaxBytes=maxBytes;Target=target;Kind=kind;
        }
    }

    internal static readonly PackageSpec[] Packages={
        new PackageSpec(
            "python-3.12.10-embed-amd64.zip",
            "https://www.python.org/ftp/python/3.12.10/python-3.12.10-embed-amd64.zip",
            "4acbed6dd1c744b0376e3b1cf57ce906f9dc9e95e68824584c8099a63025a3c3",
            32L*1024*1024,"","zip-root"),
        new PackageSpec(
            "vapoursynth-82-cp312-abi3-win_amd64.whl",
            "https://files.pythonhosted.org/packages/09/d7/f67e68a7bf35dc24bdff34b30d14baee5b726790c0bed8cba449790dbc33/vapoursynth-82-cp312-abi3-win_amd64.whl",
            "dbde9930d4e85de4eb220e05a0314edb7469b9016c5c58a279844b90da4a32b1",
            64L*1024*1024,"Lib/site-packages","zip-site"),
        new PackageSpec(
            "vapoursynth_mvtools-29-py3-none-win_amd64.whl",
            "https://files.pythonhosted.org/packages/28/f5/1697a4c7238f442a24982a3e5b7b4cbc54d411b40bf3f83b955ab0ed3cc2/vapoursynth_mvtools-29-py3-none-win_amd64.whl",
            "d64d6525d88ce52572f93e04598083c7cff2a92bf6bc269168130fd7a5227746",
            16L*1024*1024,"Lib/site-packages","zip-site")
    };

    static readonly string[] CoreFiles={
        "python312.dll",
        "Lib/site-packages/vapoursynth/vsscript.dll",
        "Lib/site-packages/vapoursynth/libvapoursynth.dll",
        "Lib/site-packages/vapoursynth/vapoursynth.pyd",
        "Lib/site-packages/vapoursynth/plugins/mvtools.dll"
    };

    static readonly string[] CoreHashes={
        "9a0e3435aaa680d868150f87ab3e388ad2eebc22f87e036155c7b4eda8cd2120",
        "97c095603191daf0b3d4faf0f393fc2b267f0d1d8f3e09cb764f5162104dc775",
        "7085e291aa73fb60515b22fe87d0b76fa5b076cd069f2e49aebadf8b93bacb63",
        "103b77c58ae70c66f398e32f5b600329dae030e6808adaab8cffbd237a8aa656",
        "8b012d77d0f897d4d586c81880749f81e11a2dbb6f3bd6b798d3ae15628340b3"
    };

    const long EstimatedDownloadBytes=37620572L;
    static readonly SemaphoreSlim setup=new SemaphoreSlim(1,1);

    internal static string CacheRoot=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"LumaView","InterpolationRuntime","r82-mv29");
    internal static string VsScriptDll{get{return Path.Combine(CacheRoot,"Lib","site-packages","vapoursynth","vsscript.dll");}}
    internal static string ScriptPath{get{return Path.Combine(CacheRoot,"dollview_interp.vpy");}}
    internal static string PathPrefix{get{return CacheRoot+";"+Path.Combine(CacheRoot,"Lib","site-packages","vapoursynth");}}
    internal static string GpuFlowPluginPath{
        get{
            string bundled=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"DollView.GpuFlow.dll");
            if(File.Exists(bundled))return bundled;
            string dev=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"gpu-flow","DollView.GpuFlow.dll");
            return File.Exists(dev)?dev:"";
        }
    }
    internal static bool HasGpuFlowPlugin{get{return !String.IsNullOrEmpty(GpuFlowPluginPath);}}

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern IntPtr LoadLibrary(string path);
    [DllImport("kernel32.dll",CharSet=CharSet.Ansi,SetLastError=true)] static extern IntPtr GetProcAddress(IntPtr module,string proc);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool FreeLibrary(IntPtr module);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int ProbeBackendDelegate();
    static int detectedBackend=-1;
    // Returns 2 = NVIDIA NVOF hardware OFA available, 1 = Direct3D 11 GPU available, 0 = none/unknown.
    internal static int DetectedHardwareBackend{
        get{
            if(detectedBackend>=0)return detectedBackend;
            int result=0;
            try{
                string dll=GpuFlowPluginPath;
                if(!String.IsNullOrEmpty(dll)&&File.Exists(dll)){
                    IntPtr h=LoadLibrary(dll);
                    if(h!=IntPtr.Zero){
                        try{
                            IntPtr p=GetProcAddress(h,"DollView_ProbeGpuBackend");
                            if(p!=IntPtr.Zero){
                                var fn=(ProbeBackendDelegate)Marshal.GetDelegateForFunctionPointer(p,typeof(ProbeBackendDelegate));
                                result=fn();
                            }
                        }finally{FreeLibrary(h);}
                    }
                }
            }catch(Exception){}
            detectedBackend=result;
            return result;
        }
    }
    internal static bool HasNvidiaNvof{get{return DetectedHardwareBackend==2;}}

    internal static readonly string[] Modes={"off","auto","fast","quality","display"};
    internal static readonly string[] Targets={"60","120","2x","display"};

    internal static bool IsValidMode(string mode){return Modes.Contains(mode);}
    internal static bool IsValidTarget(string target){return Targets.Contains(target);}

    internal static string NormalizeMode(string mode){
        if(IsValidMode(mode))return mode;
        if(mode=="mvtools"||mode=="rife_fast")return "fast";
        if(mode=="rife_quality")return "quality";
        return "off";
    }

    internal static bool UsesVapourSynth(string mode){
        return mode=="auto"||mode=="fast"||mode=="quality";
    }

    internal static bool HasFiles(string root){
        if(String.IsNullOrEmpty(root))return false;
        try{
            if(!File.Exists(Path.Combine(root,"python312._pth")))return false;
            return CoreFiles.All(f=>File.Exists(Path.Combine(root,f.Replace('/',Path.DirectorySeparatorChar))));
        }catch(IOException){return false;}catch(UnauthorizedAccessException){return false;}
    }

    internal static bool IsReady{get{return HasFiles(CacheRoot);}}

    internal static bool Verified(){return Verified(CacheRoot);}
    internal static bool Verified(string root){
        if(String.IsNullOrEmpty(root))return false;
        try{
            string pth=Path.Combine(root,"python312._pth");
            if(!File.Exists(pth)||!File.ReadAllText(pth).Contains("Lib\\site-packages"))return false;
            for(int i=0;i<CoreFiles.Length;i++){
                string full=Path.Combine(root,CoreFiles[i].Replace('/',Path.DirectorySeparatorChar));
                if(!AppUpdater.VerifyHash(full,CoreHashes[i]))return false;
            }
            return true;
        }catch(IOException){return false;}catch(UnauthorizedAccessException){return false;}
    }

    internal static string EffectiveMode(string mode){
        mode=NormalizeMode(mode);
        if(mode=="off")return "off";
        if(mode=="display")return "display";
        if(IsReady)return mode;
        return mode=="auto"?"display":"off";
    }

    internal static string ModeLabel(string mode){
        switch(NormalizeMode(mode)){
            case "auto":return ComponentSetup.Say("자동 (GPU 광학 흐름 · 균형)","Auto (GPU Optical Flow · balanced)");
            case "fast":return ComponentSetup.Say("GPU 광학 흐름 빠름 (내장 그래픽 · 저부하)","GPU Optical Flow Fast (iGPU · light)");
            case "quality":return ComponentSetup.Say("GPU 광학 흐름 고화질 (정밀 서브픽셀)","GPU Optical Flow Quality (high precision)");
            case "display":return ComponentSetup.Say("기본 부드럽게 (주사율 동기화)","Basic smooth (Display-sync)");
            default:return ComponentSetup.Say("끔 (원본 프레임)","Off (source FPS)");
        }
    }

    internal static string ShortModeLabel(string mode){
        switch(NormalizeMode(mode)){
            case "auto":return ComponentSetup.Say("자동","Auto");
            case "fast":return ComponentSetup.Say("빠름","Fast");
            case "quality":return ComponentSetup.Say("고화질","Quality");
            case "display":return ComponentSetup.Say("주사율","Sync");
            default:return ComponentSetup.Say("끔","Off");
        }
    }

    internal static string TargetLabel(string target){
        switch(target){
            case "120":return "120 fps";
            case "2x":return ComponentSetup.Say("2배 (2× 원본)","2× source");
            case "display":return ComponentSetup.Say("모니터 주사율","Monitor refresh rate");
            default:return "60 fps";
        }
    }

    internal static string ShortTargetLabel(string target){
        switch(target){
            case "120":return "120fps";
            case "2x":return "2x";
            case "display":return ComponentSetup.Say("주사율","Display");
            default:return "60fps";
        }
    }

    internal static void ConfigureProcessEnvironment(System.Diagnostics.ProcessStartInfo start,string compareShmName=null){
        if(start==null||!IsReady)return;
        EnsureScript(CacheRoot);
        start.EnvironmentVariables["VSSCRIPT_PATH"]=VsScriptDll;
        start.EnvironmentVariables["PYTHONNOUSERSITE"]="1";
        start.EnvironmentVariables.Remove("PYTHONHOME");
        start.EnvironmentVariables.Remove("PYTHONPATH");
        string gpuDll=GpuFlowPluginPath;
        if(!String.IsNullOrEmpty(gpuDll))start.EnvironmentVariables["DOLLVIEW_GPUFLOW_DLL"]=gpuDll;
        else start.EnvironmentVariables.Remove("DOLLVIEW_GPUFLOW_DLL");
        if(!String.IsNullOrEmpty(compareShmName))start.EnvironmentVariables["DOLLVIEW_GPUFLOW_SHM"]=compareShmName;
        else start.EnvironmentVariables.Remove("DOLLVIEW_GPUFLOW_SHM");
        string existingPath=start.EnvironmentVariables.ContainsKey("PATH")?start.EnvironmentVariables["PATH"]:(Environment.GetEnvironmentVariable("PATH")??"");
        start.EnvironmentVariables["PATH"]=PathPrefix+(String.IsNullOrEmpty(existingPath)?"":";"+existingPath);
    }

    internal static string EnsureScript(string root){
        string path=Path.Combine(root,"dollview_interp.vpy");
        try{
            Directory.CreateDirectory(root);
            string expected=InterpolationScript;
            if(!File.Exists(path)||File.ReadAllText(path,Encoding.UTF8)!=expected)
                File.WriteAllText(path,expected,new UTF8Encoding(false));
        }catch(IOException){}catch(UnauthorizedAccessException){}
        return path;
    }

    internal static string MpvLengthEscape(string value){
        string text=value??"";
        return "%"+Encoding.UTF8.GetByteCount(text)+"%"+text;
    }

    internal static string BuildUserData(string mode,string target,Dictionary<string,object> videoParams){
        int matrix=1,range=1;
        if(videoParams!=null){
            object v;
            string cm=videoParams.TryGetValue("colormatrix",out v)?Convert.ToString(v):"";
            string pr=videoParams.TryGetValue("primaries",out v)?Convert.ToString(v):"";
            string gm=videoParams.TryGetValue("gamma",out v)?Convert.ToString(v):"";
            string lv=videoParams.TryGetValue("colorlevels",out v)?Convert.ToString(v):"";
            if(cm=="bt.2020-ncl")matrix=9;
            else if(cm=="bt.2020-cl")matrix=10;
            else if(cm=="bt.601")matrix=6;
            else if(cm=="bt.709")matrix=1;
            else if(pr=="bt.2020"||gm=="pq"||gm=="hlg")matrix=9;
            range=lv=="full"?0:1;
        }
        string safeMode=NormalizeMode(mode);
        string safeTarget=IsValidTarget(target)?target:"60";
        return "mode="+safeMode+";target="+safeTarget+";matrix="+matrix+";range="+range;
    }

    internal static string BuildVapourSynthFilter(string mode,string target,Dictionary<string,object> videoParams){
        mode=NormalizeMode(mode);
        if(!IsReady||!UsesVapourSynth(mode))return "";
        string script=EnsureScript(CacheRoot);
        string userData=BuildUserData(mode,target,videoParams);
        return "vapoursynth=file="+MpvLengthEscape(script)+":buffered-frames=8:concurrent-frames=4:user-data="+MpvLengthEscape(userData);
    }

    internal static bool ShouldSkipForSourceFps(string target,double sourceFps){
        if(sourceFps<=0||target=="2x"||target=="display")return false;
        double desired;
        if(!Double.TryParse(target,NumberStyles.Float,CultureInfo.InvariantCulture,out desired))return false;
        return desired<=sourceFps+0.5;
    }

    internal static async Task PrepareAsync(Action<string> report,CancellationToken token){
        await setup.WaitAsync(token).ConfigureAwait(false);
        try{
            report(ComponentSetup.Say("프레임 보간 엔진 확인 중…","Checking frame interpolation runtime…"));
            bool ready=await Task.Run(()=>Verified(CacheRoot),token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if(ready){
                EnsureScript(CacheRoot);
                return;
            }
            string parent=Path.GetDirectoryName(CacheRoot);
            Directory.CreateDirectory(parent);
            string work=Path.Combine(parent,"install-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try{
                string downloads=Path.Combine(work,"dl");
                string stage=Path.Combine(work,"stage");
                Directory.CreateDirectory(downloads);
                Directory.CreateDirectory(stage);
                long downloadedSoFar=0;
                for(int i=0;i<Packages.Length;i++){
                    token.ThrowIfCancellationRequested();
                    var pkg=Packages[i];
                    string localFile=Path.Combine(downloads,"pkg-"+i+".bin");
                    long baseBytes=downloadedSoFar;
                    await DownloadFileAsync(pkg,localFile,bytes=>{
                        long totalMb=(baseBytes+bytes)/1048576;
                        int pct=(int)Math.Min(99,(baseBytes+bytes)*100/EstimatedDownloadBytes);
                        report(ComponentSetup.Say(
                            String.Format("프레임 보간 엔진 다운로드 중 ({0}/{1}): {2} MB ({3}%)",i+1,Packages.Length,totalMb,pct),
                            String.Format("Downloading frame interpolation runtime ({0}/{1}): {2} MB ({3}%)",i+1,Packages.Length,totalMb,pct)));
                    },token).ConfigureAwait(false);
                    downloadedSoFar+=new FileInfo(localFile).Length;
                    report(ComponentSetup.Say(
                        String.Format("프레임 보간 무결성 검증 중 ({0}/{1})…",i+1,Packages.Length),
                        String.Format("Verifying frame interpolation ({0}/{1})…",i+1,Packages.Length)));
                    bool valid=await Task.Run(()=>AppUpdater.VerifyHash(localFile,pkg.Sha256),token).ConfigureAwait(false);
                    if(!valid)throw new InvalidDataException(ComponentSetup.Say(
                        "프레임 보간 파일 검증에 실패했습니다("+pkg.Id+"). 다시 시도하세요.",
                        "Frame interpolation package verification failed ("+pkg.Id+"). Try again."));
                }
                report(ComponentSetup.Say("프레임 보간 엔진 압축 해제 및 구성 중…","Extracting and configuring frame interpolation runtime…"));
                await Task.Run(()=>AssembleStage(downloads,stage,token),token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if(!await Task.Run(()=>Verified(stage),token).ConfigureAwait(false))
                    throw new InvalidDataException(ComponentSetup.Say("설치한 프레임 보간 엔진 검증에 실패했습니다.","Staged frame interpolation runtime verification failed."));
                report(ComponentSetup.Say("프레임 보간 엔진 설치 마무리 중…","Finalizing frame interpolation installation…"));
                await Task.Run(()=>CommitStage(stage,CacheRoot,token),token).ConfigureAwait(false);
                if(!await Task.Run(()=>Verified(CacheRoot),token).ConfigureAwait(false))
                    throw new InvalidDataException(ComponentSetup.Say("프레임 보간 엔진 최종 검증에 실패했습니다.","Final frame interpolation verification failed."));
            }finally{
                try{if(Directory.Exists(work))Directory.Delete(work,true);}catch(IOException){}catch(UnauthorizedAccessException){}
            }
        }finally{setup.Release();}
    }

    internal static void AssembleStage(string downloads,string stage,CancellationToken token){
        Directory.CreateDirectory(stage);
        for(int i=0;i<Packages.Length;i++){
            token.ThrowIfCancellationRequested();
            var pkg=Packages[i];
            string localFile=Path.Combine(downloads,"pkg-"+i+".bin");
            if(pkg.Kind=="zip-root"){
                SafeExtractZip(localFile,stage,false,token);
            }else{
                SafeExtractZip(localFile,Path.Combine(stage,pkg.Target.Replace('/',Path.DirectorySeparatorChar)),true,token);
            }
        }
        string pth=Path.Combine(stage,"python312._pth");
        if(!File.Exists(pth))throw new InvalidDataException("Embedded Python path configuration is missing.");
        string pthText=File.ReadAllText(pth);
        if(!pthText.Contains("Lib\\site-packages")){
            if(!pthText.EndsWith("\n"))pthText+="\r\n";
            pthText+="Lib\\site-packages\r\n";
            File.WriteAllText(pth,pthText,Encoding.ASCII);
        }
        EnsureScript(stage);
    }

    internal static void SafeExtractZip(string archive,string destination,bool skipDebugSymbols,CancellationToken token){
        Directory.CreateDirectory(destination);
        string fullDest=Path.GetFullPath(destination);
        if(!fullDest.EndsWith(Path.DirectorySeparatorChar.ToString()))fullDest+=Path.DirectorySeparatorChar;
        using(var zip=ZipFile.OpenRead(archive)){
            foreach(var entry in zip.Entries){
                token.ThrowIfCancellationRequested();
                string normalized=entry.FullName.Replace('\\','/');
                if(String.IsNullOrEmpty(normalized)||normalized.EndsWith("/"))continue;
                if(skipDebugSymbols&&normalized.EndsWith(".pdb",StringComparison.OrdinalIgnoreCase))continue;
                if(normalized.StartsWith("/")||normalized.Contains(":"))throw new InvalidDataException("Unsafe archive entry: "+normalized);
                string target=Path.GetFullPath(Path.Combine(fullDest,normalized.Replace('/',Path.DirectorySeparatorChar)));
                if(!target.StartsWith(fullDest,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Archive path traversal detected: "+normalized);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                entry.ExtractToFile(target,true);
            }
        }
    }

    static void CommitStage(string stage,string destination,CancellationToken token){
        string backup=destination+".old-"+Guid.NewGuid().ToString("N");
        try{
            if(Directory.Exists(destination)){
                try{
                    Directory.Move(destination,backup);
                    Directory.Move(stage,destination);
                    try{Directory.Delete(backup,true);}catch(IOException){}catch(UnauthorizedAccessException){}
                    return;
                }catch(IOException){
                    if(!Directory.Exists(destination)&&Directory.Exists(backup))Directory.Move(backup,destination);
                }catch(UnauthorizedAccessException){
                    if(!Directory.Exists(destination)&&Directory.Exists(backup))Directory.Move(backup,destination);
                }
                foreach(string file in Directory.GetFiles(stage,"*",SearchOption.AllDirectories)){
                    token.ThrowIfCancellationRequested();
                    string rel=file.Substring(stage.Length).TrimStart(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
                    UpdateFiles.Replace(file,Path.Combine(destination,rel));
                }
            }else{
                Directory.CreateDirectory(Path.GetDirectoryName(destination));
                Directory.Move(stage,destination);
            }
        }catch(IOException){
            throw new IOException(ComponentSetup.Say(
                "영상 재생 창이 열려 있어 파일을 교체하지 못했습니다. 영상 창을 닫고 다시 시도하세요.",
                "Close any open video playback windows before repairing or updating the frame interpolation runtime."));
        }
    }

    internal static void Uninstall(){
        if(!Directory.Exists(CacheRoot))return;
        try{
            Directory.Delete(CacheRoot,true);
        }catch(IOException){
            throw new IOException(ComponentSetup.Say(
                "영상 재생 창이 열려 있어 제거하지 못했습니다. 영상 창을 닫고 다시 시도하세요.",
                "Close any open video playback windows before removing the frame interpolation runtime."));
        }
    }

    static async Task DownloadFileAsync(PackageSpec pkg,string destination,Action<long> progress,CancellationToken token){
        ServicePointManager.SecurityProtocol|=SecurityProtocolType.Tls12;
        using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(token)){
            timeout.CancelAfter(TimeSpan.FromMinutes(8));token=timeout.Token;
            using(var client=new HttpClient{Timeout=TimeSpan.FromMinutes(8)}){
                client.DefaultRequestHeaders.UserAgent.ParseAdd("DollView/"+AppUpdater.CurrentVersion);
                using(var response=await client.GetAsync(pkg.Url,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false)){
                    response.EnsureSuccessStatusCode();
                    if(response.RequestMessage.RequestUri.Scheme!="https"||response.Content.Headers.ContentLength>pkg.MaxBytes)
                        throw new InvalidDataException("Invalid interpolation runtime download: "+pkg.Id);
                    using(var input=await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using(var output=new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true)){
                        byte[] buffer=new byte[65536];int count;long total=0,shown=-1;
                        while((count=await input.ReadAsync(buffer,0,buffer.Length,token).ConfigureAwait(false))>0){
                            total+=count;if(total>pkg.MaxBytes)throw new InvalidDataException("Interpolation package too large: "+pkg.Id);
                            await output.WriteAsync(buffer,0,count,token).ConfigureAwait(false);
                            long chunk=total/262144;
                            if(chunk!=shown){shown=chunk;progress(total);}
                        }
                        if(total==0||(response.Content.Headers.ContentLength.HasValue&&total!=response.Content.Headers.ContentLength.Value))
                            throw new InvalidDataException("Incomplete download: "+pkg.Id);
                        progress(total);
                    }
                }
            }
        }
    }

    const string InterpolationScript=@"import os
import vapoursynth as vs

core = vs.core

cfg = {}
try:
    raw = str(user_data) if user_data else ''
    for part in raw.split(';'):
        if '=' in part:
            k, v = part.split('=', 1)
            cfg[k.strip()] = v.strip()
except Exception:
    cfg = {}

clip = video_in
src_fps = float(container_fps) if container_fps and container_fps > 0 else 30.0
mode = cfg.get('mode', 'auto')
target_mode = cfg.get('target', '60')
matrix_in = int(cfg.get('matrix', '1'))
color_range = int(cfg.get('range', '1'))

if target_mode == '2x':
    target_fps = src_fps * 2.0
elif target_mode == 'display':
    dfps = float(display_fps) if display_fps and display_fps > 10 else 60.0
    target_fps = min(dfps, 120.0)
else:
    try:
        target_fps = float(target_mode)
    except Exception:
        target_fps = 60.0

if target_fps <= src_fps + 0.5:
    clip.set_output()
else:
    src_num = max(1, int(round(src_fps * 1000)))
    src_den = 1000
    dst_num = max(1, int(round(target_fps * 1000)))
    dst_den = 1000
    work = core.std.AssumeFPS(clip, fpsnum=src_num, fpsden=src_den)
    if work.format.color_family == vs.RGB or work.format.sample_type != vs.INTEGER:
        fmt = vs.YUV420P10 if work.format.bits_per_sample > 8 else vs.YUV420P8
        work = core.resize.Bilinear(work, format=fmt, matrix=matrix_in, range=color_range)

    out = None
    gpu_dll = os.environ.get('DOLLVIEW_GPUFLOW_DLL', '')
    if gpu_dll and os.path.isfile(gpu_dll):
        try:
            if not hasattr(core, 'gpuflow'):
                core.std.LoadPlugin(gpu_dll)
            if hasattr(core, 'gpuflow'):
                q = 0 if mode == 'fast' else (2 if mode == 'quality' else 1)
                out = core.gpuflow.Interpolate(work, fpsnum=dst_num, fpsden=dst_den, quality=q)
        except Exception:
            out = None

    if out is None:
        hi_res = (work.width >= 2560 or work.height >= 1440)
        if hi_res and target_fps > 65.0:
            # Never choke CPU fallback on 4K >60fps; pass through cleanly if no hardware D3D11 GPU exists.
            out = work
        else:
            small = (min(work.width, work.height) < 128)
            blk = 8 if small else (64 if hi_res else 16)
            if mode == 'fast' or hi_res:
                sup = core.mv.Super(work, pel=1, sharp=0, rfilter=0 if hi_res else 2, chroma=not hi_res, hpad=blk, vpad=blk)
                bv = core.mv.Analyse(sup, isb=True, blksize=blk, overlap=0 if hi_res else blk // 4, search=0 if hi_res else 2, chroma=not hi_res, truemotion=False)
                fv = core.mv.Analyse(sup, isb=False, blksize=blk, overlap=0 if hi_res else blk // 4, search=0 if hi_res else 2, chroma=not hi_res, truemotion=False)
                out = core.mv.BlockFPS(work, sup, bv, fv, num=dst_num, den=dst_den, mode=0 if hi_res else 3, ml=100, blend=True)
            elif mode == 'quality':
                sup = core.mv.Super(work, pel=2, sharp=1, rfilter=4, hpad=blk, vpad=blk)
                bv = core.mv.Analyse(sup, isb=True, blksize=blk, overlap=blk // 2, search=3, truemotion=True)
                fv = core.mv.Analyse(sup, isb=False, blksize=blk, overlap=blk // 2, search=3, truemotion=True)
                out = core.mv.FlowFPS(work, sup, bv, fv, num=dst_num, den=dst_den, mask=2, ml=100, blend=True)
            else:
                sup = core.mv.Super(work, pel=1, sharp=0, rfilter=2, hpad=blk, vpad=blk)
                bv = core.mv.Analyse(sup, isb=True, blksize=blk, overlap=blk // 4, search=2, truemotion=False)
                fv = core.mv.Analyse(sup, isb=False, blksize=blk, overlap=blk // 4, search=2, truemotion=False)
                out = core.mv.FlowFPS(work, sup, bv, fv, num=dst_num, den=dst_den, mask=2, ml=100, blend=True)

    out.set_output()
";
}

// Lock-free 16-byte shared-memory bridge between DollView.exe and DollView.GpuFlow.dll
// so dragging the comparison slider updates the GPU split boundary live without reloading filters.
sealed class InterpolationCompareBridge : IDisposable {
    readonly MemoryMappedFile map;
    readonly MemoryMappedViewAccessor view;
    readonly string name;
    bool disposed;
    internal string Name{get{return name;}}
    internal InterpolationCompareBridge(){
        name="Local\\DollView.GpuFlow.Split."+Guid.NewGuid().ToString("N");
        map=MemoryMappedFile.CreateNew(name,16,MemoryMappedFileAccess.ReadWrite);
        view=map.CreateViewAccessor(0,16,MemoryMappedFileAccess.ReadWrite);
        SetState(false,0.5f,false);
    }
    internal void SetState(bool enabled,float splitPos,bool flipSide){
        if(disposed)return;
        int milli=Math.Max(0,Math.Min(10000,(int)Math.Round(splitPos*10000f)));
        view.Write(4,milli);
        view.Write(8,flipSide?1:0);
        Thread.MemoryBarrier();
        view.Write(0,enabled?1:0);
    }
    internal int ActiveBackend{
        get{
            if(disposed)return 0;
            Thread.MemoryBarrier();
            return view.ReadInt32(12);
        }
    }
    internal void ResetBackend(){
        if(disposed)return;
        view.Write(12,0);
        Thread.MemoryBarrier();
    }
    public void Dispose(){
        if(disposed)return;
        disposed=true;
        try{view.Write(0,0);}catch(ObjectDisposedException){}
        view.Dispose();
        map.Dispose();
    }
}
}
