using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

class InterpolationChecks {
    static readonly BindingFlags All=BindingFlags.Static|BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    static Assembly app;
    static Type runtime,ui;

    static object Get(object o,string name){var f=o.GetType().GetField(name,All);if(f!=null)return f.GetValue(o);var p=o.GetType().GetProperty(name,All);return p.GetValue(o,null);}
    static void Set(object o,string name,object value){o.GetType().GetField(name,All).SetValue(o,value);}
    static object Call(object o,string name,params object[] args){try{return o.GetType().GetMethod(name,All).Invoke(o,args);}catch(TargetInvocationException ex){throw ex.InnerException;}}
    static object CallStatic(Type t,string name,params object[] args){try{var m=t.GetMethods(All).First(x=>x.Name==name&&x.GetParameters().Length==args.Length);return m.Invoke(null,args);}catch(TargetInvocationException ex){throw ex.InnerException;}}
    static void Check(bool condition,string message){if(!condition)throw new Exception("FAIL: "+message);Console.WriteLine("PASS "+message);Console.Out.Flush();}
    static void Pump(int ms){var w=Stopwatch.StartNew();while(w.ElapsedMilliseconds<ms){Application.DoEvents();Thread.Sleep(2);}}
    static void Wait(Func<bool> cond,Func<string> reason,int timeout=20000){var w=Stopwatch.StartNew();while(!cond()&&w.ElapsedMilliseconds<timeout)Pump(10);if(!cond())throw new Exception("Timeout: "+reason());}
    static void Wait(Func<bool> cond,string reason,int timeout=20000){Wait(cond,()=>reason,timeout);}
    static object Command(Form viewer,params object[] command){
        var task=(Task<object>)Call(Get(viewer,"player"),"Command",new object[]{command});
        Wait(()=>task.IsCompleted,"IPC "+command[0]);
        return task.GetAwaiter().GetResult();
    }
    static object TryProp(Form viewer,string name){try{return Command(viewer,"get_property",name);}catch(InvalidOperationException){return null;}}
    static void Loaded(Form viewer,string file){
        Wait(()=>(bool)Get(viewer,"ready")&&String.Equals((string)Get(viewer,"current"),file,StringComparison.OrdinalIgnoreCase),()=>{
            var st=Get(viewer,"startup") as Task;
            return "load "+file+" | details="+((Label)Get(viewer,"details")).Text+" | startup="+(st==null?"null":st.Status.ToString()+"/"+st.Exception)+" | mpv="+Get(Get(viewer,"player"),"LastError");
        });
    }

    static void UnitChecks(string scratch){
        // 1. Legacy mode normalization
        Check((string)CallStatic(runtime,"NormalizeMode","rife_fast")=="fast","migrates legacy rife_fast to fast");
        Check((string)CallStatic(runtime,"NormalizeMode","rife_quality")=="quality","migrates legacy rife_quality to quality");
        Check((string)CallStatic(runtime,"NormalizeMode","mvtools")=="fast","migrates legacy mvtools to fast");
        Check((string)CallStatic(runtime,"NormalizeMode","unknown")=="off","invalid mode safely falls back to off");

        // 2. UTF-8 length escaping for Korean/space/colon paths
        string krPath=@"C:\Users\홍길동\AppData\Local\LumaView\dollview_interp.vpy";
        string esc=(string)CallStatic(runtime,"MpvLengthEscape",krPath);
        int utf8Bytes=System.Text.Encoding.UTF8.GetByteCount(krPath);
        Check(esc=="%"+utf8Bytes+"%"+krPath,"mpv length-escape uses exact UTF-8 byte count for Korean paths");

        // 3. Color metadata mapping for SDR, HDR10 (PQ), HLG
        string sdrData=(string)CallStatic(runtime,"BuildUserData","fast","60",new Dictionary<string,object>{{"colormatrix","bt.709"},{"primaries","bt.709"},{"gamma","bt.1886"},{"colorlevels","limited"}});
        Check(sdrData=="mode=fast;target=60;matrix=1;range=1","maps SDR BT.709 color metadata");
        string hdrData=(string)CallStatic(runtime,"BuildUserData","quality","60",new Dictionary<string,object>{{"colormatrix","bt.2020-ncl"},{"primaries","bt.2020"},{"gamma","pq"},{"colorlevels","limited"}});
        Check(hdrData=="mode=quality;target=60;matrix=9;range=1","maps HDR10 PQ BT.2020 color metadata");
        string hlgData=(string)CallStatic(runtime,"BuildUserData","auto","display",new Dictionary<string,object>{{"colormatrix","bt.2020-ncl"},{"primaries","bt.2020"},{"gamma","hlg"},{"colorlevels","full"}});
        Check(hlgData=="mode=auto;target=display;matrix=9;range=0","maps HLG BT.2020 full-range metadata");

        // 4. Source FPS skip logic
        Check((bool)CallStatic(runtime,"ShouldSkipForSourceFps","60",60.0),"skips VapourSynth when source already meets 60fps target");
        Check(!(bool)CallStatic(runtime,"ShouldSkipForSourceFps","60",29.97),"interpolates 30fps video to 60fps");
        Check(!(bool)CallStatic(runtime,"ShouldSkipForSourceFps","120",60.0),"interpolates 60fps video to 120fps");
        Check(!(bool)CallStatic(runtime,"ShouldSkipForSourceFps","2x",60.0),"2x mode never skips based on 60fps");

        // 5. Fallback behavior when runtime is absent
        string origRoot=(string)runtime.GetField("CacheRoot",All).GetValue(null);
        string missing=Path.Combine(scratch,"missing-runtime");
        runtime.GetField("CacheRoot",All).SetValue(null,missing);
        try{
            Check(!(bool)runtime.GetProperty("IsReady",All).GetValue(null,null),"missing interpolation runtime detected");
            Check((string)CallStatic(runtime,"EffectiveMode","auto")=="display","auto mode degrades cleanly to mpv display-sync when uninstalled");
            Check((string)CallStatic(runtime,"EffectiveMode","fast")=="off","explicit optical flow mode returns off when uninstalled");
            Check((string)CallStatic(runtime,"EffectiveMode","display")=="display","display mode works without installation");
            try{((Task)CallStatic(runtime,"PrepareAsync",(Action<string>)(s=>{}),new CancellationToken(true))).GetAwaiter().GetResult();throw new Exception("Cancellation ignored");}
            catch(OperationCanceledException){}
            Check(!Directory.Exists(missing),"cancelled interpolation setup leaves no directory");
        }finally{runtime.GetField("CacheRoot",All).SetValue(null,origRoot);}

        // 6. Zip-Slip traversal protection
        string evilZip=Path.Combine(scratch,"evil.zip");
        using(var zip=ZipFile.Open(evilZip,ZipArchiveMode.Create)){
            var entry=zip.CreateEntry("../escape.txt");
            using(var w=new StreamWriter(entry.Open()))w.Write("bad");
        }
        bool rejected=false;
        try{CallStatic(runtime,"SafeExtractZip",evilZip,Path.Combine(scratch,"extract"),false,CancellationToken.None);}
        catch(InvalidDataException){rejected=true;}
        Check(rejected,"SafeExtractZip rejects Zip-Slip path traversal");

        // 7. Settings persistence round-trip
        string origSettings=(string)ui.GetField("SettingsPath",All).GetValue(null);
        string testIni=Path.Combine(scratch,"interp-settings.ini");
        ui.GetField("SettingsPath",All).SetValue(null,testIni);
        try{
            ui.GetField("InterpolationMode",All).SetValue(null,"quality");
            ui.GetField("InterpolationTarget",All).SetValue(null,"120");
            ui.GetMethod("Save",All).Invoke(null,new object[]{"ko","dark"});
            ui.GetField("InterpolationMode",All).SetValue(null,"off");
            ui.GetField("InterpolationTarget",All).SetValue(null,"60");
            ui.GetMethod("Load",All).Invoke(null,null);
            Check((string)ui.GetField("InterpolationMode",All).GetValue(null)=="quality","interpolation mode persists across reload");
            Check((string)ui.GetField("InterpolationTarget",All).GetValue(null)=="120","interpolation target persists across reload");
        }finally{
            ui.GetField("SettingsPath",All).SetValue(null,origSettings);
            ui.GetField("InterpolationMode",All).SetValue(null,"off");
            ui.GetField("InterpolationTarget",All).SetValue(null,"60");
        }
    }

    static void LivePlaybackChecks(string fixtureDir,string runtimeRoot){
        string sdr=Path.Combine(fixtureDir,"sdr.mp4");
        string hdr=Path.Combine(fixtureDir,"hdr10.mp4");
        string origRoot=(string)runtime.GetField("CacheRoot",All).GetValue(null);
        string origSettings=(string)ui.GetField("SettingsPath",All).GetValue(null);
        string testIni=Path.Combine(fixtureDir,"live-settings-"+Guid.NewGuid().ToString("N")+".ini");
        runtime.GetField("CacheRoot",All).SetValue(null,runtimeRoot);
        ui.GetField("SettingsPath",All).SetValue(null,testIni);
        ui.GetMethod("Load",All).Invoke(null,null);
        try{
            Check((bool)CallStatic(runtime,"Verified",runtimeRoot),"isolated interpolation runtime passes SHA-256 verification");
            ui.GetField("InterpolationMode",All).SetValue(null,"off");
            ui.GetField("InterpolationTarget",All).SetValue(null,"60");

            using(var view=(Form)Activator.CreateInstance(app.GetType("LumaView.VideoViewer"),new object[]{sdr,new Rectangle(60,60,1050,700)})){
                try{
                view.Show();Loaded(view,sdr);
                var interpBadge=(Label)Get(view,"interpBadge");
                var hdrBadge=(Label)Get(view,"hdrBadge");
                var interpBtn=(Button)Get(view,"interpFooterButton");
                var fullBtn=(Button)Get(view,"fullscreenFooterButton");
                var interpPopup=(ContextMenuStrip)Get(view,"interpPopup");
                Check(interpBtn.Visible&&fullBtn.Visible,"bottom bar shows interpolation settings and fullscreen icon buttons");
                Check(interpBtn.Text==""&&fullBtn.Text=="","footer icon buttons use crisp vector drawing with no text");
                Check(fullBtn.Left>=interpBtn.Right-1,"fullscreen icon sits to the right of interpolation settings icon");
                interpBtn.PerformClick();Pump(80);
                Check(interpPopup.Visible&&interpPopup.Items.Count>=9,"clicking bottom gear icon opens interpolation settings popup");
                interpPopup.Close();Pump(40);
                fullBtn.PerformClick();Pump(120);
                Check((bool)Get(view,"fullscreen")&&(bool)fullBtn.GetType().GetProperty("IsFullscreen").GetValue(fullBtn,null),"bottom fullscreen icon enters fullscreen and updates icon state");
                var detailsOverlay=(Form)Get(view,"detailsOverlay");
                var detailsBtn=(ToolStripButton)Get(view,"detailsButton");
                var detailsLabel=(Label)Get(view,"details");
                var procKey=view.GetType().GetMethod("ProcessCmdKey",All);
                object[] tabArgs=new object[]{new Message(),Keys.Tab};
                procKey.Invoke(view,tabArgs);Pump(100);
                Check(detailsBtn.Checked&&detailsOverlay.Visible,"Tab shows fullscreen details HUD overlay even when top bar is hidden");
                procKey.Invoke(view,tabArgs);Pump(80);
                Check(!detailsBtn.Checked&&!detailsOverlay.Visible,"second Tab hides fullscreen details HUD overlay");
                procKey.Invoke(view,tabArgs);Pump(80);
                if(fullBtn.Visible)fullBtn.PerformClick();else typeof(Button).GetMethod("OnClick",All).Invoke(fullBtn,new object[]{EventArgs.Empty});
                Pump(120);
                Check(!(bool)Get(view,"fullscreen")&&!(bool)fullBtn.GetType().GetProperty("IsFullscreen").GetValue(fullBtn,null),"bottom fullscreen icon returns to windowed mode");
                Check(!detailsOverlay.Visible&&detailsLabel.Visible,"exiting fullscreen switches details from HUD overlay to docked panel");
                procKey.Invoke(view,tabArgs);Pump(60);
                Check(!detailsBtn.Checked&&!detailsLabel.Visible,"Tab hides docked details panel in windowed mode");
                Check(!interpBadge.Visible,"interpolation badge hidden when off");
                Check(!Convert.ToBoolean(Command(view,"get_property","interpolation")),"mpv interpolation disabled when off");

                // Display-sync mode
                Call(view,"SetInterpolationMode","display");
                Wait(()=>Convert.ToBoolean(Command(view,"get_property","interpolation")),"display-sync interpolation enabled");
                Check(Convert.ToString(Command(view,"get_property","video-sync"))=="display-resample","display-sync sets video-sync=display-resample");
                Check(interpBadge.Visible&&interpBadge.Text=="SYNC","display-sync badge visible");

                // Auto mode (Direct3D 11 GPU Optical Flow) -> 60fps
                Check((bool)runtime.GetProperty("HasGpuFlowPlugin",All).GetValue(null,null),"DollView.GpuFlow.dll is present alongside DollView.exe");
                Call(view,"SetInterpolationMode","auto");
                Wait(()=>{
                    var fpsObj=TryProp(view,"estimated-vf-fps");
                    return fpsObj!=null&&Convert.ToDouble(fpsObj)>=54.0;
                },()=>"Auto GPU optical flow reaches ~60 fps | fps="+TryProp(view,"estimated-vf-fps"),20000);
                string hwJson=new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(TryProp(view,"hwdec"));
                Check(hwJson.Contains("auto-copy"),"auto mode activates hwdec=auto-copy ("+hwJson+")");
                Pump(120);
                int backendAuto=(int)Get(view,"ActiveGpuBackend");
                string expectedAutoBadge=backendAuto==2?"NVIDIA 60":"GPU 60";
                Check(interpBadge.Visible&&interpBadge.Text==expectedAutoBadge,"auto mode badge displayed ("+interpBadge.Text+", backend="+backendAuto+")");
                Check((bool)interpBtn.GetType().GetProperty("Active").GetValue(interpBtn,null)&&(string)interpBtn.GetType().GetProperty("Badge").GetValue(interpBtn,null)=="60","bottom gear icon reflects active 60fps badge");

                // Flip + Interpolation combined
                Set(view,"flipHorizontal",true);
                Call(view,"ApplyFlip");
                Pump(400);
                string vfJson=new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(TryProp(view,"vf"));
                Check(vfJson.Contains("vapoursynth")&&vfJson.Contains("hflip"),"flip preserves active VapourSynth interpolation filter");
                Set(view,"flipHorizontal",false);Call(view,"ApplyFlip");Pump(300);

                // Fast mode (GPU Optical Flow Fast) -> 60fps
                Command(view,"seek",0,"absolute");
                Command(view,"set_property","pause",false);
                Call(view,"SetInterpolationMode","fast");
                Wait(()=>{
                    var fpsObj=TryProp(view,"estimated-vf-fps");
                    return fpsObj!=null&&Convert.ToDouble(fpsObj)>=54.0&&(interpBadge.Text=="NVIDIA 60"||interpBadge.Text=="GPU 60");
                },()=>"Fast GPU optical flow reaches ~60 fps | fps="+TryProp(view,"estimated-vf-fps")+" | badge="+interpBadge.Text+" | pos="+TryProp(view,"time-pos")+" | eof="+TryProp(view,"eof-reached")+" | pause="+TryProp(view,"pause")+" | err="+Get(Get(view,"player"),"LastError"),20000);
                int backendFast=(int)Get(view,"ActiveGpuBackend");
                Check(interpBadge.Visible&&interpBadge.Text==(backendFast==2?"NVIDIA 60":"GPU 60"),"fast mode badge displayed ("+interpBadge.Text+")");

                // HDR10 + Quality mode (half-pixel FlowFPS) -> 60fps while preserving HDR10 PQ
                Call(view,"SetInterpolationMode","quality");
                Call(view,"OpenDroppedFiles",new object[]{new[]{hdr}});
                Loaded(view,hdr);
                Wait(()=>{
                    var fpsObj=TryProp(view,"estimated-vf-fps");
                    return fpsObj!=null&&Convert.ToDouble(fpsObj)>=54.0;
                },()=>"Quality optical flow reaches ~60 fps on HDR10 | fps="+TryProp(view,"estimated-vf-fps")+" | pos="+TryProp(view,"time-pos")+" | dur="+TryProp(view,"duration")+" | eof="+TryProp(view,"eof-reached")+" | pause="+TryProp(view,"pause")+" | drop="+TryProp(view,"frame-drop-count")+" | vf="+new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(TryProp(view,"vf"))+" | err="+Get(Get(view,"player"),"LastError"),20000);
                Pump(120);
                int backendQuality=(int)Get(view,"ActiveGpuBackend");
                string expectedQualityBadge=backendQuality==2?"NVIDIA HQ 60":"HQ 60";
                Check(interpBadge.Visible&&interpBadge.Text==expectedQualityBadge,"quality mode badge displayed ("+interpBadge.Text+", backend="+backendQuality+")");
                Check(hdrBadge.Visible&&Convert.ToString(Get(view,"sourceColor")).Contains("PQ"),"HDR10 PQ metadata and badge preserved under quality optical flow");

                // Minimum width check with both HDR and interpolation active
                view.Size=new Size(400,310);Pump(120);
                Check(hdrBadge.Visible&&!hdrBadge.Bounds.IntersectsWith(((Label)Get(view,"timing")).Bounds)&&!interpBadge.Visible,"narrow window hides interp badge so HDR badge and timing never collide");
                Check(interpBtn.Visible&&fullBtn.Visible&&fullBtn.Right<=fullBtn.Parent.ClientSize.Width,"bottom gear and fullscreen icons remain visible at minimum width");
                view.Size=new Size(1050,700);Pump(100);

                // Comparison slider (Original | Interpolated): popup menu, shared memory, drag, hflip, fullscreen, auto-enable
                Call(view,"ShowFooterInterpolationMenu");
                Pump(80);
                var compareItem=interpPopup.Items.Cast<ToolStripItem>().OfType<ToolStripMenuItem>().FirstOrDefault(it=>it.Name=="videoInterpCompareItem");
                Check(compareItem!=null&&!compareItem.Checked,"bottom interpolation popup includes compare slider toggle");
                interpPopup.Close();
                Pump(40);

                string shmName=(string)Get(view,"CompareShmName");
                Func<int[]> readShm=()=>{
                    using(var mmf=MemoryMappedFile.OpenExisting(shmName,MemoryMappedFileRights.Read))
                    using(var acc=mmf.CreateViewAccessor(0,16,MemoryMappedFileAccess.Read))
                        return new[]{acc.ReadInt32(0),acc.ReadInt32(4),acc.ReadInt32(8)};
                };

                Call(view,"SetCompareMode",true);
                Pump(100);
                Check((bool)Get(view,"CompareMode")&&(bool)Get(view,"CompareOverlayVisible"),"enabling compare slider activates overlay above video");
                var shmState=readShm();
                Check(shmState[0]==1&&shmState[1]==5000&&shmState[2]==0,"compare slider writes enabled=1, split=50%, flip=0 to GPU shared memory");

                Call(view,"SetCompareSplit",0.25f);
                Pump(80);
                shmState=readShm();
                Check(shmState[0]==1&&shmState[1]==2500&&shmState[2]==0,"dragging compare slider updates shared memory split position immediately");

                view.GetType().GetField("flipHorizontal",All).SetValue(view,true);
                Call(view,"ApplyFlip");
                Pump(100);
                shmState=readShm();
                Check(shmState[0]==1&&shmState[1]==7500&&shmState[2]==1,"horizontal flip mirrors shader split and flip flag so original stays on left");
                view.GetType().GetField("flipHorizontal",All).SetValue(view,false);
                Call(view,"ApplyFlip");
                Pump(100);

                Call(view,"ToggleFullscreen");
                Pump(140);
                Check((bool)Get(view,"CompareOverlayVisible"),"compare slider overlay remains visible in fullscreen");
                Call(view,"ToggleFullscreen");
                Pump(120);

                // Off disables compare mode and clears shared memory flag
                Call(view,"SetInterpolationMode","off");
                Wait(()=>!interpBadge.Visible&&new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(TryProp(view,"hwdec")).Contains("\"auto\""),"turning off restores hwdec=auto and hides badge");
                shmState=readShm();
                Check(!(bool)Get(view,"CompareMode")&&!(bool)Get(view,"CompareOverlayVisible")&&shmState[0]==0,"turning interpolation off automatically closes compare slider");

                // Enabling compare mode while off auto-activates GPU interpolation
                Call(view,"SetCompareMode",true);
                Wait(()=>((bool)Get(view,"CompareOverlayVisible"))&&readShm()[0]==1,"enabling compare slider while off auto-enables GPU interpolation",15000);
                Call(view,"SetCompareMode",false);
                Pump(80);
                Check(!(bool)Get(view,"CompareMode")&&!(bool)Get(view,"CompareOverlayVisible")&&readShm()[0]==0,"disabling compare slider hides overlay while keeping interpolation active");

                Call(view,"SetInterpolationMode","off");
                Wait(()=>!interpBadge.Visible,"final off cleanup completes");
                view.Close();
                }catch(Exception ex){Console.Error.WriteLine("INNER: "+ex);throw;}
            }
        }finally{
            runtime.GetField("CacheRoot",All).SetValue(null,origRoot);
            ui.GetField("SettingsPath",All).SetValue(null,origSettings);
            if(File.Exists(testIni))File.Delete(testIni);
        }
    }

    static void LiveDownloadCheck(string scratch){
        string origRoot=(string)runtime.GetField("CacheRoot",All).GetValue(null);
        string cache=Path.Combine(scratch,"dl-cache");
        runtime.GetField("CacheRoot",All).SetValue(null,cache);
        try{
            using(var cts=new CancellationTokenSource(TimeSpan.FromMinutes(6))){
                ((Task)CallStatic(runtime,"PrepareAsync",(Action<string>)(s=>{if(s.Contains("검증")||s.Contains("마무리"))Console.WriteLine("  "+s);}),cts.Token)).GetAwaiter().GetResult();
                Check((bool)CallStatic(runtime,"Verified",cache),"one-click PrepareAsync downloads 3 packages, verifies SHA-256, and installs runtime");
                int msgs=0;
                ((Task)CallStatic(runtime,"PrepareAsync",(Action<string>)(s=>msgs++),cts.Token)).GetAwaiter().GetResult();
                Check(msgs==1,"second PrepareAsync verifies existing runtime without re-downloading");
                File.WriteAllText(Path.Combine(cache,"Lib","site-packages","vapoursynth","plugins","mvtools.dll"),"corrupt");
                Check(!(bool)CallStatic(runtime,"Verified",cache),"corrupted mvtools plugin detected");
                ((Task)CallStatic(runtime,"PrepareAsync",(Action<string>)(s=>{}),cts.Token)).GetAwaiter().GetResult();
                Check((bool)CallStatic(runtime,"Verified",cache),"retry repairs corrupted interpolation runtime");
                CallStatic(runtime,"Uninstall");
                Check(!Directory.Exists(cache),"Uninstall cleanly removes interpolation runtime");
            }
        }finally{runtime.GetField("CacheRoot",All).SetValue(null,origRoot);}
    }

    [STAThread] static int Main(string[] args){
        try{
            Application.EnableVisualStyles();
            app=Assembly.LoadFrom(Path.GetFullPath(args[0]));
            runtime=app.GetType("LumaView.InterpolationRuntime");
            ui=app.GetType("LumaView.Ui");
            string scratch=Path.Combine(Path.GetFullPath(args[1]),"interp-check-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(scratch);
            UnitChecks(scratch);
            if(args.Length>2&&!String.IsNullOrEmpty(args[2])&&Directory.Exists(args[2])){
                LivePlaybackChecks(Path.GetFullPath(args[1]),Path.GetFullPath(args[2]));
            }
            if(args.Contains("--download")){
                LiveDownloadCheck(scratch);
            }
            Console.WriteLine("PASS frame interpolation test suite");
            return 0;
        }catch(Exception ex){
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
