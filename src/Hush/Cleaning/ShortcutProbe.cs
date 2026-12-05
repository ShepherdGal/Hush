using System.IO;
using System.Runtime.InteropServices;

namespace Hush;

// Reads a shortcut's target and arguments through the shell's own link object (IShellLinkW + IPersistFile.Load). Never resolves, launches, repairs
// or visits the target: Load only parses the .lnk file, and IShellLink.Resolve is never called.
// Phase 2 (December 4, 2026): this used WScript.Shell through `dynamic`, a new object per shortcut. WScript.Shell is an apartment (single-thread)
// object and the scan runs on multi-thread workers, so Windows hosted each object on a helper thread and carried every call across: about 1 ms per
// shortcut. The shell link object is registered for both kinds of threads, so it is created and read on the scan's own thread: 519 shortcuts on the owner's
// PC took 277 ms instead of 564 ms, with the same target and arguments for every one. Reusing one link object measured no faster (the time is the shell's
// own parsing), so a new one is made for every shortcut: nothing read from one shortcut can ever be left over in the answer for the next.
internal static class ShortcutProbe
{
    private const int MaxPath = 32768;
    private const int ShellPath = 0; // the path as the shell reads it from the link (what WScript.Shell's TargetPath returned, letter case included)

    // The application a shortcut starts when that application and its install folder are verified missing; otherwise null.
    internal static string? MissingApplication(string path)
    {
        var link = Read(path);
        if (link == null) return null;
        return string.IsNullOrWhiteSpace(link.Value.Arguments) && CleanupEngine.IsOrphanExecutable(link.Value.Target) ? link.Value.Target : null;
    }

    // The target path and the arguments of a shortcut, or null when it cannot be read.
    internal static (string Target, string Arguments)? Read(string path)
    {
        IShellLinkW? link = null;
        try
        {
            link = (IShellLinkW)new ShellLink();
            ((IPersistFile)link).Load(path, 0 /* STGM_READ */);
            var buffer = new char[MaxPath];
            link.GetPath(buffer, buffer.Length, IntPtr.Zero, ShellPath);
            string target = Text(buffer);
            Array.Clear(buffer);
            link.GetArguments(buffer, buffer.Length);
            return (target, Text(buffer));
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidCastException or ArgumentException) { return null; }
        finally
        {
            if (link != null) Marshal.FinalReleaseComObject(link);
        }
    }

    private static string Text(char[] buffer)
    {
        int end = Array.IndexOf(buffer, '\0');
        return new string(buffer, 0, end < 0 ? buffer.Length : end);
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    // The vtable up to GetArguments, in Windows' order; the later methods are not declared because they are never called.
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] file, int max, IntPtr data, int flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] name, int max);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] directory, int max);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] arguments, int max);
    }

    [ComImport, Guid("0000010b-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid id);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string file, int mode);
    }
}
