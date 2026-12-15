using System.Runtime.InteropServices;

namespace AiKeypad;

// No provider/package dependency. Never creates a database or writes PRAGMAs.
internal sealed class LocalSqlite : IDisposable
{
    private nint _db;
    internal LocalSqlite(string path)
    {
        var result = sqlite3_open_v2(SafeFiles.LocalDatabase(path), out _db, 1, 0); // SQLITE_OPEN_READONLY
        if (result != 0) { Dispose(); throw new IOException("本地数据库不可用"); }
        _ = sqlite3_busy_timeout(_db, 200);
    }
    internal List<Dictionary<string, string?>> Query(string sql, params object?[] parameters)
    {
        if (sqlite3_prepare_v2(_db, sql, -1, out var statement, 0) != 0) throw new IOException("本地数据库格式不兼容");
        try
        {
            for (var i = 0; i < parameters.Length; i++)
            {
                var bound = parameters[i] switch
                {
                    null => sqlite3_bind_null(statement, i + 1),
                    int number => sqlite3_bind_int64(statement, i + 1, number),
                    long number => sqlite3_bind_int64(statement, i + 1, number),
                    string value => sqlite3_bind_text(statement, i + 1, value, -1, new nint(-1)),
                    _ => throw new ArgumentException("不支持的数据库参数类型")
                };
                if (bound != 0) throw new IOException("数据库参数错误");
            }
            var rows = new List<Dictionary<string, string?>>();
            int result;
            while ((result = sqlite3_step(statement)) == 100)
            {
                var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < sqlite3_column_count(statement); i++)
                    row[Marshal.PtrToStringUTF8(sqlite3_column_name(statement, i))!] = Marshal.PtrToStringUTF8(sqlite3_column_text(statement, i));
                rows.Add(row);
            }
            if (result != 101) throw new IOException("本地数据库忙或不可读");
            return rows;
        }
        finally { _ = sqlite3_finalize(statement); }
    }
    public void Dispose() { if (_db != 0) { _ = sqlite3_close(_db); _db = 0; } }
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out nint db, int flags, nint vfs);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close(nint db);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_busy_timeout(nint db, int ms);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_prepare_v2(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int bytes, out nint statement, nint tail);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_text(nint statement, int index, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, int length, nint destructor);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_int64(nint statement, int index, long value);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_null(nint statement, int index);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_step(nint statement);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_finalize(nint statement);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_count(nint statement);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern nint sqlite3_column_name(nint statement, int column);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern nint sqlite3_column_text(nint statement, int column);
}
