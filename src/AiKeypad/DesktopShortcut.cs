using System.Runtime.InteropServices;

namespace AiKeypad;

internal enum DesktopIconState { Off, On, NameTaken }
internal enum DesktopIconResult { Done, Unchanged, NameTaken, Failed, OtherKept }

// The one Windows application id: the running window, the pinned taskbar button and the desktop shortcut all carry it, so they are one icon.
internal static class AppIdentity
{
    internal const string AppUserModelId = "rxxldq.AiKeypad";
    internal static void ApplyToProcess() { try { _ = SetCurrentProcessExplicitAppUserModelID(AppUserModelId); } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or COMException) { } }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);
}

// A shortcut to this program in one folder (the desktop, passed in so tests never touch the real one). The shortcut is named for the
// language at that moment. Another file with that name is never replaced or deleted; shortcuts made by hand count as "on".
internal sealed class DesktopShortcut(string folder, string executable, Func<string>? name = null, IReadOnlyList<string>? ownNames = null)
{
    private string FileName => (name?.Invoke() ?? Loc.Get("desktop.name")) + ".lnk";
    private string OwnPath => Path.Combine(folder, FileName);
    // The two names this program gives its shortcut; written as escapes because the text tables only hold the current language. A test keeps them equal to "desktop.name".
    internal static readonly string ChineseName = "AI " + new string([(char)0x5C0F, (char)0x952E, (char)0x76D8]);
    internal const string EnglishName = "AI Keypad";
    private IEnumerable<string> OwnNames => (ownNames ?? [ChineseName, EnglishName]).Append(Path.GetFileNameWithoutExtension(FileName)).Distinct(StringComparer.OrdinalIgnoreCase);
    internal static string RealDesktop => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    internal DesktopIconState State() => Sta(() =>
    {
        if (!Directory.Exists(folder)) return DesktopIconState.Off;
        if (Directory.EnumerateFiles(folder, "*.lnk").Any(PointsHere)) return DesktopIconState.On;
        return File.Exists(OwnPath) ? DesktopIconState.NameTaken : DesktopIconState.Off;
    }, DesktopIconState.Off);

    internal DesktopIconResult Create() => Sta(() =>
    {
        if (!Directory.Exists(folder)) return DesktopIconResult.Failed;
        if (Directory.EnumerateFiles(folder, "*.lnk").Any(PointsHere)) return DesktopIconResult.Unchanged;
        if (File.Exists(OwnPath)) return DesktopIconResult.NameTaken;
        var link = (IShellLinkW)new ShellLink();
        try
        {
            link.SetPath(executable); link.SetWorkingDirectory(Path.GetDirectoryName(executable) ?? ""); link.SetIconLocation(executable, 0);
            link.SetDescription(Path.GetFileNameWithoutExtension(FileName));
            SetAppId(link, AppIdentity.AppUserModelId);
            ((IPersistFile)link).Save(OwnPath, true);
            return DesktopIconResult.Done;
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }, DesktopIconResult.Failed);

    // Turning off removes the shortcuts this program names (in either language, so a language switch does not matter) that point here, and
    // nothing else. A shortcut the user named himself stays, and he is told.
    internal DesktopIconResult Remove() => Sta(() =>
    {
        var deleted = false;
        foreach (var own in OwnNames)
        {
            var path = Path.Combine(folder, own + ".lnk");
            if (File.Exists(path) && PointsHere(path)) { File.Delete(path); deleted = true; }
        }
        if (Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.lnk").Any(PointsHere)) return DesktopIconResult.OtherKept;
        if (deleted) return DesktopIconResult.Done;
        return File.Exists(OwnPath) ? DesktopIconResult.NameTaken : DesktopIconResult.Unchanged;
    }, DesktopIconResult.Failed);

    internal string? ReadAppId(string path) => Sta(() => { var link = Open(path); try { return link is null ? null : GetAppId(link); } finally { if (link is not null) Marshal.FinalReleaseComObject(link); } }, (string?)null);
    internal string FilePath => OwnPath;

    private bool PointsHere(string path)
    {
        var link = Open(path);
        if (link is null) return false;
        try
        {
            var text = new char[1024]; link.GetPath(text, text.Length, 0, 4);
            var target = new string(text).TrimEnd('\0');
            return target.Length > 0 && string.Equals(Normalize(target), Normalize(executable), StringComparison.OrdinalIgnoreCase);
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }
    private static string Normalize(string path) { try { return Path.GetFullPath(path); } catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return path; } }
    private static IShellLinkW? Open(string path)
    {
        var link = (IShellLinkW)new ShellLink();
        try { ((IPersistFile)link).Load(path, 0); return link; }
        catch (Exception e) when (e is COMException or IOException) { Marshal.FinalReleaseComObject(link); return null; }
    }
    // Shell links are apartment objects: the work runs on its own STA thread, and a refusal (no rights, locked file) becomes a plain result.
    private static T Sta<T>(Func<T> work, T failure)
    {
        T result = failure;
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException or InvalidCastException or System.Security.SecurityException) { result = failure; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join(); return result;
    }

    private static readonly Guid AppIdFormat = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    private static void SetAppId(IShellLinkW link, string id)
    {
        var store = (IPropertyStore)link; var key = new PropertyKey(AppIdFormat, 5); var value = new PropVariant { Type = 31, Pointer = Marshal.StringToCoTaskMemUni(id) };
        try { store.SetValue(ref key, ref value); store.Commit(); } finally { _ = PropVariantClear(ref value); }
    }
    private static string? GetAppId(IShellLinkW link)
    {
        var store = (IPropertyStore)link; var key = new PropertyKey(AppIdFormat, 5);
        store.GetValue(ref key, out var value);
        try { return value.Type == 31 && value.Pointer != 0 ? Marshal.PtrToStringUni(value.Pointer) : null; } finally { _ = PropVariantClear(ref value); }
    }
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);

    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey(Guid format, uint id) { public Guid Format = format; public uint Id = id; }
    [StructLayout(LayoutKind.Sequential)] private struct PropVariant { public ushort Type, R1, R2, R3; public nint Pointer, Extra; }
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] private class ShellLink { }
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] file, int max, nint data, uint flags);
        void GetIDList(out nint list); void SetIDList(nint list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] text, int max);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] dir, int max);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] args, int max);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey); void SetHotkey(short hotkey);
        void GetShowCmd(out int command); void SetShowCmd(int command);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] path, int max, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, int reserved);
        void Resolve(nint window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
    [ComImport, Guid("0000010B-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid id); [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string file, uint mode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string file, [MarshalAs(UnmanagedType.Bool)] bool remember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string file); void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string file);
    }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count); void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value); void SetValue(ref PropertyKey key, ref PropVariant value); void Commit();
    }
}
