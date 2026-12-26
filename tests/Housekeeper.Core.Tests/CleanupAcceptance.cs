using System.Security.Cryptography;
using Housekeeper.Core;

internal static class CleanupAcceptance
{
    // Production is Windows-only. This portable file adapter tests the workflow without
    // pretending that a Unix rename proves Win32 handle sharing or reparse-point semantics.
    private sealed class PortableFixtureFiles : IReviewedFiles
    {
        public IDisposable? PinDirectory(string path) => ReviewedQuarantine.IsPlainDirectoryTree(path) ? new MemoryStream() : null;
        public CleanupStamp? Inspect(string path)
        {
            var f=new FileInfo(path);
            if (!f.Exists || (f.Attributes & (FileAttributes.Directory|FileAttributes.ReparsePoint)) != 0) return null;
            using var stream=f.OpenRead();
            return new(Convert.ToHexString(SHA256.HashData(stream)),f.Length,f.LastWriteTimeUtc);
        }
        public bool MoveIfUnchanged(string path,CleanupStamp reviewed,string dest)
        {
            if (Inspect(path) != reviewed) return false;
            File.Move(path,dest,overwrite:false);
            return true;
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    public static void Run()
    {
        int n=0;
        void Check(bool ok,string label) { if (!ok) throw new Exception("Cleanup failure: "+label); n++; }
        string temp=Directory.CreateTempSubdirectory("hk-clean-fixture-").FullName;
        if (OperatingSystem.IsMacOS() && (temp.StartsWith("/var/") || temp.StartsWith("/tmp/"))) temp="/private"+temp;
        string source=Path.Combine(temp,"in"), recovery=Path.Combine(temp,"out");
        Directory.CreateDirectory(source);
        var clock=new Clock();
        IReviewedFiles files=OperatingSystem.IsWindows() ? new WindowsReviewedFiles() : new PortableFixtureFiles();
        var engine=new ReviewedQuarantine(source,recovery,files,clock);
        string Fixture(string name,string text="abc",bool old=true)
        {
            var p=Path.Combine(source,name); File.WriteAllText(p,text);
            if (old) File.SetLastWriteTimeUtc(p,clock.Now.UtcDateTime.AddDays(-14)); return p;
        }
        try
        {
            var a=Fixture("alpha.tmp","alpha");
            var b=Fixture("beta.TEMP","beta");
            var recent=Fixture("active.tmp",old:false);
            var project=Fixture("draft.docx");
            var empty=Fixture("empty.tmp","");
            var folder=Directory.CreateDirectory(Path.Combine(source,"working.tmp")).FullName;
            File.WriteAllText(Path.Combine(folder,"state.tmp"),"user");
            var list=engine.Scan();
            Check(list.Items.Count==2 && list.Items.Select(i=>i.Name).Order().SequenceEqual(new[]{"alpha.tmp","beta.TEMP"}),"eligible extension, age, nonempty and regular file");
            var idA=list.Items.Single(i=>i.Name=="alpha.tmp").Id;
            var later=Fixture("late.tmp");
            Check(engine.CountForOverview().Count==3,"dashboard can count newly arrived files without replacing review");
            Check(engine.Quarantine(list.ReviewId,[idA,idA]).Moved==0 && File.Exists(a),"reject duplicate selection");
            Check(engine.Quarantine(list.ReviewId,[idA,later]).Moved==0 && File.Exists(a) && File.Exists(later),"reject entire selection containing unlisted or path-like value");
            var moved=engine.Quarantine(list.ReviewId,[idA]);
            Check(moved.Moved==1 && moved.Skipped==0 && !File.Exists(a) && File.Exists(b) && File.Exists(later),"only checked reviewed file moves");
            Check(File.Exists(recent) && File.Exists(project) && File.Exists(empty) && Directory.Exists(folder) && File.Exists(Path.Combine(folder,"state.tmp")),"unreviewed data intact");
            var recover1=Directory.GetFiles(recovery,"alpha.tmp",SearchOption.AllDirectories).Single();
            Check(File.ReadAllText(recover1)=="alpha" && File.ReadAllText(Path.Combine(Path.GetDirectoryName(recover1)!,"Recovery.txt")).Contains(source),"receipt saved before move with original location");
            Check(engine.Quarantine(list.ReviewId,[idA]).Moved==0,"cannot replay consumed review");
            Fixture("alpha.tmp","ALPHA");
            var dup=engine.Scan();
            Check(engine.Quarantine(dup.ReviewId,[dup.Items.Single(i=>i.Name=="alpha.tmp").Id]).Moved==1,"same-name new reviewed generation allowed separately");
            Check(Directory.GetFiles(recovery,"alpha.tmp",SearchOption.AllDirectories).Select(File.ReadAllText).Order(StringComparer.Ordinal).SequenceEqual(new[]{"ALPHA","alpha"}),"two same-name versions recoverable without overwrite");
            var old=engine.Scan(); var current=engine.Scan();
            Check(engine.Quarantine(old.ReviewId,[old.Items[0].Id]).Moved==0,"new scan invalidates old snapshot");
            var originalMtime=File.GetLastWriteTimeUtc(b);
            string replaced=Path.Combine(temp,"original-beta"); File.Move(b,replaced); Fixture("beta.TEMP","BETA"); File.SetLastWriteTimeUtc(b,originalMtime);
            var changed=engine.Quarantine(current.ReviewId,[current.Items.Single(i=>i.Name=="beta.TEMP").Id]);
            Check(changed.Moved==0 && changed.Skipped==1 && File.ReadAllText(b)=="BETA","same-name, same-size and same-time replacement stays put");
            var editing=engine.Scan();
            File.WriteAllText(b,"edIT"); File.SetLastWriteTimeUtc(b,originalMtime);
            Check(engine.Quarantine(editing.ReviewId,[editing.Items.Single(i=>i.Name=="beta.TEMP").Id]).Moved==0 && File.ReadAllText(b)=="edIT","in-place edit with same length and reset write time refused");
            var partial=engine.Scan(); File.Delete(later);
            var mixed=engine.Quarantine(partial.ReviewId,partial.Items.Select(i=>i.Id).ToArray());
            Check(mixed.Moved==1 && mixed.Skipped==1 && !File.Exists(b),"missing reviewed file produces truthful partial result");
            Fixture("aged.tmp","aged");
            var expires=engine.Scan(); clock.Now=clock.Now.AddMinutes(11);
            Check(engine.Quarantine(expires.ReviewId,[expires.Items[0].Id]).Moved==0 && File.Exists(Path.Combine(source,"aged.tmp")),"expired review is not reusable");
            for (int i=0;i<130;i++) Fixture($"many-{i:D3}.tmp");
            var many=engine.Scan();
            Check(many.Items.Count==40 && many.Message.Contains("limited") && many.Items.Select(i=>i.Id).Distinct().Count()==40,"bounded list and visibly limited result");
            var selected=many.Items.Take(2).Select(i=>i.Id).ToArray();
            int before=Directory.GetFiles(source).Length;
            Check(engine.Quarantine(many.ReviewId,selected).Moved==2 && Directory.GetFiles(source).Length==before-2,"only displayed-and-checked items move");
            var unavailable=new ReviewedQuarantine(Path.Combine(temp,"not-created"),recovery,files);
            Check(unavailable.Scan().Items.Count==0 && unavailable.Scan().Message.Contains("unavailable"),"missing temp is not success");
            // Ordinary directory-link parity on platforms permitting unprivileged symlinks.
            if (!OperatingSystem.IsWindows())
            {
                string link=Path.Combine(temp,"link-root"), outLink=Path.Combine(temp,"link-quarantine");
                Directory.CreateSymbolicLink(link,source); Directory.CreateSymbolicLink(outLink,recovery);
                try
                {
                    Check(new ReviewedQuarantine(link,recovery,files).Scan().Items.Count==0,"redirected source refused");
                    var q2=new ReviewedQuarantine(source,outLink,files); var r=q2.Scan();
                    Check(q2.Quarantine(r.ReviewId,[r.Items[0].Id]).Moved==0 && File.Exists(Path.Combine(source,r.Items[0].Name)),"redirected destination refused");
                }
                finally { Directory.Delete(link); Directory.Delete(outLink); }
            }
            Console.WriteLine($"Reviewed quarantine: {n} assertions passed ({(OperatingSystem.IsWindows()?"native Windows handle identity + rename":"portable fixture workflow, Windows kernel not exercised")}).");
        }
        finally { Directory.Delete(temp,true); }
    }
}
