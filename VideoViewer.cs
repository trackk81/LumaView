using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Collections.Generic;
using System.Threading.Tasks;



using Color=System.Drawing.Color;

namespace LumaView {
static class MediaFiles {
    static readonly string[] videos={".mp4",".m4v",".mov",".wmv",".avi",".mpg",".mpeg",".mkv",".webm"};
    public static bool IsVideo(string path){return videos.Contains(Path.GetExtension(path).ToLowerInvariant());}
    public static string[] ListImagesAndVideos(string directory){
        return Directory.GetFiles(directory).Where(p=>Album.Supported(p)||IsVideo(p)).OrderBy(p=>p,new NaturalSort()).ToArray();
    }
    // A PDF occupies one folder slot until we know how many pages that step enters.
    internal static int WheelDestination(string[] files,int current,ref int steps){
        int direction=Math.Sign(steps),next=current;
        while(steps!=0){
            int index=next+direction;
            if(index<0||index>=files.Length){steps=0;break;}
            next=index;steps-=direction;
            if(PdfPages.IsPdf(files[next]))break;
        }
        return next;
    }
    public static bool Supported(string path){return Album.Supported(path)||IsVideo(path)||ModelFiles.Supported(path);}
    [StructLayout(LayoutKind.Sequential)] struct ThumbnailSize { public int Width,Height; }
    [ComImport,Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IImageFactory { [PreserveSig] int GetImage(ThumbnailSize size,uint flags,out IntPtr bitmap); }
    [DllImport("shell32.dll",CharSet=CharSet.Unicode,PreserveSig=true)]
    static extern int SHCreateItemFromParsingName(string path,IntPtr context,ref Guid iid,[MarshalAs(UnmanagedType.Interface)] out IImageFactory factory);
    [DllImport("ole32.dll")] static extern int CoInitializeEx(IntPtr reserved,uint mode);
    [DllImport("ole32.dll")] static extern void CoUninitialize();
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr handle);
    [StructLayout(LayoutKind.Sequential)] struct PropertyKey { public Guid Format;public uint Id; }
    [StructLayout(LayoutKind.Explicit,Size=24)] struct PropertyValue { [FieldOffset(0)] public ushort Type;[FieldOffset(8)] public uint UInt; }
    [ComImport,Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index,out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key,out PropertyValue value);
    }
    [DllImport("shell32.dll",CharSet=CharSet.Unicode)] static extern int SHGetPropertyStoreFromParsingName(string path,IntPtr context,uint flags,ref Guid iid,out IPropertyStore store);
    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropertyValue value);
    public static double FrameRate(string path){
        IPropertyStore store=null;PropertyValue value=new PropertyValue();int initialized=CoInitializeEx(IntPtr.Zero,0);
        try{
            Guid iid=typeof(IPropertyStore).GUID;
            if(SHGetPropertyStoreFromParsingName(path,IntPtr.Zero,0,ref iid,out store)<0)return 0;
            var key=new PropertyKey{Format=new Guid("64440491-4c8b-11d1-8b70-080036b11a03"),Id=6};
            if(store.GetValue(ref key,out value)<0||value.Type!=19)return 0;
            double fps=value.UInt/1000.0;return fps>0&&fps<=1000?fps:0;
        }catch(COMException){return 0;}
        finally{PropVariantClear(ref value);if(store!=null)Marshal.FinalReleaseComObject(store);if(initialized>=0)CoUninitialize();}
    }
    // Called by the gallery/filmstrip background loaders, never the UI thread.
    internal static Bitmap ReadShellThumbnail(string path){
        int initialized=CoInitializeEx(IntPtr.Zero,0);IImageFactory factory=null;IntPtr handle=IntPtr.Zero;
        try {
            Guid iid=typeof(IImageFactory).GUID;
            if(SHCreateItemFromParsingName(Path.GetFullPath(path),IntPtr.Zero,ref iid,out factory)<0)return null;
            if(factory.GetImage(new ThumbnailSize{Width=360,Height=240},0x9,out handle)<0||handle==IntPtr.Zero)return null;
            using(var image=System.Drawing.Image.FromHbitmap(handle))return new Bitmap(image);
        }catch(COMException){return null;}catch(ArgumentException){return null;}
        finally {
            if(handle!=IntPtr.Zero)DeleteObject(handle);
            if(factory!=null)Marshal.FinalReleaseComObject(factory);
            if(initialized>=0)CoUninitialize();
        }
    }
    // Some Windows installations lack a shell thumbnail provider for MOV, MKV or HEVC.
    static Bitmap ReadDecoderThumbnail(string path){
        string exe=VideoRuntime.Executable;
        if(exe==null)return null;
        var start=new ProcessStartInfo(exe){
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,
            WorkingDirectory=Path.GetDirectoryName(exe),
            Arguments="--no-config --load-scripts=no --no-terminal --no-audio --no-sub --hwdec=no --vd-lavc-threads=1 "+
                "--start=10% --frames=1 --vf=lavfi=[scale=192:160:force_original_aspect_ratio=decrease,format=rgb24] "+
                "--ovc=png --of=image2pipe --o=- -- "+UpdateFiles.Quote(Path.GetFullPath(path))};
        try{
            using(var output=new MemoryStream())
            using(var process=Process.Start(start)){
                var read=process.StandardOutput.BaseStream.CopyToAsync(output);
                if(!process.WaitForExit(4000)){
                    if(!process.HasExited)process.Kill();
                    process.WaitForExit();
                }
                read.GetAwaiter().GetResult();
                if(process.ExitCode!=0||output.Length==0)return null;
                output.Position=0;
                using(var image=Image.FromStream(output))return new Bitmap(image);
            }
        }catch(IOException){return null;}catch(ExternalException){return null;}catch(InvalidOperationException){return null;}catch(ArgumentException){return null;}
    }
    public static Bitmap VideoTile(string path,bool decodeIfMissing=false){
        var bitmap=new Bitmap(180,120);using(var g=Graphics.FromImage(bitmap)){
            g.Clear(Color.FromArgb(30,36,45));
            using(var preview=ReadShellThumbnail(path)??(decodeIfMissing?ReadDecoderThumbnail(path):null)){
                if(preview!=null){
                    float scale=Math.Min(180f/preview.Width,120f/preview.Height);
                    float w=preview.Width*scale,h=preview.Height*scale;
                    g.InterpolationMode=System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(preview,(180-w)/2,(120-h)/2,w,h);
                }
            }
            g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using(var shade=new SolidBrush(Color.FromArgb(175,0,0,0)))g.FillEllipse(shade,67,37,46,46);
            using(var brush=new SolidBrush(Color.White))g.FillPolygon(brush,new[]{new Point(84,47),new Point(84,73),new Point(103,60)});
            using(var font=new Font("Segoe UI",8,FontStyle.Bold))using(var format=new StringFormat{Alignment=StringAlignment.Far}){
                string label=Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
                float width=g.MeasureString(label,font).Width+8;
                using(var shade=new SolidBrush(Color.FromArgb(190,0,0,0)))g.FillRectangle(shade,180-width,102,width,18);
                g.DrawString(label,font,System.Drawing.Brushes.White,new RectangleF(0,103,177,17),format);
            }
        }return bitmap;
    }
}
// The image and video surfaces live in different forms but represent one viewer window.
struct MediaWindowPlacement {
    public Rectangle NormalBounds;
    public FormWindowState NormalState;
    public Rectangle? FullscreenBounds;
    public static MediaWindowPlacement Capture(Form form,bool fullscreen,Rectangle savedBounds,FormWindowState savedState){
        return new MediaWindowPlacement{
            NormalBounds=fullscreen?savedBounds:(form.WindowState==FormWindowState.Normal?form.Bounds:form.RestoreBounds),
            NormalState=fullscreen?savedState:form.WindowState,
            FullscreenBounds=fullscreen?(Rectangle?)form.Bounds:null
        };
    }
    public void ApplyWindowed(Form form){
        form.WindowState=FormWindowState.Normal;
        form.Bounds=NormalBounds;
        form.WindowState=NormalState;
    }
}
partial class Viewer {
    void OpenVideo(string path,bool fromDial=false){
        StopSlide();enterAfterLoad=false;startSlideAfterLoad=false;
        if(fromDial){canvas.Sidebar.Hide();if(chrome!=null)chrome.Disable();}
        else{
            if(full&&!startupOpening)ExitImageView();
            ShowFileFolder(path);
        }
        var area=Screen.FromControl(this).WorkingArea;
        var size=new Size(Math.Min(1200,area.Width),Math.Min(820,area.Height));
        var bounds=new Rectangle(area.X+(area.Width-size.Width)/2,area.Y+(area.Height-size.Height)/2,size.Width,size.Height);
        string imagePath=null,lastPath=path;int entryPage=0;
        var placement=fromDial?MediaWindowPlacement.Capture(this,imageFullscreen,oldBounds,oldState):new MediaWindowPlacement{NormalBounds=bounds};
        string[] order=fromDial?album.WheelFiles:null;
        playbackActive=true;
        try{
            using(var player=new VideoViewer(path,placement,order,dialInput,groupSequences)){
                ShowMediaViewer(player);
                order=player.WheelFiles;imagePath=player.RequestedImage;lastPath=player.CurrentFile;
                if(imagePath!=null){placement=player.ImagePlacement;entryPage=player.EntryPage;pendingSteps=player.RemainingSteps;}
            }
        }finally{playbackActive=false;startupOpening=false;}
        if(IsDisposed)return;
        sidebarButton.Checked=Ui.WheelSidebarEnabled;
        if(imagePath!=null){
            EnterImageView(true);
            if(imageFullscreen&&placement.FullscreenBounds.HasValue){
                oldBounds=placement.NormalBounds;oldState=placement.NormalState;
                Bounds=placement.FullscreenBounds.Value;chrome.Enable();
            }else{
                if(imageFullscreen)SetImageFullscreen(false);
                placement.ApplyWindowed(this);
                if(placement.FullscreenBounds.HasValue)SetImageFullscreen(true,placement.FullscreenBounds);
            }
            canvas.Focus();dialInput.ResumeDrag(canvas);LoadAsync(imagePath,-1,order,entryPage,true);
            return;
        }
        dialInput.Reset();
        if(full)ExitImageView();
        ShowFileFolder(lastPath);
        fileList.Focus();UpdateBrowserInfo();
    }
}
// mpv renders into a native child window. A click-through, per-pixel alpha window
// keeps the same dial visible above that surface without covering its mouse input.
sealed class VideoDialOverlay : Form {
    [StructLayout(LayoutKind.Sequential,Pack=1)]
    struct Blend {public byte Operation,Flags,Opacity,AlphaFormat;}
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr source);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc,IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd,IntPtr screen,ref Point location,ref Size size,IntPtr dc,ref Point source,int key,ref Blend blend,int flags);
    protected override CreateParams CreateParams{get{var p=base.CreateParams;p.ExStyle|=0x80000|0x20|0x08000000;return p;}}
    protected override bool ShowWithoutActivation{get{return true;}}
    public VideoDialOverlay(){
        FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=false;StartPosition=FormStartPosition.Manual;AutoScaleMode=AutoScaleMode.None;
    }
    public void Present(Form owner,Bitmap layer,Point location,float opacity){
        var size=layer.Size;var source=Point.Empty;
        if(!Visible)Bounds=new Rectangle(location,size);
        var blend=new Blend{Opacity=(byte)Math.Round(255*opacity),AlphaFormat=1};
        IntPtr dc=CreateCompatibleDC(IntPtr.Zero);
        if(dc==IntPtr.Zero)return;
        try{
            IntPtr bitmap=layer.GetHbitmap(Color.FromArgb(0));
            IntPtr previous=SelectObject(dc,bitmap);
            try{
                if(UpdateLayeredWindow(Handle,IntPtr.Zero,ref location,ref size,dc,ref source,0,ref blend,2)&&!Visible)Show(owner);
            }finally{SelectObject(dc,previous);DeleteObject(bitmap);}
        }finally{DeleteDC(dc);}
    }
}
// Vector drawing stays sharp at different Windows display scales and does not
// depend on an emoji/font being installed. The native button keeps focus/hover UI.
sealed class VideoSpeakerButton : Button {
    bool silent;
    public bool Silent{get{return silent;}set{if(silent!=value){silent=value;Invalidate();}}}
    protected override void OnPaint(PaintEventArgs e){
        base.OnPaint(e);
        var g=e.Graphics;var state=g.Save();
        try{
            g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float scale=Math.Min(ClientSize.Width/32f,ClientSize.Height/26f);
            g.TranslateTransform((ClientSize.Width-28*scale)/2,(ClientSize.Height-24*scale)/2);g.ScaleTransform(scale,scale);
            Color ink=Enabled?ForeColor:SystemColors.GrayText;
            using(var brush=new SolidBrush(ink))g.FillPolygon(brush,new[]{new PointF(3,9),new PointF(8,9),new PointF(14,4),new PointF(14,20),new PointF(8,15),new PointF(3,15)});
            using(var pen=new Pen(ink,1.7f)){
                pen.StartCap=pen.EndCap=System.Drawing.Drawing2D.LineCap.Round;
                if(silent){g.DrawLine(pen,19,8,25,16);g.DrawLine(pen,19,16,25,8);}
                else{g.DrawArc(pen,12,7,10,10,-60,120);g.DrawArc(pen,11,3,17,18,-60,120);}
            }
        }finally{g.Restore(state);}
    }
}
sealed class VideoViewer : MediaViewerForm {
    readonly VideoSurface host=new VideoSurface();
    readonly ToolStrip tools=new ViewerToolStrip();
    readonly Label title=new Label(),details=new Label(),timing=new Label();
    readonly VideoTimeline seek=new VideoTimeline();
    readonly TrackBar volume=new TrackBar{Minimum=0,Maximum=100,TickStyle=TickStyle.None,Dock=DockStyle.Fill,AutoSize=false,AccessibleName="볼륨 / Volume",Name="videoVolume"};
    readonly Label volumeText=new Label{Dock=DockStyle.Right,Width=38,TextAlign=ContentAlignment.MiddleRight};
    readonly VideoSpeakerButton mute=new VideoSpeakerButton{Dock=DockStyle.Left,Width=36,FlatStyle=FlatStyle.Flat,AccessibleName="음소거 / Mute",Name="videoMute"};
    readonly Label hdrBadge=new Label{Text="HDR",Dock=DockStyle.Right,Width=44,TextAlign=ContentAlignment.MiddleCenter,BackColor=Color.FromArgb(74,60,25),ForeColor=Color.FromArgb(255,218,117),Visible=false,Name="videoHdrBadge",AccessibleName="HDR 영상 / HDR video"};
    readonly ToolTip audioTips=new ToolTip();
    bool sourceHdr;
    bool syncingAudio,audioChanged;
    string sourceColor="",outputColor="";
    readonly Timer timer=new Timer{Interval=33};
    readonly Queue<int> frames=new Queue<int>();
    readonly FullscreenChrome chrome;
    readonly MpvPlayer player;
    readonly MediaDialInput dialInput;
    readonly WheelSidebar sidebar;
    readonly VideoDialOverlay dialOverlay=new VideoDialOverlay();
    readonly ToolStripButton sidebarButton;
    bool dialDirty;
    internal string[] WheelFiles{get;private set;}
    internal int EntryPage,RemainingSteps;
    internal string RequestedImage{get;private set;}
    internal MediaWindowPlacement ImagePlacement{get;private set;}
    internal string CurrentFile{get{return current??files[index];}}
    int wheelIndex;
    Task startup;
    ToolStripButton play,detailsButton;
    readonly ToolStripButton modeButton;
    bool fullscreen;
    Rectangle windowBounds;
    FormWindowState windowState;
    bool ready,paused,ended,dragging,closing,navigating,resumeAfterScrub,flipHorizontal,flipVertical,muted;
    double position,duration,frameRate;
    double? pendingSeek,seekTarget;
    int loadVersion,width,height;
    string codec="",hardware="",current;
    string[] files;
    int index;
    public VideoViewer(string path,Rectangle bounds):this(path,new MediaWindowPlacement{NormalBounds=bounds},null,new MediaDialInput()){}
    internal VideoViewer(string path,MediaWindowPlacement placement,string[] folderFiles,MediaDialInput input,bool groupSequences=true){
        Text=AppUpdater.WindowTitle(Path.GetFileName(path));BackColor=Color.Black;ForeColor=Color.White;Font=new Font("Malgun Gothic",9);KeyPreview=true;ImeMode=ImeMode.Disable;FormBorderStyle=FormBorderStyle.Sizable;MinimumSize=new Size(400,310);StartPosition=FormStartPosition.Manual;placement.ApplyWindowed(this);
        path=Path.GetFullPath(path);dialInput=input;
        WheelFiles=folderFiles??MediaFiles.ListImagesAndVideos(Path.GetDirectoryName(path));
        files=WheelFiles.Where(MediaFiles.IsVideo).ToArray();index=Array.FindIndex(files,p=>String.Equals(p,path,StringComparison.OrdinalIgnoreCase));
        if(index<0){WheelFiles=files=new[]{path};index=0;}
        wheelIndex=Array.IndexOf(WheelFiles,files[index]);
        sidebar=new WheelSidebar(host,delegate(Rectangle area){dialDirty=true;}){GroupSequences=groupSequences};
        tools.GripStyle=ToolStripGripStyle.Hidden;tools.Padding=new Padding(10,8,10,8);
        Button(Ui.T("목록으로 (Esc)"),delegate{Close();});
        modeButton=Button(ComponentSetup.Say("전체화면","Fullscreen"),ToggleFullscreen);
        modeButton.ToolTipText=Shortcuts.Format("fullscreen");
        Button(Ui.T("◀ 이전 영상"),delegate{Next(-1);});Button(Ui.T("다음 영상 ▶"),delegate{Next(1);});
        sidebarButton=WheelSidebar.ToggleButton(delegate{
            if(Ui.WheelSidebarEnabled)RevealDial();else{sidebar.Hide();dialOverlay.Hide();}
            host.Focus();
        });
        tools.Items.Add(sidebarButton);tools.Items.Add(new ToolStripSeparator());
        play=Button(Ui.T("Ⅱ 일시정지"),Toggle);Button(Ui.T("−5초"),delegate{Seek(-5);});Button(Ui.T("+5초"),delegate{Seek(5);});Button(Ui.T("처음으로"),Restart);
        Button(Ui.T("◀ 프레임 (D)"),delegate{StepFrame(-1);});Button(Ui.T("프레임 ▶ (F)"),delegate{StepFrame(1);});
        var flip=new ToolStripDropDownButton(Ui.T("반전"));flip.DropDownItems.Add(Ui.T("좌우 반전"),null,delegate{flipHorizontal=!flipHorizontal;ApplyFlip();});flip.DropDownItems.Add(Ui.T("상하 반전"),null,delegate{flipVertical=!flipVertical;ApplyFlip();});tools.Items.Add(flip);
        volume.Value=Ui.VideoVolume;muted=Ui.VideoMuted;UpdateAudio();
        volume.ValueChanged+=delegate{UpdateAudio();if(syncingAudio)return;audioChanged=true;Ui.VideoVolume=volume.Value;Send("set_property","volume",volume.Value);if(muted&&volume.Value>0)SetMute(false);};
        mute.Click+=delegate{SetMute(!muted);host.Focus();};
        detailsButton=Button(Ui.T("상세 정보"),delegate{});detailsButton.CheckOnClick=true;detailsButton.ToolTipText=Ui.T("상세 정보")+" ("+Shortcuts.Format("details")+")";
        detailsButton.CheckedChanged+=delegate{details.Visible=detailsButton.Checked;};
        title.Height=28;title.Padding=new Padding(12,4,0,0);details.Height=64;details.Padding=new Padding(12,6,0,0);details.Visible=false;
        var bottom=new Panel{Height=78,BackColor=Color.FromArgb(38,42,48),Padding=new Padding(8)};
        var audioRow=new Panel{Dock=DockStyle.Bottom,Height=30};
        var audioControls=new Panel{Dock=DockStyle.Right,Width=184};
        audioControls.Controls.Add(volume);audioControls.Controls.Add(mute);audioControls.Controls.Add(volumeText);
        timing.Dock=DockStyle.Fill;timing.TextAlign=ContentAlignment.MiddleLeft;
        audioRow.Controls.Add(timing);audioRow.Controls.Add(hdrBadge);audioRow.Controls.Add(audioControls);
        audioTips.SetToolTip(hdrBadge,ComponentSetup.Say("HDR 원본 영상 · 화면에 맞춰 HDR 출력 또는 SDR 톤 매핑","HDR source video · HDR output or SDR tone mapping for your display"));
        bottom.Controls.Add(seek);bottom.Controls.Add(audioRow);
        InstallDropTarget(this);InstallDropTarget(host);InstallDropTarget(tools);InstallDropTarget(title);InstallDropTarget(details);InstallDropTarget(bottom);InstallDropTarget(seek);InstallDropTarget(audioRow);InstallDropTarget(timing);InstallDropTarget(audioControls);InstallDropTarget(volume);InstallDropTarget(mute);InstallDropTarget(volumeText);InstallDropTarget(hdrBadge);
        seek.MouseDown+=delegate{if(!ready)return;dragging=true;resumeAfterScrub=!paused&&!ended;paused=true;Send("set_property","pause",true);UpdatePlay();};
        seek.Scroll+=delegate{SeekAbsolute();};
        seek.MouseUp+=delegate{if(!dragging)return;dragging=false;SeekAbsolute();};
        seek.MouseCaptureChanged+=delegate{if(dragging&&!seek.Capture){dragging=false;SeekAbsolute();}};
        host.MouseDown+=delegate(object sender,MouseEventArgs e){if(e.Button==MouseButtons.Left){host.Focus();Toggle();}};Controls.Add(host);
        dialInput.Attach(host,()=>!closing,MoveDial);
        host.SizeChanged+=delegate{dialDirty=true;};
        host.LocationChanged+=delegate{dialDirty=true;};
        LocationChanged+=delegate{dialDirty=true;};
        chrome=new FullscreenChrome(this,tools,bottom,delegate(Keys key){var msg=new Message();return ProcessCmdKey(ref msg,key);});chrome.AddTop(details);chrome.AddTop(title);
        DockWindowControls();
        // The chrome applies the general theme; keep the source HDR marker distinct.
        hdrBadge.BackColor=Color.FromArgb(74,60,25);hdrBadge.ForeColor=Color.FromArgb(255,218,117);
        HandleCreated+=delegate{ModernUi.TitleBar(this);};
        player=new MpvPlayer(this);player.Message+=OnPlayerMessage;player.Failed+=ShowFailure;
        timer.Tick+=delegate{UpdateTimeline();DrainNavigation();if(dialDirty)DrawDial();};
        Shown+=delegate{
            // These controls move between the viewer and owned overlays. Measure
            // the final font instead of assuming the original 96-DPI widths.
            audioRow.Height=Math.Max(30,volumeText.Font.Height+12);
            volumeText.Width=TextRenderer.MeasureText("100%",volumeText.Font).Width+8;
            hdrBadge.Width=TextRenderer.MeasureText("HDR",hdrBadge.Font).Width+16;
            mute.Width=audioRow.Height+6;
            audioControls.Width=mute.Width+volumeText.Width+Math.Max(80,volumeText.Font.Height*5);
            bottom.Height=audioRow.Height+Math.Max(28,volumeText.Font.Height+10)+bottom.Padding.Vertical;
            if(placement.FullscreenBounds.HasValue){ToggleFullscreen();Bounds=placement.FullscreenBounds.Value;}
            if(folderFiles!=null){dialInput.ResumeDrag(host);RevealDial();}
            startup=player.Start(host.Handle);LoadCurrent();timer.Start();
        };
        FormClosed+=delegate{closing=true;loadVersion++;timer.Stop();timer.Dispose();sidebar.Dispose();dialOverlay.Dispose();chrome.Dispose();player.Dispose();audioTips.Dispose();if(audioChanged){try{Ui.Save(Ui.Language,Ui.Theme);}catch(IOException){}catch(UnauthorizedAccessException){}};};
    }
    void UpdateAudio(){volumeText.Text=volume.Value+"%";mute.Silent=muted||volume.Value==0;mute.AccessibleName=muted?ComponentSetup.Say("음소거 해제","Unmute"):Ui.T("음소거");audioTips.SetToolTip(mute,mute.AccessibleName+" (M)");mute.BackColor=muted?Color.FromArgb(70,90,110):Color.FromArgb(38,42,48);}
    void SetSourceVideo(Dictionary<string,object> video){
        sourceColor=ColorDescription(video);object gamma;
        sourceHdr=video!=null&&video.TryGetValue("gamma",out gamma)&&(Convert.ToString(gamma)=="pq"||Convert.ToString(gamma)=="hlg");
        hdrBadge.Visible=ready&&sourceHdr;
    }
    void SetMute(bool value){muted=value;Ui.VideoMuted=value;audioChanged=true;UpdateAudio();Send("set_property","mute",value);}
    static string ColorDescription(Dictionary<string,object> video){
        if(video==null)return "";object value;
        string gamma=video.TryGetValue("gamma",out value)?Convert.ToString(value):"";
        string primaries=video.TryGetValue("primaries",out value)?Convert.ToString(value):"";
        if(String.IsNullOrEmpty(gamma))return "";
        string label=gamma=="pq"?"HDR10 / PQ":gamma=="hlg"?"HDR / HLG":gamma=="linear"?"Linear":"SDR";
        return label+(String.IsNullOrEmpty(primaries)?"":" ("+primaries+")");
    }
    void InstallDropTarget(Control control){
        control.AllowDrop=true;
        control.DragEnter+=VideoDragEnter;control.DragOver+=VideoDragEnter;
        control.DragDrop+=delegate(object sender,DragEventArgs e){if(e.Data.GetDataPresent(DataFormats.FileDrop))OpenDroppedFiles(e.Data.GetData(DataFormats.FileDrop) as string[]);};
    }
    void VideoDragEnter(object sender,DragEventArgs e){
        var paths=e.Data.GetData(DataFormats.FileDrop) as string[];
        e.Effect=paths!=null&&paths.Any(p=>MediaFiles.IsVideo(p)&&File.Exists(p))?(e.AllowedEffect&DragDropEffects.Copy):DragDropEffects.None;
    }
    internal void OpenDroppedFiles(string[] paths){
        if(closing||paths==null)return;
        string path=paths.FirstOrDefault(p=>!String.IsNullOrEmpty(p)&&MediaFiles.IsVideo(p)&&File.Exists(p));
        if(path==null)return;
        try{
            path=Path.GetFullPath(path);
            string[] nearby;
            try{nearby=MediaFiles.ListImagesAndVideos(Path.GetDirectoryName(path));}
            catch(IOException){nearby=new[]{path};}catch(UnauthorizedAccessException){nearby=new[]{path};}
            if(!nearby.Contains(path,StringComparer.OrdinalIgnoreCase))nearby=new[]{path};
            WheelFiles=nearby;files=nearby.Where(MediaFiles.IsVideo).ToArray();
            index=Array.FindIndex(files,p=>String.Equals(p,path,StringComparison.OrdinalIgnoreCase));
            dialInput.Reset();sidebar.Hide();dialOverlay.Hide();LoadCurrent();Activate();host.Focus();
        }catch(Exception ex){details.Visible=true;details.Text=ex.Message;}
    }
    void RevealDial(){if(Ui.WheelSidebarEnabled)sidebar.Reveal(WheelFiles,wheelIndex,null);}
    void DrawDial(){
        dialDirty=false;
        var layer=Visible&&WindowState!=FormWindowState.Minimized?sidebar.Layer():null;
        if(layer==null){dialOverlay.Hide();return;}
        dialOverlay.Present(this,layer,host.PointToScreen(sidebar.Location),sidebar.Opacity);
    }
    void MoveDial(int steps){
        int direction=Math.Sign(steps);
        int next=MediaFiles.WheelDestination(WheelFiles,wheelIndex,ref steps);
        if(next!=wheelIndex){
            string path=WheelFiles[next];
            if(!MediaFiles.IsVideo(path)){
                ImagePlacement=MediaWindowPlacement.Capture(this,fullscreen,windowBounds,windowState);
                EntryPage=direction<0?-1:0;RemainingSteps=steps;RequestedImage=path;Close();return;
            }
            index=Array.IndexOf(files,path);LoadCurrent();
        }
        RevealDial();
    }
    void DockWindowControls(){
        chrome.DockToolbarInOwner();
        Controls.Add(details);
        details.Dock=DockStyle.Top;
        Controls.SetChildIndex(details,Controls.GetChildIndex(tools));
        host.BringToFront();
    }
    void ToggleFullscreen(){
        if(closing)return;
        fullscreen=!fullscreen;
        sidebarButton.Checked=Ui.WheelSidebarEnabled;
        if(fullscreen){
            var screen=Screen.FromControl(this).Bounds;
            windowState=WindowState;
            windowBounds=windowState==FormWindowState.Normal?Bounds:RestoreBounds;
            WindowState=FormWindowState.Normal;
            FormBorderStyle=FormBorderStyle.None;
            Bounds=screen;
            chrome.AddTop(details);
            chrome.Enable();
        }else{
            dialInput.Reset();sidebar.Hide();dialOverlay.Hide();
            DockWindowControls();
            FormBorderStyle=FormBorderStyle.Sizable;
            Bounds=windowBounds;
            WindowState=windowState;
        }
        modeButton.Text=fullscreen?ComponentSetup.Say("창 모드","Windowed mode"):ComponentSetup.Say("전체화면","Fullscreen");
        host.Focus();
    }
    ToolStripButton Button(string label,Action action){var b=new ToolStripButton(label){DisplayStyle=ToolStripItemDisplayStyle.Text,Padding=new Padding(4,3,4,3)};b.Click+=delegate{action();};tools.Items.Add(b);return b;}
    async void Send(params object[] command){try{if(startup!=null)await startup;if(!closing)await player.Command(command);}catch(Exception ex){if(!closing)ShowFailure(ex.Message);}}
    async void LoadCurrent(){
        int version=++loadVersion;player.CancelNavigation();pendingSeek=seekTarget=null;frames.Clear();dragging=resumeAfterScrub=false;
        current=files[index];ready=false;sourceHdr=false;hdrBadge.Visible=false;paused=false;ended=false;duration=position=frameRate=0;width=height=0;codec=hardware=sourceColor=outputColor="";flipHorizontal=flipVertical=false;
        wheelIndex=Array.IndexOf(WheelFiles,current);sidebar.Select(WheelFiles,wheelIndex,null);
        seek.Value=0;seek.Enabled=false;timing.Text=Ui.T("불러오는 중…");title.Text=Path.GetFileName(current);Text=AppUpdater.WindowTitle(title.Text);details.Text="";UpdatePlay();
        try{await startup;if(closing||version!=loadVersion)return;await player.Command("set_property","vf","");if(closing||version!=loadVersion)return;await player.Command("loadfile",current,"replace");}
        catch(Exception ex){if(!closing&&version==loadVersion)ShowFailure(ex.Message);}
    }
    async Task<object> Property(string name){try{return await player.Command("get_property",name);}catch(InvalidOperationException){return null;}}
    async void FileLoaded(){
        int version=loadVersion;
        try{
            string path=Convert.ToString(await Property("path"));if(closing||version!=loadVersion||!String.Equals(path,current,StringComparison.OrdinalIgnoreCase))return;
            double nextDuration=Number(await Property("duration")),nextRate=Number(await Property("estimated-vf-fps")),nextPosition=Number(await Property("time-pos"));string nextCodec=Convert.ToString(await Property("video-codec")),nextHardware=Convert.ToString(await Property("hwdec-current"));
            var video=await Property("video-params") as Dictionary<string,object>;int nextWidth=video==null?0:Convert.ToInt32(video["w"]),nextHeight=video==null?0:Convert.ToInt32(video["h"]);
            if(closing||version!=loadVersion)return;duration=nextDuration;frameRate=nextRate;position=nextPosition;codec=nextCodec;hardware=nextHardware;width=nextWidth;height=nextHeight;ready=true;SetSourceVideo(video);seek.Enabled=duration>0;paused=false;await player.Command("set_property","pause",false);
            if(closing||version!=loadVersion)return;title.Text=Path.GetFileName(current)+"  ·  "+width+" × "+height;UpdateDetails();UpdatePlay();host.Focus();
        }catch(Exception ex){if(!closing&&version==loadVersion)ShowFailure(ex.Message);}
    }
    void OnPlayerMessage(Dictionary<string,object> data){
        object value;string kind=data.TryGetValue("event",out value)?Convert.ToString(value):"";
        if(kind=="file-loaded"){FileLoaded();return;}
        if(kind=="end-file"&&Convert.ToString(data["reason"])=="error"){ShowFailure("파일을 읽을 수 없습니다. "+player.LastError);return;}
        if(kind!="property-change"||!data.TryGetValue("data",out value)||value==null)return;
        string name=Convert.ToString(data["name"]);
        if(name=="dropped-files"){
            var drop=value as Dictionary<string,object>;object items;
            if(drop!=null&&drop.TryGetValue("files",out items)){
                var paths=items as System.Collections.IEnumerable;
                if(paths!=null)OpenDroppedFiles(paths.Cast<object>().Select(Convert.ToString).ToArray());
            }
            return;
        }
        if(name=="volume"){syncingAudio=true;try{volume.Value=Math.Max(0,Math.Min(100,(int)Math.Round(Number(value))));}finally{syncingAudio=false;}UpdateAudio();}
        if(name=="mute"){muted=Convert.ToBoolean(value);UpdateAudio();}
        if(name=="video-params"){SetSourceVideo(value as Dictionary<string,object>);if(ready)UpdateDetails();}
        if(name=="video-target-params"){outputColor=ColorDescription(value as Dictionary<string,object>);if(ready)UpdateDetails();}
        if(name=="time-pos")position=Number(value);
        if(name=="duration")duration=Number(value);
        if(name=="pause"&&!dragging&&!navigating){paused=Convert.ToBoolean(value);UpdatePlay();}
        if(name=="eof-reached"){ended=Convert.ToBoolean(value);if(ended){paused=true;UpdatePlay();}}
        if(name=="video-codec")codec=Convert.ToString(value);
        if(name=="hwdec-current"){hardware=Convert.ToString(value);if(ready)UpdateDetails();}
    }
    static double Number(object value){return value==null?0:Convert.ToDouble(value,System.Globalization.CultureInfo.InvariantCulture);}
    void ShowFailure(string error){if(closing)return;ready=false;sourceHdr=false;hdrBadge.Visible=false;paused=true;seek.Enabled=false;pendingSeek=seekTarget=null;frames.Clear();resumeAfterScrub=false;player.CancelNavigation();play.Text=Ui.T("재생 불가");details.Visible=true;details.Text=error;title.Text=Ui.T("재생할 수 없는 영상: ")+Path.GetFileName(current);}
    void UpdatePlay(){play.Text=ended?Ui.T("▶ 다시 재생"):paused?Ui.T("▶ 재생"):Ui.T("Ⅱ 일시정지");}
    void UpdateTimeline(){if(!ready)return;double shown=pendingSeek??seekTarget??position;if(!dragging&&duration>0)seek.Value=Math.Max(0,Math.Min(10000,(int)(shown/duration*10000)));double time=dragging?duration*seek.Value/10000.0:shown;string text=TimeText(time)+" / "+TimeText(duration);timing.Text=TextRenderer.MeasureText(text,timing.Font).Width>timing.Width?CompactTime(time)+" / "+CompactTime(duration):text;}
    static string CompactTime(double seconds){var t=TimeSpan.FromSeconds(Math.Max(0,seconds));return (t.TotalHours>=1?((int)t.TotalHours)+":"+t.Minutes.ToString("00"):((int)t.TotalMinutes).ToString("00"))+":"+t.Seconds.ToString("00");}
    static string TimeText(double seconds){var t=TimeSpan.FromSeconds(Math.Max(0,seconds));return ((int)t.TotalHours).ToString("00")+":"+t.Minutes.ToString("00")+":"+t.Seconds.ToString("00")+"."+t.Milliseconds.ToString("000");}
    void UpdateDetails(){try{var file=new FileInfo(current);details.Text=String.Format(Ui.T("파일: {0}  [{1}/{2}]\n크기: {3:N2} MB  ·  수정: {4:yyyy-MM-dd HH:mm:ss}  ·  영상: {5} × {6}  ·  길이: {7}"),file.Name,index+1,files.Length,file.Length/1048576.0,file.LastWriteTime,width,height,TimeText(duration))+"\nmpv / FFmpeg · "+codec+" · "+frameRate.ToString("0.###")+" fps · "+(String.IsNullOrEmpty(hardware)||hardware=="no"?"CPU":hardware)+" · "+sourceColor+(String.IsNullOrEmpty(outputColor)?"":" → "+outputColor);}catch(IOException){}}
    void Toggle(){if(!ready)return;if(ended){Restart();return;}resumeAfterScrub=false;paused=!paused;Send("set_property","pause",paused);UpdatePlay();}
    void Restart(){if(!ready)return;paused=true;Send("set_property","pause",true);resumeAfterScrub=true;QueueSeek(0);}
    void Seek(double delta){if(!ready||duration<=0)return;QueueSeek((pendingSeek??seekTarget??position)+delta);}
    void SeekAbsolute(){if(ready&&duration>0)QueueSeek(duration*seek.Value/10000.0);}
    void QueueSeek(double seconds){frames.Clear();pendingSeek=Math.Max(0,Math.Min(duration,seconds));ended=false;UpdateTimeline();}
    async void DrainNavigation(){
        if(navigating||!ready||closing||(!pendingSeek.HasValue&&frames.Count==0))return;
        navigating=true;int version=loadVersion;
        try{
            while(ready&&!closing&&version==loadVersion&&(pendingSeek.HasValue||frames.Count>0)){
                if(pendingSeek.HasValue){double target=pendingSeek.Value;pendingSeek=null;seekTarget=target;await player.Navigate(position,false,"seek",target,"absolute+exact");}
                else{int direction=frames.Dequeue();if((direction<0&&position<.00001)||(direction>0&&ended))continue;await player.Command("set_property","pause",true);await player.Navigate(position,true,direction<0?"frame-back-step":"frame-step");}
                if(closing||version!=loadVersion)return;position=Number(await Property("time-pos"));seekTarget=null;UpdateTimeline();
            }
            if(!closing&&version==loadVersion&&!dragging&&resumeAfterScrub){resumeAfterScrub=false;paused=false;await player.Command("set_property","pause",false);UpdatePlay();}
        }catch(TaskCanceledException){}
        catch(Exception ex){if(!closing&&version==loadVersion){pendingSeek=seekTarget=null;frames.Clear();details.Visible=true;details.Text=ex.Message;}}
        finally{navigating=false;if(version==loadVersion)seekTarget=null;}
    }
    void StepFrame(int direction){if(!ready||duration<=0||width<=0||(direction>0&&ended)||(direction<0&&position<=.000001))return;resumeAfterScrub=false;paused=true;if(direction<0)ended=false;Send("set_property","pause",true);if(frames.Count<120)frames.Enqueue(direction);UpdatePlay();}
    // Retained for existing time-grid calculations; decoder stepping does not use it.
    internal static double FrameTarget(double position,int direction,double fps,double length){double frame=Math.Floor(position*fps+.0001)+direction;return Math.Max(0,Math.Min(Math.Max(0,Math.Ceiling(length*fps)-1),frame))/fps;}
    void ApplyFlip(){string filter=flipHorizontal?(flipVertical?"hflip,vflip":"hflip"):(flipVertical?"vflip":"");Send("set_property","vf",filter);}
    void Next(int delta){int next=Math.Max(0,Math.Min(files.Length-1,index+delta));if(next!=index){index=next;LoadCurrent();}}
    protected override bool ProcessCmdKey(ref Message msg,Keys key){if(Shortcuts.Matches("fullscreen",key)){ToggleFullscreen();return true;}if(Shortcuts.Matches("details",key)){detailsButton.PerformClick();return true;}switch(key){case Keys.Escape:Close();return true;case Keys.Space:Toggle();return true;case Keys.M:SetMute(!muted);return true;case Keys.Up:volume.Value=Math.Min(100,volume.Value+5);return true;case Keys.Down:volume.Value=Math.Max(0,volume.Value-5);return true;case Keys.Left:Seek(-5);return true;case Keys.Right:Seek(5);return true;case Keys.D:StepFrame(-1);return true;case Keys.F:StepFrame(1);return true;case Keys.PageDown:Next(1);return true;case Keys.PageUp:Next(-1);return true;case Keys.Home:if(ready)QueueSeek(0);return true;}return base.ProcessCmdKey(ref msg,key);}
}
}
