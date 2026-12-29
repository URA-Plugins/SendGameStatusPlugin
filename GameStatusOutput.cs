using EventLoggerPlugin;
using Newtonsoft.Json;

namespace SendGameStatusPlugin;

/// <summary>
/// 回合帧写出：thisTurn.json 与 game{id}_turn{N}[_{k}].json。
/// 局包归档与跨插件采集在 <see cref="GamePack"/>。
/// </summary>
internal static class GameStatusOutput
{
    static readonly JsonSerializerSettings Settings = new()
    {
        NullValueHandling = NullValueHandling.Ignore
    };

    internal static readonly object WriteGate = new();

    // 同一 (charaId, turn) 的重复调用计数器；按 (charaId, turn) 复合 key 累计 N。
    // 进程内有效，不跨插件重载保留。
    static readonly Dictionary<(long charaId, int turn), int> TurnSequence = [];

    public static string PluginDataDirectory { get; private set; } = Path.Combine("PluginData", "SendGameStatusPlugin");

    public static void Configure(string pluginDataDirectory)
        => PluginDataDirectory = pluginDataDirectory;

    // 同剧本、同回合也可能属于另一局。只有当前育成的统计可以进入回合或终局数据。
    internal static EventLoggerRoundSnapshot RoundFor(int charaId)
    {
        var round = EventLogger.Current;
        return charaId > 0 && round.SingleModeCharaId == charaId ? round : EventLoggerRoundSnapshot.Empty;
    }

    public static void WriteScenarioData(object payload, int turn, int charaId)
    {
        if (charaId <= 0)
            return;

        GamePackBoundary.ObserveGame(charaId);
        lock (WriteGate)
        {
            Write(PluginDataDirectory, payload, turn, charaId);
        }
    }

    /// <summary>
    /// 终局帧专用输出：game{charaId}_finalScore.json，按育成 ID 区分不同局。
    /// 不写 thisTurn.json、不参与回合序号计数——终局帧不进决策链路。
    /// 帧内同时携带整局玩家动作（actions），与终局数据一次原子落盘。
    /// 局包在 finish 端点收口（见 <see cref="GamePack.PackGame"/>）。
    /// </summary>
    public static void WriteFinalScore(object payload, long charaId)
    {
        lock (WriteGate)
        {
            Directory.CreateDirectory(PluginDataDirectory);
            var json = JsonConvert.SerializeObject(payload, Formatting.Indented, Settings);
            WriteAtomically(Path.Combine(PluginDataDirectory, $"game{charaId}_finalScore.json"), json);
        }
    }

    internal static string FrameName(long charaId, int turn, int sequence)
        => sequence > 1 ? $"game{charaId}_turn{turn}_{sequence}.json" : $"game{charaId}_turn{turn}.json";

    static void Write(string directory, object payload, int turn, int charaId)
    {
        Directory.CreateDirectory(directory);
        string turnPath;
        do
        {
            turnPath = Path.Combine(directory, FrameName(charaId, turn, NextSequence(charaId, turn)));
        }
        while (File.Exists(turnPath));
        var currentTurnPath = Path.Combine(directory, "thisTurn.json");

        Exception? lastException = null;
        for (var tried = 0; tried < 10; tried++)
        {
            try
            {
                var json = JsonConvert.SerializeObject(payload, Formatting.Indented, Settings);
                WriteAtomically(turnPath, json);
                WriteAtomically(currentTurnPath, json);
                return;
            }
            catch (Exception ex)
            {
                lastException = ex;
                Thread.Sleep(500);
            }
        }

        throw new IOException($"写入 {currentTurnPath} 失败，已重试 10 次。", lastException);
    }

    /// <summary>
    /// 同一 (charaId, turn) 的下一次序号；首调返回 1。
    /// </summary>
    static int NextSequence(long charaId, int turn)
    {
        var key = (charaId, turn);
        var n = TurnSequence.TryGetValue(key, out var current) ? current + 1 : 1;
        TurnSequence[key] = n;
        return n;
    }

    static void WriteAtomically(string path, string contents)
    {
        var temporaryPath = path + ".tmp";
        File.WriteAllText(temporaryPath, contents);
        File.Move(temporaryPath, path, true);
    }
}
