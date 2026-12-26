using System.Diagnostics;
using System.Runtime.Versioning;

namespace Housekeeper.Core;

public sealed record SpaceEntry(string Path,string Name,bool IsDirectory,long SizeBytes,bool IsEstimate);
public sealed record SpaceReview(bool Ok,string? Path,string? ParentPath,List<SpaceEntry> Entries,string Message,bool Limited,int Visited);

public sealed class HomeSpaceLens
{
    internal const int ListLimit=80, RootVisitLimit=512, FolderVisitLimit=64, TotalVisitLimit=2048;
    private static readonly StringComparison Comparison=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
    private readonly string _home;
    private readonly Func<string,IDisposable?> _pinDirectory;
    private readonly object _single=new();
    internal HomeSpaceLens(string home,Func<string,IDisposable?> pinDirectory)
    {
        _home=Path.TrimEndingDirectorySeparator(Path.GetFullPath(home));
        _pinDirectory=pinDirectory;
    }

    [SupportedOSPlatform("windows")]
    public static HomeSpaceLens ForCurrentUser() =>
        new(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),new WindowsReviewedFiles().PinDirectory);

    private bool InHome(string path) => path.Equals(_home,Comparison) || path.StartsWith(_home+Path.DirectorySeparatorChar,Comparison);

    private bool CanBrowse(string request,out string path)
    {
        path="";
        if (string.IsNullOrWhiteSpace(request) || request.Length>32767 || !Path.IsPathFullyQualified(request)) return false;
        // Reject device aliases, UNC paths, streams, and ambiguous relative components before touching the filesystem.
        if (request.StartsWith(@"\\",StringComparison.Ordinal) || request.StartsWith("//",StringComparison.Ordinal) ||
            request.Split(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar).Any(c=>c is "." or "..")) return false;
        if (OperatingSystem.IsWindows() && (request.Length<3 || !char.IsAsciiLetter(request[0]) || request[1]!=':' ||
            request.AsSpan(2).Contains(':') || request.IndexOfAny(['*','?','"','<','>','|'])>=0)) return false;
        path=Path.TrimEndingDirectorySeparator(Path.GetFullPath(request));
        if (!InHome(path)) return false;
        if (OperatingSystem.IsWindows())
        {
            string root=Path.GetPathRoot(path)!;
            if (root.Length!=3 || new DriveInfo(root).DriveType!=DriveType.Fixed) return false;
            foreach (string segment in path[root.Length..].Split(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar))
            {
                if (segment.EndsWith('.') || segment.EndsWith(' ')) return false;
                string stem=segment.Split('.')[0].ToUpperInvariant();
                if (stem is "CON" or "NUL" or "PRN" or "AUX" or "CONIN$" or "CONOUT$" ||
                    (stem.Length==4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "0123456789¹²³".Contains(stem[3]))) return false;
            }
        }
        return true;
    }

    private static bool Recoverable(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException;
    private const FileAttributes SkipFlags=FileAttributes.ReparsePoint|FileAttributes.Offline|FileAttributes.Device|(FileAttributes)0x40000|(FileAttributes)0x400000;
    private static readonly EnumerationOptions Enumerate = new(){
        RecurseSubdirectories=false,IgnoreInaccessible=false,AttributesToSkip=0,ReturnSpecialDirectories=false
    };
    private sealed class Budget
    {
        public readonly Stopwatch Clock=Stopwatch.StartNew();
        public int Visits;
        public bool Stopped => Visits>=TotalVisitLimit || Clock.ElapsedMilliseconds>=1500;
    }

    public SpaceReview Browse(string? requested)
    {
        if (!Monitor.TryEnter(_single)) return new(false,null,null,[],"Space Lens is already reading a folder. Try again shortly.",false,0);
        try { return BrowseCore(requested); } finally { Monitor.Exit(_single); }
    }

    private SpaceReview BrowseCore(string? requested)
    {
        var budget=new Budget();
        SpaceReview Unavailable() => new(false,null,null,[],"Choose an accessible local folder inside your home. Linked, online-only and external folders are not scanned.",false,budget.Visits);
        try
        {
            if (!CanBrowse(requested??_home,out var path) || !ReviewedQuarantine.IsPlainDirectoryTree(path)) return Unavailable();
            using var pin=_pinDirectory(path);
            if (pin==null || (File.GetAttributes(path)&SkipFlags)!=0) return Unavailable();

            // Collect the visible rows before estimating any sizes so a single enormous folder
            // cannot hide other items. No file contents, reparse points or online placeholders are read.
            int examined=0;
            bool listLimited=false,omitted=false;
            var rows=new List<(string Path,string Name,bool Dir,long Length)>();
            foreach (var e in new DirectoryInfo(path).EnumerateFileSystemInfos("*",Enumerate))
            {
                if (rows.Count>=ListLimit || examined>=RootVisitLimit || budget.Stopped) { listLimited=true; break; }
                examined++; budget.Visits++;
                try
                {
                    if ((e.Attributes&SkipFlags)!=0) {omitted=true; continue;}
                    bool dir=(e.Attributes&FileAttributes.Directory)!=0;
                    rows.Add((e.FullName,e.Name,dir,dir?0:((FileInfo)e).Length));
                }
                catch(Exception ex) when(Recoverable(ex)) {omitted=true;}
            }
            var entries=new List<SpaceEntry>(rows.Count);
            bool estimated=false;
            foreach(var row in rows)
            {
                (long size,bool partial) = row.Dir ? Estimate(row.Path,budget) : (row.Length,false);
                estimated|=partial;
                entries.Add(new(row.Path,row.Name,row.Dir,size,partial));
            }
            entries=entries.OrderByDescending(row=>row.SizeBytes).ThenBy(row=>row.Name,StringComparer.OrdinalIgnoreCase).ToList();
            var message=entries.Count==0 ? (omitted || listLimited ? "No ordinary local items in this preview." : "This folder is empty.") :
                $"Showing {entries.Count} item(s)"+(listLimited?" from a limited preview.":".");
            if (estimated) message+=" Some folder sizes are partial counts, not full totals.";
            if (omitted) message+=" Linked, online-only or unreadable entries were skipped.";
            return new(true,path,path.Equals(_home,Comparison)?null:Path.GetDirectoryName(path),entries,message,listLimited||omitted||estimated,budget.Visits);
        }
        catch(Exception ex) when(Recoverable(ex)) { return Unavailable(); }
    }

    private (long,bool) Estimate(string path,Budget budget)
    {
        long size=0; int local=0; bool partial=false;
        var pending=new Queue<(string Path,int Depth)>();pending.Enqueue((path,0));
        while(pending.TryDequeue(out var next))
        {
            if(budget.Stopped || local>=FolderVisitLimit) return (size,true);
            try
            {
                using var pin=_pinDirectory(next.Path);
                if (pin==null || (File.GetAttributes(next.Path)&SkipFlags)!=0) {partial=true;continue;}
                foreach(var e in new DirectoryInfo(next.Path).EnumerateFileSystemInfos("*",Enumerate))
                {
                    if (budget.Stopped || local>=FolderVisitLimit) return (size,true);
                    local++; budget.Visits++;
                    try
                    {
                        if((e.Attributes&SkipFlags)!=0) {partial=true;continue;}
                        if((e.Attributes&FileAttributes.Directory)!=0)
                        {
                            if(next.Depth<2) pending.Enqueue((e.FullName,next.Depth+1)); else partial=true;
                        }
                        else size=checked(size+((FileInfo)e).Length);
                    }
                    catch(Exception ex) when(Recoverable(ex)) {partial=true;}
                    catch(OverflowException) {return (size,true);}
                }
            }
            catch(Exception ex) when(Recoverable(ex)) {partial=true;}
        }
        return (size,partial);
    }
}
