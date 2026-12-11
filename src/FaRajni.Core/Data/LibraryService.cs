using FaRajni.Core.Models;
using FaRajni.Core.Scanning;

namespace FaRajni.Core.Data;

/// <summary>Keeps the catalog in step with what is on disk.</summary>
public sealed class LibraryService
{
    private readonly LibraryDatabase _db;
    private readonly FolderScanner _scanner = new();

    public LibraryService(LibraryDatabase db) => _db = db;

    public long AddAndScanFolder(string path, DeleteMode mode = DeleteMode.Confirm)
    {
        var id = _db.AddFolder(path, mode);
        ScanFolder(id, path);
        return id;
    }

    public void RescanAll()
    {
        foreach (var f in _db.GetFolders()) ScanFolder(f.Id, f.Path);
    }

    /// <summary>Index every video under <paramref name="path"/> and drop rows for files that are gone.
    /// A folder that is temporarily unreachable (unplugged drive) is left alone rather than emptied.</summary>
    public void ScanFolder(long folderId, string path)
    {
        if (!Directory.Exists(path)) return;
        var found = new List<string>();
        var stamps = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        _db.Batch(() =>
        {
            foreach (var file in _scanner.FindVideos(path, dir => stamps[dir] = Stamp(dir)))
                if (Index(folderId, file)) found.Add(file);
            _db.RemoveVideosNotIn(folderId, found);
            _db.ReplaceDirStamps(folderId, stamps);
        });
    }

    /// <summary>Bring every folder up to date after the app was closed, cheaply: Windows (NTFS) updates a
    /// directory's last-modified time whenever a file in it is added, removed or renamed, so only the
    /// directories whose time moved since the last scan are listed again. Folders without stamps yet,
    /// or on drives that do not keep directory times reliably, get a normal full scan.
    /// Returns true when anything was looked at again.</summary>
    public bool CatchUpAll()
    {
        var any = false;
        foreach (var f in _db.GetFolders()) any |= CatchUp(f.Id, f.Path);
        return any;
    }

    public bool CatchUp(long folderId, string path)
    {
        if (!Directory.Exists(path)) return false;   // unplugged drive: leave it as it was
        var stamps = _db.GetDirStamps(folderId);
        if (stamps.Count == 0 || !KeepsDirectoryTimes(path)) { ScanFolder(folderId, path); return true; }

        var changed = false;
        _db.Batch(() =>
        {
            foreach (var (dir, saved) in stamps.OrderBy(s => s.Key.Length))
            {
                var info = new DirectoryInfo(dir);
                if (!info.Exists)
                {
                    // Folder deleted or renamed away: its videos go (a renamed one is found again via its parent).
                    foreach (var (id, _) in _db.VideosIn(folderId, dir, recursive: true)) _db.DeleteVideo(id);
                    _db.RemoveDirStamps(folderId, dir);
                    changed = true;
                    continue;
                }
                if (info.LastWriteTimeUtc.Ticks == saved) continue;
                RelistDirectory(folderId, dir, stamps);
                changed = true;
            }
        });
        return changed;
    }

    /// <summary>Re-read one directory whose contents changed: index its videos, drop rows of files that are
    /// gone, and fully walk any subfolder that is new to the library (copied or moved in, or renamed).</summary>
    private void RelistDirectory(long folderId, string dir, IReadOnlyDictionary<string, long> known)
    {
        _db.SetDirStamp(folderId, dir, Stamp(dir));   // stamp first: a change during the listing shows up next time
        string[] files, subdirs;
        try { files = Directory.GetFiles(dir); subdirs = Directory.GetDirectories(dir); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }

        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
            if (VideoExtensions.IsVideo(file) && Index(folderId, file)) present.Add(file);
        foreach (var (id, p) in _db.VideosIn(folderId, dir, recursive: false))
            if (!present.Contains(p)) _db.DeleteVideo(id);

        foreach (var sub in subdirs)
        {
            if (known.ContainsKey(sub)) continue;
            foreach (var file in _scanner.FindVideos(sub, d => _db.SetDirStamp(folderId, d, Stamp(d))))
                Index(folderId, file);
        }
    }

    private bool Index(long folderId, string file)
    {
        FileInfo info;
        try { info = new FileInfo(file); _ = info.Length; }
        catch { return false; }
        _db.UpsertVideo(new Video
        {
            FolderId = folderId,
            FilePath = file,
            Title = Path.GetFileNameWithoutExtension(file),
            FileSize = info.Length,
            DateAdded = ArrivedUtc(info),
            FileModified = info.LastWriteTimeUtc,
        });
        return true;
    }

    private static long Stamp(string dir)
    {
        try { return Directory.GetLastWriteTimeUtc(dir).Ticks; }
        catch { return 0; }
    }

    /// <summary>NTFS (and ReFS) update a folder's time on every add/remove/rename. Others, including
    /// network shares we cannot identify, get a full scan to be safe.</summary>
    private static bool KeepsDirectoryTimes(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\")) return false;
            var fs = new DriveInfo(root).DriveFormat;
            return fs.Equals("NTFS", StringComparison.OrdinalIgnoreCase) || fs.Equals("ReFS", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>When the file landed in its folder. Windows stamps the creation time when a file is
    /// copied or downloaded (the last-write time keeps the original date), so it is the "date added".
    /// Falls back to the last-write time when the creation time is missing or bogus.</summary>
    public static DateTime ArrivedUtc(FileInfo info)
    {
        var created = info.CreationTimeUtc;
        var now = DateTime.UtcNow;
        if (created.Year < 1980) created = info.LastWriteTimeUtc;
        return created > now ? now : created;
    }
}
