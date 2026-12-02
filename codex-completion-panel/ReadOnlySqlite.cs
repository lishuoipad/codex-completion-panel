using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CompletionPanel;

internal sealed class ReadOnlySqlite : SafeHandleZeroOrMinusOneIsInvalid
{
    private const int OpenReadOnly = 1;
    private const int Row = 100;
    private const int Done = 101;

    public ReadOnlySqlite(string path) : base(ownsHandle: true)
    {
        var result = Native.Open(path, out var db, OpenReadOnly, IntPtr.Zero);
        SetHandle(db);
        try
        {
            Check(result);
            Check(Native.BusyTimeout(this, 350));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public Statement Prepare(string sql)
    {
        Check(Native.Prepare(this, sql, -1, out var statement, IntPtr.Zero));
        return new Statement(this, statement);
    }

    private void Check(int result)
    {
        if (result == 0)
            return;

        var message = IsInvalid ? null : Marshal.PtrToStringUTF8(Native.Error(this));
        throw new IOException($"SQLite {result} · {message}");
    }

    protected override bool ReleaseHandle() => Native.Close(handle) == 0;

    internal sealed class Statement : SafeHandleZeroOrMinusOneIsInvalid
    {
        private readonly ReadOnlySqlite database;

        internal Statement(ReadOnlySqlite database, IntPtr statement) : base(ownsHandle: true)
        {
            this.database = database;
            SetHandle(statement);
        }

        public void Bind(int index, string value) =>
            database.Check(Native.BindText(this, index, value, -1, new IntPtr(-1)));

        public void Bind(int index, long value) =>
            database.Check(Native.BindInteger(this, index, value));

        public bool Next()
        {
            var result = Native.Step(this);
            if (result == Row)
                return true;
            if (result != Done)
                database.Check(result);
            return false;
        }

        public string Text(int column) =>
            Marshal.PtrToStringUTF8(Native.ColumnText(this, column)) ?? "";

        public long Integer(int column) => Native.ColumnInteger(this, column);

        public void Reset()
        {
            database.Check(Native.Reset(this));
            database.Check(Native.ClearBindings(this));
        }

        protected override bool ReleaseHandle() => Native.Finalize(handle) == 0;
    }

    private static class Native
    {
        private const string Library = "winsqlite3.dll";

        [DllImport(Library, EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Library, EntryPoint = "sqlite3_close_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Close(IntPtr db);
        [DllImport(Library, EntryPoint = "sqlite3_errmsg", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr Error(ReadOnlySqlite db);
        [DllImport(Library, EntryPoint = "sqlite3_busy_timeout", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int BusyTimeout(ReadOnlySqlite db, int milliseconds);
        [DllImport(Library, EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Prepare(ReadOnlySqlite db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
            int length, out IntPtr statement, IntPtr tail);
        [DllImport(Library, EntryPoint = "sqlite3_bind_text", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int BindText(Statement statement, int index, [MarshalAs(UnmanagedType.LPUTF8Str)] string value,
            int length, IntPtr destructor);
        [DllImport(Library, EntryPoint = "sqlite3_bind_int64", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int BindInteger(Statement statement, int index, long value);
        [DllImport(Library, EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Step(Statement statement);
        [DllImport(Library, EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr ColumnText(Statement statement, int column);
        [DllImport(Library, EntryPoint = "sqlite3_column_int64", CallingConvention = CallingConvention.Cdecl)]
        internal static extern long ColumnInteger(Statement statement, int column);
        [DllImport(Library, EntryPoint = "sqlite3_reset", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Reset(Statement statement);
        [DllImport(Library, EntryPoint = "sqlite3_clear_bindings", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ClearBindings(Statement statement);
        [DllImport(Library, EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Finalize(IntPtr statement);
    }
}
