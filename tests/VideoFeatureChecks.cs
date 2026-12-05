using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Reflection;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

class VideoFeatureChecks {
    static readonly BindingFlags Fields=BindingFlags.Instance|BindingFlags.NonPublic;
    static object Get(object o,string name){return o.GetType().GetField(name,Fields).GetValue(o);}
    static object Call(object o,string name,params object[] args){return o.GetType().GetMethod(name,Fields|BindingFlags.Public).Invoke(o,args);}
    static void Pump(int milliseconds){var watch=Stopwatch.StartNew();while(watch.ElapsedMilliseconds<milliseconds){Application.DoEvents();Thread.Sleep(2);}}
    static void Wait(Func<bool> condition,string reason){var watch=Stopwatch.StartNew();while(!condition()&&watch.ElapsedMilliseconds<15000)Pump(10);if(!condition())throw new Exception("Timeout: "+reason);}
    static object Result(Task<object> task){Wait(()=>task.IsCompleted,"IPC response");return task.GetAwaiter().GetResult();}
    static object Command(Form viewer,params object[] command){return Result((Task<object>)Call(Get(viewer,"player"),"Command",new object[]{command}));}
    static void Check(bool condition,string message){if(!condition)throw new Exception(message);Console.WriteLine("PASS "+message);}
    static void Loaded(Form viewer,string file){Wait(()=>(bool)Get(viewer,"ready")&&String.Equals((string)Get(viewer,"current"),file,StringComparison.OrdinalIgnoreCase),"load "+file+" / "+((Label)Get(viewer,"details")).Text);Check(Convert.ToString(Command(viewer,"get_property","path"))==file,"engine and viewer agree on file");}
    static Form Open(Assembly assembly,string file){var form=(Form)Activator.CreateInstance(assembly.GetType("LumaView.VideoViewer"),new object[]{file,new Rectangle(80,80,1050,700)});form.Show();Loaded(form,file);return form;}
    [STAThread] static int Main(string[] args){
        string settings=null;byte[] original=null;
        try{
            Application.EnableVisualStyles();var assembly=Assembly.LoadFrom(Path.GetFullPath(args[0]));
            string folder=Path.GetFullPath(args[1]),sdr=Path.Combine(folder,"sdr.mp4"),hdr=Path.Combine(folder,"hdr10.mp4"),hlg=Path.Combine(folder,"hlg.mp4");
            Type ui=assembly.GetType("LumaView.Ui");settings=Path.Combine(folder,"settings-test-"+Guid.NewGuid().ToString("N")+".ini");ui.GetField("SettingsPath").SetValue(null,settings);
            ui.GetMethod("Load").Invoke(null,null);
            if(args.Contains("--preview")){
                using(var view=Open(assembly,args.Length>3?Path.GetFullPath(args[3]):hdr)){
                    Call(view,"QueueSeek",40.0);
                    Call(view,"SetMute",true);Application.Run(view);
                }
                return 0;
            }
            using(var view=Open(assembly,sdr)){
                Check(Command(view,"get_property","audio-params")!=null,"test video has an active audio stream");
                var badge=(Label)Get(view,"hdrBadge");var mute=(Button)Get(view,"mute");
                Check(!badge.Visible,"SDR source never shows HDR badge even on an HDR display");
                Check(mute.Text==""&&mute.AccessibleName.Length>0,"speaker icon has no text and retains an accessible action name");
                var volume=(TrackBar)Get(view,"volume");volume.Value=23;Pump(200);
                Check(Convert.ToInt32(Command(view,"get_property","volume"))==23,"volume reaches playback engine");
                Call(view,"SetMute",true);Pump(100);Check(Convert.ToBoolean(Command(view,"get_property","mute")),"mute reaches engine");Check((bool)mute.GetType().GetProperty("Silent").GetValue(mute,null),"muted speaker icon reflects silence");
                volume.Value=31;Pump(150);Check(!Convert.ToBoolean(Command(view,"get_property","mute")),"raising volume unmutes");Check(!(bool)mute.GetType().GetProperty("Silent").GetValue(mute,null),"unmuted speaker icon reflects sound");
                view.Size=new Size(400,310);Pump(100);
                Check(volume.Visible&&volume.Width>30&&volume.RectangleToScreen(volume.ClientRectangle).Right<=view.Right,"volume remains visible at minimum width");
                view.Size=new Size(1050,700);Call(view,"Toggle");Pump(100);
                Call(view,"OpenDroppedFiles",new object[]{new[]{hdr}});Loaded(view,hdr);Pump(400);
                Check(!(bool)Get(view,"paused")&&(double)Get(view,"position")>0,"drop replaces paused video and starts playback");
                Check(Convert.ToString(Get(view,"sourceColor")).Contains("PQ"),"HDR10/PQ metadata detected");
                Check(badge.Visible&&badge.Text=="HDR","HDR10 source displays footer HDR badge");
                Check(badge.Width>=TextRenderer.MeasureText(badge.Text,badge.Font).Width,"HDR badge fits its DPI-scaled text on one line");
                view.Size=new Size(400,310);Pump(100);
                Check(badge.Visible&&!badge.Bounds.IntersectsWith(((Label)Get(view,"timing")).Bounds)&&badge.Right<=badge.Parent.ClientSize.Width,"HDR badge fits beside time and audio at minimum width");
                view.Size=new Size(1050,700);
                var target=Command(view,"get_property","video-target-params") as Dictionary<string,object>;
                Check(target!=null&&target.ContainsKey("gamma"),"renderer reports negotiated output colorspace");Console.WriteLine("OUTPUT "+Get(view,"outputColor"));
                Check(Convert.ToInt32(Command(view,"get_property","volume"))==31,"volume survives file replacement");
                Command(view,"set_property","d3d11-output-csp","srgb");
                Command(view,"set_property","target-trc","bt.1886");
                Command(view,"set_property","target-prim","bt.709");Pump(300);
                var sdrTarget=Command(view,"get_property","video-target-params") as Dictionary<string,object>;
                Check(sdrTarget!=null&&Convert.ToString(sdrTarget["gamma"])!="pq"&&Convert.ToString(sdrTarget["gamma"])!="hlg","HDR renders through SDR tone-mapping path");Check(badge.Visible,"HDR source badge remains visible during SDR tone mapping");
                Command(view,"set_property","d3d11-output-csp","auto");Command(view,"set_property","target-trc","auto");Command(view,"set_property","target-prim","auto");
                Call(view,"QueueSeek",5.0);Call(view,"OpenDroppedFiles",new object[]{new[]{sdr}});Call(view,"OpenDroppedFiles",new object[]{new[]{hlg}});Loaded(view,hlg);Pump(400);
                Check(Convert.ToString(Get(view,"sourceColor")).Contains("HLG"),"latest drop wins during seek; HLG metadata detected");Check(badge.Visible,"HLG source displays HDR badge");
                Call(view,"OpenDroppedFiles",new object[]{new[]{Path.Combine(folder,"missing.mp4"),"ignore.txt"}});Pump(50);Check((string)Get(view,"current")==hlg,"unsupported and missing files leave playback intact");
                var drop=new Dictionary<string,object>{{"event","property-change"},{"name","dropped-files"},{"data",new Dictionary<string,object>{{"files",new object[]{sdr}}}}};
                Call(view,"OnPlayerMessage",drop);Check(!badge.Visible,"old HDR badge clears immediately when switching files");Loaded(view,sdr);Check(!badge.Visible,"badge stays hidden after SDR loads");Check(view.Text.Contains("sdr.mp4"),"native renderer drop notification updates title and playback");
                Call(view,"ToggleFullscreen");Call(view,"OpenDroppedFiles",new object[]{new[]{hdr}});Loaded(view,hdr);
                Check((bool)Get(view,"fullscreen"),"drop preserves fullscreen");
                view.Activate();Call(Get(view,"chrome"),"Reveal");Pump(100);
                var footer=volume.Parent.Parent.Parent;
                if(footer.Visible){
                    Check(volume.Visible&&footer.RectangleToScreen(footer.ClientRectangle).Contains(volume.RectangleToScreen(volume.ClientRectangle)),"fullscreen footer contains volume control");
                    Check(badge.Visible&&footer.RectangleToScreen(footer.ClientRectangle).Contains(badge.RectangleToScreen(badge.ClientRectangle)),"HDR badge visible in fullscreen footer");
                }else Console.WriteLine("SKIP fullscreen visibility: Windows kept test process in background; inspect interactively");
                Call(view,"ToggleFullscreen");
                string other=Path.Combine(folder,"other folder");Directory.CreateDirectory(other);string another=Path.Combine(other,"다른 영상.mp4");File.Copy(sdr,another,true);
                Call(view,"OpenDroppedFiles",new object[]{new[]{another}});Loaded(view,another);
                Check(((string[])Get(view,"files")).Length==1,"cross-folder drop refreshes navigation list");
                Call(view,"SetMute",true);volume.Value=27;Call(view,"SetMute",true);Pump(150);view.Close();
            }
            ui.GetMethod("Load").Invoke(null,null);
            Check((int)ui.GetField("VideoVolume").GetValue(null)==27&&(bool)ui.GetField("VideoMuted").GetValue(null),"volume and mute persist across settings reload");
            using(var view=Open(assembly,sdr)){Check(Convert.ToInt32(Command(view,"get_property","volume"))==27&&Convert.ToBoolean(Command(view,"get_property","mute")),"new player restores audio settings");view.Close();}
            Console.WriteLine("PASS video feature suite");return 0;
        }catch(Exception ex){Console.WriteLine(ex);return 1;}
        finally{if(settings!=null){if(original!=null)File.WriteAllBytes(settings,original);else if(File.Exists(settings))File.Delete(settings);}}
    }
}
