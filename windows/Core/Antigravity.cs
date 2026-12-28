using System.Runtime.InteropServices;
using System.Text;

namespace AgentUsage.Core;

/// <summary>스키마 없이 protobuf를 필드 단위로 읽는 최소 디코더</summary>
public static class PB
{
    public readonly record struct Field(int Num, ulong? Int, ArraySegment<byte>? Bytes);

    public static List<Field>? Parse(ArraySegment<byte> b)
    {
        var buf = b.Array!;
        int i = b.Offset, end = b.Offset + b.Count;
        var outList = new List<Field>();

        ulong? Varint()
        {
            ulong r = 0; int s = 0;
            while (i < end)
            {
                var c = buf[i++];
                if (s < 64) r |= (ulong)(c & 0x7f) << s;
                s += 7;
                if (c < 0x80) return r;
            }
            return null;
        }

        while (i < end)
        {
            var k = Varint();
            if (k is not { } key || key >> 3 == 0) return null;
            var f = (int)(key >> 3);
            switch (key & 7)
            {
                case 0:
                    if (Varint() is not { } v) return null;
                    outList.Add(new Field(f, v, null)); break;
                case 1: i += 8; outList.Add(new Field(f, null, null)); break;
                case 5: i += 4; outList.Add(new Field(f, null, null)); break;
                case 2:
                    if (Varint() is not { } l || l > (ulong)(end - i)) return null;
                    outList.Add(new Field(f, null, new ArraySegment<byte>(buf, i, (int)l)));
                    i += (int)l; break;
                default: return null;
            }
            if (i > end) return null;
        }
        return outList;
    }

    public static List<Field>? Sub(List<Field> m, int f)
    {
        foreach (var x in m) if (x.Num == f && x.Bytes is { } b) return Parse(b);
        return null;
    }

    public static long Int(List<Field> m, int f)
    {
        foreach (var x in m) if (x.Num == f && x.Int is { } v) return unchecked((long)v);
        return 0;
    }

    public static string? Str(List<Field> m, int f)
    {
        foreach (var x in m)
            if (x.Num == f && x.Bytes is { } b)
            {
                try { return new UTF8Encoding(false, true).GetString(b); } catch { return null; }
            }
        return null;
    }

    public static IEnumerable<List<Field>> All(List<Field> m, int f)
    {
        foreach (var x in m)
            if (x.Num == f && x.Bytes is { } b && Parse(b) is { } sub) yield return sub;
    }
}

/// <summary>
/// SQLite 최소 바인딩. Windows는 기본 내장된 winsqlite3.dll, macOS는 시스템 libsqlite3를 쓴다 (추가 설치 없음).
/// </summary>
static class Sqlite
{
    const string Lib = "sqlite3";
    public const int OK = 0, ERROR = 1, BUSY = 5, LOCKED = 6, ROW = 100, DONE = 101;
    public const int OPEN_READONLY = 0x1, OPEN_URI = 0x40;

    static Sqlite()
    {
        NativeLibrary.SetDllImportResolver(typeof(Sqlite).Assembly, (name, asm, path) =>
        {
            if (name != Lib) return IntPtr.Zero;
            string[] candidates = OperatingSystem.IsWindows() ? new[] { "winsqlite3.dll", "sqlite3.dll" }
                : OperatingSystem.IsMacOS() ? new[] { "/usr/lib/libsqlite3.dylib" }
                : new[] { "libsqlite3.so.0", "libsqlite3.so" };
            foreach (var c in candidates)
                if (NativeLibrary.TryLoad(c, out var h)) return h;
            return IntPtr.Zero;
        });
    }

    public static void Init() { }

    [DllImport(Lib)] public static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Lib)] public static extern int sqlite3_close(IntPtr db);
    [DllImport(Lib)] public static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr cb, IntPtr arg, IntPtr err);
    [DllImport(Lib)] public static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    [DllImport(Lib)] public static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int n, out IntPtr stmt, IntPtr tail);
    [DllImport(Lib)] public static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Lib)] public static extern long sqlite3_column_int64(IntPtr stmt, int col);
    [DllImport(Lib)] public static extern int sqlite3_column_bytes(IntPtr stmt, int col);
    [DllImport(Lib)] public static extern IntPtr sqlite3_column_blob(IntPtr stmt, int col);
    [DllImport(Lib)] public static extern int sqlite3_finalize(IntPtr stmt);

    public static byte[] Z(string s) => Encoding.UTF8.GetBytes(s + "\0");
}

public static partial class Parsers
{
    // Antigravity CLI (Gemini) — ~/.gemini/antigravity*/conversations/<대화ID>.db (SQLite)
    //  gen_metadata.data(protobuf) 1 = 모델 호출 정보
    //    1.4 = 사용량 {2: 캐시 안 된 입력, 3: 출력(추론 포함), 5: 캐시 읽기}
    //    1.19 = 모델 ID, 1.20 = key/value 목록 (last_step_index)
    //  steps.metadata(protobuf) 1.1 = 해당 step 생성 시각(Unix 초)
    public static List<UsageRecord> Antigravity(string path)
    {
        var outList = new List<UsageRecord>();
        var db = OpenReadOnly(path);
        if (db == IntPtr.Zero) throw new IOException("SQLite 파일을 열 수 없음");
        try
        {
            var stepTime = new Dictionary<long, DateTime>();
            Query(db, "SELECT idx, metadata FROM steps", (idx, blob) =>
            {
                if (PB.Parse(blob) is { } m && PB.Sub(m, 1) is { } c)
                {
                    var secs = PB.Int(c, 1);
                    if (secs > 0) stepTime[idx] = DateTimeOffset.FromUnixTimeSeconds(secs).LocalDateTime;
                }
            });

            var session = Path.GetFileNameWithoutExtension(path);
            var fallback = File.GetLastWriteTime(path);
            Query(db, "SELECT idx, data FROM gen_metadata", (_, blob) =>
            {
                if (PB.Parse(blob) is not { } top || PB.Sub(top, 1) is not { } gen || PB.Sub(gen, 4) is not { } u) return;
                long input = PB.Int(u, 2), output = PB.Int(u, 3), cached = PB.Int(u, 5);
                if (input + output + cached <= 0) return;
                long? stepIdx = null;
                foreach (var kv in PB.All(gen, 20))
                    if (PB.Str(kv, 1) == "last_step_index" && long.TryParse(PB.Str(kv, 2), out var n)) stepIdx = n;
                var date = stepIdx is { } s && stepTime.TryGetValue(s, out var t) ? t : fallback;
                outList.Add(new UsageRecord(Agent.Gemini, date, PB.Str(gen, 19) ?? "unknown", session,
                    input, output, cached, 0, 0, null));
            });
        }
        finally { Sqlite.sqlite3_close(db); }
        return outList;
    }

    /// <summary>
    /// 실행 중인 대화(WAL 사용 중)는 일반 읽기 전용으로,
    /// 끝난 대화(-shm 없음)는 immutable 모드로 연다. 어느 쪽도 파일을 쓰지 않는다.
    /// </summary>
    static IntPtr OpenReadOnly(string path)
    {
        Sqlite.Init();
        var rc = Sqlite.sqlite3_open_v2(Sqlite.Z(path), out var db, Sqlite.OPEN_READONLY, IntPtr.Zero);
        if (rc == Sqlite.OK)
        {
            Sqlite.sqlite3_busy_timeout(db, 500);
            rc = Sqlite.sqlite3_exec(db, Sqlite.Z("SELECT 1 FROM gen_metadata LIMIT 1"), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (rc == Sqlite.OK) return db;
        }
        Sqlite.sqlite3_close(db);
        // 잠겨 있을 때 immutable 로 열면 WAL의 최신 기록이 빠지므로 이번에는 실패로 둔다
        if ((rc & 0xff) is Sqlite.BUSY or Sqlite.LOCKED) return IntPtr.Zero;
        var uri = new Uri(Path.GetFullPath(path)).AbsoluteUri + "?immutable=1";
        if (Sqlite.sqlite3_open_v2(Sqlite.Z(uri), out db, Sqlite.OPEN_READONLY | Sqlite.OPEN_URI, IntPtr.Zero) == Sqlite.OK)
            return db;
        Sqlite.sqlite3_close(db);
        return IntPtr.Zero;
    }

    static void Query(IntPtr db, string sql, Action<long, ArraySegment<byte>> row)
    {
        var sqlBytes = Sqlite.Z(sql);
        var rc = Sqlite.sqlite3_prepare_v2(db, sqlBytes, -1, out var stmt, IntPtr.Zero);
        if (rc == Sqlite.ERROR) return;   // 테이블이 없는 형식
        if (rc != Sqlite.OK) throw new IOException($"SQLite 읽기 실패 ({rc})");
        try
        {
            while ((rc = Sqlite.sqlite3_step(stmt)) == Sqlite.ROW)
            {
                var idx = Sqlite.sqlite3_column_int64(stmt, 0);
                var n = Sqlite.sqlite3_column_bytes(stmt, 1);
                var p = Sqlite.sqlite3_column_blob(stmt, 1);
                if (n <= 0 || p == IntPtr.Zero) continue;
                var bytes = new byte[n];
                Marshal.Copy(p, bytes, 0, n);
                row(idx, bytes);
            }
            if (rc != Sqlite.DONE) throw new IOException($"SQLite 읽기 실패 ({rc})");
        }
        finally { Sqlite.sqlite3_finalize(stmt); }
    }
}
