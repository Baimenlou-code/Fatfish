using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace FatFish.App;

/// <summary>
/// 从 Edge / Chrome 的 localStorage 里捞出 platform.deepseek.com 的 <c>userToken</c>。
/// </summary>
/// <remarks>
/// ★ 为什么要走这条路：用量取数认的是**控制台登录态**，而它不在 cookie 里、也不在 .env 里，
///   只存在浏览器 localStorage（Chromium 系列是明文 LevelDB，不加密、不涉 Keychain）。
///   用户点一下按钮就能取到，比「自己开 F12 复制」少踩坑。
///
/// ★ 为什么只取「键后第一段 token 形态的串」而不是全库扫：
///   同一份 leveldb 里有**所有站点**的 localStorage。把窗口附近的碎片挨个拿去打 API，
///   等于把无关站点的凭据往外发（这条是被审查员驳回过一次换来的）。
///   实测：值区首字节是编码标志（0x00=UTF-16 / 0x01=Latin-1），值外面可能还包着引号，
///   所以从 0/1/2 三个起点各试一次、每段只看前 200 字符里的**第一段**。
///
/// ★ 不在这里做网络验证：这里只负责"找出候选"，有效性由
///   <see cref="FatFish.Core.Net.PlatformUsageService.ValidateAsync"/> 逐条确认 ——
///   猜出来的串在真实接口上必然露馅（40003），而那样不会误存任何东西。
/// </remarks>
internal static class PlatformTokenSource
{
    private static readonly Regex TokenRun = new(@"[A-Za-z0-9\-_.]{20,512}", RegexOptions.Compiled);

    /// <summary>已知的 Chromium 系浏览器用户数据目录。</summary>
    private static IEnumerable<string> BrowserRoots()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        yield return Path.Combine(local, "Microsoft", "Edge", "User Data");
        yield return Path.Combine(local, "Google", "Chrome", "User Data");
        yield return Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data");
    }

    /// <summary>
    /// 列出候选 token（最多 10 条），<paramref name="detail"/> 说明扫了哪些地方。
    /// </summary>
    public static IReadOnlyList<string> Candidates(out string detail)
    {
        var found = new List<string>();
        var notes = new List<string>();

        foreach (var root in BrowserRoots())
        {
            if (!Directory.Exists(root))
                continue;

            foreach (var profile in SafeDirs(root))
            {
                var name = Path.GetFileName(profile);

                // 只看真实配置目录；Guest Profile / System Profile 里不会有登录态
                if (!name.Equals("Default", StringComparison.OrdinalIgnoreCase)
                    && !Regex.IsMatch(name, @"^Profile \d+$"))
                    continue;

                var leveldb = Path.Combine(profile, "Local Storage", "leveldb");

                if (!Directory.Exists(leveldb))
                    continue;

                var hit = 0;

                foreach (var file in SafeFiles(leveldb))
                {
                    var ext = Path.GetExtension(file);

                    if (!ext.Equals(".ldb", StringComparison.OrdinalIgnoreCase)
                        && !ext.Equals(".log", StringComparison.OrdinalIgnoreCase))
                        continue;

                    byte[] blob;

                    try
                    {
                        blob = File.ReadAllBytes(file);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // 浏览器正在写、文件被占用是常态：跳过，不影响其它文件
                        continue;
                    }

                    var idx = IndexOf(blob, "userToken");

                    while (idx >= 0)
                    {
                        foreach (var candidate in FromKeyTail(blob, idx))
                        {
                            if (found.Contains(candidate))
                                continue;

                            found.Add(candidate);
                            hit++;
                        }

                        // 找下一个「userToken」；同一个文件里可能有多份快照（compaction 留下的）
                        idx = IndexOf(blob, "userToken", idx + 9);
                    }
                }

                if (hit > 0)
                    notes.Add(name + " ×" + hit);
            }
        }

        detail = found.Count == 0
            ? "没在 Edge / Chrome 里找到 userToken（可能从没用浏览器登录过，或登录态在别的浏览器里）"
            : "来源：" + string.Join("，", notes);

        return found.Take(10).ToList();
    }

    /// <summary>从 <c>userToken</c> 之后的值区里取出第一段 token 形态的串。</summary>
    private static IEnumerable<string> FromKeyTail(byte[] blob, int keyIndex)
    {
        var start = keyIndex + "userToken".Length;
        var len = Math.Min(900, blob.Length - start);

        if (len <= 0)
            yield break;

        var tail = new byte[len];
        Buffer.BlockCopy(blob, start, tail, 0, len);

        for (var skip = 0; skip < 3; skip++)
        {
            if (skip >= tail.Length)
                continue;

            foreach (var enc in new[] { Encoding.Latin1, Encoding.Unicode })
            {
                string text;

                try
                {
                    text = enc.GetString(tail, skip, tail.Length - skip);
                }
                catch (ArgumentException)
                {
                    continue;
                }

                if (text.Length > 200)
                    text = text[..200];

                var m = TokenRun.Match(text);

                if (!m.Success)
                    continue;

                var token = m.Value;

                if (!token.Any(char.IsDigit) || !token.Any(char.IsLetter))
                    continue;

                yield return token;
            }
        }
    }

    private static int IndexOf(byte[] haystack, string needle, int from = 0)
    {
        var pattern = Encoding.ASCII.GetBytes(needle);

        for (var i = Math.Max(0, from); i <= haystack.Length - pattern.Length; i++)
        {
            var ok = true;

            for (var j = 0; j < pattern.Length; j++)
            {
                if (haystack[i + j] != pattern[j])
                {
                    ok = false;
                    break;
                }
            }

            if (ok)
                return i;
        }

        return -1;
    }

    private static IEnumerable<string> SafeDirs(string path)
    {
        try
        {
            return Directory.EnumerateDirectories(path).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static IEnumerable<string> SafeFiles(string path)
    {
        try
        {
            return Directory.EnumerateFiles(path).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
