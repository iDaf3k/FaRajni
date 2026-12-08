using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace FaRajni.App.Interop;

/// <summary>Explorer's own file plumbing: "show in folder" with the file selected, and dragging
/// files out of the app with the Shell's data object (same formats and drag thumbnail as Explorer,
/// so Discord, browsers, chat apps and Explorer itself all accept the drop).</summary>
internal static class ShellFiles
{
    // ---------------- reveal ----------------

    /// <summary>Open the file's folder in Explorer with the file selected (reuses an open window
    /// on that folder). Runs off the UI thread so the app never stalls on Explorer.</summary>
    public static void Reveal(string path)
    {
        var t = new Thread(() =>
        {
            if (TrySelect(path)) return;
            try
            {
                var args = File.Exists(path) ? $"/select,\"{path}\"" : $"\"{Path.GetDirectoryName(path)}\"";
                Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
            }
            catch { /* best effort */ }
        }) { IsBackground = true, Name = "Reveal" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    private static bool TrySelect(string path)
    {
        IntPtr folder = IntPtr.Zero, file = IntPtr.Zero;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (dir is null || !File.Exists(path)) return false;
            if (SHParseDisplayName(dir, IntPtr.Zero, out folder, 0, out _) != 0) return false;
            if (SHParseDisplayName(path, IntPtr.Zero, out file, 0, out _) != 0) return false;
            return SHOpenFolderAndSelectItems(folder, 1, new[] { file }, 0) == 0;
        }
        catch { return false; }
        finally
        {
            if (folder != IntPtr.Zero) Marshal.FreeCoTaskMem(folder);
            if (file != IntPtr.Zero) Marshal.FreeCoTaskMem(file);
        }
    }

    // ---------------- drag out ----------------

    private static bool _oleReady;

    /// <summary>Start an Explorer-style drag of the files (copy/link only, so a drop on another
    /// folder never moves a library file away). Blocks until the drop, like any drag.</summary>
    public static void Drag(DependencyObject source, IReadOnlyCollection<string> paths)
    {
        var files = paths.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (files.Length == 0) return;

        var data = CreateShellDataObject(files);
        if (data != IntPtr.Zero)
        {
            try
            {
                if (!_oleReady) { OleInitialize(IntPtr.Zero); _oleReady = true; }
                var hwnd = Window.GetWindow(source) is { } w ? new WindowInteropHelper(w).Handle : IntPtr.Zero;
                if (SHDoDragDrop(hwnd, data, IntPtr.Zero, DROPEFFECT_COPY | DROPEFFECT_LINK, out _) >= 0) return;
            }
            catch { /* fall back below */ }
            finally { Marshal.Release(data); }
        }

        // Fallback: plain file list (still accepted by every drop target, just no thumbnail).
        try { DragDrop.DoDragDrop(source, new DataObject(DataFormats.FileDrop, files), DragDropEffects.Copy | DragDropEffects.Link); }
        catch { /* drop target failed; nothing to undo */ }
    }

    /// <summary>The IDataObject Explorer would hand out for these files, or zero.</summary>
    private static IntPtr CreateShellDataObject(string[] files)
    {
        var pidls = new IntPtr[files.Length];
        try
        {
            for (var i = 0; i < files.Length; i++)
                if (SHParseDisplayName(files[i], IntPtr.Zero, out pidls[i], 0, out _) != 0) return IntPtr.Zero;
            if (SHCreateShellItemArrayFromIDLists((uint)pidls.Length, pidls, out var array) != 0) return IntPtr.Zero;
            try
            {
                var bhid = BHID_DataObject;
                var iid = IID_IDataObject;
                return array.BindToHandler(IntPtr.Zero, ref bhid, ref iid, out var obj) == 0 ? obj : IntPtr.Zero;
            }
            finally { Marshal.ReleaseComObject(array); }
        }
        catch { return IntPtr.Zero; }
        finally
        {
            foreach (var p in pidls) if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
        }
    }

    // ---------------- native ----------------

    private const uint DROPEFFECT_COPY = 1, DROPEFFECT_LINK = 4;
    private static readonly Guid BHID_DataObject = new("B8C0BD9F-ED24-455c-83E6-D5390C4FE8C4");
    private static readonly Guid IID_IDataObject = new("0000010e-0000-0000-C000-000000000046");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr pbc, out IntPtr pidl, uint sfgaoIn, out uint sfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl,
        [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl, uint flags);

    [DllImport("shell32.dll")]
    private static extern int SHCreateShellItemArrayFromIDLists(uint cidl, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] rgpidl,
                                                                out IShellItemArray ppsiItemArray);

    [DllImport("shell32.dll")]
    private static extern int SHDoDragDrop(IntPtr hwnd, IntPtr pdata, IntPtr pdsrc, uint dwEffect, out uint pdwEffect);

    [DllImport("ole32.dll")]
    private static extern int OleInitialize(IntPtr reserved);

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("b63ea76d-1f85-456f-a19c-48159efa858b")]
    private interface IShellItemArray
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        // (remaining methods unused)
    }
}
