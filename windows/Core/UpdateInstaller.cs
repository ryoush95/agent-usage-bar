using System.IO.Compression;
using System.Security.Cryptography;

namespace AgentUsage.Core;

/// <summary>화면에 그대로 보여 줄 수 있는 짧은 메시지를 담은 업데이트 오류</summary>
public sealed class UpdateException(string message) : Exception(message);

/// <summary>
/// 새 버전 받기·교체. 실행 중인 단일 파일 exe는 자기 파일을 바꾸면 안 되므로(나중에 읽는 부분이 깨짐)
/// 1) 임시 폴더에 받아 확인하고 2) 거기 있는 새 exe를 --install 로 띄운 뒤 종료하면
/// 3) 새 exe가 원래 폴더의 파일을 교체하고 다시 실행한다. 4) 정상 실행이 확인되지 않으면 이전 버전으로 되돌린다.
/// </summary>
public static class UpdateInstaller
{
    public const string AppExe = "AgentUsage.exe";
    static readonly string[] Files = { AppExe, "agent-usage-statusline.exe" };
    const string WorkPrefix = "AgentUsage-update-";
    const string OldSuffix = ".old", NewSuffix = ".new";
    static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    /// <summary>받기 전에 앱 폴더에 쓸 수 있는지 먼저 확인한다 (Program Files 등)</summary>
    public static void EnsureWritable(string dir)
    {
        var probe = Path.Combine(dir, $".agentusage-{Guid.NewGuid():N}.tmp");
        try { File.WriteAllText(probe, ""); File.Delete(probe); }
        catch { throw new UpdateException("앱 폴더 쓰기 권한 없음"); }
    }

    /// <summary>zip을 받아 SHA-256을 확인하고 임시 폴더에 푼다. 푼 폴더를 돌려준다</summary>
    public static async Task<string> DownloadAsync(HttpClient http, string url, string digest, IProgress<int>? progress)
    {
        var work = Path.Combine(Path.GetTempPath(), WorkPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var zip = Path.Combine(work, "update.zip");
            using (var cts = new CancellationTokenSource(StallTimeout))
            using (var res = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
            {
                res.EnsureSuccessStatusCode();
                var total = res.Content.Headers.ContentLength ?? 0;
                await using var src = await res.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                await using var dst = File.Create(zip);
                var buf = new byte[128 * 1024];
                long done = 0;
                int n, last = -1;
                while ((n = await src.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
                {
                    cts.CancelAfter(StallTimeout);   // 전체 시간이 아니라 멈춰 있는 시간만 제한
                    await dst.WriteAsync(buf.AsMemory(0, n), cts.Token).ConfigureAwait(false);
                    done += n;
                    var pct = total > 0 ? (int)(done * 100 / total) : 0;
                    if (pct != last) progress?.Report(last = pct);
                }
            }

            string actual;
            await using (var f = File.OpenRead(zip))
                actual = "sha256:" + Convert.ToHexString(await SHA256.HashDataAsync(f).ConfigureAwait(false));
            if (!actual.Equals(digest, StringComparison.OrdinalIgnoreCase))
                throw new UpdateException("받은 파일이 올바르지 않음");

            using (var archive = ZipFile.OpenRead(zip))
                foreach (var name in Files)
                    (archive.GetEntry(name) ?? throw new UpdateException("받은 파일이 올바르지 않음"))
                        .ExtractToFile(Path.Combine(work, name));
            File.Delete(zip);
            return work;
        }
        catch
        {
            TryDeleteDir(work);
            throw;
        }
    }

    /// <summary>
    /// 새 파일로 교체한다. 먼저 .new 로 모두 복사해 두고 이름만 바꾸므로 반쯤 복사된 파일이 남지 않는다.
    /// 기존 파일은 .old 로 남겨 두며(실행 중인 exe도 이름은 바꿀 수 있음), 실패하면 되돌린다.
    /// </summary>
    public static void Replace(string from, string to)
    {
        // 지난 업데이트가 남긴 .old 를 먼저 치운다. 남아 있으면 되돌릴 때 더 오래된 버전이 살아난다
        foreach (var name in Files)
            if (File.Exists(Path.Combine(to, name))) Retry(() => File.Delete(Path.Combine(to, name + OldSuffix)));
        try
        {
            foreach (var name in Files)
                Retry(() => File.Copy(Path.Combine(from, name), Path.Combine(to, name + NewSuffix), true));
            foreach (var name in Files)
            {
                var target = Path.Combine(to, name);
                if (File.Exists(target)) Retry(() => File.Move(target, target + OldSuffix, true));
                Retry(() => File.Move(target + NewSuffix, target, true));
            }
        }
        catch
        {
            foreach (var name in Files) try { File.Delete(Path.Combine(to, name + NewSuffix)); } catch { }
            Rollback(to);
            throw;
        }
    }

    /// <summary>.old 로 남겨 둔 이전 버전을 되돌린다. 실패한 파일의 .old 는 지우지 않고 그대로 둔다</summary>
    public static bool Rollback(string dir)
    {
        var ok = true;
        foreach (var name in Files)
        {
            var target = Path.Combine(dir, name);
            if (!File.Exists(target + OldSuffix)) continue;
            try { Retry(() => File.Move(target + OldSuffix, target, true)); } catch { ok = false; }
        }
        return ok;
    }

    /// <summary>되돌리지 못한 백업이 남아 있는지</summary>
    public static bool HasBackup(string dir) => Files.Any(n => File.Exists(Path.Combine(dir, n + OldSuffix)));

    /// <summary>새 버전의 정상 실행을 확인한 설치 과정만 부른다. 아직 쓰는 중이라 못 지운 파일은 다음 업데이트 때 지운다</summary>
    public static void DeleteBackup(string dir)
    {
        foreach (var name in Files)
            try { Retry(() => File.Delete(Path.Combine(dir, name + OldSuffix))); } catch { }
    }

    /// <summary>
    /// 앱을 켤 때: 되돌리기에 실패해 없어진 파일은 .old 에서 살리고, 지난 업데이트의 임시 폴더를 지운다.
    /// .old 는 여기서 지우지 않는다 (되돌리는 데 필요할 수 있음).
    /// </summary>
    public static async Task CleanupAsync(string appDir)
    {
        for (var i = 0; i < 20; i++)   // 설치 과정이 아직 임시 폴더에서 실행 중일 수 있다
        {
            var left = false;
            foreach (var name in Files)
            {
                var target = Path.Combine(appDir, name);
                try { if (!File.Exists(target) && File.Exists(target + OldSuffix)) File.Move(target + OldSuffix, target); }
                catch { left = true; }
            }
            try
            {
                foreach (var d in Directory.GetDirectories(Path.GetTempPath(), WorkPrefix + "*"))
                    if (!TryDeleteDir(d)) left = true;
            }
            catch { }
            if (!left) return;
            await Task.Delay(1000).ConfigureAwait(false);
        }
    }

    static bool TryDeleteDir(string dir)
    {
        try { Directory.Delete(dir, true); return true; } catch { return false; }
    }

    /// <summary>백신 검사 등으로 잠깐 잠긴 파일을 위해 몇 번 다시 시도한다</summary>
    static void Retry(Action action)
    {
        for (var i = 0; ; i++)
        {
            try { action(); return; }
            catch (Exception e) when (i < 10 && (e is IOException or UnauthorizedAccessException)) { Thread.Sleep(300); }
        }
    }
}
