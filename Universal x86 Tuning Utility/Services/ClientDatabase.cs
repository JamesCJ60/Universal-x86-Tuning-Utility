using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace Universal_x86_Tuning_Utility.Services;

internal sealed class ClientDatabase : IDisposable
{
    private IntPtr _db;

    internal ClientDatabase(string path)
    {
        const int readOnly = 1;
        if (File.Exists(path) && sqlite3_open_v2(path, out _db, readOnly, IntPtr.Zero) != 0)
            Dispose();
    }

    internal IEnumerable<Dictionary<string, string?>> Query(string sql, params string[] parameters)
    {
        if (_db == IntPtr.Zero || sqlite3_prepare_v2(_db, sql, -1, out var statement, IntPtr.Zero) != 0)
            yield break;
        try
        {
            for (var i = 0; i < parameters.Length; i++)
                if (sqlite3_bind_text(statement, i + 1, parameters[i], -1, new IntPtr(-1)) != 0)
                    yield break;
            var columns = new string[sqlite3_column_count(statement)];
            for (var i = 0; i < columns.Length; i++)
                columns[i] = Marshal.PtrToStringUTF8(sqlite3_column_name(statement, i)) ?? "";
            while (sqlite3_step(statement) == 100)
            {
                var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < columns.Length; i++)
                {
                    if (sqlite3_column_bytes(statement, i) > 8 * 1024 * 1024) yield break;
                    row[columns[i]] = Marshal.PtrToStringUTF8(sqlite3_column_text(statement, i));
                }
                yield return row;
            }
        }
        finally { sqlite3_finalize(statement); }
    }

    public void Dispose()
    {
        if (_db != IntPtr.Zero) sqlite3_close(_db);
        _db = IntPtr.Zero;
    }

    private const string Library = "winsqlite3.dll";

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string file, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_prepare_v2(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int bytes, out IntPtr statement, IntPtr tail);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_bind_text(IntPtr statement, int index, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int bytes, IntPtr destructor);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_step(IntPtr statement);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_column_count(IntPtr statement);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_column_name(IntPtr statement, int index);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_column_bytes(IntPtr statement, int index);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_column_text(IntPtr statement, int index);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_finalize(IntPtr statement);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close(IntPtr db);
}
