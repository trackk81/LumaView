using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;



using Color=System.Drawing.Color;
using Timer=System.Windows.Forms.Timer;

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
        if(fromDial){SetImageCompare(false);canvas.Sidebar.Hide();if(chrome!=null)chrome.Disable();}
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
// Interactive per-pixel-alpha comparison slider floating above mpv's D3D11 surface.
// Alpha=0 pixels pass clicks straight through to the video; only the vertical divider
// grab strip, central drag handle and close button accept mouse input without stealing focus.
sealed class VideoCompareOverlay : Form {
    [StructLayout(LayoutKind.Sequential,Pack=1)]
    struct Blend {public byte Operation,Flags,Opacity,AlphaFormat;}
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr source);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc,IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd,IntPtr screen,ref Point location,ref Size size,IntPtr dc,ref Point source,int key,ref Blend blend,int flags);
    protected override CreateParams CreateParams{get{var p=base.CreateParams;p.ExStyle|=0x80000|0x08000000;return p;}}
    protected override bool ShowWithoutActivation{get{return true;}}
    bool dragging,hoverHandle,hoverClose;
    Rectangle closeRect;
    float splitRatio=0.5f;
    string leftLabel="",rightLabel="";
    Form hostOwner;
    Point overlayScreenPos;
    Size overlaySize;
    int videoLeftInOverlay,videoWidthInOverlay=1;
    internal bool IsDragging{get{return dragging;}}
    internal float SplitRatio{get{return splitRatio;}}
    internal event Action<float> SplitChanged;
    internal event Action DragFinished;
    internal event Action CloseRequested;
    public VideoCompareOverlay(){
        FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=false;StartPosition=FormStartPosition.Manual;AutoScaleMode=AutoScaleMode.None;
    }
    protected override void WndProc(ref Message m){
        const int WM_MOUSEACTIVATE=0x0021,MA_NOACTIVATE=3,WM_SETCURSOR=0x0020;
        if(m.Msg==WM_MOUSEACTIVATE){m.Result=(IntPtr)MA_NOACTIVATE;return;}
        if(m.Msg==WM_SETCURSOR){
            Point p=PointToClient(Cursor.Position);
            Cursor.Current=(!dragging&&closeRect.Contains(p))?Cursors.Hand:Cursors.SizeWE;
            m.Result=(IntPtr)1;
            return;
        }
        base.WndProc(ref m);
    }
    void UpdateFromClientX(int x){
        float next=Math.Max(0f,Math.Min(1f,(x-videoLeftInOverlay)/(float)Math.Max(1,videoWidthInOverlay)));
        if(Math.Abs(next-splitRatio)>0.0002f){
            splitRatio=next;
            Redraw();
            var handler=SplitChanged;
            if(handler!=null)handler(splitRatio);
        }
    }
    protected override void OnMouseDown(MouseEventArgs e){
        base.OnMouseDown(e);
        if(e.Button!=MouseButtons.Left)return;
        if(closeRect.Contains(e.Location)){
            var close=CloseRequested;
            if(close!=null)close();
            return;
        }
        if(e.Clicks>=2){
            splitRatio=0.5f;
            Redraw();
            var handler=SplitChanged;
            if(handler!=null)handler(splitRatio);
            var fin=DragFinished;
            if(fin!=null)fin();
            return;
        }
        dragging=true;
        hoverHandle=true;
        Capture=true;
        UpdateFromClientX(e.X);
        Redraw();
    }
    protected override void OnMouseMove(MouseEventArgs e){
        base.OnMouseMove(e);
        if(dragging&&(e.Button&MouseButtons.Left)!=0){
            UpdateFromClientX(e.X);
            return;
        }
        bool nextClose=closeRect.Contains(e.Location);
        bool nextHandle=!nextClose;
        if(nextClose!=hoverClose||nextHandle!=hoverHandle){
            hoverClose=nextClose;hoverHandle=nextHandle;
            Redraw();
        }
    }
    protected override void OnMouseLeave(EventArgs e){
        base.OnMouseLeave(e);
        if(!dragging&&(hoverHandle||hoverClose)){
            hoverHandle=false;hoverClose=false;
            Redraw();
        }
    }
    protected override void OnMouseUp(MouseEventArgs e){
        base.OnMouseUp(e);
        if(dragging&&e.Button==MouseButtons.Left){
            dragging=false;
            Capture=false;
            Redraw();
            var fin=DragFinished;
            if(fin!=null)fin();
        }
    }
    protected override void OnMouseCaptureChanged(EventArgs e){
        base.OnMouseCaptureChanged(e);
        if(dragging&&!Capture){
            dragging=false;
            Redraw();
            var fin=DragFinished;
            if(fin!=null)fin();
        }
    }
    public void Present(Form owner,Point screenLocation,Size size,int videoLeft,int videoWidth,float split,string leftText,string rightText){
        if(size.Width<40||size.Height<40){Hide();return;}
        hostOwner=owner;
        overlayScreenPos=screenLocation;
        overlaySize=size;
        videoLeftInOverlay=videoLeft;
        videoWidthInOverlay=Math.Max(1,videoWidth);
        splitRatio=Math.Max(0f,Math.Min(1f,split));
        leftLabel=leftText??"";
        rightLabel=rightText??"";
        Redraw();
    }
    void Redraw(){
        if(hostOwner==null||hostOwner.IsDisposed||overlaySize.Width<40||overlaySize.Height<40)return;
        int w=overlaySize.Width,h=overlaySize.Height;
        float dpiScale=Math.Max(1f,hostOwner.DeviceDpi/96f);
        int dividerX=Math.Max(0,Math.Min(w-1,(int)Math.Round(videoLeftInOverlay+splitRatio*videoWidthInOverlay)));
        int grabHalf=Math.Max(14,(int)Math.Round(15*dpiScale));
        float knobR=Math.Max(16f,19f*dpiScale);
        float cy=h/2f;
        int closeSize=Math.Max(26,(int)Math.Round(28*dpiScale));
        int margin=Math.Max(10,(int)Math.Round(12*dpiScale));
        closeRect=new Rectangle(Math.Max(margin,w-margin-closeSize),margin,closeSize,closeSize);

        using(var layer=new Bitmap(w,h,System.Drawing.Imaging.PixelFormat.Format32bppPArgb)){
            layer.SetResolution(hostOwner.DeviceDpi,hostOwner.DeviceDpi);
            using(var g=Graphics.FromImage(layer)){
                g.Clear(Color.FromArgb(0,0,0,0));
                g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

                // Invisible 1-alpha grab strip along the divider line so users can grab anywhere along the vertical split.
                int gx=Math.Max(0,dividerX-grabHalf);
                int gw=Math.Min(w-gx,grabHalf*2+1);
                using(var hit=new SolidBrush(Color.FromArgb(1,0,0,0)))g.FillRectangle(hit,gx,0,gw,h);

                // Vertical divider shadow + crisp line (split cleanly around the center handle).
                float topEnd=Math.Max(0f,cy-knobR-1f);
                float botStart=Math.Min((float)h,cy+knobR+1f);
                using(var shadow=new Pen(Color.FromArgb(128,0,0,0),Math.Max(3f,3.5f*dpiScale))){
                    if(topEnd>0)g.DrawLine(shadow,dividerX,0,dividerX,topEnd);
                    if(botStart<h)g.DrawLine(shadow,dividerX,botStart,dividerX,h);
                }
                Color accent=dragging||hoverHandle?Color.FromArgb(132,226,255):Color.White;
                using(var line=new Pen(Color.FromArgb(238,accent.R,accent.G,accent.B),Math.Max(1.5f,1.8f*dpiScale))){
                    if(topEnd>0)g.DrawLine(line,dividerX,0,dividerX,topEnd);
                    if(botStart<h)g.DrawLine(line,dividerX,botStart,dividerX,h);
                }

                // Center circular drag handle with left/right chevrons.
                var knob=new RectangleF(dividerX-knobR,cy-knobR,knobR*2f,knobR*2f);
                using(var halo=new SolidBrush(Color.FromArgb(90,0,0,0)))g.FillEllipse(halo,knob.X-2,knob.Y-1,knob.Width+4,knob.Height+4);
                using(var fill=new SolidBrush(dragging?Color.FromArgb(232,16,56,74):Color.FromArgb(214,18,22,28)))g.FillEllipse(fill,knob);
                using(var border=new Pen(Color.FromArgb(240,accent.R,accent.G,accent.B),Math.Max(1.6f,1.9f*dpiScale)))g.DrawEllipse(border,knob);
                float arrowGap=knobR*0.26f,arrowW=knobR*0.28f,arrowH=knobR*0.28f;
                using(var arrow=new Pen(accent,Math.Max(1.6f,1.9f*dpiScale)){StartCap=System.Drawing.Drawing2D.LineCap.Round,EndCap=System.Drawing.Drawing2D.LineCap.Round,LineJoin=System.Drawing.Drawing2D.LineJoin.Round}){
                    g.DrawLines(arrow,new[]{
                        new PointF(dividerX-arrowGap,cy-arrowH),
                        new PointF(dividerX-arrowGap-arrowW,cy),
                        new PointF(dividerX-arrowGap,cy+arrowH)});
                    g.DrawLines(arrow,new[]{
                        new PointF(dividerX+arrowGap,cy-arrowH),
                        new PointF(dividerX+arrowGap+arrowW,cy),
                        new PointF(dividerX+arrowGap,cy+arrowH)});
                }

                // Top floating pills hugging the divider line so users immediately see Original vs Interpolated.
                using(var font=new Font("Malgun Gothic",9.2f,FontStyle.Bold)){
                    int pillPadX=(int)Math.Round(10*dpiScale);
                    int pillH=Math.Max(24,(int)Math.Round(font.Height+10*dpiScale));
                    int pillY=margin;
                    int gap=Math.Max(10,(int)Math.Round(12*dpiScale));
                    if(!String.IsNullOrEmpty(leftLabel)){
                        int lw=(int)Math.Ceiling(g.MeasureString(leftLabel,font).Width)+pillPadX*2;
                        int lx=dividerX-gap-lw;
                        if(lx>=margin){
                            var rect=new RectangleF(lx,pillY,lw,pillH);
                            using(var path=ModernUi.Rounded(rect,6*dpiScale))
                            using(var fill=new SolidBrush(Color.FromArgb(204,18,22,28)))
                            using(var border=new Pen(Color.FromArgb(115,255,255,255),1f)){
                                g.FillPath(fill,path);g.DrawPath(border,path);
                            }
                            using(var fmt=new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center})
                                g.DrawString(leftLabel,font,Brushes.White,rect,fmt);
                        }
                    }
                    if(!String.IsNullOrEmpty(rightLabel)){
                        int rw=(int)Math.Ceiling(g.MeasureString(rightLabel,font).Width)+pillPadX*2;
                        int rx=dividerX+gap;
                        if(rx+rw<=closeRect.Left-gap){
                            var rect=new RectangleF(rx,pillY,rw,pillH);
                            using(var path=ModernUi.Rounded(rect,6*dpiScale))
                            using(var fill=new SolidBrush(Color.FromArgb(214,15,50,68)))
                            using(var border=new Pen(Color.FromArgb(185,112,216,255),1.1f)){
                                g.FillPath(fill,path);g.DrawPath(border,path);
                            }
                            using(var brush=new SolidBrush(Color.FromArgb(228,248,255)))
                            using(var fmt=new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center})
                                g.DrawString(rightLabel,font,brush,rect,fmt);
                        }
                    }
                }

                // Compact close button at top-right of the video overlay.
                var closeF=new RectangleF(closeRect.X,closeRect.Y,closeRect.Width,closeRect.Height);
                using(var cPath=ModernUi.Rounded(closeF,closeF.Width/2f))
                using(var cFill=new SolidBrush(hoverClose?Color.FromArgb(224,196,43,58):Color.FromArgb(196,20,24,30)))
                using(var cBorder=new Pen(Color.FromArgb(140,255,255,255),1f)){
                    g.FillPath(cFill,cPath);g.DrawPath(cBorder,cPath);
                }
                float pad=closeRect.Width*0.30f;
                using(var xPen=new Pen(Color.White,Math.Max(1.6f,1.8f*dpiScale)){StartCap=System.Drawing.Drawing2D.LineCap.Round,EndCap=System.Drawing.Drawing2D.LineCap.Round}){
                    g.DrawLine(xPen,closeF.Left+pad,closeF.Top+pad,closeF.Right-pad,closeF.Bottom-pad);
                    g.DrawLine(xPen,closeF.Right-pad,closeF.Top+pad,closeF.Left+pad,closeF.Bottom-pad);
                }
            }

            var size=layer.Size;var source=Point.Empty;var location=overlayScreenPos;
            if(!Visible)Bounds=new Rectangle(location,size);
            var blend=new Blend{Opacity=255,AlphaFormat=1};
            IntPtr dc=CreateCompatibleDC(IntPtr.Zero);
            if(dc==IntPtr.Zero)return;
            try{
                IntPtr bitmap=layer.GetHbitmap(Color.FromArgb(0));
                IntPtr previous=SelectObject(dc,bitmap);
                try{
                    if(UpdateLayeredWindow(Handle,IntPtr.Zero,ref location,ref size,dc,ref source,0,ref blend,2)&&!Visible)Show(hostOwner);
                }finally{SelectObject(dc,previous);DeleteObject(bitmap);}
            }finally{DeleteDC(dc);}
        }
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
sealed class VideoInterpButton : Button {
    string badge="";
    bool active;
    public string Badge{get{return badge;}set{string next=value??"";if(badge!=next){badge=next;Invalidate();}}}
    public bool Active{get{return active;}set{if(active!=value){active=value;Invalidate();}}}
    protected override void OnPaint(PaintEventArgs e){
        base.OnPaint(e);
        var g=e.Graphics;var state=g.Save();
        try{
            g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            float scale=Math.Min(ClientSize.Width/34f,ClientSize.Height/26f);
            g.TranslateTransform((ClientSize.Width-30*scale)/2,(ClientSize.Height-24*scale)/2);
            g.ScaleTransform(scale,scale);
            Color ink=Enabled?(active?Color.FromArgb(148,229,255):ForeColor):SystemColors.GrayText;
            float cx=12.5f,cy=12.5f,rOut=8.3f,rIn=6.1f;
            var pts=new PointF[32];
            for(int i=0;i<32;i++){
                double a=i*Math.PI/16.0-Math.PI/2.0;
                int slot=i%4;
                float r=(slot==0||slot==1)?rOut:rIn;
                pts[i]=new PointF(cx+(float)(Math.Cos(a)*r),cy+(float)(Math.Sin(a)*r));
            }
            using(var pen=new Pen(ink,1.65f){LineJoin=System.Drawing.Drawing2D.LineJoin.Round}){
                g.DrawPolygon(pen,pts);
                g.DrawEllipse(pen,cx-3.0f,cy-3.0f,6.0f,6.0f);
            }
            if(!String.IsNullOrEmpty(badge)){
                var pill=new RectangleF(14.5f,1.5f,15.0f,9.2f);
                using(var path=ModernUi.Rounded(pill,2.2f))
                using(var fill=new SolidBrush(active?Color.FromArgb(14,155,212):Color.FromArgb(95,105,120)))
                    g.FillPath(fill,path);
                using(var font=new Font("Segoe UI",5.6f,FontStyle.Bold,GraphicsUnit.World))
                using(var brush=new SolidBrush(Color.White))
                using(var fmt=new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center})
                    g.DrawString(badge,font,brush,new RectangleF(pill.X,pill.Y+0.3f,pill.Width,pill.Height),fmt);
            }
        }finally{g.Restore(state);}
    }
}
sealed class VideoFullscreenButton : Button {
    bool isFullscreen;
    public bool IsFullscreen{get{return isFullscreen;}set{if(isFullscreen!=value){isFullscreen=value;Invalidate();}}}
    protected override void OnPaint(PaintEventArgs e){
        base.OnPaint(e);
        var g=e.Graphics;var state=g.Save();
        try{
            g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float scale=Math.Min(ClientSize.Width/32f,ClientSize.Height/26f);
            g.TranslateTransform((ClientSize.Width-28*scale)/2,(ClientSize.Height-24*scale)/2);
            g.ScaleTransform(scale,scale);
            Color ink=Enabled?ForeColor:SystemColors.GrayText;
            using(var pen=new Pen(ink,2.0f){StartCap=System.Drawing.Drawing2D.LineCap.Round,EndCap=System.Drawing.Drawing2D.LineCap.Round,LineJoin=System.Drawing.Drawing2D.LineJoin.Round}){
                if(!isFullscreen){
                    g.DrawLine(pen,11.5f,10.5f,6.5f,5.5f);
                    g.DrawLines(pen,new[]{new PointF(6.5f,10.5f),new PointF(6.5f,5.5f),new PointF(11.5f,5.5f)});
                    g.DrawLine(pen,16.5f,13.5f,21.5f,18.5f);
                    g.DrawLines(pen,new[]{new PointF(16.5f,18.5f),new PointF(21.5f,18.5f),new PointF(21.5f,13.5f)});
                }else{
                    g.DrawLine(pen,6.5f,5.5f,12.0f,11.0f);
                    g.DrawLines(pen,new[]{new PointF(7.0f,11.0f),new PointF(12.0f,11.0f),new PointF(12.0f,6.0f)});
                    g.DrawLine(pen,21.5f,18.5f,16.0f,13.0f);
                    g.DrawLines(pen,new[]{new PointF(21.0f,13.0f),new PointF(16.0f,13.0f),new PointF(16.0f,18.0f)});
                }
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
    readonly VideoInterpButton interpFooterButton=new VideoInterpButton{Dock=DockStyle.Right,Width=36,FlatStyle=FlatStyle.Flat,Cursor=Cursors.Hand,AccessibleName="프레임 보간 설정 / Frame interpolation settings",Name="videoInterpButton"};
    readonly VideoFullscreenButton fullscreenFooterButton=new VideoFullscreenButton{Dock=DockStyle.Right,Width=34,FlatStyle=FlatStyle.Flat,Cursor=Cursors.Hand,AccessibleName="전체화면 / Fullscreen",Name="videoFullscreenButton"};
    readonly ContextMenuStrip interpPopup=new ContextMenuStrip{ShowImageMargin=false,ShowCheckMargin=true};
    readonly Label hdrBadge=new Label{Text="HDR",Dock=DockStyle.Right,Width=44,TextAlign=ContentAlignment.MiddleCenter,BackColor=Color.FromArgb(74,60,25),ForeColor=Color.FromArgb(255,218,117),Visible=false,Name="videoHdrBadge",AccessibleName="HDR 영상 / HDR video"};
    readonly Label interpBadge=new Label{Text="60fps",Dock=DockStyle.Right,Width=56,TextAlign=ContentAlignment.MiddleCenter,BackColor=Color.FromArgb(24,62,78),ForeColor=Color.FromArgb(132,224,255),Visible=false,Name="videoInterpBadge",AccessibleName="프레임 보간 / Frame interpolation"};
    readonly ToolTip audioTips=new ToolTip();
    bool sourceHdr;
    bool syncingAudio,audioChanged,interpChanged,installingInterp;
    string sourceColor="",outputColor="";
    string interpMode=InterpolationRuntime.NormalizeMode(Ui.InterpolationMode),interpTarget=Ui.InterpolationTarget,lastActiveInterpMode="auto",runtimeInterpOverride;
    string appliedHwdec="",appliedVideoSync="audio",appliedVf="";
    bool appliedInterpolation;
    readonly InterpolationCompareBridge compareBridge=new InterpolationCompareBridge();
    readonly VideoCompareOverlay compareOverlay=new VideoCompareOverlay();
    bool compareMode,compareDirty,pendingCompareAfterInstall,refreshingPausedCompare;
    float compareSplit=0.5f;
    int bottomBarInset,osdW,osdH,osdMl,osdMr,osdMt,osdMb,activeGpuBackend;
    Dictionary<string,object> currentVideoParams;
    double sourceFrameRate;
    long frameDropCount,dropWindowBase=-1,dropWindowStartMs;
    readonly Stopwatch playbackWatch=Stopwatch.StartNew();
    readonly CancellationTokenSource interpCancel=new CancellationTokenSource();
    readonly Timer timer=new Timer{Interval=33};
    readonly Queue<int> frames=new Queue<int>();
    readonly FullscreenChrome chrome;
    MpvPlayer player;
    readonly MediaDialInput dialInput;
    readonly WheelSidebar sidebar;
    readonly VideoDialOverlay dialOverlay=new VideoDialOverlay();
    readonly VideoDialOverlay detailsOverlay=new VideoDialOverlay();
    readonly ToolStripButton sidebarButton;
    bool dialDirty,detailsDirty;
    int detailsTopInset;
    internal string[] WheelFiles{get;private set;}
    internal int EntryPage,RemainingSteps;
    internal string RequestedImage{get;private set;}
    internal MediaWindowPlacement ImagePlacement{get;private set;}
    internal string CurrentFile{get{return current??files[index];}}
    int wheelIndex;
    Task startup;
    ToolStripButton play,detailsButton;
    readonly ToolStripDropDownButton interpButton;
    readonly ToolStripButton modeButton;
    bool fullscreen;
    Rectangle windowBounds;
    FormWindowState windowState;
    bool ready,paused,ended,dragging,closing,navigating,resumeAfterScrub,flipHorizontal,flipVertical,muted;
    double position,duration,frameRate;
    double? pendingSeek,seekTarget;
    int loadVersion,filterVersion,width,height;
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
        if(interpMode!="off")lastActiveInterpMode=interpMode;
        interpButton=new ToolStripDropDownButton(Ui.T("보간")){Name="videoInterpMenu",ToolTipText=ComponentSetup.Say("프레임 보간 (I)","Frame interpolation (I)")};
        interpButton.DropDownOpening+=delegate{RebuildInterpolationMenu();};
        tools.Items.Add(interpButton);
        volume.Value=Ui.VideoVolume;muted=Ui.VideoMuted;UpdateAudio();
        volume.ValueChanged+=delegate{UpdateAudio();if(syncingAudio)return;audioChanged=true;Ui.VideoVolume=volume.Value;Send("set_property","volume",volume.Value);if(muted&&volume.Value>0)SetMute(false);};
        mute.Click+=delegate{SetMute(!muted);host.Focus();};
        detailsButton=Button(Ui.T("상세 정보"),delegate{});detailsButton.CheckOnClick=true;detailsButton.ToolTipText=Ui.T("상세 정보")+" ("+Shortcuts.Format("details")+")";
        detailsButton.CheckedChanged+=delegate{SyncDetailsVisibility();};
        details.TextChanged+=delegate{detailsDirty=true;};
        title.Height=28;title.Padding=new Padding(12,4,0,0);details.Height=64;details.Padding=new Padding(12,6,0,0);details.Visible=false;
        var bottom=new Panel{Height=78,BackColor=Color.FromArgb(38,42,48),Padding=new Padding(8)};
        var audioRow=new Panel{Dock=DockStyle.Bottom,Height=30};
        var audioControls=new Panel{Dock=DockStyle.Right,Width=184};
        audioControls.Controls.Add(volume);audioControls.Controls.Add(mute);audioControls.Controls.Add(volumeText);
        timing.Dock=DockStyle.Fill;timing.TextAlign=ContentAlignment.MiddleLeft;
        audioRow.Controls.Add(timing);audioRow.Controls.Add(interpBadge);audioRow.Controls.Add(hdrBadge);audioRow.Controls.Add(audioControls);audioRow.Controls.Add(interpFooterButton);audioRow.Controls.Add(fullscreenFooterButton);
        interpFooterButton.Click+=delegate{ShowFooterInterpolationMenu();};
        fullscreenFooterButton.Click+=delegate{ToggleFullscreen();};
        audioTips.SetToolTip(hdrBadge,ComponentSetup.Say("HDR 원본 영상 · 화면에 맞춰 HDR 출력 또는 SDR 톤 매핑","HDR source video · HDR output or SDR tone mapping for your display"));
        bottom.Controls.Add(seek);bottom.Controls.Add(audioRow);
        InstallDropTarget(this);InstallDropTarget(host);InstallDropTarget(tools);InstallDropTarget(title);InstallDropTarget(details);InstallDropTarget(bottom);InstallDropTarget(seek);InstallDropTarget(audioRow);InstallDropTarget(timing);InstallDropTarget(audioControls);InstallDropTarget(volume);InstallDropTarget(mute);InstallDropTarget(volumeText);InstallDropTarget(hdrBadge);InstallDropTarget(interpBadge);InstallDropTarget(interpFooterButton);InstallDropTarget(fullscreenFooterButton);
        seek.MouseDown+=delegate{if(!ready)return;dragging=true;resumeAfterScrub=!paused&&!ended;paused=true;Send("set_property","pause",true);UpdatePlay();};
        seek.Scroll+=delegate{SeekAbsolute();};
        seek.MouseUp+=delegate{if(!dragging)return;dragging=false;SeekAbsolute();};
        seek.MouseCaptureChanged+=delegate{if(dragging&&!seek.Capture){dragging=false;SeekAbsolute();}};
        host.MouseDown+=delegate(object sender,MouseEventArgs e){if(e.Button==MouseButtons.Left){host.Focus();Toggle();}};Controls.Add(host);
        dialInput.Attach(host,()=>!closing,MoveDial);
        host.SizeChanged+=delegate{dialDirty=true;detailsDirty=true;compareDirty=true;UpdateInterpolationUi();};
        host.LocationChanged+=delegate{dialDirty=true;detailsDirty=true;compareDirty=true;};
        LocationChanged+=delegate{dialDirty=true;detailsDirty=true;compareDirty=true;};
        SizeChanged+=delegate{compareDirty=true;};
        VisibleChanged+=delegate{compareDirty=true;};
        compareOverlay.SplitChanged+=pos=>{compareSplit=pos;SyncCompareBridge();};
        compareOverlay.DragFinished+=delegate{if(paused&&ready&&compareMode)RefreshPausedCompareFrame();};
        compareOverlay.CloseRequested+=delegate{SetCompareMode(false);host.Focus();};
        chrome=new FullscreenChrome(this,tools,bottom,delegate(Keys key){var msg=new Message();return ProcessCmdKey(ref msg,key);});chrome.AddTop(title);chrome.BottomPopupOpen=()=>interpPopup.Visible;chrome.SuppressReveal=()=>compareOverlay.IsDragging;
        chrome.TopInsetChanged+=inset=>{detailsTopInset=inset;detailsDirty=true;compareDirty=true;};
        chrome.BottomInsetChanged+=inset=>{bottomBarInset=inset;compareDirty=true;};
        DockWindowControls();
        // The chrome applies the general theme; keep the footer icons and badges crisp and distinct.
        hdrBadge.BackColor=Color.FromArgb(74,60,25);hdrBadge.ForeColor=Color.FromArgb(255,218,117);
        interpBadge.BackColor=Color.FromArgb(24,62,78);interpBadge.ForeColor=Color.FromArgb(132,224,255);
        StyleFooterIconButton(mute);
        StyleFooterIconButton(interpFooterButton);
        StyleFooterIconButton(fullscreenFooterButton);
        UpdateAudio();
        UpdateFullscreenUi();
        UpdateInterpolationUi();
        HandleCreated+=delegate{ModernUi.TitleBar(this);};
        player=new MpvPlayer(this);player.Message+=OnPlayerMessage;player.Failed+=ShowFailure;
        timer.Tick+=delegate{UpdateTimeline();DrainNavigation();CheckInterpolationDropWatchdog();PollGpuBackend();if(dialDirty)DrawDial();if(detailsDirty)DrawDetailsOverlay();if(compareDirty)DrawCompareOverlay();};
        Shown+=delegate{
            // These controls move between the viewer and owned overlays. Measure
            // the final font instead of assuming the original 96-DPI widths.
            audioRow.Height=Math.Max(30,volumeText.Font.Height+12);
            volumeText.Width=TextRenderer.MeasureText("100%",volumeText.Font).Width+8;
            hdrBadge.Width=TextRenderer.MeasureText("HDR",hdrBadge.Font).Width+16;
            interpBadge.Width=TextRenderer.MeasureText("AI 120",interpBadge.Font).Width+16;
            mute.Width=audioRow.Height+4;
            interpFooterButton.Width=audioRow.Height+6;
            fullscreenFooterButton.Width=audioRow.Height+4;
            audioControls.Width=mute.Width+volumeText.Width+Math.Max(68,volumeText.Font.Height*4);
            bottom.Height=audioRow.Height+Math.Max(28,volumeText.Font.Height+10)+bottom.Padding.Vertical;
            if(placement.FullscreenBounds.HasValue){ToggleFullscreen();Bounds=placement.FullscreenBounds.Value;}
            if(folderFiles!=null){dialInput.ResumeDrag(host);RevealDial();}
            startup=player.Start(host.Handle,compareBridge.Name);LoadCurrent();timer.Start();
        };
        FormClosed+=delegate{closing=true;loadVersion++;interpCancel.Cancel();interpCancel.Dispose();interpPopup.Dispose();timer.Stop();timer.Dispose();sidebar.Dispose();dialOverlay.Dispose();detailsOverlay.Dispose();compareOverlay.Dispose();compareBridge.Dispose();chrome.Dispose();player.Dispose();audioTips.Dispose();if(audioChanged||interpChanged){try{Ui.Save(Ui.Language,Ui.Theme);}catch(IOException){}catch(UnauthorizedAccessException){}};};
    }
    void UpdateAudio(){volumeText.Text=volume.Value+"%";mute.Silent=muted||volume.Value==0;mute.AccessibleName=muted?ComponentSetup.Say("음소거 해제","Unmute"):Ui.T("음소거");audioTips.SetToolTip(mute,mute.AccessibleName+" (M)");mute.BackColor=muted?Color.FromArgb(70,90,110):Color.FromArgb(38,42,48);}
    void SetSourceVideo(Dictionary<string,object> video){
        currentVideoParams=video;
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
            details.Visible=false;
            chrome.Enable();
        }else{
            dialInput.Reset();sidebar.Hide();dialOverlay.Hide();detailsOverlay.Hide();detailsTopInset=0;bottomBarInset=0;
            DockWindowControls();
            FormBorderStyle=FormBorderStyle.Sizable;
            Bounds=windowBounds;
            WindowState=windowState;
        }
        SyncDetailsVisibility();
        UpdateFullscreenUi();
        compareDirty=true;
        DrawCompareOverlay();
        host.Focus();
    }
    void ToggleDetails(){
        detailsButton.Checked=!detailsButton.Checked;
    }
    void SyncDetailsVisibility(){
        if(fullscreen){
            details.Visible=false;
            detailsDirty=true;
            DrawDetailsOverlay();
        }else{
            detailsOverlay.Hide();
            details.Visible=detailsButton.Checked;
        }
    }
    void DrawDetailsOverlay(){
        detailsDirty=false;
        if(closing||!fullscreen||!detailsButton.Checked||!Visible||WindowState==FormWindowState.Minimized||String.IsNullOrEmpty(details.Text)){
            detailsOverlay.Hide();
            return;
        }
        int maxW=Math.Max(160,Math.Min(780,host.ClientSize.Width-32));
        using(var font=new Font("Malgun Gothic",10.5f,FontStyle.Regular)){
            SizeF measured;
            using(var g=CreateGraphics())measured=g.MeasureString(details.Text,font,maxW);
            int w=Math.Max(60,(int)Math.Ceiling(Math.Min(maxW,measured.Width))+26);
            int h=Math.Max(34,(int)Math.Ceiling(measured.Height)+20);
            using(var layer=new Bitmap(w,h,System.Drawing.Imaging.PixelFormat.Format32bppPArgb)){
                layer.SetResolution(DeviceDpi,DeviceDpi);
                using(var g=Graphics.FromImage(layer)){
                    g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    using(var path=ModernUi.Rounded(new RectangleF(0.5f,0.5f,w-1,h-1),8))
                    using(var fill=new SolidBrush(Color.FromArgb(208,16,19,24)))
                    using(var border=new Pen(Color.FromArgb(72,255,255,255),1)){
                        g.FillPath(fill,path);
                        g.DrawPath(border,path);
                    }
                    g.DrawString(details.Text,font,Brushes.White,new RectangleF(13,10,maxW,measured.Height+4));
                }
                Point pos=host.PointToScreen(new Point(14,14+detailsTopInset));
                detailsOverlay.Present(this,layer,pos,1f);
            }
        }
    }
    static void StyleFooterIconButton(Button button){
        button.FlatStyle=FlatStyle.Flat;
        button.FlatAppearance.BorderSize=0;
        button.FlatAppearance.MouseOverBackColor=Color.FromArgb(62,70,82);
        button.FlatAppearance.MouseDownBackColor=Color.FromArgb(76,86,100);
        button.BackColor=Color.FromArgb(38,42,48);
        button.ForeColor=Color.FromArgb(235,238,243);
        button.Text="";
    }
    void UpdateFullscreenUi(){
        string label=fullscreen?ComponentSetup.Say("창 모드","Windowed mode"):ComponentSetup.Say("전체화면","Fullscreen");
        modeButton.Text=label;
        fullscreenFooterButton.IsFullscreen=fullscreen;
        fullscreenFooterButton.AccessibleName=label;
        audioTips.SetToolTip(fullscreenFooterButton,label+" ("+Shortcuts.Format("fullscreen")+")");
    }
    ToolStripButton Button(string label,Action action){var b=new ToolStripButton(label){DisplayStyle=ToolStripItemDisplayStyle.Text,Padding=new Padding(4,3,4,3)};b.Click+=delegate{action();};tools.Items.Add(b);return b;}
    async void Send(params object[] command){try{if(startup!=null)await startup;if(!closing)await player.Command(command);}catch(Exception ex){if(!closing)ShowFailure(ex.Message);}}
    double? pendingResumePosition;
    async void LoadCurrent(double? resumeAt=null){
        int version=++loadVersion;filterVersion++;player.CancelNavigation();pendingSeek=seekTarget=null;frames.Clear();dragging=resumeAfterScrub=false;
        pendingResumePosition=resumeAt;
        current=files[index];ready=false;sourceHdr=false;hdrBadge.Visible=false;interpBadge.Visible=false;paused=false;ended=false;duration=position=frameRate=sourceFrameRate=0;width=height=0;osdW=osdH=osdMl=osdMr=osdMt=osdMb=0;activeGpuBackend=0;compareBridge.ResetBackend();codec=hardware=sourceColor=outputColor="";currentVideoParams=null;flipHorizontal=flipVertical=false;runtimeInterpOverride=null;frameDropCount=0;ResetDropWatchdog();SyncCompareBridge();compareOverlay.Hide();
        wheelIndex=Array.IndexOf(WheelFiles,current);sidebar.Select(WheelFiles,wheelIndex,null);
        seek.Value=0;seek.Enabled=false;timing.Text=Ui.T("불러오는 중…");title.Text=Path.GetFileName(current);Text=AppUpdater.WindowTitle(title.Text);details.Text="";UpdatePlay();UpdateInterpolationUi();
        try{
            await startup;if(closing||version!=loadVersion)return;
            string effective=InterpolationRuntime.EffectiveMode(interpMode);
            string desiredHwdec=InterpolationRuntime.UsesVapourSynth(effective)&&player.InterpolationEnvironmentActive?"auto-copy":"auto";
            await player.Command("set_property","vf","");
            appliedVf="";
            if(appliedHwdec!=desiredHwdec){
                await player.Command("set_property","hwdec",desiredHwdec);
                appliedHwdec=desiredHwdec;
            }
            if(closing||version!=loadVersion)return;
            await player.Command("loadfile",current,"replace");
        }
        catch(Exception ex){if(!closing&&version==loadVersion)ShowFailure(ex.Message);}
    }
    async Task<object> Property(string name){try{return await player.Command("get_property",name);}catch(InvalidOperationException){return null;}}
    async void FileLoaded(){
        int version=loadVersion;
        try{
            string path=Convert.ToString(await Property("path"));if(closing||version!=loadVersion||!String.Equals(path,current,StringComparison.OrdinalIgnoreCase))return;
            double nextDuration=Number(await Property("duration")),nextSourceRate=Number(await Property("container-fps")),nextRate=Number(await Property("estimated-vf-fps")),nextPosition=Number(await Property("time-pos"));string nextCodec=Convert.ToString(await Property("video-codec")),nextHardware=Convert.ToString(await Property("hwdec-current"));
            var video=await Property("video-params") as Dictionary<string,object>;int nextWidth=video==null?0:Convert.ToInt32(video["w"]),nextHeight=video==null?0:Convert.ToInt32(video["h"]);
            var dim=await Property("osd-dimensions") as Dictionary<string,object>;
            if(closing||version!=loadVersion)return;
            if(dim!=null){osdW=IntField(dim,"w");osdH=IntField(dim,"h");osdMl=IntField(dim,"ml");osdMr=IntField(dim,"mr");osdMt=IntField(dim,"mt");osdMb=IntField(dim,"mb");}
            duration=nextDuration;sourceFrameRate=nextSourceRate>0?nextSourceRate:nextRate;frameRate=nextRate>0?nextRate:sourceFrameRate;position=nextPosition;codec=nextCodec;hardware=nextHardware;width=nextWidth;height=nextHeight;ready=true;SetSourceVideo(video);seek.Enabled=duration>0;
            if(compareMode&&sourceFrameRate>0&&InterpolationRuntime.ShouldSkipForSourceFps(interpTarget,sourceFrameRate)){
                interpTarget=sourceFrameRate>=119.0?"2x":"120";
                Ui.InterpolationTarget=interpTarget;
                interpChanged=true;
            }
            await ApplyVideoFiltersAsync();
            if(closing||version!=loadVersion)return;
            if(pendingResumePosition.HasValue&&pendingResumePosition.Value>0&&pendingResumePosition.Value<duration){
                double resume=pendingResumePosition.Value;pendingResumePosition=null;
                await player.Command("seek",resume,"absolute+exact");
                position=Number(await Property("time-pos"));
            }else pendingResumePosition=null;
            paused=false;await player.Command("set_property","pause",false);
            if(closing||version!=loadVersion)return;title.Text=Path.GetFileName(current)+"  ·  "+width+" × "+height;SyncCompareBridge();compareDirty=true;UpdateInterpolationUi();UpdateDetails();UpdatePlay();DrawCompareOverlay();host.Focus();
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
        if(name=="container-fps"){double fps=Number(value);if(fps>0)sourceFrameRate=fps;if(ready){SyncCompareBridge();compareDirty=true;UpdateDetails();}}
        if(name=="estimated-vf-fps"){double fps=Number(value);if(fps>0){frameRate=fps;if(ready){compareDirty=true;UpdateInterpolationUi();UpdateDetails();}}}
        if(name=="osd-dimensions"){
            var dim=value as Dictionary<string,object>;
            if(dim!=null){
                osdW=IntField(dim,"w");osdH=IntField(dim,"h");
                osdMl=IntField(dim,"ml");osdMr=IntField(dim,"mr");
                osdMt=IntField(dim,"mt");osdMb=IntField(dim,"mb");
                compareDirty=true;
            }
        }
        if(name=="frame-drop-count"){frameDropCount=(long)Math.Round(Number(value));}
        if(name=="time-pos")position=Number(value);
        if(name=="duration")duration=Number(value);
        if(name=="pause"&&!dragging&&!navigating){paused=Convert.ToBoolean(value);if(!paused)ResetDropWatchdog();UpdatePlay();}
        if(name=="eof-reached"){ended=Convert.ToBoolean(value);if(ended){paused=true;UpdatePlay();}}
        if(name=="video-codec")codec=Convert.ToString(value);
        if(name=="hwdec-current"){hardware=Convert.ToString(value);if(ready)UpdateDetails();}
    }
    static double Number(object value){return value==null?0:Convert.ToDouble(value,System.Globalization.CultureInfo.InvariantCulture);}
    static int IntField(Dictionary<string,object> map,string key){object v;return map.TryGetValue(key,out v)&&v!=null?(int)Math.Round(Number(v)):0;}
    void ShowFailure(string error){if(closing)return;ready=false;sourceHdr=false;hdrBadge.Visible=false;interpBadge.Visible=false;compareOverlay.Hide();SyncCompareBridge();paused=true;seek.Enabled=false;pendingSeek=seekTarget=null;frames.Clear();resumeAfterScrub=false;player.CancelNavigation();play.Text=Ui.T("재생 불가");details.Text=error;detailsButton.Checked=true;SyncDetailsVisibility();title.Text=Ui.T("재생할 수 없는 영상: ")+Path.GetFileName(current);}
    void UpdatePlay(){play.Text=ended?Ui.T("▶ 다시 재생"):paused?Ui.T("▶ 재생"):Ui.T("Ⅱ 일시정지");}
    void UpdateTimeline(){if(!ready)return;double shown=pendingSeek??seekTarget??position;if(!dragging&&duration>0)seek.Value=Math.Max(0,Math.Min(10000,(int)(shown/duration*10000)));double time=dragging?duration*seek.Value/10000.0:shown;string text=TimeText(time)+" / "+TimeText(duration);timing.Text=TextRenderer.MeasureText(text,timing.Font).Width>timing.Width?CompactTime(time)+" / "+CompactTime(duration):text;}
    static string CompactTime(double seconds){var t=TimeSpan.FromSeconds(Math.Max(0,seconds));return (t.TotalHours>=1?((int)t.TotalHours)+":"+t.Minutes.ToString("00"):((int)t.TotalMinutes).ToString("00"))+":"+t.Seconds.ToString("00");}
    static string TimeText(double seconds){var t=TimeSpan.FromSeconds(Math.Max(0,seconds));return ((int)t.TotalHours).ToString("00")+":"+t.Minutes.ToString("00")+":"+t.Seconds.ToString("00")+"."+t.Milliseconds.ToString("000");}
    void UpdateDetails(){
        try{
            var file=new FileInfo(current);
            string fpsInfo=sourceFrameRate>0&&Math.Abs(frameRate-sourceFrameRate)>1.0
                ?sourceFrameRate.ToString("0.###")+" → "+frameRate.ToString("0.###")+" fps"
                :frameRate.ToString("0.###")+" fps";
            string effective=ActiveEffectiveMode();
            string adaptNote=runtimeInterpOverride==null?"":ComponentSetup.Say(" · 자동 최적화"," · Auto-adapted");
            string engineTag=InterpolationRuntime.UsesVapourSynth(effective)&&activeGpuBackend==2?"NVIDIA NVOF · ":"";
            string interpText=effective=="off"?"":" · "+engineTag+InterpolationRuntime.ShortModeLabel(effective)+(InterpolationRuntime.UsesVapourSynth(effective)?" ("+InterpolationRuntime.ShortTargetLabel(interpTarget)+")":"")+adaptNote;
            details.Text=String.Format(Ui.T("파일: {0}  [{1}/{2}]\n크기: {3:N2} MB  ·  수정: {4:yyyy-MM-dd HH:mm:ss}  ·  영상: {5} × {6}  ·  길이: {7}"),file.Name,index+1,files.Length,file.Length/1048576.0,file.LastWriteTime,width,height,TimeText(duration))+"\nmpv / FFmpeg · "+codec+" · "+fpsInfo+interpText+" · "+(String.IsNullOrEmpty(hardware)||hardware=="no"?"CPU":hardware)+" · "+sourceColor+(String.IsNullOrEmpty(outputColor)?"":" → "+outputColor);
        }catch(IOException){}
    }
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
                if(pendingSeek.HasValue){double target=pendingSeek.Value;pendingSeek=null;seekTarget=target;await player.Navigate(position,false,"seek",target,"absolute+exact");ResetDropWatchdog();}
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
    string FlipFilter(){return flipHorizontal?(flipVertical?"hflip,vflip":"hflip"):(flipVertical?"vflip":"");}
    void ApplyFlip(){SyncCompareBridge();ApplyVideoFilters();}
    async void ApplyVideoFilters(){
        try{await ApplyVideoFiltersAsync();}
        catch(Exception ex){if(!closing){details.Visible=true;details.Text=ex.Message;}}
    }
    string ActiveEffectiveMode(){return InterpolationRuntime.EffectiveMode(runtimeInterpOverride??interpMode);}
    void ResetDropWatchdog(){dropWindowBase=-1;dropWindowStartMs=playbackWatch.ElapsedMilliseconds+2500;}
    void CheckInterpolationDropWatchdog(){
        if(!ready||paused||ended||dragging||navigating||closing)return;
        string effective=ActiveEffectiveMode();
        if(!InterpolationRuntime.UsesVapourSynth(effective))return;
        if(InterpolationRuntime.ShouldSkipForSourceFps(interpTarget,sourceFrameRate))return;
        long now=playbackWatch.ElapsedMilliseconds;
        if(now<dropWindowStartMs)return;
        if(dropWindowBase<0){dropWindowBase=frameDropCount;dropWindowStartMs=now+2500;return;}
        long dropped=frameDropCount-dropWindowBase;
        dropWindowBase=frameDropCount;
        dropWindowStartMs=now+2500;
        if(dropped<35)return;
        runtimeInterpOverride=(effective=="quality"||effective=="auto")?"fast":"display";
        ApplyVideoFilters();
    }
    async Task ApplyVideoFiltersAsync(){
        if(closing||startup==null)return;
        int lv=loadVersion,fv=++filterVersion;
        await startup;if(closing||lv!=loadVersion||fv!=filterVersion)return;
        ResetDropWatchdog();
        string effective=ActiveEffectiveMode();
        string flip=FlipFilter();
        bool wantVs=InterpolationRuntime.UsesVapourSynth(effective)&&!InterpolationRuntime.ShouldSkipForSourceFps(interpTarget,sourceFrameRate);
        if(InterpolationRuntime.UsesVapourSynth(effective)&&!player.InterpolationEnvironmentActive){
            RestartPlayerForInterpolation();
            return;
        }
        bool wantInterp=effective=="display";
        string wantSync=wantInterp?"display-resample":"audio";
        string wantHwdec=wantVs?"auto-copy":"auto";
        string wantVf=wantVs?InterpolationRuntime.BuildVapourSynthFilter(effective,interpTarget,currentVideoParams):"";
        if(!String.IsNullOrEmpty(flip))wantVf=String.IsNullOrEmpty(wantVf)?flip:wantVf+","+flip;

        if(!wantInterp&&appliedInterpolation){
            await player.Command("set_property","interpolation",false);
            appliedInterpolation=false;
            if(closing||lv!=loadVersion||fv!=filterVersion)return;
        }
        if(appliedVideoSync!=wantSync){
            await player.Command("set_property","video-sync",wantSync);
            appliedVideoSync=wantSync;
            if(closing||lv!=loadVersion||fv!=filterVersion)return;
        }
        if(appliedHwdec!=wantHwdec){
            // Clear vf before switching hwdec so mpv never tears down VapourSynth twice during decoder reinit.
            await player.Command("set_property","vf","");
            appliedVf="";
            if(closing||lv!=loadVersion||fv!=filterVersion)return;
            await player.Command("set_property","hwdec",wantHwdec);
            appliedHwdec=wantHwdec;
            if(closing||lv!=loadVersion||fv!=filterVersion)return;
        }
        if(appliedVf!=wantVf){
            if(!wantVs){activeGpuBackend=0;compareBridge.ResetBackend();}
            await player.Command("set_property","vf",wantVf);
            appliedVf=wantVf;
            if(closing||lv!=loadVersion||fv!=filterVersion)return;
        }
        if(wantInterp){
            await player.Command("set_property","tscale","oversample");
            if(closing||lv!=loadVersion||fv!=filterVersion)return;
            if(!appliedInterpolation){
                await player.Command("set_property","interpolation",true);
                appliedInterpolation=true;
            }
        }
        if(closing||lv!=loadVersion||fv!=filterVersion)return;
        PollGpuBackend();
        SyncCompareBridge();
        compareDirty=true;
        UpdateInterpolationUi();
        if(ready)UpdateDetails();
        DrawCompareOverlay();
    }
    void RestartPlayerForInterpolation(){
        if(closing)return;
        double resume=position;
        player.Message-=OnPlayerMessage;player.Failed-=ShowFailure;
        player.Dispose();
        appliedHwdec="";appliedVideoSync="audio";appliedVf="";appliedInterpolation=false;
        player=new MpvPlayer(this);player.Message+=OnPlayerMessage;player.Failed+=ShowFailure;
        startup=player.Start(host.Handle,compareBridge.Name);
        LoadCurrent(resume);
    }
    void PopulateInterpolationItems(ToolStripItemCollection items){
        items.Clear();
        bool installed=InterpolationRuntime.IsReady;
        foreach(string m in InterpolationRuntime.Modes){
            string mode=m;
            string label=InterpolationRuntime.ModeLabel(mode);
            if(!installed&&InterpolationRuntime.UsesVapourSynth(mode)&&mode!="auto")
                label+=" "+ComponentSetup.Say("(설치 필요)","(install required)");
            var item=new ToolStripMenuItem(label){Checked=interpMode==mode};
            item.Click+=delegate{SetInterpolationMode(mode);};
            items.Add(item);
        }
        items.Add(new ToolStripSeparator());
        foreach(string t in InterpolationRuntime.Targets){
            string target=t;
            var item=new ToolStripMenuItem(ComponentSetup.Say("목표: ","Target: ")+InterpolationRuntime.TargetLabel(target)){Checked=interpTarget==target};
            item.Click+=delegate{SetInterpolationTarget(target);};
            items.Add(item);
        }
        items.Add(new ToolStripSeparator());
        var compareItem=new ToolStripMenuItem(
            ComponentSetup.Say("비교 슬라이드 (원본 | 보간)","Compare slider (Original | Interpolated)")){
            Name="videoInterpCompareItem",
            Checked=compareMode
        };
        compareItem.Click+=delegate{ToggleCompareMode();};
        items.Add(compareItem);
        if(!installed||installingInterp){
            items.Add(new ToolStripSeparator());
            var installItem=new ToolStripMenuItem(
                installingInterp?ComponentSetup.Say("프레임 보간 설치 중…","Installing interpolation…")
                :ComponentSetup.Say("프레임 보간 한 번에 설치 (약 36 MB)…","Install frame interpolation (~36 MB)…")){Enabled=!installingInterp};
            installItem.Click+=delegate{InstallInterpolationInViewer(interpMode=="off"?"auto":interpMode);};
            items.Add(installItem);
        }
    }
    void RebuildInterpolationMenu(){
        PopulateInterpolationItems(interpButton.DropDownItems);
        Ui.Apply(interpButton.DropDown);
    }
    void ShowFooterInterpolationMenu(){
        if(interpPopup.Visible){interpPopup.Close();return;}
        PopulateInterpolationItems(interpPopup.Items);
        Ui.Apply(interpPopup);
        var pref=interpPopup.GetPreferredSize(Size.Empty);
        Point screenAnchor=interpFooterButton.PointToScreen(new Point(interpFooterButton.Width-pref.Width,-pref.Height-4));
        var area=Screen.FromControl(this).WorkingArea;
        if(fullscreen)area=Screen.FromControl(this).Bounds;
        int x=Math.Max(area.Left+4,Math.Min(area.Right-pref.Width-4,screenAnchor.X));
        int y=Math.Max(area.Top+4,screenAnchor.Y);
        interpPopup.Show(new Point(x,y));
    }
    internal void SetInterpolationMode(string mode){
        mode=InterpolationRuntime.NormalizeMode(mode);
        if(InterpolationRuntime.UsesVapourSynth(mode)&&mode!="auto"&&!InterpolationRuntime.IsReady){
            var answer=MessageBox.Show(this,
                ComponentSetup.Say("Direct3D 11 GPU 광학 흐름 프레임 보간 엔진을 설치할까요? (약 36 MB)\nNVIDIA, AMD, Intel 어떤 그래픽 카드에서도 4K·HDR10까지 부드럽게 작동합니다.","Install the Direct3D 11 GPU Optical Flow frame interpolation runtime? (~36 MB)\nWorks smoothly across NVIDIA, AMD, and Intel GPUs including 4K HDR10."),
                ComponentSetup.Say("프레임 보간 설치","Install frame interpolation"),
                MessageBoxButtons.YesNo,MessageBoxIcon.Question);
            if(answer==DialogResult.Yes)InstallInterpolationInViewer(mode);
            return;
        }
        runtimeInterpOverride=null;
        interpMode=mode;Ui.InterpolationMode=mode;interpChanged=true;
        if(mode!="off")lastActiveInterpMode=mode;
        if(!InterpolationRuntime.UsesVapourSynth(InterpolationRuntime.EffectiveMode(mode))){
            compareMode=false;
            SyncCompareBridge();
            compareOverlay.Hide();
        }
        UpdateInterpolationUi();
        ApplyVideoFilters();host.Focus();
    }
    internal void SetInterpolationTarget(string target){
        if(!InterpolationRuntime.IsValidTarget(target))return;
        runtimeInterpOverride=null;
        interpTarget=target;Ui.InterpolationTarget=target;interpChanged=true;
        if(interpMode!="off")ApplyVideoFilters();
        else UpdateInterpolationUi();
        host.Focus();
    }
    internal bool CompareMode{get{return compareMode;}}
    internal float CompareSplit{get{return compareSplit;}}
    internal bool CompareOverlayVisible{get{return compareOverlay.Visible;}}
    internal string CompareShmName{get{return compareBridge.Name;}}
    internal void ToggleCompareMode(){SetCompareMode(!compareMode);}
    internal void SetCompareMode(bool enable){
        if(!enable){
            compareMode=false;
            pendingCompareAfterInstall=false;
            SyncCompareBridge();
            compareOverlay.Hide();
            UpdateInterpolationUi();
            if(ready)UpdateDetails();
            host.Focus();
            return;
        }
        if(!InterpolationRuntime.IsReady){
            var answer=MessageBox.Show(this,
                ComponentSetup.Say("비교 슬라이드를 사용하려면 GPU 프레임 보간 엔진이 필요합니다. 지금 설치할까요? (약 36 MB)\nNVIDIA, AMD, Intel 어떤 그래픽 카드에서도 작동합니다.","The comparison slider requires the GPU frame interpolation runtime. Install now? (~36 MB)\nWorks on NVIDIA, AMD, and Intel GPUs."),
                ComponentSetup.Say("프레임 보간 설치","Install frame interpolation"),
                MessageBoxButtons.YesNo,MessageBoxIcon.Question);
            if(answer==DialogResult.Yes){
                pendingCompareAfterInstall=true;
                InstallInterpolationInViewer(InterpolationRuntime.UsesVapourSynth(lastActiveInterpMode)?lastActiveInterpMode:"auto");
            }
            return;
        }
        compareMode=true;
        compareSplit=0.5f;
        runtimeInterpOverride=null;
        if(!InterpolationRuntime.UsesVapourSynth(InterpolationRuntime.EffectiveMode(interpMode))){
            interpMode=InterpolationRuntime.UsesVapourSynth(lastActiveInterpMode)?lastActiveInterpMode:"auto";
            lastActiveInterpMode=interpMode;
            Ui.InterpolationMode=interpMode;
            interpChanged=true;
        }
        if(sourceFrameRate>0&&InterpolationRuntime.ShouldSkipForSourceFps(interpTarget,sourceFrameRate)){
            interpTarget=sourceFrameRate>=119.0?"2x":"120";
            Ui.InterpolationTarget=interpTarget;
            interpChanged=true;
        }
        SyncCompareBridge();
        compareDirty=true;
        UpdateInterpolationUi();
        ApplyVideoFilters();
        DrawCompareOverlay();
        host.Focus();
    }
    internal void SetCompareSplit(float ratio){
        compareSplit=Math.Max(0f,Math.Min(1f,ratio));
        SyncCompareBridge();
        compareDirty=true;
        DrawCompareOverlay();
    }
    bool IsCompareEffectivelyActive(){
        string effective=ActiveEffectiveMode();
        return compareMode&&ready&&InterpolationRuntime.UsesVapourSynth(effective)&&!InterpolationRuntime.ShouldSkipForSourceFps(interpTarget,sourceFrameRate);
    }
    void SyncCompareBridge(){
        bool active=IsCompareEffectivelyActive();
        float shaderSplit=flipHorizontal?(1f-compareSplit):compareSplit;
        compareBridge.SetState(active,shaderSplit,flipHorizontal);
    }
    Rectangle VideoDisplayRect(){
        int cw=Math.Max(1,host.ClientSize.Width),ch=Math.Max(1,host.ClientSize.Height);
        if(osdW>0&&osdH>0){
            double sx=(double)cw/osdW,sy=(double)ch/osdH;
            int left=Math.Max(0,(int)Math.Round(osdMl*sx));
            int right=Math.Min(cw,(int)Math.Round((osdW-osdMr)*sx));
            int top=Math.Max(0,(int)Math.Round(osdMt*sy));
            int bottom=Math.Min(ch,(int)Math.Round((osdH-osdMb)*sy));
            if(right-left>=32&&bottom-top>=32)return new Rectangle(left,top,right-left,bottom-top);
        }
        return new Rectangle(0,0,cw,ch);
    }
    void DrawCompareOverlay(){
        compareDirty=false;
        if(closing||!IsCompareEffectivelyActive()||!Visible||WindowState==FormWindowState.Minimized||!host.IsHandleCreated){
            compareOverlay.Hide();
            return;
        }
        Rectangle video=VideoDisplayRect();
        int clipTop=fullscreen?detailsTopInset:0;
        int clipBottom=host.ClientSize.Height-(fullscreen?bottomBarInset:0);
        int top=Math.Max(video.Top,clipTop);
        int bottom=Math.Min(video.Bottom,clipBottom);
        if(bottom-top<48||video.Width<48){compareOverlay.Hide();return;}
        string srcFpsLabel=sourceFrameRate>0?Math.Round(sourceFrameRate)+"fps":"";
        double targetOutFps=frameRate>sourceFrameRate+1.0?frameRate:(interpTarget=="120"?120:(interpTarget=="2x"&&sourceFrameRate>0?sourceFrameRate*2:60));
        string dstFpsLabel=targetOutFps>0?Math.Round(targetOutFps)+"fps":InterpolationRuntime.ShortTargetLabel(interpTarget);
        string leftText=ComponentSetup.Say("원본","Original")+(String.IsNullOrEmpty(srcFpsLabel)?"":" · "+srcFpsLabel);
        string modeTag=activeGpuBackend==2?"NVIDIA "+InterpolationRuntime.ShortModeLabel(ActiveEffectiveMode()):InterpolationRuntime.ShortModeLabel(ActiveEffectiveMode());
        string rightText=ComponentSetup.Say("보간","Interpolated")+" · "+modeTag+" "+dstFpsLabel;
        Point screenPos=host.PointToScreen(new Point(video.Left,top));
        compareOverlay.Present(this,screenPos,new Size(video.Width,bottom-top),0,video.Width,compareSplit,leftText,rightText);
    }
    async void RefreshPausedCompareFrame(){
        if(refreshingPausedCompare||closing||!ready||!paused||dragging||navigating||!IsCompareEffectivelyActive())return;
        refreshingPausedCompare=true;
        try{
            await player.Command("seek",0,"relative+exact");
        }catch(Exception){}
        finally{refreshingPausedCompare=false;}
    }
    void ToggleInterpolation(){
        if(interpMode!="off")SetInterpolationMode("off");
        else SetInterpolationMode(InterpolationRuntime.IsReady?lastActiveInterpMode:"auto");
    }
    async void InstallInterpolationInViewer(string targetModeAfterInstall){
        if(installingInterp||closing)return;
        installingInterp=true;
        details.Visible=true;detailsButton.Checked=true;
        try{
            details.Text=ComponentSetup.Say("프레임 보간 엔진 한 번에 설치 중…","Installing frame interpolation engine…");
            await InterpolationRuntime.PrepareAsync(msg=>{
                if(!closing&&!IsDisposed)BeginInvoke((Action)delegate{if(!closing&&!IsDisposed)details.Text=msg;});
            },interpCancel.Token);
            if(closing)return;
            interpMode=InterpolationRuntime.IsValidMode(targetModeAfterInstall)&&targetModeAfterInstall!="off"?targetModeAfterInstall:"auto";
            lastActiveInterpMode=interpMode;
            Ui.InterpolationMode=interpMode;interpChanged=true;
            if(pendingCompareAfterInstall){
                pendingCompareAfterInstall=false;
                compareMode=true;compareSplit=0.5f;
                if(sourceFrameRate>0&&InterpolationRuntime.ShouldSkipForSourceFps(interpTarget,sourceFrameRate)){
                    interpTarget=sourceFrameRate>=119.0?"2x":"120";
                    Ui.InterpolationTarget=interpTarget;
                }
            }
            details.Text=ComponentSetup.Say("프레임 보간 엔진 설치 완료! 영상에 바로 적용하는 중…","Frame interpolation installed! Applying to playback…");
            RestartPlayerForInterpolation();
        }catch(OperationCanceledException){
            pendingCompareAfterInstall=false;
            if(!closing)details.Text=ComponentSetup.Say("프레임 보간 설치가 취소되었습니다.","Frame interpolation installation was cancelled.");
        }catch(Exception ex){
            pendingCompareAfterInstall=false;
            if(!closing)details.Text=ex.Message;
        }finally{
            installingInterp=false;
            if(!closing)UpdateInterpolationUi();
        }
    }
    internal int ActiveGpuBackend{get{return activeGpuBackend;}}
    void PollGpuBackend(){
        if(closing)return;
        string effective=ActiveEffectiveMode();
        bool wantVs=ready&&InterpolationRuntime.UsesVapourSynth(effective)&&!InterpolationRuntime.ShouldSkipForSourceFps(interpTarget,sourceFrameRate);
        int next=wantVs?compareBridge.ActiveBackend:0;
        if(next!=activeGpuBackend){
            activeGpuBackend=next;
            UpdateInterpolationUi();
            if(ready)UpdateDetails();
            if(compareMode){compareDirty=true;DrawCompareOverlay();}
        }
    }
    void UpdateInterpolationUi(){
        string effective=ActiveEffectiveMode();
        bool active=effective!="off";
        interpButton.Text=active?Ui.T("보간")+" · "+InterpolationRuntime.ShortModeLabel(effective):Ui.T("보간");
        bool skipped=active&&InterpolationRuntime.UsesVapourSynth(effective)&&InterpolationRuntime.ShouldSkipForSourceFps(interpTarget,sourceFrameRate);
        bool nvofActive=active&&!skipped&&InterpolationRuntime.UsesVapourSynth(effective)&&activeGpuBackend==2;
        bool showBadge=ready&&active&&!skipped&&ClientSize.Width>=560;
        if(showBadge){
            string targetShort=InterpolationRuntime.ShortTargetLabel(interpTarget).Replace("fps","");
            string label;
            if(effective=="display")label="SYNC";
            else if(nvofActive)label=effective=="quality"?"NVIDIA HQ "+targetShort:"NVIDIA "+targetShort;
            else label=(effective=="quality"?"HQ ":"GPU ")+targetShort;
            interpBadge.Text=label;
            interpBadge.BackColor=nvofActive?Color.FromArgb(24,64,30):Color.FromArgb(24,62,78);
            interpBadge.ForeColor=nvofActive?Color.FromArgb(148,240,118):Color.FromArgb(132,224,255);
            interpBadge.Width=TextRenderer.MeasureText(label,interpBadge.Font).Width+14;
            string enginePrefix=nvofActive?"NVIDIA NVOF · ":"";
            audioTips.SetToolTip(interpBadge,enginePrefix+InterpolationRuntime.ModeLabel(effective)+" · "+InterpolationRuntime.TargetLabel(interpTarget)+" (I)");
        }
        interpBadge.Visible=showBadge;
        interpFooterButton.Active=active&&!skipped;
        interpFooterButton.Badge=!active||skipped?"":effective=="display"?"HZ":interpTarget=="120"?"120":interpTarget=="2x"?"2X":interpTarget=="display"?"HZ":"60";
        interpFooterButton.BackColor=active&&!skipped?(nvofActive?Color.FromArgb(26,62,34):Color.FromArgb(28,54,68)):Color.FromArgb(38,42,48);
        string compareNote=IsCompareEffectivelyActive()?ComponentSetup.Say(" · 비교 슬라이드"," · Compare slider"):"";
        string nvNote=nvofActive?"NVIDIA NVOF · ":"";
        audioTips.SetToolTip(interpFooterButton,
            ComponentSetup.Say("프레임 보간 설정","Frame interpolation settings")+" · "+
            (active?nvNote+InterpolationRuntime.ShortModeLabel(effective)+" ("+InterpolationRuntime.TargetLabel(interpTarget)+")":ComponentSetup.Say("끔","Off"))+compareNote+" (I)");
    }
    void Next(int delta){int next=Math.Max(0,Math.Min(files.Length-1,index+delta));if(next!=index){index=next;LoadCurrent();}}
    protected override bool ProcessCmdKey(ref Message msg,Keys key){if(Shortcuts.Matches("fullscreen",key)){ToggleFullscreen();return true;}if(Shortcuts.Matches("details",key)){ToggleDetails();return true;}switch(key){case Keys.Escape:Close();return true;case Keys.Space:Toggle();return true;case Keys.I:ToggleInterpolation();return true;case Keys.M:SetMute(!muted);return true;case Keys.Up:volume.Value=Math.Min(100,volume.Value+5);return true;case Keys.Down:volume.Value=Math.Max(0,volume.Value-5);return true;case Keys.Left:Seek(-5);return true;case Keys.Right:Seek(5);return true;case Keys.D:StepFrame(-1);return true;case Keys.F:StepFrame(1);return true;case Keys.PageDown:Next(1);return true;case Keys.PageUp:Next(-1);return true;case Keys.Home:if(ready)QueueSeek(0);return true;}return base.ProcessCmdKey(ref msg,key);}
}
}
