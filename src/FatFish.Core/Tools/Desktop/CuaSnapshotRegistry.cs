namespace FatFish.Core.Tools.Desktop;

/// <summary>
/// cua_snapshot 的「ref → 坐标」缓存（最近一次快照）。
///
/// <para>
/// 2026-12-15 从 dsh-computer-use-mcp / Open Computer Use 那里学来的模式：
/// snapshot 返回带编号的控件树，之后按 <c>ref</c> 点 —— 比像素坐标稳。
/// 但这里只缓存**最近一次**快照（不动磁盘、不跨进程）：
/// 快照里每个节点本来就带 <c>center</c> 坐标，缓存丢了也能直接用 x/y 点。
/// </para>
/// </summary>
internal static class CuaSnapshotRegistry
{
    private static readonly object Gate = new();

    private static string _lastId = string.Empty;

    private static Dictionary<string, (int X, int Y, string Desc)> _elements =
        new(StringComparer.OrdinalIgnoreCase);

    public static string LastSnapshotId
    {
        get
        {
            lock (Gate)
                return _lastId;
        }
    }

    public static string Store(Dictionary<string, (int X, int Y, string Desc)> map)
    {
        lock (Gate)
        {
            _lastId = "snap_" + DateTime.Now.ToString("HHmmssfff");
            _elements = new Dictionary<string, (int, int, string)>(map, StringComparer.OrdinalIgnoreCase);
            return _lastId;
        }
    }

    public static bool TryResolve(
        string? snapshotId, string reference,
        out int x, out int y, out string desc, out string error)
    {
        x = 0;
        y = 0;
        desc = string.Empty;
        error = string.Empty;

        var key = reference.Trim();

        if (!key.StartsWith('#'))
            key = "#" + key;

        lock (Gate)
        {
            if (!string.IsNullOrEmpty(snapshotId)
                && !string.Equals(snapshotId, _lastId, StringComparison.OrdinalIgnoreCase))
            {
                error = $"找不到快照 {snapshotId}：只缓存最近一次（当前是 {(_lastId.Length == 0 ? "无" : _lastId)}）。"
                        + "重新 cua_snapshot，或者直接用快照里的 center 坐标点。";
                return false;
            }

            if (_lastId.Length == 0)
            {
                error = "还没有快照：先 cua_snapshot 拿到 ref。#N";
                return false;
            }

            if (!_elements.TryGetValue(key, out var e))
            {
                error = $"快照 {_lastId} 里没有 {key}（可能已截断，或快照太旧被覆盖了）：重新 cua_snapshot。";
                return false;
            }

            x = e.X;
            y = e.Y;
            desc = e.Desc;
            return true;
        }
    }
}
