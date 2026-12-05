using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

// Optional network integration check; uses an isolated cache and never registers
// associations, installs WebView2 or touches the user's runtime/settings.
class VideoRuntimeChecks {
    static Type runtime;
    const BindingFlags Flags=BindingFlags.Static|BindingFlags.NonPublic;
    static object Call(string name,params object[] args){try{return runtime.GetMethod(name,Flags).Invoke(null,args);}catch(TargetInvocationException ex){throw ex.InnerException;}}
    static void Check(bool condition,string message){if(!condition)throw new Exception(message);Console.WriteLine("PASS "+message);}
    static int Main(string[] args){
        try{
            var app=Assembly.LoadFrom(Path.GetFullPath(args[0]));runtime=app.GetType("LumaView.VideoRuntime");
            string root=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"runtime-check-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
            string cache=Path.Combine(root,"cache"),bundled=Path.Combine(root,"missing-bundle");
            runtime.GetField("CacheRoot",Flags).SetValue(null,cache);runtime.GetField("BundledRoot",Flags).SetValue(null,bundled);
            Check(runtime.GetProperty("Executable",Flags).GetValue(null,null)==null,"missing runtime detected");
            var cancelled=new CancellationToken(true);
            try{((Task)Call("PrepareAsync",(Action<string>)(s=>{}),cancelled)).GetAwaiter().GetResult();throw new Exception("Cancellation ignored");}catch(OperationCanceledException){}
            Check(!Directory.Exists(cache),"cancelled setup leaves no installed runtime");
            string bad=Path.Combine(root,"invalid.zip");File.WriteAllText(bad,"not a zip");
            try{Call("ExtractVerified",bad,Path.Combine(root,"bad"),CancellationToken.None);throw new Exception("Invalid ZIP accepted");}catch(InvalidDataException){}
            Console.WriteLine("PASS invalid archive rejected");
            using(var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(4))){
                ((Task)Call("PrepareAsync",(Action<string>)(s=>{if(s.Contains("0 MB"))Console.WriteLine(s);}),timeout.Token)).GetAwaiter().GetResult();
                Check((bool)Call("Verified",cache),"download, checksum and installation of all HDR runtime files");
                Check((string)runtime.GetProperty("Executable",Flags).GetValue(null,null)==Path.Combine(cache,"mpv.exe"),"player resolves recovered runtime");
                int messages=0;((Task)Call("PrepareAsync",(Action<string>)(s=>messages++),timeout.Token)).GetAwaiter().GetResult();
                Check(messages==1,"second setup verifies existing runtime without download");
                File.WriteAllText(Path.Combine(cache,"mpv","fonts.conf"),"corrupt");
                Check(!(bool)Call("Verified",cache),"corrupted component detected");
                ((Task)Call("PrepareAsync",(Action<string>)(s=>{}),timeout.Token)).GetAwaiter().GetResult();
                Check((bool)Call("Verified",cache),"retry repairs corrupted runtime");
            }
            Console.WriteLine("PASS runtime recovery suite; evidence: "+root);return 0;
        }catch(Exception ex){Console.WriteLine(ex);return 1;}
    }
}
