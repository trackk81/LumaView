using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace LumaView {
// Recover the exact runtime already shipped in the verified release. The ZIP
// and all extracted files are pinned; no installer, elevation or codec pack.
static class VideoRuntime {
    internal const string PackageUrl="https://github.com/trackk81/LumaView/releases/download/v0.2.38/DollView-0.2.38-win-x64.zip";
    internal const string PackageHash="ee03e98efd6e987ff994b23adc8d302707a5cd3c35a1acdc5b88dbaaa997c1a0";
    internal static readonly string[] Files={"mpv.exe","d3dcompiler_43.dll","mpv/fonts.conf"};
    static readonly string[] Hashes={"3ea89fe7a4284b25dff3c72e1bde83e27324c90cfc4a074fe679293d19ee7c85","4b074a3976399dc735484f5d43d04b519b7bdee8ac719d9ab8ed6bd4e6be0345","ccb1a61f4b42a150ca9935c164697bd32174a848205f6bc261c22bc56abe47a1"};
    static readonly SemaphoreSlim setup=new SemaphoreSlim(1,1);
    internal static readonly string BundledRoot=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"video-runtime");
    internal static readonly string CacheRoot=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"LumaView","VideoRuntime","bcde6b93cc");
    internal static bool HasFiles(string root){return Files.All(f=>File.Exists(Path.Combine(root,f)));}
    internal static string Executable{get{return HasFiles(CacheRoot)?Path.Combine(CacheRoot,"mpv.exe"):HasFiles(BundledRoot)?Path.Combine(BundledRoot,"mpv.exe"):null;}}
    internal static bool Verified(string root){
        try{return Files.Select((f,i)=>AppUpdater.VerifyHash(Path.Combine(root,f),Hashes[i])).All(ok=>ok);}
        catch(IOException){return false;}catch(UnauthorizedAccessException){return false;}
    }
    internal static async Task PrepareAsync(Action<string> report,CancellationToken token){
        await setup.WaitAsync(token);
        try{
            report(ComponentSetup.Say("HDR 영상 재생 파일 확인 중…","Checking HDR video runtime…"));
            bool ready=await Task.Run(()=>Verified(CacheRoot)||(!HasFiles(CacheRoot)&&Verified(BundledRoot)),token);
            token.ThrowIfCancellationRequested();if(ready)return;
            string work=Path.Combine(Path.GetDirectoryName(CacheRoot),"download-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try{
                string archive=Path.Combine(work,"runtime.zip");
                await DownloadAsync(archive,report,token);
                if(!await Task.Run(()=>AppUpdater.VerifyHash(archive,PackageHash),token))throw new InvalidDataException(ComponentSetup.Say("영상 재생 파일 검증에 실패했습니다. 다시 시도하세요.","Video runtime verification failed. Try again."));
                string stage=Path.Combine(work,"payload");
                await Task.Run(()=>ExtractVerified(archive,stage,token),token);
                token.ThrowIfCancellationRequested();
                // Atomic replacement of each file; a failed attempt is detected
                // and repaired on retry. Running mpv instances are left alone.
                foreach(string file in Files){token.ThrowIfCancellationRequested();UpdateFiles.Replace(Path.Combine(stage,file),Path.Combine(CacheRoot,file));}
                if(!Verified(CacheRoot))throw new InvalidDataException("Installed video runtime verification failed.");
            }finally{try{Directory.Delete(work,true);}catch(IOException){}catch(UnauthorizedAccessException){}}
        }finally{setup.Release();}
    }
    internal static void ExtractVerified(string archive,string destination,CancellationToken token){
        using(var zip=ZipFile.OpenRead(archive)){
            foreach(string file in Files){
                token.ThrowIfCancellationRequested();
                // Only exact allowlisted entries are extracted, never ZIP paths.
                var entries=zip.Entries.Where(e=>e.FullName.Replace('\\','/')=="video-runtime/"+file).ToArray();
                if(entries.Length!=1||entries[0].Length<=0||entries[0].Length>200L*1024*1024)throw new InvalidDataException("Invalid video runtime archive.");
                string target=Path.Combine(destination,file);Directory.CreateDirectory(Path.GetDirectoryName(target));
                entries[0].ExtractToFile(target);
            }
        }
        if(!Verified(destination))throw new InvalidDataException("Extracted video runtime checksum mismatch.");
    }
    static async Task DownloadAsync(string destination,Action<string> report,CancellationToken token){
        ServicePointManager.SecurityProtocol|=SecurityProtocolType.Tls12;
        using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(token)){
            timeout.CancelAfter(TimeSpan.FromMinutes(10));token=timeout.Token;
            using(var client=new HttpClient{Timeout=TimeSpan.FromMinutes(10)}){
                client.DefaultRequestHeaders.UserAgent.ParseAdd("DollView/"+AppUpdater.CurrentVersion);
                using(var response=await client.GetAsync(PackageUrl,HttpCompletionOption.ResponseHeadersRead,token)){
                    response.EnsureSuccessStatusCode();
                    const long limit=256L*1024*1024;
                    if(response.RequestMessage.RequestUri.Scheme!="https"||response.Content.Headers.ContentLength>limit)throw new InvalidDataException("Invalid video runtime download.");
                    using(var input=await response.Content.ReadAsStreamAsync())
                    using(var output=new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true)){
                        byte[] buffer=new byte[65536];int count;long total=0,shown=-1;
                        while((count=await input.ReadAsync(buffer,0,buffer.Length,token))>0){
                            total+=count;if(total>limit)throw new InvalidDataException("Video runtime download too large.");
                            await output.WriteAsync(buffer,0,count,token);
                            long mb=total/1048576;if(mb!=shown){shown=mb;report(ComponentSetup.Say("HDR 영상 재생 파일 다운로드 중: ","Downloading HDR video runtime: ")+mb+" MB");}
                        }
                        if(total==0||(response.Content.Headers.ContentLength.HasValue&&total!=response.Content.Headers.ContentLength.Value))throw new InvalidDataException("Incomplete video runtime download.");
                    }
                }
            }
        }
    }
}
}
