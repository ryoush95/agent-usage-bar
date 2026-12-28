import Foundation
import SQLite3

/// 스키마 없이 protobuf를 필드 단위로 읽는 최소 디코더
enum PB {
    enum V { case int(UInt64), bytes(ArraySlice<UInt8>), other }
    typealias Msg = [(Int, V)]

    static func parse(_ b: ArraySlice<UInt8>) -> Msg? {
        var i = b.startIndex
        var out: Msg = []
        func varint() -> UInt64? {
            var r: UInt64 = 0, s: UInt64 = 0
            while i < b.endIndex {
                let c = b[i]; i += 1
                if s < 64 { r |= UInt64(c & 0x7f) << s }
                s += 7
                if c < 0x80 { return r }
            }
            return nil
        }
        while i < b.endIndex {
            guard let k = varint(), k >> 3 > 0 else { return nil }
            let f = Int(k >> 3)
            switch k & 7 {
            case 0: guard let v = varint() else { return nil }; out.append((f, .int(v)))
            case 1: i += 8; out.append((f, .other))
            case 5: i += 4; out.append((f, .other))
            case 2:
                guard let l = varint(), l <= UInt64(b.endIndex - i) else { return nil }
                out.append((f, .bytes(b[i..<i + Int(l)]))); i += Int(l)
            default: return nil
            }
            if i > b.endIndex { return nil }
        }
        return out
    }

    static func sub(_ m: Msg, _ f: Int) -> Msg? {
        for case let (k, .bytes(b)) in m where k == f { return parse(b) }
        return nil
    }
    static func int(_ m: Msg, _ f: Int) -> Int {
        for case let (k, .int(v)) in m where k == f { return Int(truncatingIfNeeded: v) }
        return 0
    }
    static func string(_ m: Msg, _ f: Int) -> String? {
        for case let (k, .bytes(b)) in m where k == f { return String(bytes: b, encoding: .utf8) }
        return nil
    }
    static func all(_ m: Msg, _ f: Int) -> [Msg] {
        m.compactMap { k, v in
            if k == f, case let .bytes(b) = v { return parse(b) }
            return nil
        }
    }
}

extension Parsers {
    // MARK: Antigravity CLI (Gemini) — ~/.gemini/antigravity*/conversations/<대화ID>.db (SQLite)
    //  gen_metadata.data(protobuf) 1 = 모델 호출 정보
    //    1.4 = 사용량 {2: 캐시 안 된 입력, 3: 출력(추론 포함), 5: 캐시 읽기}
    //    1.19 = 모델 ID, 1.20 = key/value 목록 (last_step_index)
    //  steps.metadata(protobuf) 1.1 = 해당 step 생성 시각(Unix 초)

    static func antigravity(_ url: URL) throws -> [UsageRecord] {
        guard let db = openReadOnly(url) else { throw CocoaError(.fileReadUnknown) }
        defer { sqlite3_close(db) }

        var stepTime: [Int: Date] = [:]
        try query(db, "SELECT idx, metadata FROM steps") { idx, blob in
            if let m = PB.parse(blob[...]), let c = PB.sub(m, 1) {
                let secs = PB.int(c, 1)
                if secs > 0 { stepTime[idx] = Date(timeIntervalSince1970: TimeInterval(secs)) }
            }
        }

        let session = url.deletingPathExtension().lastPathComponent
        let fallback = (try? url.resourceValues(forKeys: [.contentModificationDateKey]))?.contentModificationDate ?? Date()
        var out: [UsageRecord] = []
        try query(db, "SELECT idx, data FROM gen_metadata") { _, blob in
            guard let top = PB.parse(blob[...]), let gen = PB.sub(top, 1), let u = PB.sub(gen, 4) else { return }
            let input = PB.int(u, 2), output = PB.int(u, 3), cached = PB.int(u, 5)
            guard input + output + cached > 0 else { return }
            var stepIdx: Int?
            for kv in PB.all(gen, 20) where PB.string(kv, 1) == "last_step_index" {
                stepIdx = PB.string(kv, 2).flatMap { Int($0) }
            }
            out.append(UsageRecord(
                agent: .gemini,
                date: stepIdx.flatMap { stepTime[$0] } ?? fallback,
                model: PB.string(gen, 19) ?? "unknown",
                session: session,
                input: input, output: output, cacheRead: cached, cacheWrite: 0,
                reasoning: 0, dedupKey: nil))
        }
        return out
    }

    /// 실행 중인 대화(WAL 사용 중)는 일반 읽기 전용으로,
    /// 끝난 대화(-shm 없음)는 immutable 모드로 연다. 어느 쪽도 파일을 쓰지 않는다.
    private static func openReadOnly(_ url: URL) -> OpaquePointer? {
        var db: OpaquePointer?
        var rc = sqlite3_open_v2(url.path, &db, SQLITE_OPEN_READONLY, nil)
        if rc == SQLITE_OK {
            sqlite3_busy_timeout(db, 500)
            rc = sqlite3_exec(db, "SELECT 1 FROM gen_metadata LIMIT 1", nil, nil, nil)
            if rc == SQLITE_OK { return db }
        }
        sqlite3_close(db); db = nil
        // 잠겨 있을 때 immutable 로 열면 WAL의 최신 기록이 빠지므로 이번에는 실패로 둔다
        if rc & 0xff == SQLITE_BUSY || rc & 0xff == SQLITE_LOCKED { return nil }
        let uri = url.absoluteString + "?immutable=1"
        if sqlite3_open_v2(uri, &db, SQLITE_OPEN_READONLY | SQLITE_OPEN_URI, nil) == SQLITE_OK {
            return db
        }
        sqlite3_close(db)
        return nil
    }

    private static func query(_ db: OpaquePointer?, _ sql: String, _ row: (Int, [UInt8]) -> Void) throws {
        var stmt: OpaquePointer?
        var rc = sqlite3_prepare_v2(db, sql, -1, &stmt, nil)
        if rc == SQLITE_ERROR { return }   // 테이블이 없는 형식
        guard rc == SQLITE_OK else { throw CocoaError(.fileReadUnknown) }
        defer { sqlite3_finalize(stmt) }
        while true {
            rc = sqlite3_step(stmt)
            guard rc == SQLITE_ROW else { break }
            let idx = Int(sqlite3_column_int64(stmt, 0))
            let n = Int(sqlite3_column_bytes(stmt, 1))
            guard n > 0, let p = sqlite3_column_blob(stmt, 1) else { continue }
            row(idx, Array(UnsafeRawBufferPointer(start: p, count: n)))
        }
        guard rc == SQLITE_DONE else { throw CocoaError(.fileReadUnknown) }
    }
}
