using System.Security.Cryptography;

namespace Housekeeper.Core;

public sealed record SwapOutcome(bool Updated, bool Restored, string Message, string? Backup);

/// Files on the installed volume are swapped atomically. An unfamiliar target is never replaced during rollback.
public static class WindowsUpdateSwap
{
    public static string Digest(string f) { using var s = File.OpenRead(f); return Convert.ToHexString(SHA256.HashData(s)); }
    static bool Regular(string path) => File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
    public static async Task<SwapOutcome> Apply(string target, string candidate, string expectedOld, string expectedNew, Func<Task<bool>> confirmReady)
    {
        if (!Regular(target) || !Regular(candidate) || Digest(target) != expectedOld || Digest(candidate) != expectedNew || expectedOld == expectedNew)
            return new(false, false, "The installed or reviewed file changed. Nothing was replaced.", null);
        string dir = Path.GetDirectoryName(target)!;
        string stamp = Guid.NewGuid().ToString("N");
        string next = Path.Combine(dir, ".hk-next-" + stamp), backup = Path.Combine(dir, "Housekeeper.previous-" + stamp + ".exe");
        bool replaced = false, nextOwned = false;
        try
        {
            using (var src = File.OpenRead(candidate))
            using (var dst = new FileStream(next, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { nextOwned = true; await src.CopyToAsync(dst); dst.Flush(true); }
            if (Digest(next) != expectedNew || Digest(target) != expectedOld) return new(false, false, "File changed while staging.", null);
            File.Replace(next, target, backup); replaced = true;
            // The independently produced backup is the definitive identity of what was atomically replaced.
            if (Digest(backup) != expectedOld)
            {
                if (Regular(target) && Digest(target) == expectedNew)
                {
                    File.Replace(backup, target, null);
                    return new(false, true, "The installed file changed at the last moment. Its bytes were restored.", null);
                }
                return new(false, false, "Files changed during staging. The previous bytes were kept.", backup);
            }
            bool ready = false;
            try { ready = await confirmReady(); } catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException or OperationCanceledException) { }
            if (ready) return new(true, false, "Updated; previous version retained.", backup);
            if (!Regular(target) || Digest(target) != expectedNew || !Regular(backup) || Digest(backup) != expectedOld)
                return new(false, false, "Could not safely roll back. The previous version has been kept.", backup);
            File.Replace(backup, target, null);
            return new(false, true, "New app did not confirm startup. Previous version restored.", null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        { return new(false, false, replaced ? "Could not finish the switch. The previous executable was retained." : "Could not safely replace the running app.", replaced ? backup : null); }
        finally { if (nextOwned && File.Exists(next)) { try { File.Delete(next); } catch (IOException) { } } }
    }
}
