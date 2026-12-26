using Housekeeper.Core;

internal static class SpaceLensAcceptance
{
    internal static void Run()
    {
        int count=0;
        void Check(bool ok,string label) { if(!ok) throw new Exception("Lens: "+label); count++; }
        string temp=Directory.CreateTempSubdirectory("hk-lens-fixture-").FullName;
        if (OperatingSystem.IsMacOS() && (temp.StartsWith("/var/") || temp.StartsWith("/tmp/"))) temp="/private"+temp;
        var home=Directory.CreateDirectory(Path.Combine(temp,"Home")).FullName;
        var sibling=Directory.CreateDirectory(Path.Combine(temp,"Home-copy")).FullName;
        Func<string,IDisposable?> pin=OperatingSystem.IsWindows()?new WindowsReviewedFiles().PinDirectory:p=>ReviewedQuarantine.IsPlainDirectoryTree(p)?new MemoryStream():null;
        var lens=new HomeSpaceLens(home,pin);
        try
        {
            var empty=lens.Browse(null);
            Check(empty.Ok && empty.Entries.Count==0 && !empty.Limited && empty.ParentPath==null && empty.Message.Contains("empty"),"empty home is distinct from failure");
            File.WriteAllText(Path.Combine(sibling,"other.tmp"), "outside");
            foreach(string refused in new[]{sibling,Path.Combine(home,"..","Home-copy"),Path.Combine(home,"missing"),"relative",Path.GetPathRoot(home)!,@"\\sample-host\share",@"\\.\PhysicalDrive0","//server/share"})
                Check(!lens.Browse(refused).Ok,"refused missing, outside or non-local path");
            File.WriteAllText(Path.Combine(home,"readable.txt"),"tenbytest!");
            var shallow=Directory.CreateDirectory(Path.Combine(home,"small")).FullName;
            File.WriteAllText(Path.Combine(shallow,"hello"),"hello");
            var deeper=Directory.CreateDirectory(Path.Combine(home,"deep","a","b","c")).FullName;
            File.WriteAllText(Path.Combine(deeper,"not-counted"),"eight!!!");
            var first=lens.Browse(home);
            var file=first.Entries.Single(e=>e.Name=="readable.txt"); var small=first.Entries.Single(e=>e.Name=="small");
            var deep=first.Entries.Single(e=>e.Name=="deep");
            Check(!file.IsDirectory && file.SizeBytes==10 && !file.IsEstimate && small.SizeBytes==5 && !small.IsEstimate,"small complete estimates match logical file lengths");
            Check(deep.IsEstimate && deep.SizeBytes==0 && first.Limited && first.Message.Contains("partial"),"depth cutoff never claims complete zero");
            Check(lens.Browse(shallow).ParentPath==home && first.ParentPath==null,"parent navigation stops at home");
            var heavy=Directory.CreateDirectory(Path.Combine(home,"heavy")).FullName;
            for(int i=0;i<180;i++) File.WriteAllText(Path.Combine(heavy,$"s{i}"),"x");
            var sampled=lens.Browse(home).Entries.Single(e=>e.Name=="heavy");
            Check(sampled.IsEstimate && sampled.SizeBytes<=HomeSpaceLens.FolderVisitLimit && sampled.SizeBytes>0,"per-folder measurement bounded and labelled");
            var wide=lens.Browse(heavy);
            Check(wide.Ok && wide.Limited && wide.Entries.Count==HomeSpaceLens.ListLimit && wide.Visited<=HomeSpaceLens.TotalVisitLimit,"wide listing capped before full enumeration");
            var redir=Path.Combine(home,"linked");
            if(!OperatingSystem.IsWindows())
            {
                Directory.CreateSymbolicLink(redir,sibling);
                try
                {
                    var r=lens.Browse(home); Check(r.Ok && r.Limited && r.Entries.All(e=>e.Name!="linked"),"listing skips link without measuring a different folder");
                    Check(!lens.Browse(redir).Ok,"explicit linked folder refused");
                    var linkFile=Path.Combine(shallow,"other.tmp"); File.CreateSymbolicLink(linkFile,Path.Combine(sibling,"other.tmp"));
                    try { var sub=lens.Browse(shallow); Check(sub.Ok && sub.Entries.Count==1 && sub.Message.Contains("skipped"),"file link not counted or exposed"); }
                    finally {File.Delete(linkFile);}
                }
                finally{Directory.Delete(redir);}
            }
            else
            {
                foreach(string component in new[]{"bad:name","CON","COM1.txt","oops.","oops ",@"..\Home","*"})
                    Check(!lens.Browse(Path.Combine(home,component)).Ok,"refuse alias or ambiguous path");
            }
            var crowded=Directory.CreateDirectory(Path.Combine(home,"crowded")).FullName;
            for(int d=0;d<40;d++)
            {
                var bucket=Directory.CreateDirectory(Path.Combine(crowded,$"d{d:D2}")).FullName;
                for(int f=0;f<64;f++) File.WriteAllText(Path.Combine(bucket,$"f{f:D2}"),"x");
            }
            var underLoad=lens.Browse(crowded);
            Check(underLoad.Ok && underLoad.Limited && underLoad.Entries.Count==40 && underLoad.Visited<=HomeSpaceLens.TotalVisitLimit &&
                underLoad.Entries.Any(e=>e.IsEstimate) && underLoad.Entries.Sum(e=>e.SizeBytes)<2560,
                "2,560-file fixture respects global budget without hiding immediate directories or presenting partial sizes as exact");
            using var entered=new ManualResetEventSlim(); using var release=new ManualResetEventSlim();
            var blocking=new HomeSpaceLens(home,p=>{entered.Set();release.Wait(TimeSpan.FromSeconds(5));return pin(p);});
            var background=Task.Run(()=>blocking.Browse(home)); Check(entered.Wait(TimeSpan.FromSeconds(3)),"fixture entered in-flight scan");
            try{ var busy=blocking.Browse(home);Check(!busy.Ok && busy.Message.Contains("already") && busy.Visited==0,"a second scan does not duplicate work"); }
            finally{release.Set();background.GetAwaiter().GetResult();}
            Console.WriteLine($"Space Lens: {count} assertions passed; bounded metadata-only previews.");
        }
        finally {Directory.Delete(temp,true);}
    }
}
