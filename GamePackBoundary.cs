namespace SendGameStatusPlugin;

/// <summary>
/// 局边界收口：切局与启动遗留走不完整包（game{id}_part.zip）；正常结束由 finish 端点触发完整包。
/// 判定只看「局数（single_mode_chara_id）是否变化」：
/// - 同一局再次出现 → 继续录，不打包；
/// - 观测到不同的局 → 上一局打成不完整包（switched），并兜底扫描上一进程遗留的局（stale）；
/// - 插件启动时只登记遗留局、不打包；首个活动局若就是遗留局，视为继续录。
/// 退出 / 插件卸载不打包：URA 重启后继续同一局是常见操作，提前定死会丢掉完整包。
/// </summary>
internal static class GamePackBoundary
{
    static readonly object Gate = new();

    // 启动时目录里「有回合帧、没完整包」的局；一旦确认不是活动局就收口。
    static readonly HashSet<long> LegacyGames = [];

    // 当前正在写的局；0 表示尚未观测到（刚启动 / 刚重载）。
    static long activeGameId;

    /// <summary>插件初始化：登记遗留局，不打包（等确定活动局再收口）</summary>
    public static void Initialize()
    {
        lock (Gate)
        {
            activeGameId = 0;
            LegacyGames.Clear();
            foreach (var charaId in GamePack.UnpackedGames())
                LegacyGames.Add(charaId);
        }
    }

    /// <summary>
    /// 观测到一局的响应（任意带 single_mode_chara_id 的响应、或任一回合帧）。
    /// 必须在 ActionLog / LoadLog 的 ObserveGame 之前调用：那里会清掉上一局的读档时间线。
    /// </summary>
    public static void ObserveGame(long charaId)
    {
        if (charaId <= 0)
            return;

        long previous = 0;
        var previousLoads = new List<(int turn, long at)>();
        List<long>? sweep = null;

        lock (Gate)
        {
            if (activeGameId == charaId)
                return;

            if (activeGameId != 0)
            {
                // 切局：上一局的读档时间线还没被清空，先取快照再收口。
                previous = activeGameId;
                previousLoads = LoadLog.Snapshot(previous);
                activeGameId = charaId;
                LegacyGames.Remove(charaId);
                sweep = [.. LegacyGames];
                LegacyGames.Clear();
            }
            else
            {
                activeGameId = charaId;
                if (LegacyGames.Remove(charaId))
                    return; // 局数不变：这是上一进程没打完的同一局，继续录。

                // 局数改变（活动局不在遗留集合里）：兜底扫描遗留局。
                sweep = [.. LegacyGames];
                LegacyGames.Clear();
            }
        }

        if (previous != 0)
            CloseGame(previous, GamePack.ReasonSwitched, previousLoads);

        if (sweep is null)
            return;
        foreach (var charaId_ in sweep)
            CloseGame(charaId_, GamePack.ReasonStale, LoadLog.Snapshot(charaId_));
    }

    static void CloseGame(long charaId, string reason, IEnumerable<(int turn, long at)> loads)
        => GamePack.PackGame(charaId, complete: false, reason, loads);
}
