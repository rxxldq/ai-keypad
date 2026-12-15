using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AiKeypad.Tests;

internal sealed class ServiceFiles : IDisposable
{
    internal string Root { get; } = Path.Combine(Path.GetTempPath(), "AiKeypad-services-" + Guid.NewGuid().ToString("N"));
    internal ServiceFiles() { Directory.CreateDirectory(Root); }
    internal string FilePath(string name) => Path.Combine(Root, name);
    internal string Json(string name, object data)
    { var path = FilePath(name); File.WriteAllText(path, JsonSerializer.Serialize(data)); return path; }
    internal string Database(string name, string sql)
    {
        var path = FilePath(name);
        Assert.Equal(0, Open(path, out var db, 6, 0));
        try { Assert.Equal(0, Exec(db, sql, 0, 0, 0)); }
        finally { _ = Close(db); }
        return path;
    }
    internal nint Lock(string path)
    {
        Assert.Equal(0, Open(path, out var db, 2, 0)); Assert.Equal(0, Exec(db, "BEGIN EXCLUSIVE", 0, 0, 0)); return db;
    }
    internal nint Connection(string path) { Assert.Equal(0, Open(path, out var db, 2, 0)); return db; }
    internal static void Execute(nint db, string sql) => Assert.Equal(0, Exec(db, sql, 0, 0, 0));
    public void Dispose() { try { Directory.Delete(Root, true); } catch (IOException) { } }
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)] private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out nint db, int flags, nint vfs);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_exec", CallingConvention = CallingConvention.Cdecl)] private static extern int Exec(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, nint callback, nint data, nint error);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close", CallingConvention = CallingConvention.Cdecl)] internal static extern int Close(nint db);
}
