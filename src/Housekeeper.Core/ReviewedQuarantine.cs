using System.Runtime.CompilerServices;
using System.Text;

[assembly: InternalsVisibleTo("Housekeeper.Core.Tests")]
namespace Housekeeper.Core;

public sealed record CleanupItem(string Id, string Name, long SizeBytes);
public sealed record CleanupReview(string ReviewId, List<CleanupItem> Items, string Message);
public sealed record CleanupResult(int Moved, int Skipped, string Message);
internal sealed record CleanupStamp(string Identity, long Length, DateTime WriteUtc);
internal interface IReviewedFiles
{
    IDisposable? PinDirectory(string path);
    CleanupStamp? Inspect(string path);
    bool MoveIfUnchanged(string path, CleanupStamp reviewed, string destination);
}

public sealed class ReviewedQuarantine
{
    // One listing, one decision. Only the server holds paths and fingerprints; the client gets IDs.
    private const int ListLimit = 40, VisitLimit = 2048;
    private static readonly TimeSpan MinimumAge = TimeSpan.FromDays(7);
    private readonly string _source, _quarantine;
    private readonly TimeProvider _clock;
    private readonly IReviewedFiles _files;
    private readonly object _gate = new();
    private sealed record Entry(CleanupItem Item, string Path, CleanupStamp Stamp);
    private sealed record Batch(string Id, DateTimeOffset Expires, Dictionary<string,Entry> Entries);
    private Batch? _pending;

    internal ReviewedQuarantine(string source, string quarantine, IReviewedFiles files, TimeProvider? clock = null)
    {
        _source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        _quarantine = Path.TrimEndingDirectorySeparator(Path.GetFullPath(quarantine));
        _files = files;
        _clock = clock ?? TimeProvider.System;
    }

    public static ReviewedQuarantine ForCurrentUser()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        // Do not trust a redirected TEMP environment variable to define what counts as junk.
        var temp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp");
        return new(temp, SystemEngines.QuarantineRoot, new WindowsReviewedFiles());
    }

    private static bool Recoverable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException;

    internal static bool IsPlainDirectoryTree(string path)
    {
        try
        {
            for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
                if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }
        catch (Exception ex) when (Recoverable(ex)) { return false; }
    }

    private (Dictionary<string,Entry> Entries,string Message) Inspect()
    {
        var entries = new Dictionary<string,Entry>(StringComparer.Ordinal);
        if (!IsPlainDirectoryTree(_source)) return (entries,"The temporary folder is unavailable or redirected. No files were selected.");
        var limited = false;
        try
        {
            int visited = 0;
            foreach (var path in Directory.EnumerateFileSystemEntries(_source))
            {
                if (++visited > VisitLimit || entries.Count >= ListLimit) { limited = true; break; }
                var ext = Path.GetExtension(path);
                if (!ext.Equals(".tmp",StringComparison.OrdinalIgnoreCase) && !ext.Equals(".temp",StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var snapshot = _files.Inspect(path);
                    if (snapshot == null || snapshot.Length < 1 || snapshot.WriteUtc > _clock.GetUtcNow().UtcDateTime - MinimumAge) continue;
                    var item = new CleanupItem(Guid.NewGuid().ToString("N"),Path.GetFileName(path),snapshot.Length);
                    entries.Add(item.Id,new(item,path,snapshot));
                }
                catch (Exception ex) when (Recoverable(ex)) { /* Busy, disappeared or not a regular file. */ }
            }
        }
        catch (Exception ex) when (Recoverable(ex)) { return (new(),"Could not finish reviewing the temporary folder. No files were selected."); }
        return (entries, limited ? $"Showing a limited review ({entries.Count} eligible files). Only checked files below can move." :
            entries.Count == 0 ? "No eligible temporary files found." : $"Review {entries.Count} temporary file(s). Only checked files will move.");
    }

    public bool CanOpenRecovery() => IsPlainDirectoryTree(_quarantine);

    public CleanupReview Scan()
    {
        lock (_gate)
        {
            var (entries,message) = Inspect();
            _pending = new(Guid.NewGuid().ToString("N"),_clock.GetUtcNow().AddMinutes(10),entries);
            return new(_pending.Id,entries.Values.Select(e=>e.Item).OrderByDescending(i=>i.SizeBytes).ToList(),message);
        }
    }

    // Dashboard / optional local Q&A must not create, replace or consume a user's cleanup approval.
    public (int Count,long Bytes) CountForOverview()
    {
        var (entries,_) = Inspect();
        return (entries.Count,entries.Values.Sum(e=>e.Stamp.Length));
    }

    public CleanupResult Quarantine(string? reviewId, IReadOnlyList<string>? selected)
    {
        lock (_gate)
        {
            var pending = _pending;
            if (pending == null || pending.Id != reviewId || pending.Expires <= _clock.GetUtcNow())
                return new(0,selected?.Count ?? 0,"This review is no longer current. Scan again; no files moved.");
            if (selected == null || selected.Count is < 1 or > ListLimit || selected.Any(x=>x is null || !pending.Entries.ContainsKey(x)) || selected.Distinct().Count() != selected.Count)
                return new(0,selected?.Count ?? 0,"Choose files from the current list. No files moved.");
            _pending = null;
            if (!IsPlainDirectoryTree(_source) || !IsPlainDirectoryTree(Path.GetDirectoryName(_quarantine)!))
                return new(0,selected.Count,"The source or Quarantine folder changed. No files moved.");
            int moved = 0;
            try
            {
                using var sourcePin = _files.PinDirectory(_source);
                using var homePin = _files.PinDirectory(Path.GetDirectoryName(_quarantine)!);
                if (sourcePin == null || homePin == null) return new(0,selected.Count,"The source or Quarantine folder is not available. No files moved.");
                Directory.CreateDirectory(_quarantine);
                using var quarantinePin = _files.PinDirectory(_quarantine);
                if (quarantinePin == null) return new(0,selected.Count,"Cannot safely open Quarantine. No files moved.");
                if (!IsPlainDirectoryTree(_quarantine)) return new(0,selected.Count,"The Quarantine folder is redirected. No files moved.");
                // Each batch has its own unguessable name. Never merge with or overwrite an earlier recovery.
                var batch = Path.Combine(_quarantine,_clock.GetUtcNow().ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(batch);
                using var batchPin = _files.PinDirectory(batch);
                if (batchPin == null || !IsPlainDirectoryTree(batch)) return new(0,selected.Count,"Cannot safely open Quarantine. No files moved.");
                // Record where to put the files BEFORE moving anything. Never write into a preexisting file.
                using (var receipt = new FileStream(Path.Combine(batch,"Recovery.txt"),FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    var instruction = Encoding.UTF8.GetBytes("Housekeeper Quarantine\r\nThe .tmp / .temp files in this folder kept their original names. To restore one, close the app that used it, then use Explorer to move the file back into:\r\n" + _source + "\r\nDo not replace an existing file. If there are no .tmp / .temp files here, nothing was moved.\r\n");
                    receipt.Write(instruction);
                    receipt.Flush(true);
                }
                foreach (var id in selected)
                {
                    var entry = pending.Entries[id];
                    try
                    {
                        if (IsPlainDirectoryTree(_source) && IsPlainDirectoryTree(batch) && _files.MoveIfUnchanged(entry.Path,entry.Stamp,Path.Combine(batch,entry.Item.Name))) moved++;
                    }
                    catch (Exception ex) when (Recoverable(ex)) { /* Never retry with copy/delete, overwrite or a new identity. */ }
                }
            }
            catch (Exception ex) when (Recoverable(ex)) { /* Not enough space, protected or unavailable. Files already moved keep their receipt. */ }
            return new(moved,selected.Count-moved,$"Moved {moved} of {selected.Count} selected file(s). " +
                (moved != selected.Count ? "Changed, busy or unavailable files were left alone. " : "") +
                (moved > 0 ? "Open Quarantine for the files and recovery instructions." : "Scan again to review."));
        }
    }
}
