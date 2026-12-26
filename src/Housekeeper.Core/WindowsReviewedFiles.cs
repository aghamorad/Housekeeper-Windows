using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Housekeeper.Core;

// Obtain the file ID at review. At execution, compare the ID and metadata, then rename that
// same open handle without replacing anything. A second pathname lookup would reintroduce
// the review-to-action race. Do not copy+delete across volumes or fall back on any failure.
[SupportedOSPlatform("windows")]
internal sealed class WindowsReviewedFiles : IReviewedFiles
{
    [StructLayout(LayoutKind.Sequential)] private struct Info
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Access, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [StructLayout(LayoutKind.Sequential)] private struct BasicInfo
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint FileAttributes;
    }
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle h,int kind,out BasicInfo info,uint size);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    private static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle h,out Info info);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle h,StringBuilder name,uint size,uint flags);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle h,int kind,byte[] buffer,uint size);

    private const uint ReadAttributes=0x80, DeleteAccess=0x10000, OpenExisting=3, OpenReparsePoint=0x200000, BackupSemantics=0x02000000;
    private static SafeFileHandle Open(string path,bool move=false,bool dir=false) =>
        CreateFileW(path, ReadAttributes | (move?DeleteAccess:0u), dir ? 3u : (move ? 0u : 7u), IntPtr.Zero, OpenExisting,OpenReparsePoint | (dir?BackupSemantics:0u),IntPtr.Zero);

    private static bool AtExpectedLocation(SafeFileHandle handle,string path)
    {
        if (handle.IsInvalid) return false;
        var name = new StringBuilder(512);
        uint n=GetFinalPathNameByHandleW(handle,name,(uint)name.Capacity,0);
        if (n >= name.Capacity && n < 32768) { name.EnsureCapacity((int)n+1); n=GetFinalPathNameByHandleW(handle,name,(uint)name.Capacity,0); }
        if (n == 0 || n >= name.Capacity) return false;
        var actual=name.ToString();
        if (actual.StartsWith(@"\\?\",StringComparison.Ordinal)) actual=actual[4..];
        return string.Equals(Path.TrimEndingDirectorySeparator(actual),Path.TrimEndingDirectorySeparator(path),StringComparison.OrdinalIgnoreCase);
    }

    private sealed class DirectoryPins : IDisposable
    {
        internal readonly List<SafeFileHandle> Handles=[];
        public void Dispose() { foreach(var h in Handles) h.Dispose(); }
    }

    public IDisposable? PinDirectory(string path)
    {
        // Hold every component without delete sharing so an ancestor cannot be renamed
        // between validating our recovery location, writing Recovery.txt, and renaming.
        var pins=new DirectoryPins();
        bool success=false;
        try
        {
            var chain=new Stack<string>();
            // The drive root itself cannot be renamed as a child; do not require a volume handle.
            if (Path.GetPathRoot(path) is not { Length: 3 } volume || volume[1] != ':') return null;
            for (var dir=new DirectoryInfo(path); dir.Parent!=null; dir=dir.Parent) chain.Push(dir.FullName);
            while (chain.TryPop(out var dir))
            {
                var h=Open(dir,dir:true); pins.Handles.Add(h);
                if (!AtExpectedLocation(h,dir) || !GetFileInformationByHandle(h,out var info) ||
                    ((FileAttributes)info.Attributes & (FileAttributes.Directory|FileAttributes.ReparsePoint)) != FileAttributes.Directory) return null;
            }
            success=true; return pins;
        }
        finally { if (!success) pins.Dispose(); }
    }

    private static CleanupStamp? Read(SafeFileHandle h,string path)
    {
        if (!AtExpectedLocation(h,path) || !GetFileInformationByHandle(h,out var info) ||
            !GetFileInformationByHandleEx(h,0,out var basic,(uint)Marshal.SizeOf<BasicInfo>()) || basic.ChangeTime == 0) return null;
        var flags=(FileAttributes)info.Attributes;
        if ((flags & (FileAttributes.Directory|FileAttributes.ReparsePoint|FileAttributes.Device|FileAttributes.Hidden|FileAttributes.System|FileAttributes.ReadOnly|FileAttributes.Offline)) != 0 ||
            info.Links != 1 || (info.IndexHigh==0 && info.IndexLow==0)) return null;
        static long Join(uint hi,uint lo) => ((long)hi<<32)|lo;
        static long Time(System.Runtime.InteropServices.ComTypes.FILETIME t) => Join((uint)t.dwHighDateTime,(uint)t.dwLowDateTime);
        return new($"{info.Volume:X8}:{info.IndexHigh:X8}{info.IndexLow:X8}:{Time(info.Created):X16}:{basic.ChangeTime:X16}", Join(info.SizeHigh,info.SizeLow), DateTime.FromFileTimeUtc(Time(info.Written)));
    }

    public CleanupStamp? Inspect(string path)
    {
        if (SystemEngines.IsProtectedPath(path)) return null;
        using var h=Open(path);
        return Read(h,path);
    }

    public bool MoveIfUnchanged(string path,CleanupStamp reviewed,string destination)
    {
        if (SystemEngines.IsProtectedPath(path)) return false;
        var targetParent=Path.GetDirectoryName(destination)!;
        using var parent=Open(targetParent,dir:true);
        using var h=Open(path,move:true);
        if (!AtExpectedLocation(parent,targetParent) || !GetFileInformationByHandle(parent,out var dirInfo) ||
            ((FileAttributes)dirInfo.Attributes & (FileAttributes.Directory|FileAttributes.ReparsePoint)) != FileAttributes.Directory ||
            Read(h,path) != reviewed) return false;

        // FILE_RENAME_INFO: Flags=0 (no replacement), RootDirectory=NULL, FileNameLength, WCHARs.
        // SetFileInformationByHandle(FileRenameInfo=3) keeps source identity pinned. Batch
        // directory is held without delete sharing for the entire operation.
        var bytes=Encoding.Unicode.GetBytes(destination);
        int rootOffset=IntPtr.Size, lengthOffset=rootOffset+IntPtr.Size, nameOffset=lengthOffset+4;
        var buffer=new byte[Math.Max(nameOffset+bytes.Length+2,IntPtr.Size==8 ? 24 : 16)];
        BitConverter.GetBytes(bytes.Length).CopyTo(buffer,lengthOffset);
        bytes.CopyTo(buffer,nameOffset);
        return SetFileInformationByHandle(h,3,buffer,(uint)buffer.Length);
    }
}
