using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace LumaView {
static class Program {
    [STAThread] static void Main(string[] args) {
        if(args.Length==2&&(args[0]=="--explorer-thumbnail"||args[0]=="--explorer-pdf-thumbnail")){
            Environment.ExitCode=ExplorerThumbnail.Decode(args[1],args[0]=="--explorer-pdf-thumbnail");return;
        }
        Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
        if (args.Length > 0 && args[0] == "--self-test") { Tests.Run(); return; }
        Ui.Load();
        if (FileAssociations.HandleInstallerCommand(args)) return;
        var appIcon=System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Application.Idle+=delegate{foreach(Form window in Application.OpenForms)if(window.Icon!=appIcon)window.Icon=appIcon;};
        string updateId=null;Guid parsed;
        if(args.Length>=2&&args[0]=="--update-complete"&&Guid.TryParseExact(args[1],"N",out parsed)){updateId=args[1];args=args.Skip(2).ToArray();}
        using(var viewer=new Viewer(args.Length>0?args[0]:null)){
            if(updateId!=null)viewer.Shown+=delegate{try{using(var ready=System.Threading.EventWaitHandle.OpenExisting("Local\\LumaView.Update."+updateId)){ready.Set();viewer.ShowUpdateComplete();}}catch(System.Threading.WaitHandleCannotBeOpenedException){}};
            viewer.Shown+=delegate{System.Threading.Tasks.Task.Run(()=>{
                string executable=Application.ExecutablePath;
                UpdateFiles.RemoveLegacyLaunchers(executable,FileAssociations.MigrateLegacyCommand);
                try{FileAssociations.RefreshThumbnailOverlays(executable);ExplorerThumbnail.UpgradePdfThumbnails();}
                catch(UnauthorizedAccessException){}
                catch(System.Security.SecurityException){}
                catch(IOException){}
            });};
            Application.Run(viewer);
        }
        if(AppUpdater.ExitForUpdate)Environment.Exit(0);
    }
}
class NaturalSort : System.Collections.Generic.IComparer<string> {
    [DllImport("shlwapi.dll", CharSet=CharSet.Unicode)] static extern int StrCmpLogicalW(string a, string b);
    public int Compare(string a, string b) { return StrCmpLogicalW(Path.GetFileName(a), Path.GetFileName(b)); }
}
class Album : IDisposable {
    internal static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Bitmap,object> OpaqueImages =
        new System.Runtime.CompilerServices.ConditionalWeakTable<Bitmap,object>();
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Bitmap,object> OriginalSizes =
        new System.Runtime.CompilerServices.ConditionalWeakTable<Bitmap,object>();
    internal static void SetOriginalSize(Bitmap bitmap,Size size){
        if(bitmap==null)return;
        OriginalSizes.Remove(bitmap);
        OriginalSizes.Add(bitmap,size);
    }
    internal static Size OriginalSize(Bitmap bitmap){
        if(bitmap==null)return Size.Empty;
        object value;
        return OriginalSizes.TryGetValue(bitmap,out value)?(Size)value:bitmap.Size;
    }
    public string[] Files = new string[0];
    public string[] WheelFiles = new string[0];
    public int Index = -1;
    public int PageIndex, PageCount=1;
    public string DisplayName { get {return Path.GetFileName(Current)+(PdfPages.IsPdf(Current)?"  ["+(PageIndex+1)+" / "+PageCount+"]":"");} }
    public Bitmap Image;
    internal GifPlayback Animation;

    public string Current { get { return Index >= 0 ? Files[Index] : ""; } }
    public static bool Supported(string path) { return PdfPages.IsPdf(path)||new[]{".jpg",".jpeg",".png",".bmp",".gif",".tif",".tiff",".ico"}.Concat(ExtendedDecoder.Extensions).Contains(Path.GetExtension(path).ToLowerInvariant()); }
    public static Bitmap Decode(string path) {
        if(PdfPages.IsPdf(path))return PdfPages.Render(path,0,3200);
        if(ExtendedDecoder.Extensions.Contains(Path.GetExtension(path).ToLowerInvariant())) return ExtendedDecoder.Decode(path);
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var image = System.Drawing.Image.FromStream(stream, true, true)) {
            int origW=image.Width,origH=image.Height;
            var target=PsdDecoder.ComputeTargetSize(origW,origH,0,0);
            Bitmap bitmap;
            if(target.Width==origW&&target.Height==origH){
                bitmap=new Bitmap(image);
            }else{
                bitmap=new Bitmap(target.Width,target.Height);
                try{
                    using(var g=Graphics.FromImage(bitmap)){
                        g.InterpolationMode=InterpolationMode.HighQualityBicubic;
                        g.DrawImage(image,0,0,target.Width,target.Height);
                    }
                }catch{bitmap.Dispose();throw;}
            }
            try {
                if (image.PropertyIdList.Contains(0x112)) {
                    int orientation = BitConverter.ToUInt16(image.GetPropertyItem(0x112).Value, 0);
                    RotateFlipType[] transforms = {RotateFlipType.RotateNoneFlipNone,RotateFlipType.RotateNoneFlipNone,RotateFlipType.RotateNoneFlipX,RotateFlipType.Rotate180FlipNone,RotateFlipType.Rotate180FlipX,RotateFlipType.Rotate90FlipX,RotateFlipType.Rotate90FlipNone,RotateFlipType.Rotate270FlipX,RotateFlipType.Rotate270FlipNone};
                    if (orientation >= 1 && orientation <= 8) {
                        bitmap.RotateFlip(transforms[orientation]);
                        if (orientation >= 5) { int t=origW; origW=origH; origH=t; }
                    }
                }
            } catch (ArgumentException) { }
            if(origW!=bitmap.Width||origH!=bitmap.Height)SetOriginalSize(bitmap,new Size(origW,origH));
            if(image.RawFormat.Guid==ImageFormat.Jpeg.Guid||image.PixelFormat==PixelFormat.Format24bppRgb||
                image.PixelFormat==PixelFormat.Format32bppRgb||image.PixelFormat==PixelFormat.Format48bppRgb)
                OpaqueImages.Add(bitmap,new object());
            return bitmap;
        }
    }
    public void Open(string path) {OpenFromFolder(path,null);}
    public void OpenFromFolder(string path,string[] folderFiles,int page=0) {
        path = Path.GetFullPath(path);
        bool directory = Directory.Exists(path);
        WheelFiles=folderFiles??MediaFiles.ListImagesAndVideos(directory?path:Path.GetDirectoryName(path));
        var files=WheelFiles.Where(Supported).ToArray();
        if (files.Length == 0) throw new InvalidDataException("폴더에 지원하는 이미지가 없습니다.");
        int index = directory ? 0 : Array.FindIndex(files,p=>String.Equals(p,path,StringComparison.OrdinalIgnoreCase));
        if (index < 0) throw new InvalidDataException("지원하지 않는 파일 형식입니다.");
        LoadImage(files[index],page);
        Files=files;Index=index;
    }
    public void Select(int index,int page=0) {
        if (Files.Length == 0) return;
        index = Math.Max(0,Math.Min(Files.Length-1,index));
        LoadImage(Files[index],page);
        Index=index;
    }
    void LoadImage(string file,int page){
        int count=1;
        Bitmap next;
        GifPlayback animation=null;
        if(String.Equals(Path.GetExtension(file),".gif",StringComparison.OrdinalIgnoreCase))animation=GifPlayback.Open(file,out next);
        else next=PdfPages.IsPdf(file)?PdfPages.Render(file,page,3200,out count):Decode(file);
        Dispose();
        Animation=animation;
        PageCount=count;PageIndex=page<0?count-1:Math.Min(page,count-1);
        Image=next;
    }
    public void Dispose() {
        if(Animation!=null){Animation.Dispose();Animation=null;}
        if(Image!=null){Image.Dispose();Image=null;}
    }
}
class Canvas : Control {
    public bool FlipHorizontal,FlipVertical;
    Bitmap image;
    public Bitmap Image {
        get{return image;}
        set{if(ReferenceEquals(image,value))return;image=value;InvalidateGpuImage();}
    }
    bool compareMode;
    Bitmap compareImage;
    string primaryLabel="",compareLabel="";
    float compareSplit=0.5f;
    bool draggingDivider,hoverDivider,hoverDropZone,hoverCompareClose,hoverCompareReplace,compareDragHover;
    Rectangle compareDropRect,compareCloseRect,compareReplaceRect;
    internal bool CompareMode {
        get{return compareMode;}
        set{
            if(compareMode==value)return;
            compareMode=value;
            draggingDivider=hoverDivider=hoverDropZone=hoverCompareClose=hoverCompareReplace=compareDragHover=false;
            if(!compareMode){compareSplit=0.5f;DisposeCompareSprites();}
            Invalidate();
            if(CompareStateChanged!=null)CompareStateChanged();
        }
    }
    internal Bitmap CompareImage {
        get{return compareImage;}
        set{if(ReferenceEquals(compareImage,value))return;compareImage=value;InvalidateGpuCompareImage();Invalidate();}
    }
    internal string PrimaryLabel {
        get{return primaryLabel;}
        set{string next=value??"";if(primaryLabel!=next){primaryLabel=next;if(compareMode)Invalidate();}}
    }
    internal string CompareLabel {
        get{return compareLabel;}
        set{string next=value??"";if(compareLabel!=next){compareLabel=next;if(compareMode)Invalidate();}}
    }
    internal float CompareSplit {
        get{return compareSplit;}
        set{float next=Math.Max(0.02f,Math.Min(0.98f,value));if(Math.Abs(compareSplit-next)>0.0002f){compareSplit=next;if(compareMode)Invalidate();}}
    }
    internal bool CompareDragHover {
        get{return compareDragHover;}
        set{if(compareDragHover!=value){compareDragHover=value;if(compareMode)Invalidate();}}
    }
    internal bool IsDraggingCompareDivider {get{return draggingDivider;}}
    internal event Action CompareStateChanged;
    internal event Action ComparePickRequested;
    internal event Action CompareCloseRequested;
    internal bool IsPointOnCompareRightSide(Point clientPoint){
        if(!compareMode)return false;
        if(compareImage==null)return true;
        return clientPoint.X>=CompareDividerX();
    }
    internal bool IsPointOnCompareControl(Point clientPoint){
        if(!compareMode)return false;
        if(HitDivider(clientPoint))return true;
        if(compareCloseRect.Contains(clientPoint))return true;
        if(compareImage==null&&compareDropRect.Contains(clientPoint))return true;
        if(compareImage!=null&&compareReplaceRect.Contains(clientPoint))return true;
        return false;
    }
    RectangleF CompareImageBounds(float scale,out float cmpScale){
        var primary=ImageBounds(scale);
        float fitPrimary=(float)Math.Min((double)Math.Max(1,Width-32)/Math.Max(1,Image.Width),(double)Math.Max(1,Height-32)/Math.Max(1,Image.Height));
        float fitCompare=(float)Math.Min((double)Math.Max(1,Width-32)/Math.Max(1,compareImage.Width),(double)Math.Max(1,Height-32)/Math.Max(1,compareImage.Height));
        cmpScale=fitPrimary>0.00001f?fitCompare*(scale/fitPrimary):Math.Min(primary.Width/Math.Max(1f,compareImage.Width),primary.Height/Math.Max(1f,compareImage.Height));
        float cw=compareImage.Width*cmpScale,ch=compareImage.Height*cmpScale;
        return new RectangleF(primary.X+(primary.Width-cw)/2f,primary.Y+(primary.Height-ch)/2f,cw,ch);
    }
    void CompareSpan(out float left,out float right){
        float pad=Math.Max(18f,20f*Math.Max(1f,DeviceDpi/96f));
        float minX=pad,maxX=Math.Max(pad+1f,Width-pad);
        if(Image!=null){
            float scale=(float)ViewScale;
            var b=ImageBounds(scale);
            float uLeft=b.Left,uRight=b.Right;
            if(compareImage!=null){
                float cmpScale;
                var cb=CompareImageBounds(scale,out cmpScale);
                uLeft=Math.Min(uLeft,cb.Left);
                uRight=Math.Max(uRight,cb.Right);
            }
            float bLeft=Math.Max(minX,uLeft);
            float bRight=Math.Min(maxX,uRight);
            if(bRight-bLeft>=80f){left=bLeft;right=bRight;return;}
        }
        left=minX;right=maxX;
    }
    internal float CompareDividerX(){
        float left,right;
        CompareSpan(out left,out right);
        return left+compareSplit*(right-left);
    }
    bool HitDivider(Point p){
        if(!compareMode||Image==null)return false;
        float dx=CompareDividerX();
        float dpi=Math.Max(1f,DeviceDpi/96f);
        float grab=Math.Max(14f,15f*dpi);
        if(Math.Abs(p.X-dx)<=grab)return true;
        float knobR=Math.Max(18f,20f*dpi)+4f;
        float dy=p.Y-Height/2f;
        return (p.X-dx)*(p.X-dx)+dy*dy<=knobR*knobR;
    }
    void UpdateSplitFromClientX(int clientX){
        float left,right;
        CompareSpan(out left,out right);
        CompareSplit=(clientX-left)/Math.Max(1f,right-left);
    }
    GpuCanvas gpu;
    internal WheelSidebar Sidebar;
    bool gpuUnavailable;
    [DllImport("user32.dll")]
    static extern bool ValidateRect(IntPtr window,IntPtr rectangle);
    internal void InvalidateGpuImage(){if(gpu!=null)gpu.InvalidateImage();}
    internal void InvalidateGpuCompareImage(){if(gpu!=null)gpu.InvalidateCompareImage();}
    static bool IsOpaqueBitmap(Bitmap bmp){
        object marker;
        return Album.OpaqueImages.TryGetValue(bmp,out marker)||
            (!System.Drawing.Image.IsAlphaPixelFormat(bmp.PixelFormat)&&(bmp.PixelFormat&PixelFormat.Indexed)==0);
    }
    protected override void OnHandleDestroyed(EventArgs e){
        DisposeCompareSprites();
        if(gpu!=null){gpu.Dispose();gpu=null;}
        if(detailsLayer!=null){detailsLayer.Dispose();detailsLayer=null;}
        gpuUnavailable=false;
        base.OnHandleDestroyed(e);
    }
    protected override void Dispose(bool disposing){
        if(disposing){
            DisposeCompareSprites();
            if(gpu!=null){gpu.Dispose();gpu=null;}
            if(detailsLayer!=null){detailsLayer.Dispose();detailsLayer=null;}
        }
        base.Dispose(disposing);
    }
    protected override void WndProc(ref Message message){
        if(message.Msg==0x000F && message.WParam==IntPtr.Zero && Visible && Image!=null &&
            Width>0 && Height>0 && !gpuUnavailable && !FlipHorizontal && !FlipVertical){
            try{
                if(gpu==null)gpu=new GpuCanvas();
                float scale=(float)ViewScale;
                var primaryBounds=ImageBounds(scale);
                bool opaque=IsOpaqueBitmap(Image);
                var sidebar=Sidebar==null?null:Sidebar.Layer();
                float divX=0f,cmpScale=1f;
                RectangleF cmpBounds=RectangleF.Empty,lineTop=RectangleF.Empty,lineBottom=RectangleF.Empty;
                bool cmpOpaque=true;
                GpuCanvas.OverlaySprite[] cmpOverlays=null;
                if(compareMode){
                    divX=CompareDividerX();
                    if(compareImage!=null){
                        cmpBounds=CompareImageBounds(scale,out cmpScale);
                        cmpOpaque=IsOpaqueBitmap(compareImage);
                    }
                    cmpOverlays=BuildCompareOverlays(primaryBounds,divX,out lineTop,out lineBottom);
                }
                if(gpu.Render(Handle,ClientSize,Image,primaryBounds,scale,BackColor,
                    opaque,CheckerSize,BackgroundOne,Checker?BackgroundTwo:BackgroundOne,GetDetailsLayer(),DetailsLocation,
                    sidebar,sidebar==null?Point.Empty:Sidebar.Location,sidebar==null?0:Sidebar.Opacity,
                    compareMode,divX,compareImage,cmpBounds,cmpScale,cmpOpaque,cmpOverlays,lineTop,lineBottom)){
                    ValidateRect(Handle,IntPtr.Zero);
                    message.Result=IntPtr.Zero;
                    return;
                }
                Invalidate();
            }catch(ExternalException){DisableGpu();}
            catch(ArgumentException){DisableGpu();}
            catch(NotSupportedException){DisableGpu();}
            catch(DllNotFoundException){DisableGpu();}
            catch(EntryPointNotFoundException){DisableGpu();}
            catch(OutOfMemoryException){DisableGpu();}
        }
        base.WndProc(ref message);
    }
    void DisableGpu(){
        gpuUnavailable=true;
        if(gpu!=null){gpu.Dispose();gpu=null;}
    }
    RectangleF ImageBounds(float scale){
        float width=Image.Width*scale,height=Image.Height*scale;
        return new RectangleF((Width-width)/2+Pan.X,(Height-height)/2+Pan.Y,width,height);
    }
    public bool Fit = true;
    public double Zoom = 1;
    public bool ShowDetails; public string DetailsText="";
    Bitmap detailsLayer;
    string layerText;
    int layerWrapWidth,layerDpi;
    Point DetailsLocation {get{return new Point(14,14+detailsTopInset);}}
    Bitmap GetDetailsLayer(){
        if(!ShowDetails||String.IsNullOrEmpty(DetailsText))return null;
        int width=Math.Max(80,Math.Min(760,Width-48)),dpi=DeviceDpi;
        if(detailsLayer!=null&&layerText==DetailsText&&layerWrapWidth==width&&layerDpi==dpi)return detailsLayer;
        using(var font=new Font("Malgun Gothic",11,FontStyle.Regular)){
            SizeF measured;
            using(var g=CreateGraphics())measured=g.MeasureString(DetailsText,font,width);
            var layer=new Bitmap((int)Math.Ceiling(Math.Min(width,measured.Width))+24,(int)Math.Ceiling(measured.Height)+22,PixelFormat.Format32bppPArgb);
            try{
                layer.SetResolution(dpi,dpi);
                using(var g=Graphics.FromImage(layer)){
                    g.Clear(Color.FromArgb(195,15,17,20));
                    g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    g.DrawString(DetailsText,font,Brushes.White,new RectangleF(12,10,width,measured.Height+4));
                }
            }catch{layer.Dispose();throw;}
            if(detailsLayer!=null)detailsLayer.Dispose();
            detailsLayer=layer;layerText=DetailsText;layerWrapWidth=width;layerDpi=dpi;
        }
        return detailsLayer;
    }
    int detailsTopInset;
    internal void SetDetailsTopInset(int inset){
        if(detailsTopInset==inset)return;
        detailsTopInset=inset;
        if((ShowDetails||compareMode)&&!IsDisposed)Invalidate();
    }
    public PointF Pan; public int CheckerSize=24; public bool Checker=true; public Color BackgroundOne=Color.White; public Color BackgroundTwo=Color.FromArgb(205,205,205);
    Point last;
    public event Action Changed;
    public Canvas() {
        DoubleBuffered=true; BackColor=Color.FromArgb(24,26,30); Dock=DockStyle.Fill; TabStop=true;
        Resize += delegate { if(Fit) Reset(); else Invalidate(); };
        MouseDown += delegate(object s,MouseEventArgs e) {
            if(e.Button!=MouseButtons.Left)return;
            Focus();
            if(compareMode&&Image!=null){
                if(compareCloseRect.Contains(e.Location)){
                    if(CompareCloseRequested!=null)CompareCloseRequested();
                    return;
                }
                if(compareImage==null&&compareDropRect.Contains(e.Location)){
                    if(ComparePickRequested!=null)ComparePickRequested();
                    return;
                }
                if(compareImage!=null&&compareReplaceRect.Contains(e.Location)){
                    if(ComparePickRequested!=null)ComparePickRequested();
                    return;
                }
                if(HitDivider(e.Location)){
                    if(e.Clicks>=2){CompareSplit=0.5f;return;}
                    draggingDivider=true;
                    Capture=true;
                    Cursor=Cursors.SizeWE;
                    UpdateSplitFromClientX(e.X);
                    return;
                }
            }
            last=e.Location; Capture=true; Cursor=Cursors.Hand;
        };
        MouseUp += delegate {
            if(draggingDivider){draggingDivider=false;Capture=false;Cursor=Cursors.Default;Invalidate();return;}
            Capture=false; Cursor=Cursors.Default;
        };
        MouseMove += delegate(object s,MouseEventArgs e) {
            if(draggingDivider){
                if((e.Button&MouseButtons.Left)!=0)UpdateSplitFromClientX(e.X);
                else{draggingDivider=false;Capture=false;Cursor=Cursors.Default;Invalidate();}
                return;
            }
            if(Capture && (e.Button&MouseButtons.Left)!=0 && Image!=null && e.Location!=last) {
                Pan=new PointF(Pan.X+e.X-last.X,Pan.Y+e.Y-last.Y); last=e.Location; Invalidate(); return;
            }
            if(compareMode&&Image!=null){
                bool nextClose=compareCloseRect.Contains(e.Location);
                bool nextDrop=compareImage==null&&compareDropRect.Contains(e.Location);
                bool nextReplace=compareImage!=null&&compareReplaceRect.Contains(e.Location);
                bool nextDiv=!nextClose&&!nextDrop&&!nextReplace&&HitDivider(e.Location);
                Cursor=nextDiv?Cursors.SizeWE:(nextClose||nextDrop||nextReplace)?Cursors.Hand:Cursors.Default;
                if(nextClose!=hoverCompareClose||nextDrop!=hoverDropZone||nextReplace!=hoverCompareReplace||nextDiv!=hoverDivider){
                    hoverCompareClose=nextClose;hoverDropZone=nextDrop;hoverCompareReplace=nextReplace;hoverDivider=nextDiv;
                    Invalidate();
                }
            }
        };
        MouseLeave += delegate {
            if(!draggingDivider&&(hoverDivider||hoverDropZone||hoverCompareClose||hoverCompareReplace)){
                hoverDivider=hoverDropZone=hoverCompareClose=hoverCompareReplace=false;
                Cursor=Cursors.Default;
                Invalidate();
            }
        };
    }
    public double ViewScale { get { return Image==null?1:Fit?Math.Min((double)Math.Max(1,Width-32)/Image.Width,(double)Math.Max(1,Height-32)/Image.Height):Zoom; } }
    public void Reset() { Pan=PointF.Empty; Invalidate(); if(Changed!=null) Changed(); }
    public void ChangeZoom(double factor,Point anchor) {
        if(Image==null) return;
        double old=ViewScale; Zoom=Math.Max(.01,Math.Min(32,old*factor)); Fit=false;
        double ratio=Zoom/old;
        Pan=new PointF((float)(anchor.X-Width/2.0-(anchor.X-Width/2.0-Pan.X)*ratio),(float)(anchor.Y-Height/2.0-(anchor.Y-Height/2.0-Pan.Y)*ratio));
        Invalidate(); if(Changed!=null) Changed();
    }
    void DrawVisibleBitmap(Graphics graphics, Rectangle clipRect, Bitmap bmp, RectangleF bounds, float scale){
        if(bmp==null)return;
        var visible=RectangleF.Intersect(bounds,clipRect);
        if(visible.IsEmpty)return;
        var state=graphics.Save();
        try{
            // Keep filter samples beyond the viewport, so panning does not create a seam.
            var region=visible;
            if(FlipHorizontal)region.X=bounds.Right-(visible.Right-bounds.Left);
            if(FlipVertical)region.Y=bounds.Bottom-(visible.Bottom-bounds.Top);
            int margin=(int)Math.Ceiling(3/Math.Min(1f,scale));
            int x=Math.Max(0,(int)Math.Floor((region.Left-bounds.Left)/scale)-margin);
            int y=Math.Max(0,(int)Math.Floor((region.Top-bounds.Top)/scale)-margin);
            int right=Math.Min(bmp.Width,(int)Math.Ceiling((region.Right-bounds.Left)/scale)+margin);
            int bottom=Math.Min(bmp.Height,(int)Math.Ceiling((region.Bottom-bounds.Top)/scale)+margin);
            if(right<=x||bottom<=y)return;
            graphics.PixelOffsetMode=PixelOffsetMode.HighQuality;
            graphics.SetClip(visible);
            object marker;
            bool opaque=Album.OpaqueImages.TryGetValue(bmp,out marker)||
                (!System.Drawing.Image.IsAlphaPixelFormat(bmp.PixelFormat)&&(bmp.PixelFormat&PixelFormat.Indexed)==0);
            if(!opaque){
                using(var tile=new Bitmap(CheckerSize*2,CheckerSize*2)){
                    using(var tileGraphics=Graphics.FromImage(tile)){
                        tileGraphics.Clear(BackgroundOne);
                        if(Checker)using(var brush=new SolidBrush(BackgroundTwo)){
                            tileGraphics.FillRectangle(brush,CheckerSize,0,CheckerSize,CheckerSize);
                            tileGraphics.FillRectangle(brush,0,CheckerSize,CheckerSize,CheckerSize);
                        }
                    }
                    using(var brush=new TextureBrush(tile))graphics.FillRectangle(brush,visible);
                }
            }
            if(FlipHorizontal||FlipVertical){
                graphics.TranslateTransform(bounds.X+bounds.Width/2,bounds.Y+bounds.Height/2);
                graphics.ScaleTransform(FlipHorizontal?-1:1,FlipVertical?-1:1);
                graphics.TranslateTransform(-bounds.X-bounds.Width/2,-bounds.Y-bounds.Height/2);
            }
            graphics.InterpolationMode=scale>=4?InterpolationMode.NearestNeighbor:InterpolationMode.HighQualityBicubic;
            float dx=bounds.X+x*scale,dy=bounds.Y+y*scale,dw=(right-x)*scale,dh=(bottom-y)*scale;
            var dest=new[]{new PointF(dx,dy),new PointF(dx+dw,dy),new PointF(dx,dy+dh)};
            using(var attributes=new ImageAttributes()){
                attributes.SetWrapMode(WrapMode.TileFlipXY);
                graphics.DrawImage(bmp,dest,new RectangleF(x,y,right-x,bottom-y),GraphicsUnit.Pixel,attributes);
            }
        }finally{graphics.Restore(state);}
    }
    static string TruncateLabel(string text,int maxChars){
        if(String.IsNullOrEmpty(text)||text.Length<=maxChars)return text??"";
        return text.Substring(0,Math.Max(4,maxChars-1))+"…";
    }
    readonly GpuCanvas.OverlaySprite[] compareSprites=new GpuCanvas.OverlaySprite[6];
    Bitmap sprLineNormal,sprLineAccent,sprKnobNormal,sprKnobHover,sprKnobDrag,sprCloseNormal,sprCloseHover;
    Bitmap sprLeftPill,sprRightPill,sprDropCard;
    int sprDpi;
    string sprLeftKey,sprRightKey,sprDropKey;
    static void SwapSprite(ref Bitmap slot,Bitmap next){
        var old=slot;slot=next;if(old!=null)old.Dispose();
    }
    void DisposeCompareSprites(){
        if(gpu!=null)gpu.ClearCompareSlots();
        SwapSprite(ref sprLineNormal,null);
        SwapSprite(ref sprLineAccent,null);
        SwapSprite(ref sprKnobNormal,null);
        SwapSprite(ref sprKnobHover,null);
        SwapSprite(ref sprKnobDrag,null);
        SwapSprite(ref sprCloseNormal,null);
        SwapSprite(ref sprCloseHover,null);
        SwapSprite(ref sprLeftPill,null);
        SwapSprite(ref sprRightPill,null);
        SwapSprite(ref sprDropCard,null);
        sprDpi=0;sprLeftKey=sprRightKey=sprDropKey=null;
    }
    static Bitmap RenderLineSprite(int dpiPx,bool accentMode){
        float dpi=Math.Max(1f,dpiPx/96f);
        int w=Math.Max(6,(int)Math.Ceiling(6f*dpi));
        if((w&1)!=0)w++;
        var bmp=new Bitmap(w,1,PixelFormat.Format32bppPArgb);
        using(var g=Graphics.FromImage(bmp)){
            g.Clear(Color.Transparent);
            g.SmoothingMode=SmoothingMode.AntiAlias;
            float cx=w/2f;
            Color accent=accentMode?Color.FromArgb(132,226,255):Color.White;
            using(var shadow=new Pen(Color.FromArgb(128,0,0,0),Math.Max(3f,3.5f*dpi)))
                g.DrawLine(shadow,cx,-2f,cx,3f);
            using(var line=new Pen(Color.FromArgb(238,accent.R,accent.G,accent.B),Math.Max(1.5f,1.8f*dpi)))
                g.DrawLine(line,cx,-2f,cx,3f);
        }
        return bmp;
    }
    static Bitmap RenderKnobSprite(int dpiPx,bool hover,bool dragging){
        float dpi=Math.Max(1f,dpiPx/96f);
        float knobR=Math.Max(16f,19f*dpi);
        int pad=4;
        int size=(int)Math.Ceiling(knobR*2f)+pad*2;
        float c=size/2f;
        var bmp=new Bitmap(size,size,PixelFormat.Format32bppPArgb);
        using(var g=Graphics.FromImage(bmp)){
            g.Clear(Color.Transparent);
            g.SmoothingMode=SmoothingMode.AntiAlias;
            Color accent=dragging||hover?Color.FromArgb(132,226,255):Color.White;
            var knob=new RectangleF(c-knobR,c-knobR,knobR*2f,knobR*2f);
            using(var halo=new SolidBrush(Color.FromArgb(90,0,0,0)))g.FillEllipse(halo,knob.X-2,knob.Y-1,knob.Width+4,knob.Height+4);
            using(var fill=new SolidBrush(dragging?Color.FromArgb(232,16,56,74):Color.FromArgb(214,18,22,28)))g.FillEllipse(fill,knob);
            using(var border=new Pen(Color.FromArgb(240,accent.R,accent.G,accent.B),Math.Max(1.6f,1.9f*dpi)))g.DrawEllipse(border,knob);
            float arrowGap=knobR*0.26f,arrowW=knobR*0.28f,arrowH=knobR*0.28f;
            using(var arrow=new Pen(accent,Math.Max(1.6f,1.9f*dpi)){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round}){
                g.DrawLines(arrow,new[]{new PointF(c-arrowGap,c-arrowH),new PointF(c-arrowGap-arrowW,c),new PointF(c-arrowGap,c+arrowH)});
                g.DrawLines(arrow,new[]{new PointF(c+arrowGap,c-arrowH),new PointF(c+arrowGap+arrowW,c),new PointF(c+arrowGap,c+arrowH)});
            }
        }
        return bmp;
    }
    static Bitmap RenderCloseSprite(int dpiPx,int closeSize,bool hover){
        float dpi=Math.Max(1f,dpiPx/96f);
        int sz=closeSize+2;
        var bmp=new Bitmap(sz,sz,PixelFormat.Format32bppPArgb);
        using(var g=Graphics.FromImage(bmp)){
            g.Clear(Color.Transparent);
            g.SmoothingMode=SmoothingMode.AntiAlias;
            var closeF=new RectangleF(1f,1f,closeSize,closeSize);
            using(var cPath=ModernUi.Rounded(closeF,closeF.Width/2f))
            using(var cFill=new SolidBrush(hover?Color.FromArgb(224,196,43,58):Color.FromArgb(196,20,24,30)))
            using(var cBorder=new Pen(Color.FromArgb(140,255,255,255),1f)){g.FillPath(cFill,cPath);g.DrawPath(cBorder,cPath);}
            float xPad=closeSize*0.30f;
            using(var xPen=new Pen(Color.White,Math.Max(1.6f,1.8f*dpi)){StartCap=LineCap.Round,EndCap=LineCap.Round}){
                g.DrawLine(xPen,closeF.Left+xPad,closeF.Top+xPad,closeF.Right-xPad,closeF.Bottom-xPad);
                g.DrawLine(xPen,closeF.Right-xPad,closeF.Top+xPad,closeF.Left+xPad,closeF.Bottom-xPad);
            }
        }
        return bmp;
    }
    static Bitmap RenderPillSprite(string text,int dpiPx,Color fillColor,Color borderColor,Color textColor){
        float dpi=Math.Max(1f,dpiPx/96f);
        int padX=(int)Math.Round(10*dpi);
        using(var font=new Font("Malgun Gothic",9.0f,FontStyle.Bold)){
            int pw,ph;
            using(var probe=new Bitmap(1,1,PixelFormat.Format32bppPArgb)){
                probe.SetResolution(dpiPx,dpiPx);
                using(var pg=Graphics.FromImage(probe)){
                    pw=(int)Math.Ceiling(pg.MeasureString(text,font).Width)+padX*2;
                    ph=Math.Max(24,(int)Math.Round(font.GetHeight(pg)+10*dpi));
                }
            }
            var bmp=new Bitmap(pw+2,ph+2,PixelFormat.Format32bppPArgb);
            bmp.SetResolution(dpiPx,dpiPx);
            using(var g=Graphics.FromImage(bmp)){
                g.Clear(Color.Transparent);
                g.SmoothingMode=SmoothingMode.AntiAlias;
                g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                var rect=new RectangleF(1f,1f,pw,ph);
                using(var path=ModernUi.Rounded(rect,6*dpi))
                using(var fill=new SolidBrush(fillColor))
                using(var border=new Pen(borderColor,1.05f)){g.FillPath(fill,path);g.DrawPath(border,path);}
                using(var brush=new SolidBrush(textColor))
                using(var fmt=new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center})
                    g.DrawString(text,font,brush,rect,fmt);
            }
            return bmp;
        }
    }
    static Bitmap RenderDropCardSprite(int boxW,int boxH,int dpiPx,bool hi,bool dragHover){
        float dpi=Math.Max(1f,dpiPx/96f);
        int pad=2;
        var bmp=new Bitmap(boxW+pad*2,boxH+pad*2,PixelFormat.Format32bppPArgb);
        bmp.SetResolution(dpiPx,dpiPx);
        using(var g=Graphics.FromImage(bmp)){
            g.Clear(Color.Transparent);
            g.SmoothingMode=SmoothingMode.AntiAlias;
            g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            var boxF=new RectangleF(pad,pad,boxW,boxH);
            using(var path=ModernUi.Rounded(boxF,12*dpi))
            using(var fill=new SolidBrush(hi?Color.FromArgb(205,20,44,58):Color.FromArgb(175,26,30,37)))
            using(var dash=new Pen(hi?Color.FromArgb(245,113,214,255):Color.FromArgb(145,148,162,182),Math.Max(1.6f,1.8f*dpi)){DashStyle=DashStyle.Dash}){
                g.FillPath(fill,path);
                g.DrawPath(dash,path);
            }
            float iconR=Math.Max(16f,18f*dpi);
            float icx=pad+boxW/2f;
            float icy=pad+boxH*0.34f;
            using(var cFill=new SolidBrush(hi?Color.FromArgb(220,28,96,128):Color.FromArgb(180,45,52,64)))
                g.FillEllipse(cFill,icx-iconR,icy-iconR,iconR*2,iconR*2);
            float arm=iconR*0.44f;
            using(var plus=new Pen(hi?Color.FromArgb(230,250,255):Color.FromArgb(220,228,236),Math.Max(2f,2.2f*dpi)){StartCap=LineCap.Round,EndCap=LineCap.Round}){
                g.DrawLine(plus,icx-arm,icy,icx+arm,icy);
                g.DrawLine(plus,icx,icy-arm,icx,icy+arm);
            }
            string prompt=dragHover
                ?ComponentSetup.Say("여기에 놓으면 비교 시작","Drop here to compare")
                :ComponentSetup.Say("비교할 이미지를 여기에 끌어다 놓으세요","Drop an image here to compare");
            string sub=ComponentSetup.Say("또는 클릭하여 이미지 선택","or click to choose an image");
            using(var fMain=new Font("Malgun Gothic",9.5f,FontStyle.Bold))
            using(var fSub=new Font("Malgun Gothic",8.5f,FontStyle.Regular))
            using(var bMain=new SolidBrush(hi?Color.FromArgb(228,248,255):Color.FromArgb(232,236,242)))
            using(var bSub=new SolidBrush(Color.FromArgb(166,176,190)))
            using(var sf=new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Near}){
                float textY=icy+iconR+Math.Max(10f,12f*dpi);
                var mainRect=new RectangleF(pad+12,textY,boxW-24,boxH-(textY-pad)-8);
                g.DrawString(prompt,fMain,bMain,mainRect,sf);
                SizeF mSize=g.MeasureString(prompt,fMain,(int)Math.Max(40,mainRect.Width));
                float subY=textY+mSize.Height+4*dpi;
                if(subY+fSub.GetHeight(g)<pad+boxH-6)
                    g.DrawString(sub,fSub,bSub,new RectangleF(pad+12,subY,boxW-24,fSub.GetHeight(g)+8),sf);
            }
        }
        return bmp;
    }
    GpuCanvas.OverlaySprite[] BuildCompareOverlays(RectangleF primaryBounds,float dividerX,out RectangleF lineTop,out RectangleF lineBottom){
        int dpiPx=Math.Max(96,DeviceDpi);
        float dpi=dpiPx/96f;
        int divX=(int)Math.Round(dividerX);
        int topSafe=detailsTopInset+Math.Max(12,(int)Math.Round(12*dpi));
        int margin=Math.Max(10,(int)Math.Round(12*dpi));
        int closeSize=Math.Max(26,(int)Math.Round(28*dpi));
        if(sprDpi!=dpiPx||sprLineNormal==null){
            SwapSprite(ref sprLineNormal,RenderLineSprite(dpiPx,false));
            SwapSprite(ref sprLineAccent,RenderLineSprite(dpiPx,true));
            SwapSprite(ref sprKnobNormal,RenderKnobSprite(dpiPx,false,false));
            SwapSprite(ref sprKnobHover,RenderKnobSprite(dpiPx,true,false));
            SwapSprite(ref sprKnobDrag,RenderKnobSprite(dpiPx,true,true));
            SwapSprite(ref sprCloseNormal,RenderCloseSprite(dpiPx,closeSize,false));
            SwapSprite(ref sprCloseHover,RenderCloseSprite(dpiPx,closeSize,true));
            sprDpi=dpiPx;
        }
        compareCloseRect=new Rectangle(Math.Max(margin,Width-margin-closeSize),topSafe,closeSize,closeSize);
        compareDropRect=Rectangle.Empty;
        compareReplaceRect=Rectangle.Empty;

        // Slot 0: vertical divider line
        var lineBmp=draggingDivider||hoverDivider?sprLineAccent:sprLineNormal;
        float knobR=Math.Max(16f,19f*dpi);
        float cy=Height/2f;
        float topEnd=Math.Max(0f,cy-knobR-1f);
        float botStart=Math.Min((float)Height,cy+knobR+1f);
        float lineX=divX-lineBmp.Width/2f;
        lineTop=topEnd>0f?new RectangleF(lineX,0f,lineBmp.Width,topEnd):RectangleF.Empty;
        lineBottom=botStart<Height?new RectangleF(lineX,botStart,lineBmp.Width,Height-botStart):RectangleF.Empty;
        compareSprites[0]=new GpuCanvas.OverlaySprite{Bitmap=lineBmp,Bounds=RectangleF.Empty};

        // Slot 1: circular drag knob
        var knobBmp=draggingDivider?sprKnobDrag:hoverDivider?sprKnobHover:sprKnobNormal;
        compareSprites[1]=new GpuCanvas.OverlaySprite{
            Bitmap=knobBmp,
            Bounds=new RectangleF(divX-knobBmp.Width/2f,cy-knobBmp.Height/2f,knobBmp.Width,knobBmp.Height)
        };

        // Slot 2: left filename pill
        int gap=Math.Max(10,(int)Math.Round(12*dpi));
        string leftText=TruncateLabel(String.IsNullOrEmpty(primaryLabel)?ComponentSetup.Say("원본","Original"):primaryLabel,26);
        string nextLeftKey=leftText+"|"+dpiPx;
        if(sprLeftPill==null||sprLeftKey!=nextLeftKey){
            SwapSprite(ref sprLeftPill,RenderPillSprite(leftText,dpiPx,Color.FromArgb(204,18,22,28),Color.FromArgb(115,255,255,255),Color.White));
            sprLeftKey=nextLeftKey;
        }
        int lw=sprLeftPill.Width-2;
        int lx=divX-gap-lw;
        compareSprites[2]=new GpuCanvas.OverlaySprite{
            Bitmap=sprLeftPill,
            Bounds=lx>=margin?new RectangleF(lx-1,topSafe-1,sprLeftPill.Width,sprLeftPill.Height):RectangleF.Empty
        };

        // Slot 3: right filename pill
        bool hasCompare=compareImage!=null;
        bool hiR=hasCompare&&hoverCompareReplace;
        string rightText=!hasCompare
            ?ComponentSetup.Say("비교 이미지 없음","No compare image")
            :TruncateLabel(String.IsNullOrEmpty(compareLabel)?ComponentSetup.Say("비교","Compare"):compareLabel,24)+"  ▾";
        string nextRightKey=rightText+"|"+hasCompare+"|"+hiR+"|"+dpiPx;
        if(sprRightPill==null||sprRightKey!=nextRightKey){
            SwapSprite(ref sprRightPill,RenderPillSprite(rightText,dpiPx,
                !hasCompare?Color.FromArgb(185,26,30,37):hiR?Color.FromArgb(228,24,78,104):Color.FromArgb(214,15,50,68),
                !hasCompare?Color.FromArgb(110,160,170,185):Color.FromArgb(190,112,216,255),
                !hasCompare?Color.FromArgb(185,195,208):Color.FromArgb(228,248,255)));
            sprRightKey=nextRightKey;
        }
        int rw=sprRightPill.Width-2,rh=sprRightPill.Height-2;
        int rx=divX+gap;
        if(rx+rw<=compareCloseRect.Left-gap){
            if(hasCompare)compareReplaceRect=new Rectangle(rx,topSafe,rw,rh);
            compareSprites[3]=new GpuCanvas.OverlaySprite{
                Bitmap=sprRightPill,
                Bounds=new RectangleF(rx-1,topSafe-1,sprRightPill.Width,sprRightPill.Height)
            };
        }else{
            compareSprites[3]=new GpuCanvas.OverlaySprite{Bitmap=sprRightPill,Bounds=RectangleF.Empty};
        }

        // Slot 4: top-right close button
        var closeBmp=hoverCompareClose?sprCloseHover:sprCloseNormal;
        compareSprites[4]=new GpuCanvas.OverlaySprite{
            Bitmap=closeBmp,
            Bounds=new RectangleF(compareCloseRect.X-1,compareCloseRect.Y-1,closeBmp.Width,closeBmp.Height)
        };

        // Slot 5: empty drop zone card (only when compareImage == null)
        if(!hasCompare){
            int rightAvailX=divX+Math.Max(16,(int)Math.Round(18*dpi));
            int rightAvailW=Math.Max(0,Width-rightAvailX-margin);
            int slotAreaTop=Math.Max(topSafe+closeSize+margin,(int)Math.Round(Math.Max(primaryBounds.Top,topSafe)));
            int slotAreaBot=Math.Min(Height-margin,(int)Math.Round(Math.Min(primaryBounds.Bottom,Height-margin)));
            int slotAreaH=Math.Max(120,slotAreaBot-slotAreaTop);
            if(rightAvailW>=90){
                int boxW=Math.Min(Math.Max(160,(int)Math.Round(340*dpi)),Math.Max(80,rightAvailW-Math.Max(16,(int)Math.Round(24*dpi))));
                int boxH=Math.Min(Math.Max(120,(int)Math.Round(210*dpi)),Math.Max(90,slotAreaH-Math.Max(16,(int)Math.Round(24*dpi))));
                int bx=rightAvailX+(rightAvailW-boxW)/2;
                int by=Math.Max(topSafe+closeSize+8,slotAreaTop+(slotAreaH-boxH)/2);
                if(by+boxH>Height-margin)by=Math.Max(topSafe+8,Height-margin-boxH);
                compareDropRect=new Rectangle(bx,by,boxW,boxH);
                bool hi=hoverDropZone||compareDragHover;
                string nextDropKey=boxW+"x"+boxH+"|"+hi+"|"+compareDragHover+"|"+Ui.Language+"|"+dpiPx;
                if(sprDropCard==null||sprDropKey!=nextDropKey){
                    SwapSprite(ref sprDropCard,RenderDropCardSprite(boxW,boxH,dpiPx,hi,compareDragHover));
                    sprDropKey=nextDropKey;
                }
                compareSprites[5]=new GpuCanvas.OverlaySprite{
                    Bitmap=sprDropCard,
                    Bounds=new RectangleF(bx-2,by-2,sprDropCard.Width,sprDropCard.Height)
                };
            }else{
                compareSprites[5]=new GpuCanvas.OverlaySprite{Bitmap=sprDropCard,Bounds=RectangleF.Empty};
            }
        }else{
            if(sprDropCard!=null){SwapSprite(ref sprDropCard,null);sprDropKey=null;}
            compareSprites[5]=new GpuCanvas.OverlaySprite{Bitmap=null,Bounds=RectangleF.Empty};
        }
        return compareSprites;
    }
    void DrawCompareUiGdi(Graphics g,RectangleF primaryBounds,float dividerX){
        RectangleF lineTop,lineBottom;
        var overlays=BuildCompareOverlays(primaryBounds,dividerX,out lineTop,out lineBottom);
        var state=g.Save();
        try{
            g.InterpolationMode=InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode=PixelOffsetMode.Half;
            if(overlays[5].Bitmap!=null&&overlays[5].Bounds.Width>0)
                g.DrawImage(overlays[5].Bitmap,overlays[5].Bounds,new RectangleF(0,0,overlays[5].Bitmap.Width,overlays[5].Bitmap.Height),GraphicsUnit.Pixel);
            if(overlays[0].Bitmap!=null){
                var src=new RectangleF(0,0,overlays[0].Bitmap.Width,overlays[0].Bitmap.Height);
                if(lineTop.Width>0&&lineTop.Height>0)g.DrawImage(overlays[0].Bitmap,lineTop,src,GraphicsUnit.Pixel);
                if(lineBottom.Width>0&&lineBottom.Height>0)g.DrawImage(overlays[0].Bitmap,lineBottom,src,GraphicsUnit.Pixel);
            }
            for(int i=1;i<=4;i++){
                if(overlays[i].Bitmap!=null&&overlays[i].Bounds.Width>0&&overlays[i].Bounds.Height>0)
                    g.DrawImage(overlays[i].Bitmap,overlays[i].Bounds,new RectangleF(0,0,overlays[i].Bitmap.Width,overlays[i].Bitmap.Height),GraphicsUnit.Pixel);
            }
        }finally{g.Restore(state);}
    }
    protected override void OnPaint(PaintEventArgs e) {
        base.OnPaint(e);
        if(Image==null) {
            using(var title=new Font("Segoe UI",28,FontStyle.Bold))
            using(var subtitle=new Font("Malgun Gothic",11))
            using(var accent=new SolidBrush(Color.FromArgb(117,207,186)))
            using(var muted=new SolidBrush(Color.FromArgb(156,163,175))) {
                var sf=new StringFormat { Alignment=StringAlignment.Center };
                e.Graphics.DrawString("DollView",title,accent,new RectangleF(0,Height/2-70,Width,60),sf);
                e.Graphics.DrawString("이미지를 끌어 놓거나 파일을 열어 주세요\nCtrl+O  ·  JPG / PNG / BMP / GIF / TIFF",subtitle,muted,new RectangleF(0,Height/2,Width,80),sf);
            } return;
        }
        float scale=(float)ViewScale;
        var r=ImageBounds(scale);
        if(!compareMode){
            DrawVisibleBitmap(e.Graphics,e.ClipRectangle,Image,r,scale);
        }else{
            float divX=CompareDividerX();
            int splitPx=Math.Max(0,Math.Min(Width,(int)Math.Round(divX)));
            var leftClip=Rectangle.Intersect(e.ClipRectangle,new Rectangle(0,0,splitPx,Height));
            if(!leftClip.IsEmpty)DrawVisibleBitmap(e.Graphics,leftClip,Image,r,scale);
            if(compareImage!=null){
                var rightClip=Rectangle.Intersect(e.ClipRectangle,new Rectangle(splitPx,0,Math.Max(0,Width-splitPx),Height));
                if(!rightClip.IsEmpty){
                    float cmpScale;
                    var cr=CompareImageBounds(scale,out cmpScale);
                    DrawVisibleBitmap(e.Graphics,rightClip,compareImage,cr,cmpScale);
                }
            }
            DrawCompareUiGdi(e.Graphics,r,divX);
        }
        var layer=GetDetailsLayer();
        if(layer!=null)e.Graphics.DrawImageUnscaled(layer,DetailsLocation);
        var sidebar=Sidebar==null?null:Sidebar.Layer();
        if(sidebar!=null){
            var dest=new Rectangle(Sidebar.Location,sidebar.Size);
            if(Sidebar.Opacity>=1)e.Graphics.DrawImageUnscaled(sidebar,dest.Location);
            else using(var attributes=new ImageAttributes()){
                attributes.SetColorMatrix(new ColorMatrix{Matrix33=Sidebar.Opacity});
                e.Graphics.DrawImage(sidebar,dest,0,0,sidebar.Width,sidebar.Height,GraphicsUnit.Pixel,attributes);
            }
        }
    }
}
partial class Viewer : Form {
    internal string UpdateRestartPath {get{return browsingFolder;}}
    internal void ShowUpdateComplete(){info.Text=Ui.Language=="en"?"Updated to v"+AppUpdater.CurrentVersion:"v"+AppUpdater.CurrentVersion+" 업데이트 완료";}
    Album album=new Album();
    readonly Canvas canvas=new Canvas();
    readonly ToolStrip toolbar=new ViewerToolStrip();
    readonly StatusStrip status=new StatusStrip();
    readonly ToolStripStatusLabel info=new ToolStripStatusLabel();
    readonly Timer slide=new Timer();
    readonly Timer gifTimer=new Timer();
    ToolStripButton play;
    bool full;
    bool imageFullscreen,fullscreenAfterLoad;
    ToolStripButton imageModeButton;
    ToolStripButton imageCompareButton;
    Bitmap compareIconOff,compareIconOn;
    string comparePath;
    int compareLoadVersion;
    readonly ToolStripButton sidebarButton;
    readonly MediaDialInput dialInput=new MediaDialInput();
    int wheelIndex=-1,pendingSteps;
    FullscreenChrome chrome;
    Rectangle oldBounds;
    Size galleryMinimumSize;
    FormWindowState oldState;
    bool startupOpening;
    public Viewer(string path) {
        startupOpening=path!=null && File.Exists(path);
        AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;
        Text=AppUpdater.AppTitle; Size=new Size(1200,800); MinimumSize=new Size(720,440); StartPosition=FormStartPosition.CenterScreen;
        Font=new Font("Segoe UI",10); BackColor=Ui.Background; KeyPreview=true; AllowDrop=true;
        toolbar.GripStyle=ToolStripGripStyle.Hidden; toolbar.Padding=new Padding(10,8,10,8); toolbar.BackColor=Color.FromArgb(38,42,48); toolbar.ForeColor=Color.White; toolbar.RenderMode=ToolStripRenderMode.System;
        toolbar.Items.Add(ViewerPrintButton());AddShortcut(Ui.T("탐색기"),ToggleExplorer,"explorer"); Add(Ui.T("목록"),ShowPicker,"Enter"); AddShortcut(Ui.T("열기"),Choose,"open"); AddShortcut(Ui.T("폴더"),Folder,"folder"); Sep();
        AddShortcut(Ui.T("◀ 이전"),delegate{Navigate(-1);},"prev"); AddShortcut(Ui.T("다음 ▶"),delegate{Navigate(1);},"next");
        canvas.Sidebar=new WheelSidebar(canvas);
        sidebarButton=WheelSidebar.ToggleButton(delegate{
            if(!Ui.WheelSidebarEnabled)canvas.Sidebar.Hide();
            else if(full)RevealImageDial();
            canvas.Focus();
        });
        toolbar.Items.Add(sidebarButton);Sep();
        AddShortcut("−",delegate{Zoom(1/1.2);},"zoomOut"); AddShortcut("+",delegate{Zoom(1.2);},"zoomIn");
        AddShortcut(Ui.T("화면 맞춤"),delegate{canvas.Fit=true;canvas.Reset();},"fit"); AddShortcut("100%",delegate{canvas.Fit=false;canvas.Zoom=1;canvas.Reset();},"actualSize"); Sep();
        AddShortcut("↶",delegate{Rotate(false);},"rotateLeft"); AddShortcut(Ui.T("↷ 회전"),delegate{Rotate(true);},"rotateRight"); Sep();
        var flipMenu=new ToolStripDropDownButton(Ui.T("반전")){ToolTipText=Ui.T("화면에서만 반전합니다. 원본은 변경하지 않습니다.")};
        flipMenu.DropDownItems.Add(Ui.T("좌우 반전"),null,delegate{FlipImage(true);});
        flipMenu.DropDownItems.Add(Ui.T("상하 반전"),null,delegate{FlipImage(false);});
        toolbar.Items.Add(flipMenu);
        imageCompareButton=new ToolStripButton{
            Name="imageCompareButton",
            DisplayStyle=ToolStripItemDisplayStyle.Image,
            ImageScaling=ToolStripItemImageScaling.None,
            CheckOnClick=true,
            Padding=new Padding(5,2,5,2)
        };
        imageCompareButton.Click+=delegate{SetImageCompare(imageCompareButton.Checked);if(full)canvas.Focus();};
        toolbar.Items.Add(imageCompareButton);Sep();
        play=AddShortcut(Ui.T("▶ 슬라이드쇼"),ToggleSlide,"slideshow");
        var interval=new ToolStripComboBox { DropDownStyle=ComboBoxStyle.DropDownList,AutoSize=false,Width=65 };
        interval.Items.AddRange(new object[]{Ui.T("1초"),Ui.T("3초"),Ui.T("5초"),Ui.T("10초")}); interval.SelectedIndex=1;
        interval.SelectedIndexChanged+=delegate{slide.Interval=new[]{1000,3000,5000,10000}[interval.SelectedIndex];}; toolbar.Items.Add(interval);
        AddDetailsButton();
        imageModeButton=AddShortcut(ComponentSetup.Say("전체화면","Fullscreen"),Fullscreen,"fullscreen");
        Add(Ui.T("목록으로"),ExitImageView,"Esc");
        status.Padding=new Padding(14,6,14,6);info.AutoToolTip=true;
        info.Spring=true; info.TextAlign=ContentAlignment.MiddleLeft; status.Items.Add(info); status.BackColor=Color.FromArgb(38,42,48); status.ForeColor=Color.FromArgb(205,211,220); status.SizingGrip=false;
        SetupWorkspace(); toolbar.Dock=DockStyle.Top; Controls.Add(toolbar); Controls.Add(status); SetupBackgroundMenu(); SetupFileCommands(); toolbar.Visible=false;
        canvas.Changed+=UpdateInfo;canvas.MouseDoubleClick+=delegate(object sender,MouseEventArgs e){if(e.Button==MouseButtons.Left&&!canvas.IsPointOnCompareControl(e.Location))Fullscreen();};
        canvas.CompareStateChanged+=delegate{UpdateCompareButton();UpdateInfo();};
        canvas.ComparePickRequested+=ChooseCompareImage;
        canvas.CompareCloseRequested+=delegate{SetImageCompare(false);};
        canvas.AllowDrop=true;
        canvas.DragEnter+=HandleCanvasDragOver;
        canvas.DragOver+=HandleCanvasDragOver;
        canvas.DragLeave+=delegate{canvas.CompareDragHover=false;};
        canvas.DragDrop+=HandleCanvasDragDrop;
        dialInput.Attach(canvas,()=>full&&!playbackActive,MoveDial,canvas.ChangeZoom);
        slide.Interval=3000; slide.Tick+=delegate{
            if(album.PageIndex+1<album.PageCount)Select(album.Index,album.PageIndex+1);
            else if(album.Files.Length>1||album.PageCount>1)Select((album.Index+1)%album.Files.Length);
            else StopSlide();
        };
        DragEnter+=HandleFormDragOver;
        DragOver+=HandleFormDragOver;
        DragLeave+=delegate{canvas.CompareDragHover=false;};
        DragDrop+=HandleFormDragDrop;
        gifTimer.Tick+=delegate{UpdateGif();};
        canvas.VisibleChanged+=delegate{UpdateGif();};
        Resize+=delegate{UpdateGif();};
        FormClosed+=delegate{SetImageCompare(false);if(compareIconOff!=null){compareIconOff.Dispose();compareIconOff=null;}if(compareIconOn!=null){compareIconOn.Dispose();compareIconOn=null;}gifTimer.Dispose();if(chrome!=null)chrome.Dispose();canvas.Sidebar.Dispose();slide.Dispose();album.Dispose();};
        Ui.Apply(this);Ui.Apply(toolbar);RefreshShortcutTooltips();RefreshCompareButton();
        UpdateInfo(); if(path!=null) Shown+=delegate{
            enterAfterLoad=startupOpening;
            Open(path);
        };
        if(startupOpening){
            browsingFolder=Path.GetDirectoryName(Path.GetFullPath(path));
            if(Album.Supported(path))EnterImageView(true);
        }
    }
    readonly System.Collections.Generic.Dictionary<ToolStripButton,string> shortcutButtons=new System.Collections.Generic.Dictionary<ToolStripButton,string>();
    ToolStripButton Add(string text,Action action,string shortcut) { var b=new ToolStripButton(text){DisplayStyle=ToolStripItemDisplayStyle.Text,ToolTipText=text+" ("+shortcut+")",Padding=new Padding(4,3,4,3)};b.Click+=delegate{action();if(full)canvas.Focus();else fileList.Focus();};toolbar.Items.Add(b);return b; }
    ToolStripButton AddShortcut(string text,Action action,string actionId) { var b=Add(text,action,Shortcuts.Format(actionId));shortcutButtons[b]=actionId;return b; }
    void RefreshShortcutTooltips() { foreach(var pair in shortcutButtons)pair.Key.ToolTipText=pair.Key.Text+" ("+Shortcuts.Format(pair.Value)+")"; }
    static Bitmap DrawCompareSliderIcon(bool active){
        var bmp=new Bitmap(22,20,PixelFormat.Format32bppPArgb);
        using(var g=Graphics.FromImage(bmp)){
            g.SmoothingMode=SmoothingMode.AntiAlias;
            Color ink=active
                ?(Ui.Theme=="light"?Color.FromArgb(0,122,184):Color.FromArgb(90,214,245))
                :Ui.Foreground;
            var frame=new RectangleF(1.5f,3.0f,19.0f,14.0f);
            using(var framePath=ModernUi.Rounded(frame,2.5f)){
                var clip=g.Save();
                g.SetClip(new RectangleF(0f,0f,11f,20f));
                using(var fill=new SolidBrush(Color.FromArgb(active?78:50,ink.R,ink.G,ink.B)))
                    g.FillPath(fill,framePath);
                g.Restore(clip);
                using(var border=new Pen(Color.FromArgb(active?245:210,ink.R,ink.G,ink.B),1.35f))
                    g.DrawPath(border,framePath);
            }
            using(var bar=new Pen(ink,1.85f){StartCap=LineCap.Round,EndCap=LineCap.Round})
                g.DrawLine(bar,11f,1.2f,11f,18.8f);
            using(var chevron=new Pen(ink,1.45f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round}){
                g.DrawLines(chevron,new[]{new PointF(8.3f,7.8f),new PointF(5.5f,10.0f),new PointF(8.3f,12.2f)});
                g.DrawLines(chevron,new[]{new PointF(13.7f,7.8f),new PointF(16.5f,10.0f),new PointF(13.7f,12.2f)});
            }
        }
        return bmp;
    }
    void RefreshCompareButton(){
        if(imageCompareButton==null)return;
        var oldOff=compareIconOff;var oldOn=compareIconOn;
        compareIconOff=DrawCompareSliderIcon(false);
        compareIconOn=DrawCompareSliderIcon(true);
        imageCompareButton.AccessibleName=ComponentSetup.Say("이미지 비교 슬라이드","Image compare slider");
        imageCompareButton.ToolTipText=ComponentSetup.Say("비교 슬라이드 (오른쪽 여백에 비교할 이미지를 끌어다 놓거나 클릭)","Compare slider (drop or click an image on the right side)");
        UpdateCompareButton();
        if(oldOff!=null)oldOff.Dispose();
        if(oldOn!=null)oldOn.Dispose();
    }
    void UpdateCompareButton(){
        if(imageCompareButton==null)return;
        bool active=canvas.CompareMode;
        imageCompareButton.Checked=active;
        imageCompareButton.Image=active?compareIconOn:compareIconOff;
        imageCompareButton.Enabled=!busy&&album.Image!=null;
    }
    internal void SetImageCompare(bool enabled){
        if(enabled&&album.Image==null)enabled=false;
        if(!enabled){
            compareLoadVersion++;
            var old=canvas.CompareImage;
            canvas.CompareDragHover=false;
            canvas.CompareImage=null;
            canvas.CompareLabel="";
            comparePath=null;
            canvas.CompareMode=false;
            if(old!=null)old.Dispose();
        }else{
            StopSlide();
            canvas.PrimaryLabel=album.DisplayName;
            if(!canvas.CompareMode)canvas.CompareSplit=0.5f;
            canvas.CompareMode=true;
        }
        UpdateCompareButton();
        UpdateInfo();
    }
    void ChooseCompareImage(){
        if(!canvas.CompareMode)return;
        string initialDir=null;
        try{
            string seed=!String.IsNullOrEmpty(comparePath)?comparePath:album.Current;
            if(!String.IsNullOrEmpty(seed))initialDir=Path.GetDirectoryName(Path.GetFullPath(seed));
        }catch{}
        using(var d=new OpenFileDialog{
            Title=ComponentSetup.Say("비교할 이미지 선택","Choose image to compare"),
            Filter=ComponentSetup.Say("이미지 및 PDF|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff;*.ico;*.exr;*.psd;*.psb;*.webp;*.tga;*.hdr;*.dpx;*.dds;*.pdf|모든 파일|*.*","Images and PDF|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff;*.ico;*.exr;*.psd;*.psb;*.webp;*.tga;*.hdr;*.dpx;*.dds;*.pdf|All files|*.*"),
            InitialDirectory=!String.IsNullOrEmpty(initialDir)&&Directory.Exists(initialDir)?initialDir:""
        }){
            if(d.ShowDialog(this)==DialogResult.OK){
                var _=LoadCompareImageAsync(d.FileName);
            }
        }
    }
    internal async Task LoadCompareImageAsync(string path){
        if(String.IsNullOrEmpty(path)||!File.Exists(path)||!Album.Supported(path))return;
        if(!canvas.CompareMode)SetImageCompare(true);
        if(!canvas.CompareMode)return;
        int version=++compareLoadVersion;
        canvas.CompareDragHover=false;
        info.Text=ComponentSetup.Say("비교 이미지를 읽는 중…","Loading compare image…");
        try{
            string fullPath=Path.GetFullPath(path);
            var bmp=await Task.Run(()=>Album.Decode(fullPath));
            if(IsDisposed||!canvas.CompareMode||version!=compareLoadVersion){bmp.Dispose();return;}
            var old=canvas.CompareImage;
            comparePath=fullPath;
            canvas.CompareLabel=Path.GetFileName(fullPath);
            canvas.CompareImage=bmp;
            if(old!=null)old.Dispose();
            UpdateInfo();
            canvas.Focus();
        }catch(Exception ex){
            if(!IsDisposed&&version==compareLoadVersion){
                MessageBox.Show(this,ex.Message,Ui.T("이미지를 열 수 없습니다"),MessageBoxButtons.OK,MessageBoxIcon.Information);
                UpdateInfo();
            }
        }
    }
    void HandleCanvasDragOver(object s,DragEventArgs e){
        if(!e.Data.GetDataPresent(DataFormats.FileDrop)){e.Effect=DragDropEffects.None;canvas.CompareDragHover=false;return;}
        if(full&&canvas.CompareMode){
            var paths=e.Data.GetData(DataFormats.FileDrop) as string[];
            if(paths!=null&&paths.Length>0&&Album.Supported(paths[0])){
                e.Effect=DragDropEffects.Copy;
                var pt=canvas.PointToClient(new Point(e.X,e.Y));
                canvas.CompareDragHover=canvas.IsPointOnCompareRightSide(pt);
                return;
            }
            e.Effect=DragDropEffects.None;
            canvas.CompareDragHover=false;
            return;
        }
        e.Effect=DragDropEffects.Copy;
    }
    void HandleCanvasDragDrop(object s,DragEventArgs e){
        canvas.CompareDragHover=false;
        var paths=e.Data.GetData(DataFormats.FileDrop) as string[];
        if(paths==null||paths.Length==0)return;
        if(full&&canvas.CompareMode){
            if(paths.Length>=2&&Album.Supported(paths[0])&&Album.Supported(paths[1])){
                Open(paths[0]);
                var _=LoadCompareImageAsync(paths[1]);
                return;
            }
            if(!Album.Supported(paths[0]))return;
            var pt=canvas.PointToClient(new Point(e.X,e.Y));
            if(canvas.IsPointOnCompareRightSide(pt)){
                var _=LoadCompareImageAsync(paths[0]);
                return;
            }
            Open(paths[0]);
            return;
        }
        Open(paths[0]);
    }
    void HandleFormDragOver(object s,DragEventArgs e){
        if(full&&canvas.CompareMode){HandleCanvasDragOver(s,e);return;}
        if(e.Data.GetDataPresent(DataFormats.FileDrop))e.Effect=DragDropEffects.Copy;
    }
    void HandleFormDragDrop(object s,DragEventArgs e){
        if(full&&canvas.CompareMode){HandleCanvasDragDrop(s,e);return;}
        var paths=e.Data.GetData(DataFormats.FileDrop) as string[];
        if(paths!=null&&paths.Length>0)Open(paths[0]);
    }
    void Sep(){toolbar.Items.Add(new ToolStripSeparator());}
    void Choose(){using(var d=new OpenFileDialog{Filter="이미지, PDF, 영상 및 3D 모델|*.pdf;*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff;*.ico;*.exr;*.psd;*.psb;*.webp;*.tga;*.hdr;*.dpx;*.dds;*.mp4;*.m4v;*.mov;*.wmv;*.avi;*.mpg;*.mpeg;*.mkv;*.webm;*.obj;*.glb;*.gltf;*.stl;*.fbx|모든 파일|*.*"})if(d.ShowDialog(this)==DialogResult.OK)Open(d.FileName);}
    void Folder(){using(var d=new FolderBrowserDialog{Description=Ui.T("이미지가 있는 폴더 선택")})if(d.ShowDialog(this)==DialogResult.OK)Open(d.SelectedPath);}
    void Guard(Action action){try{action();}catch(Exception ex){StopSlide();MessageBox.Show(this,ex.Message,Ui.T("이미지를 열 수 없습니다"),MessageBoxButtons.OK,MessageBoxIcon.Information);}}
    void Open(string path){if(busy)return;StopSlide();if(Directory.Exists(path)){if(full)ExitImageView();Browse(path);return;}if(ModelFiles.Supported(path)){OpenModel(path);return;}if(MediaFiles.IsVideo(path)){OpenVideo(path);return;}if(!full)enterAfterLoad=true;LoadAsync(path,-1);}
    void Select(int index,int page=0){if(!busy && album.Files.Length>0)LoadAsync(null,Math.Max(0,Math.Min(album.Files.Length-1,index)),null,page);}
    void Loaded(){
        canvas.Image=album.Image;canvas.PrimaryLabel=album.DisplayName;canvas.Fit=true;canvas.Reset();
        wheelIndex=Array.IndexOf(album.WheelFiles,album.Current);
        Text=AppUpdater.WindowTitle(album.DisplayName);SyncExplorer();
        UpdateGif();
    }
    void RevealImageDial(){
        canvas.Sidebar.Reveal(album.WheelFiles,wheelIndex,album.Image,album.PageIndex,album.PageCount);
    }
    void MoveDial(int steps){
        if(!full)return;
        if(sidebarButton.Checked)RevealImageDial();
        pendingSteps+=steps;
        ContinueWheel();
    }
    void ContinueWheel(){
        if(busy||!full||pendingSteps==0||wheelIndex<0)return;
        int page=Math.Max(0,Math.Min(album.PageCount-1,album.PageIndex+pendingSteps));
        if(page!=album.PageIndex){
            pendingSteps-=page-album.PageIndex;
            LoadAsync(null,album.Index,null,page,true);return;
        }
        bool backwards=pendingSteps<0;
        int next=MediaFiles.WheelDestination(album.WheelFiles,wheelIndex,ref pendingSteps);
        if(next==wheelIndex)return;
        string path=album.WheelFiles[next];
        if(MediaFiles.IsVideo(path))OpenVideo(path,true);
        else LoadAsync(null,Array.IndexOf(album.Files,path),null,backwards?-1:0,true);
    }
    void Navigate(int delta){if(!full){if(fileList.Items.Count==0)return;int index=fileList.SelectedIndices.Count>0?fileList.SelectedIndices[0]:0;index=Math.Max(0,Math.Min(fileList.Items.Count-1,index+delta));fileList.Items[index].Selected=true;fileList.Items[index].Focused=true;fileList.Items[index].EnsureVisible();return;}int page=album.PageIndex+delta;if(page>=0&&page<album.PageCount){Select(album.Index,page);return;}int next=album.Index+delta;if(next>=0&&next<album.Files.Length)Select(next,delta<0?-1:0);}
    void Zoom(double factor){canvas.ChangeZoom(factor,new Point(canvas.Width/2,canvas.Height/2));}
    void UpdateGif(){
        var animation=album.Animation;
        if(animation==null||!full||!canvas.Visible||WindowState==FormWindowState.Minimized){
            gifTimer.Stop();if(animation!=null)animation.Pause();return;
        }
        bool changed;
        int delay;
        try{
            delay=animation.Advance(album.Image,out changed);
            if(changed){canvas.InvalidateGpuImage();canvas.Invalidate();}
            if(delay==0){gifTimer.Stop();return;}
            gifTimer.Interval=delay;gifTimer.Start();return;
        }catch(ExternalException){}catch(ArgumentException){}catch(OutOfMemoryException){}
        animation.Dispose();album.Animation=null;gifTimer.Stop();
    }
    void TransformImage(RotateFlipType transform){
        if(album.Animation!=null){
            var old=album.Image;
            album.Image=album.Animation.Transform(old,transform);
            canvas.Image=album.Image;
            canvas.Sidebar.Select(album.WheelFiles,wheelIndex,album.Image);
            old.Dispose();
            return;
        }
        album.Image.RotateFlip(transform);
        canvas.InvalidateGpuImage();
    }
    void Rotate(bool clockwise){if(busy || album.Image==null)return;var orig=Album.OriginalSize(album.Image);bool scaled=orig.Width!=album.Image.Width||orig.Height!=album.Image.Height;TransformImage(clockwise?RotateFlipType.Rotate90FlipNone:RotateFlipType.Rotate270FlipNone);if(scaled)Album.SetOriginalSize(album.Image,new Size(orig.Height,orig.Width));canvas.Reset();}
    void FlipImage(bool horizontal){if(busy||album.Image==null)return;TransformImage(horizontal?RotateFlipType.RotateNoneFlipX:RotateFlipType.RotateNoneFlipY);canvas.Invalidate();canvas.Focus();}
    void ToggleSlide(){if(!full){if(fileList.SelectedItems.Count>0){startSlideAfterLoad=true;OpenSelectedImage();}return;}if(slide.Enabled){StopSlide();return;}if(album.Files.Length==0){Choose();if(album.Files.Length==0)return;}slide.Start();play.Text=Ui.T("Ⅱ 일시정지");UpdateInfo();}
    void StopSlide(){slide.Stop();if(play!=null)play.Text=Ui.T("▶ 슬라이드쇼");UpdateInfo();}
    void UpdateInfo(){
        UpdatePrintButtons();UpdateCompareButton();RefreshDetails();
        if(!full){UpdateBrowserInfo();return;}
        if(album.Image==null){info.Text=Ui.T("준비  ·  원본 파일을 변경하지 않습니다");return;}
        var orig=Album.OriginalSize(album.Image);
        double zoom=canvas.ViewScale*album.Image.Width/Math.Max(1,orig.Width)*100;
        if(canvas.CompareMode){
            if(canvas.CompareImage!=null){
                var cmpOrig=Album.OriginalSize(canvas.CompareImage);
                info.Text=String.Format("  {0}  ⇄  {1}     ({2} × {3} px  |  {4} × {5} px)     {6:0}%",
                    album.DisplayName,canvas.CompareLabel,orig.Width,orig.Height,cmpOrig.Width,cmpOrig.Height,zoom);
            }else{
                info.Text=String.Format("  {0}  ⇄  {1}     {2:0}%",
                    album.DisplayName,ComponentSetup.Say("비교할 이미지를 끌어다 놓거나 클릭하세요","Drop or click to choose a compare image"),zoom);
            }
            return;
        }
        info.Text=String.Format("  {0} / {1}     {2}     {3} × {4} px     {5:0}%     {6}",album.Index+1,album.Files.Length,album.DisplayName,orig.Width,orig.Height,zoom,slide.Enabled?Ui.T("슬라이드쇼 재생 중"):"");
    }
    protected override bool ProcessCmdKey(ref Message msg,Keys key){
        if(key==(Keys.Control|Keys.P)){PrintSelected();return true;}
        if(!folderAddress.Focused){if(key==(Keys.Control|Keys.C)){CopyFile();return true;}if(key==(Keys.Control|Keys.V)){PasteFiles();return true;}if(key==Keys.F2){RenameFile();return true;}}
        if(key==Keys.Escape){enterAfterLoad=false;fullscreenAfterLoad=false;if(full&&canvas.CompareMode){SetImageCompare(false);return true;}if(full)ExitImageView();StopSlide();return true;}
        if(Shortcuts.Matches("fullscreen",key)){Fullscreen();return true;}
        if(!full && folderAddress.Focused) return base.ProcessCmdKey(ref msg,key);
        if(Shortcuts.Matches("explorer",key)){ToggleExplorer();return true;}
        if(Shortcuts.Matches("open",key)){Choose();return true;}
        if(Shortcuts.Matches("folder",key)){Folder();return true;}
        if(Shortcuts.Matches("slideshow",key)){ToggleSlide();return true;}
        if(full){
            if(Shortcuts.Matches("details",key)){ToggleDetails();return true;}
            if(Shortcuts.Matches("next",key)){Navigate(1);return true;}
            if(Shortcuts.Matches("prev",key)){Navigate(-1);return true;}
            if(Shortcuts.Matches("zoomIn",key)){Zoom(1.2);return true;}
            if(Shortcuts.Matches("zoomOut",key)){Zoom(1/1.2);return true;}
            if(Shortcuts.Matches("fit",key)){canvas.Fit=true;canvas.Reset();return true;}
            if(Shortcuts.Matches("actualSize",key)){canvas.Fit=false;canvas.Zoom=1;canvas.Reset();return true;}
            if(Shortcuts.Matches("rotateRight",key)){Rotate(true);return true;}
            if(Shortcuts.Matches("rotateLeft",key)){Rotate(false);return true;}
            if(key==Keys.Enter){ShowPicker();return true;}
            if(!Shortcuts.IsBound(key)){
                switch(key){
                    case Keys.Space:case Keys.PageDown:Navigate(1);return true;
                    case Keys.Back:case Keys.PageUp:Navigate(-1);return true;
                    case Keys.Home:Select(0);return true;
                    case Keys.End:Select(album.Files.Length-1);return true;
                    case Keys.Add:case Keys.Shift|Keys.Oemplus:Zoom(1.2);return true;
                    case Keys.Subtract:Zoom(1/1.2);return true;
                }
            }
            return base.ProcessCmdKey(ref msg,key);
        }
        if(key==Keys.Enter && !folderAddress.Focused){ShowPicker();return true;}
        if((fileList.Focused || folders.Focused) && (key==Keys.Left || key==Keys.Right || key==Keys.Up || key==Keys.Down || key==Keys.Home || key==Keys.End || key==Keys.PageUp || key==Keys.PageDown || key==Keys.Space)) return base.ProcessCmdKey(ref msg,key);
        if(Shortcuts.Matches("next",key)){Navigate(1);return true;}
        if(Shortcuts.Matches("prev",key)){Navigate(-1);return true;}
        return base.ProcessCmdKey(ref msg,key);
    }
}
static class Tests {
    static void Check(bool ok,string name){if(!ok)throw new Exception(name);}
    public static void Run(){
        string dir=Path.Combine(Path.GetTempPath(),"LumaView-test-"+Guid.NewGuid());Directory.CreateDirectory(dir);
        
        try{
            using(var b=new Bitmap(120,80)){using(var g=Graphics.FromImage(b)){g.Clear(Color.Coral);g.FillRectangle(Brushes.Teal,0,0,30,80);}foreach(string name in new[]{"image10.png","image2.png","image1.png"})b.Save(Path.Combine(dir,name),ImageFormat.Png);b.Save(Path.Combine(dir,"image3.jpg"),ImageFormat.Jpeg);}
            string copies=Path.Combine(dir,"copies");Directory.CreateDirectory(copies);
            string original=Path.Combine(dir,"image1.png");
            string copied=FileCommands.CopyInto(original,copies);
            string duplicate=FileCommands.CopyInto(original,copies);
            Check(copied!=duplicate && File.ReadAllBytes(copied).SequenceEqual(File.ReadAllBytes(original)),"file paste preserves bytes and avoids overwrite");
            string selfCopy=FileCommands.CopyInto(copied,copies);
            Check(selfCopy!=copied && File.Exists(copied),"same folder copy preserves original");
            Console.WriteLine("PASS: file paste bytes, collision naming, same-folder copy");
            using(var a=new Album()){
                a.Open(dir);Check(Path.GetFileName(a.Current)=="image1.png","natural sort first");a.Select(1);Check(Path.GetFileName(a.Current)=="image2.png","natural sort numeric");Check(a.Image.Width==120 && a.Image.Height==80,"dimensions");
                a.Image.RotateFlip(RotateFlipType.Rotate90FlipNone);Check(a.Image.Width==80&&a.Image.Height==120,"rotate");
                using(var raw=Album.Decode(a.Current))Check(raw.Width==120,"original unchanged");
                using(var f=new FileStream(a.Current,FileMode.Open,FileAccess.Read,FileShare.None))Check(f.Length>0,"source unlocked");
                string previous=a.Current;try{a.Open(Path.Combine(dir,"broken.png"));throw new Exception("expected decode failure");}catch(InvalidDataException){}Check(a.Current==previous && a.Image!=null,"failed open preserves current");
                a.Select(999);Check(a.Index==a.Files.Length-1,"upper bound");a.Select(-1);Check(a.Index==0,"lower bound");
                a.Open(Path.Combine(dir,"image3.jpg"));Check(a.Image.Width==120,"jpeg decode");
                using(var c=new Canvas()){c.Size=new Size(632,432);c.Image=a.Image;Check(Math.Abs(c.ViewScale-5)<.001,"fit scale");c.ChangeZoom(2,new Point(316,216));Check(!c.Fit&&Math.Abs(c.ViewScale-10)<.001,"zoom");}
            }
            foreach(string ext in ExtendedDecoder.Extensions) {
    string fixture=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"samples","alpha"+ext);
    using(var decoded=Album.Decode(fixture)){Check(decoded.Width==320 && decoded.Height==200,"extended dimensions "+ext);Check(decoded.GetPixel(150,100).R>150,"extended colors "+ext);if(ext==".exr" || ext==".psd" || ext==".psb" || ext==".webp")Check(decoded.GetPixel(0,0).A==0,"extended alpha "+ext);}
}
using(var transparent=new Bitmap(80,80)) using(var c=new Canvas()) using(var render=new Bitmap(160,160)) {
    c.Size=new Size(160,160);c.Image=transparent;c.Fit=false;c.Zoom=1;c.DrawToBitmap(render,new Rectangle(0,0,160,160));
    Check(render.GetPixel(48,48).ToArgb()==Color.White.ToArgb(),"bright checker");Check(render.GetPixel(72,48).R==205,"24px checker");
    c.Checker=false;c.BackgroundOne=Color.Red;c.DrawToBitmap(render,new Rectangle(0,0,160,160));Check(render.GetPixel(72,48).ToArgb()==Color.Red.ToArgb(),"solid background");
}
using(var leftBmp=new Bitmap(280,160)) using(var rightBmp=new Bitmap(280,160)) using(var c=new Canvas()) using(var render=new Bitmap(320,200)) {
    using(var g=Graphics.FromImage(leftBmp))g.Clear(Color.Coral);
    using(var g=Graphics.FromImage(rightBmp))g.Clear(Color.Teal);
    c.Size=new Size(320,200);c.Image=leftBmp;c.Fit=false;c.Zoom=1;c.PrimaryLabel="left.png";
    c.CompareMode=true;c.CompareSplit=0.5f;
    Check(c.IsPointOnCompareRightSide(new Point(60,150)),"empty compare slot accepts drop anywhere");
    c.DrawToBitmap(render,new Rectangle(0,0,320,200));
    var pL=render.GetPixel(60,150);var pR=render.GetPixel(260,150);
    Check(pL.R>220&&pL.B<110,"compare empty shows left image");
    Check(pR.R<100,"compare empty leaves blank slot on right half");
    c.CompareImage=rightBmp;c.CompareLabel="right.png";
    Check(!c.IsPointOnCompareRightSide(new Point(60,150))&&c.IsPointOnCompareRightSide(new Point(260,150)),"filled compare routes left/right drops by divider");
    c.DrawToBitmap(render,new Rectangle(0,0,320,200));
    pL=render.GetPixel(60,150);pR=render.GetPixel(260,150);
    Check(pL.R>220&&pL.B<110,"compare filled shows left image");
    Check(pR.R<30&&pR.G>100&&pR.B>100,"compare filled shows right image");
    c.CompareSplit=0.25f;c.DrawToBitmap(render,new Rectangle(0,0,320,200));
    var pMid=render.GetPixel(125,150);Check(pMid.R<30&&pMid.G>100&&pMid.B>100,"compare slider left move reveals right image");
    c.CompareSplit=0.75f;c.DrawToBitmap(render,new Rectangle(0,0,320,200));
    pMid=render.GetPixel(195,150);Check(pMid.R>220&&pMid.B<110,"compare slider right move reveals left image");
}
Console.WriteLine("PASS: image compare slider (blank slot, split overlay, slider shift, drop routing)");
Console.WriteLine("PASS: EXR/PSD/PSB/WebP/TGA/HDR/DPX/DDS decode, dimensions/color, supported alpha, bright 24px checker and solid background");
Console.WriteLine("PASS: natural sort, PNG/JPEG decode, dimensions, rotation, original preservation, unlocked file, failed-open transaction, navigation bounds, fit, zoom\r\nFixtures: "+dir);
        }catch(Exception e){Console.WriteLine("FAIL: "+e);Environment.ExitCode=1;}
    }
}
}


