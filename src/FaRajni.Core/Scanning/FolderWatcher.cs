using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace FaRajni.Core.Scanning;

/// <summary>
/// Watches the library folders and reports when one of them needs a rescan: a video landed,
/// was renamed or deleted, or a subfolder came or went. Bursts of events (a copy, a batch of
/// downloads) are merged into one report once the folder has been quiet for a moment, and a
/// report waits while a new video is still being written so it never shows up half-copied.
/// <see cref="FolderChanged"/> is raised on a thread-pool thread.
/// </summary>
public sealed class FolderWatcher : IDisposable
{
    private readonly TimeSpan _quiet;
    private readonly Dictionary<long, Entry> _entries = new();
    private readonly object _gate = new();
    private bool _disposed;

    public FolderWatcher(TimeSpan? quiet = null) => _quiet = quiet ?? TimeSpan.FromSeconds(2);

    public event Action<long>? FolderChanged;

    /// <summary>Watch exactly these folders. Cheap to call repeatedly: folders already watched at the
    /// same path are kept, others are started or stopped. A folder that is not reachable right now
    /// (unplugged drive) is skipped and picked up by a later call.</summary>
    public void Sync(IEnumerable<(long Id, string Path)> folders)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var wanted = folders.ToDictionary(f => f.Id, f => f.Path);
            foreach (var id in _entries.Keys.ToList())
                if (!wanted.TryGetValue(id, out var p) || !SamePath(p, _entries[id].Path))
                {
                    _entries[id].Dispose();
                    _entries.Remove(id);
                }
            foreach (var (id, path) in wanted)
                if (!_entries.ContainsKey(id) && Directory.Exists(path))
                {
                    try { _entries[id] = new Entry(this, id, path); }
                    catch (Exception) { /* not watchable now (permissions, odd drive): retried next Sync */ }
                }
        }
    }

    public bool IsWatching(long folderId) { lock (_gate) return _entries.ContainsKey(folderId); }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var e in _entries.Values) e.Dispose();
            _entries.Clear();
        }
    }

    private void Raise(long id) => FolderChanged?.Invoke(id);

    private static bool SamePath(string a, string b)
        => string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>True while another process still has the file open for writing (a copy or download in
    /// progress). A file that is gone or unreadable for another reason does not hold the rescan back.</summary>
    public static bool IsBeingWritten(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return true; }   // sharing violation: someone is writing it
    }

    private sealed class Entry : IDisposable
    {
        private readonly FolderWatcher _owner;
        private readonly long _id;
        private readonly FileSystemWatcher _fsw;
        private readonly Timer _timer;
        private readonly HashSet<string> _arriving = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _lock = new();
        private bool _dead;

        public string Path { get; }

        public Entry(FolderWatcher owner, long id, string path)
        {
            _owner = owner; _id = id; Path = path;
            _timer = new Timer(_ => Fire(), null, Timeout.Infinite, Timeout.Infinite);
            _fsw = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
            };
            _fsw.Created += (_, e) => OnEvent(e.FullPath, arriving: true);
            _fsw.Changed += (_, e) => { if (VideoExtensions.IsVideo(e.FullPath)) OnEvent(e.FullPath, arriving: true); };
            _fsw.Deleted += (_, e) => OnEvent(e.FullPath, arriving: false);
            _fsw.Renamed += (_, e) =>
            {
                if (VideoExtensions.IsVideo(e.OldFullPath) || Relevant(e.FullPath)) OnEvent(e.FullPath, arriving: true);
            };
            // Too many changes at once (buffer overflow) or the drive went away: rescan to be safe.
            _fsw.Error += (_, _) => Bump();
            _fsw.EnableRaisingEvents = true;
        }

        /// <summary>A video, or something that may be a folder (holding videos).</summary>
        private static bool Relevant(string path)
            => VideoExtensions.IsVideo(path) || string.IsNullOrEmpty(System.IO.Path.GetExtension(path)) || Directory.Exists(path);

        private void OnEvent(string path, bool arriving)
        {
            if (!Relevant(path)) return;
            lock (_lock)
            {
                if (arriving && VideoExtensions.IsVideo(path)) _arriving.Add(path);
                else if (!arriving) _arriving.Remove(path);
            }
            Bump();
        }

        private void Bump()
        {
            lock (_lock) if (!_dead) _timer.Change(_owner._quiet, Timeout.InfiniteTimeSpan);
        }

        private void Fire()
        {
            lock (_lock)
            {
                if (_dead) return;
                _arriving.RemoveWhere(p => !IsBeingWritten(p));
                if (_arriving.Count > 0) { _timer.Change(_owner._quiet, Timeout.InfiniteTimeSpan); return; }
            }
            _owner.Raise(_id);
        }

        public void Dispose()
        {
            lock (_lock) _dead = true;
            _fsw.EnableRaisingEvents = false;
            _fsw.Dispose();
            _timer.Dispose();
        }
    }
}
