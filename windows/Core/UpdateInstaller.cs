using System.IO.Compression;
using System.Security.Cryptography;

namespace AgentUsage.Core;

/// <summary>화면에 그대로 보여 줄 수 있는 짧은 메시지를 담은 업데이트 오류</summary>
public sealed class UpdateException(string message) : Exception(message);

/// <summary>
/// 새 버전 받기·교체. 실행 중인 단일 파일 exe는 자기 파일을 바꾸면 안 되므로(나중에 읽는 부분이 깨짐)
/// 1) 임시 폴더에 받아 확인하고 2) 거기 있는 새 exe를 --install 로 띄운 뒤 종료하면
/// 3) 새 exe가 원래 폴더의 파일을 교체하고 다시 실행한다.
/// </summary>
public static class UpdateInstaller
{
    public const string AppExe = "AgentUsage.exe";
    static readonly string[] Files = { AppExe, "agent-usage-statusline.exe" };
    const string WorkPrefix = "AgentUsage-update-";
    const string OldSuffix = ".old";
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
    /// 새 파일로 교체한다. 기존 파일은 .old 로 바꿔 두고(실행 중인 exe도 이름은 바꿀 수 있음),
    /// 하나라도 실패하면 모두 원래대로 되돌린다.
    /// </summary>
    public static void Replace(string from, string to)
    {
        foreach (var name in Files)
            if (!File.Exists(Path.Combine(from, name))) throw new FileNotFoundException(name);

        var moved = new List<string>();
        var placed = new List<string>();
        try
        {
            foreach (var name in Files)
            {
                var target = Path.Combine(to, name);
                if (File.Exists(target))
                {
                    Retry(() => File.Move(target, target + OldSuffix, true));
                    moved.Add(target);
                }
                placed.Add(target);
                Retry(() => File.Copy(Path.Combine(from, name), target, true));
            }
        }
        catch
        {
            foreach (var t in placed) try { File.Delete(t); } catch { }
            foreach (var t in moved) try { Retry(() => File.Move(t + OldSuffix, t, true)); } catch { }
            throw;
        }
    }

    /// <summary>지난 업데이트가 남긴 .old 파일과 임시 폴더를 지운다 (아직 쓰는 중이면 잠시 뒤 다시 시도)</summary>
    public static async Task CleanupAsync(string appDir)
    {
        for (var i = 0; i < 10; i++)
        {
            var left = false;
            foreach (var name in Files)
            {
                var old = Path.Combine(appDir, name + OldSuffix);
                try { File.Delete(old); } catch { left = true; }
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
