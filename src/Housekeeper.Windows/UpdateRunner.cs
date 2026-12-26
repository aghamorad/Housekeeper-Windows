using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Housekeeper.Core;
namespace Housekeeper.Windows;

internal static class UpdateRunner
{
    static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Housekeeper","UpdateSessions");
    const string ReadyPrefix="Local\\Housekeeper_Update_";
    static readonly UpdateReviewShelf Shelf=new(TimeProvider.System);
    internal static async Task<object> Review()
    {
        var offer=await SystemEngines.CheckSelfUpdateAsync();
        return new{offer.CurrentVersion,offer.LatestVersion,offer.UpdateAvailable,offer.Url,offer.Message,ticket=Shelf.Remember(offer)};
    }
    internal static async Task<SelfUpdateInstallResult> Start(string? ticket)
    {
        var offer=Shelf.Begin(ticket);
        if(offer==null) return new(false,false,"This update offer expired or another installation is in progress. Check for updates again.");
        string? dir=null; bool launched=false;
        try {
            string target=Path.GetFullPath(Environment.ProcessPath!);
            if(!Path.GetFileName(target).Equals("Housekeeper.exe",StringComparison.OrdinalIgnoreCase) || !PlainPath(target))
                return new(false,false,"Run updates from the original Housekeeper.exe in a regular writable folder.",offer.Url);
            // Test only a unique empty file in the exact install folder; never write the running binary.
            string probe=Path.Combine(Path.GetDirectoryName(target)!,".hk-preflight-"+Guid.NewGuid().ToString("N"));
            using(var check=new FileStream(probe,FileMode.CreateNew,FileAccess.Write,FileShare.None,1,FileOptions.DeleteOnClose)){}
            Directory.CreateDirectory(Root);
            if(!PlainPath(Root)) return new(false,false,"The update folder is unavailable.",offer.Url);
            dir=Path.Combine(Root,Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
            await WindowsRelease.StageExeAsync(offer,dir,RuntimeInformation.ProcessArchitecture);
            var helper=Path.Combine(dir,"Housekeeper-helper.exe");File.Copy(target,helper);
            var newHash=WindowsUpdateSwap.Digest(Path.Combine(dir,"Housekeeper.exe"));
            using var self=Process.GetCurrentProcess();
            var handoffId=Guid.NewGuid().ToString("N");
            using var handoff=new EventWaitHandle(false,EventResetMode.ManualReset,ReadyPrefix+handoffId);
            var psi=new ProcessStartInfo(helper){UseShellExecute=false};
            foreach(var arg in new[]{"--finish-update",target,self.Id.ToString(),self.StartTime.ToUniversalTime().Ticks.ToString(),newHash,handoffId}) psi.ArgumentList.Add(arg);
            using var child=Process.Start(psi) ?? throw new IOException("Could not start updater.");
            bool accepted=await Task.Run(()=>{
                for(int n=0;n<40&&!child.HasExited;n++)if(handoff.WaitOne(250))return !child.HasExited;
                return false;
            });
            if(!accepted){
                if(!child.HasExited){child.Kill();child.WaitForExit(3000);}
                return new(false,false,"The update helper did not start. Your current app is still running.",offer.Url);
            }
            launched=true;return new(true,true,$"Housekeeper v{offer.LatestVersion} verified. Restarting…");
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidOperationException or HttpRequestException or OperationCanceledException or System.ComponentModel.Win32Exception or BadImageFormatException or InvalidDataException)
        {return new(false,false,"The reviewed update could not be verified or staged. Your current app is unchanged.",offer.Url);}
        finally {if(!launched)Shelf.End(); if(!launched && dir!=null) Cleanup(dir); }
    }

    static bool PlainPath(string path)
    {
        for(string? p=Path.GetFullPath(path);p!=null;p=Path.GetDirectoryName(p))
            if((File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0) return false;
        return true;
    }
    static bool OwnedDir(string dir)=>Guid.TryParseExact(Path.GetFileName(dir),"N",out _) &&
        string.Equals(Path.GetDirectoryName(dir),Root,StringComparison.OrdinalIgnoreCase) && PlainPath(dir);
    // No recursive deletion, no caller-supplied path, never follow a link. An interrupted or unrecognized session stays for inspection.
    static void Cleanup(string dir)
    {
        try {
            if(!Directory.Exists(dir)||!OwnedDir(dir)) return;
            foreach(string file in new[]{"package.zip","Housekeeper.exe","done","Housekeeper-helper.exe"}){
                string p=Path.Combine(dir,file);if(File.Exists(p)&&PlainPath(p)) File.Delete(p);
            }
            Directory.Delete(dir,false);
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException){}
    }
    internal static void TidyCompleted()
    {
        try {
            if(!Directory.Exists(Root)||!PlainPath(Root))return;
            foreach(var d in Directory.EnumerateDirectories(Root).Take(100)){
                string marker=Path.Combine(d,"done");
                if(OwnedDir(d)&&File.Exists(marker)&&PlainPath(marker)&&File.GetLastWriteTimeUtc(marker)<DateTime.UtcNow.AddMinutes(-1))Cleanup(d);
            }
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException){}
    }

    internal static void Finish(string[] args)
    {
        if(args.Length!=6 || !Guid.TryParseExact(args[5],"N",out _)) return;
        string? dir=null;
        try {
            string helper=Path.GetFullPath(Environment.ProcessPath!),target=Path.GetFullPath(args[1]);
            dir=Path.GetDirectoryName(helper)!;
            if(Path.GetFileName(helper)!="Housekeeper-helper.exe" || !OwnedDir(dir)||!PlainPath(helper)
                || !Path.GetFileName(target).Equals("Housekeeper.exe",StringComparison.OrdinalIgnoreCase)||!PlainPath(target)
                || !int.TryParse(args[2],out var pid) || !long.TryParse(args[3],out var ticks)
                || args[4].Length!=64 || !args[4].All(Uri.IsHexDigit)) return;
            string source=Path.Combine(dir,"Housekeeper.exe");
            if(!PlainPath(source))return;
            using(var accepted=EventWaitHandle.OpenExisting(ReadyPrefix+args[5])) accepted.Set();
            try {
                using var old=Process.GetProcessById(pid);
                if(old.StartTime.ToUniversalTime().Ticks!=ticks || !old.WaitForExit(30000)) return;
            } catch(ArgumentException) { /* already stopped; target still must match our copy byte for byte */ }
            string oldHash=WindowsUpdateSwap.Digest(helper);
            var applied=WindowsUpdateSwap.Apply(target,source,oldHash,args[4],()=>Task.FromResult(LaunchAndVerify(target))).GetAwaiter().GetResult();
            if(!applied.Updated) {
                if(File.Exists(target)&&PlainPath(target)&&WindowsUpdateSwap.Digest(target)==oldHash)
                    Process.Start(new ProcessStartInfo(target){UseShellExecute=false});
                MessageBox.Show(applied.Message+(applied.Backup==null?"":"\nPrevious version: "+applied.Backup),"Housekeeper update",MessageBoxButtons.OK,MessageBoxIcon.Information);
            }
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidOperationException or WaitHandleCannotBeOpenedException or System.ComponentModel.Win32Exception)
        {MessageBox.Show("The update could not finish. Check the original application folder before retrying.","Housekeeper update");}
        finally {try {if(dir!=null && OwnedDir(dir)) File.WriteAllText(Path.Combine(dir,"done"),"completed");}catch(Exception e) when(e is IOException or UnauthorizedAccessException){}}
    }
    static bool LaunchAndVerify(string target)
    {
        string id=Guid.NewGuid().ToString("N");
        using var ready=new EventWaitHandle(false,EventResetMode.ManualReset,ReadyPrefix+id);
        var psi=new ProcessStartInfo(target){UseShellExecute=false};psi.Environment["HK_UPDATE_HEALTH"]=id;
        using var child=Process.Start(psi);
        if(child==null)return false;
        for(int i=0;i<90;i++) {if(child.HasExited)return false;if(ready.WaitOne(500))return !child.HasExited;}
        // This is the child we just launched for validation, not a process located by name.
        if(!child.HasExited){child.Kill();child.WaitForExit(10000);}
        return false;
    }
    static string? startupEvent;
    internal static void CaptureHealthEvent()
    {
        startupEvent=Environment.GetEnvironmentVariable("HK_UPDATE_HEALTH");
        Environment.SetEnvironmentVariable("HK_UPDATE_HEALTH",null);
    }
    internal static void ConfirmReady()
    {
        var id=Interlocked.Exchange(ref startupEvent,null);
        if(!Guid.TryParseExact(id,"N",out _))return;
        try {using var e=EventWaitHandle.OpenExisting(ReadyPrefix+id);e.Set();}catch(WaitHandleCannotBeOpenedException){}
    }
}
