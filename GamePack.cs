using System.IO.Compression;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Runtime.CompilerServices;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SendGameStatusPlugin;

/// <summary>
/// 局包归档：局边界收口、跨插件数据采集与打包。
/// 正常结束由 finish 端点触发（complete=true，包名 game{id}.zip）；
/// 切局 / 启动遗留打不完整包（game{id}_part.zip）。包内除回合帧、终局帧、
/// ai-decision 外，还收录 EventLogger 的单局事件快照与
/// SkillTipsResponseAnalyzer 的技能建议交接文件。
/// </summary>
internal static class GamePack
{
    /// <summary>正常打完：finish 端点触发</summary>
    public const string ReasonNormalEnd = "normal_end";

    /// <summary>切局：观测到新的育成 ID，上一局被放弃</summary>
    public const string ReasonSwitched = "switched";

    /// <summary>启动遗留：上一进程留下的散帧，且当前活动局不是它</summary>
    public const string ReasonStale = "stale";

    static readonly JsonSerializerSettings Settings = new()
    {
        NullValueHandling = NullValueHandling.Ignore
    };

    public static bool EventLoggerAvailable { get; set; }

    static readonly Regex TurnFilePattern =
        new(@"^game(\d+)_turn(\d+)(?:_(\d+))?\.json$", RegexOptions.Compiled);

    /// <summary>SkillTips 交接目录（相对 URA 进程目录，与各插件一致）</summary>
    static string SkillTipsDirectory => Path.Combine("PluginData", "SkillTipsResponseAnalyzer");

    /// <summary>完整局包路径（finish 收口）</summary>
    public static string CompletePackPath(long charaId)
        => Path.Combine(GameStatusOutput.PluginDataDirectory, $"game{charaId}.zip");

    /// <summary>不完整局包路径（切局 / 启动遗留）</summary>
    public static string PartPackPath(long charaId)
        => Path.Combine(GameStatusOutput.PluginDataDirectory, $"game{charaId}_part.zip");

    /// <summary>旧版归档位置（records/game{id}.zip）：只读兼容，新包不再写这里</summary>
    static string LegacyGamePackPath(long charaId)
        => Path.Combine(GameStatusOutput.PluginDataDirectory, "records", $"game{charaId}.zip");

    public static bool HasCompletePack(long charaId)
    {
        var path = CompletePackPath(charaId);
        if (!File.Exists(path))
            return File.Exists(LegacyGamePackPath(charaId));

        // 老版本只在正常结束时归档，包中没有元数据。_part 文件不能阻止续玩写终局。
        using var archive = ZipFile.OpenRead(path);
        return ReadMeta(archive, charaId)?.complete ?? true;
    }

    /// <summary>目录里「有回合帧、没完整包」的育成 ID（插件启动时登记遗留局用，不打包）</summary>
    public static IReadOnlyList<long> UnpackedGames()
    {
        lock (GameStatusOutput.WriteGate)
        {
            if (!Directory.Exists(GameStatusOutput.PluginDataDirectory))
                return [];

            var ids = new HashSet<long>();
            foreach (var path in Directory.EnumerateFiles(GameStatusOutput.PluginDataDirectory, "*.json"))
            {
                var match = TurnFilePattern.Match(Path.GetFileName(path));
                // 旧版 game0 帧可能来自不同育成，无法据此重建局包。
                if (match.Success && int.TryParse(match.Groups[1].Value, out var id) && id > 0)
                    ids.Add(id);
            }

            return ids.Where(id => !File.Exists(CompletePackPath(id))).OrderBy(id => id).ToList();
        }
    }

    /// <summary>包内跨插件数据的收录情况（只写进 pack.json，终局帧的 review 段不含）。</summary>
    public sealed class PackSections
    {
        /// <summary>是否收录 game{id}_events.json</summary>
        public bool events;
        /// <summary>是否收录 game{id}_skillplan.json</summary>
        public bool skillPlan;
        /// <summary>events 来源：EventLogger 的内存快照（CurrentRun/LastRun）。</summary>
        public string? eventsSource;
    }

    /// <summary>
    /// 局级摘要：正常写进终局帧的 review 段，也作为局包内 game{id}_pack.json 的内容（不单独落盘）。
    /// </summary>
    public sealed class ReviewMeta
    {
        public int schema = 1;
        /// <summary>本局育成 ID，供合并旧包时校验同一局</summary>
        [JsonProperty(Required = Required.Always)]
        public long charaId;
        /// <summary>本局是否正常打完；false = 切局 / 启动遗留收口的不完整局</summary>
        [JsonProperty(Required = Required.Always)]
        public bool complete;
        /// <summary>打包来源：normal_end / switched / stale</summary>
        public string? reason;
        /// <summary>包内是否含终局帧</summary>
        public bool hasFinalFrame;
        /// <summary>是否由旧的不完整包合并重建（仅包内 pack.json 有，终局帧 review 里省略）</summary>
        public bool? merged;
        public int startTurn;
        public int endTurn;
        public bool midEntry;
        public int frameCount;
        /// <summary>包内条目总数（回合帧 + 终局帧 + ai-decision + events + skillplan，不含 pack.json，仅 pack.json 有）</summary>
        public int? entryCount;
        public int[] missingTurns = [];
        public long firstCapturedAt;
        public long lastCapturedAt;
        /// <summary>打包时刻（Unix 毫秒，仅 pack.json 有）</summary>
        public long? packedAt;
        public List<Dictionary<string, object>> loads = [];
        public string pluginVersion = "";
        public object? ai;
        /// <summary>跨插件数据收录情况（仅 pack.json 有）</summary>
        public PackSections? sections;
    }

    /// <summary>终局帧路径（与帧同目录，扁平）</summary>
    public static string FinalScorePath(long charaId)
        => Path.Combine(GameStatusOutput.PluginDataDirectory, $"game{charaId}_finalScore.json");

    /// <summary>AI 侧局终标记路径（与帧同目录，扁平）</summary>
    static string AiDecisionPath(long charaId)
        => Path.Combine(GameStatusOutput.PluginDataDirectory, $"game{charaId}_ai-decision.json");

    /// <summary>本局回合帧（按 turn / 序号排序）</summary>
    static List<(int turn, int seq, string path, long mtime)> TurnFiles(long charaId)
    {
        var frames = new List<(int turn, int seq, string path, long mtime)>();
        if (!Directory.Exists(GameStatusOutput.PluginDataDirectory))
            return frames;
        foreach (var path in Directory.EnumerateFiles(GameStatusOutput.PluginDataDirectory, "*.json"))
        {
            var match = TurnFilePattern.Match(Path.GetFileName(path));
            if (!match.Success || long.Parse(match.Groups[1].Value) != charaId)
                continue;
            var turn = int.Parse(match.Groups[2].Value);
            var seq = match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 0;
            frames.Add((turn, seq, path, new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds()));
        }
        frames.Sort((a, b) => a.turn != b.turn ? a.turn.CompareTo(b.turn) : a.seq.CompareTo(b.seq));
        return frames;
    }

    /// <summary>读帧内 baseGame.isFullGame；解析失败按整局处理（不误标中途载入）</summary>
    static bool ReadIsFullGame(string path)
    {
        try
        {
            var root = JObject.Parse(File.ReadAllText(path));
            return root["baseGame"]?["isFullGame"]?.Value<bool>() ?? true;
        }
        catch (Exception)
        {
            return true;
        }
    }

    static string PluginVersion()
    {
        var assembly = typeof(GamePack).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? assembly.GetName().Version?.ToString()
                      ?? "";
        // 只留版本号：InformationalVersion 形如 2026.11.15+提交号，加号后的部分不进 review。
        var plus = version.IndexOf('+');
        return plus >= 0 ? version[..plus] : version;
    }

    /// <summary>
    /// 枚举本局回合帧并按目录派生局级摘要。
    /// complete / reason 由调用方按局边界给定；没有回合帧时用 finalTurn 兜底。
    /// </summary>
    public static ReviewMeta BuildReview(
        long charaId,
        int finalTurn,
        IEnumerable<(int turn, long at)> loads,
        bool complete,
        string reason)
    {
        var frames = TurnFiles(charaId);
        var review = new ReviewMeta
        {
            charaId = charaId,
            complete = complete,
            reason = reason,
            hasFinalFrame = File.Exists(FinalScorePath(charaId)),
            pluginVersion = PluginVersion(),
            loads = [],
        };
        foreach (var (turn, at) in loads)
            review.loads.Add(new Dictionary<string, object> { ["turn"] = turn, ["at"] = at });

        if (frames.Count == 0)
        {
            review.startTurn = finalTurn;
            review.endTurn = finalTurn;
            review.midEntry = true;
            return review;
        }

        SetCoverage(review, frames.Select(frame => frame.turn));
        review.midEntry = review.startTurn > 0 || !ReadIsFullGame(frames[0].path);
        review.firstCapturedAt = frames.Min(frame => frame.mtime);
        review.lastCapturedAt = frames.Max(frame => frame.mtime);
        var aiPath = AiDecisionPath(charaId);
        if (File.Exists(aiPath))
        {
            try
            {
                var ai = JObject.Parse(File.ReadAllText(aiPath));
                review.ai = new Dictionary<string, object?>
                {
                    ["present"] = true,
                    ["turn"] = ai.Value<int?>("turn"),
                    ["firstTurn"] = ai.Value<int?>("firstTurn"),
                    ["lastTurn"] = ai.Value<int?>("lastTurn"),
                    ["expected"] = ai.Value<double?>("expected"),
                    ["rank"] = ai.Value<string>("rank"),
                    ["writtenAt"] = ai.Value<long?>("writtenAt"),
                };
            }
            catch (Exception)
            {
                review.ai = new Dictionary<string, object?> { ["present"] = false };
            }
        }
        return review;
    }

    static void SetCoverage(ReviewMeta review, IEnumerable<int> frameTurns)
    {
        var frames = frameTurns.ToArray();
        if (frames.Length == 0)
            return;
        review.startTurn = frames.Min();
        review.endTurn = frames.Max();
        review.frameCount = frames.Length;
        review.missingTurns = Enumerable.Range(review.startTurn, review.endTurn - review.startTurn + 1)
            .Except(frames).Take(200).ToArray();
    }

    /// <summary>正常结束写完整包。切局和启动遗留写分段包，后续可继续合并。</summary>
    public static bool PackGame(long charaId, bool complete, string reason,
        IEnumerable<(int turn, long at)> loads, int finalTurn = 0)
    {
        if (charaId <= 0)
            return false;

        lock (GameStatusOutput.WriteGate)
        {
            try
            {
                return WritePack(charaId, complete, reason, loads, finalTurn);
            }
            catch (Exception error)
            {
                LogFailure(charaId, error);
                return false;
            }
        }
    }

    static bool WritePack(long charaId, bool complete, string reason,
        IEnumerable<(int turn, long at)> loads, int finalTurn)
    {
        var fullPath = CompletePackPath(charaId);
        var partPath = PartPackPath(charaId);
        if (HasCompletePack(charaId))
            return false;

        var target = complete ? fullPath : partPath;
        var entries = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var cleanup = new Dictionary<string, byte[]>();
        var review = BuildReview(charaId, finalTurn, loads, complete, reason);
        var metaName = $"game{charaId}_pack.json";
        var eventsName = $"game{charaId}_events.json";
        var skillName = $"game{charaId}_skillplan.json";
        var finalPath = FinalScorePath(charaId);
        var aiPath = AiDecisionPath(charaId);

        // 老版本可能在 .zip 中标记 complete=false。正常结束时将它与 _part 一起收录。
        foreach (var path in new[] { fullPath, partPath })
        {
            if (!File.Exists(path))
                continue;
            if (!complete && path == fullPath)
                return false;

            var bytes = File.ReadAllBytes(path);
            using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            var old = ReadMeta(archive, charaId);
            if (old is not { complete: false })
                throw new InvalidDataException($"无法确认待合并的局包 {path} 属于育成 {charaId} 且未完成。");

            review.merged = true;
            review.loads.InsertRange(0, old.loads);
            if (old.firstCapturedAt > 0 && (review.firstCapturedAt == 0 || old.firstCapturedAt < review.firstCapturedAt))
            {
                review.firstCapturedAt = old.firstCapturedAt;
                review.midEntry = old.midEntry;
            }
            review.lastCapturedAt = Math.Max(review.lastCapturedAt, old.lastCapturedAt);
            review.ai ??= old.ai;
            foreach (var entry in archive.Entries)
            {
                if (entry.FullName.Equals(metaName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!entry.FullName.StartsWith($"game{charaId}_", StringComparison.Ordinal)
                    || Path.GetFileName(entry.FullName) != entry.FullName)
                    throw new InvalidDataException($"局包 {path} 中的条目不属于本局：{entry.FullName}");
                entries.Add(entry.FullName, ReadEntry(entry));
            }
            if (path != target)
                cleanup.Add(path, bytes);
        }

        // 同一回合在重启后可能重新从 1 编号。保留旧帧，新帧按时间顺序继续编号。
        var lastSequence = new Dictionary<int, int>();
        foreach (var name in entries.Keys)
        {
            var match = TurnFilePattern.Match(name);
            if (!match.Success)
                continue;
            int turn = int.Parse(match.Groups[2].Value);
            int seq = match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 1;
            lastSequence[turn] = Math.Max(seq, lastSequence.GetValueOrDefault(turn));
        }

        foreach (var frame in TurnFiles(charaId))
        {
            var data = File.ReadAllBytes(frame.path);
            var seq = Math.Max(Math.Max(1, frame.seq), checked(lastSequence.GetValueOrDefault(frame.turn) + 1));
            var name = GameStatusOutput.FrameName(charaId, frame.turn, seq);
            entries.Add(name, data);
            lastSequence[frame.turn] = seq;
            cleanup.Add(frame.path, data);
        }

        // 每局只有一份的文件以最新内容为准。清理清单只记录本次实际读入的原件。
        if (File.Exists(finalPath))
            entries[Path.GetFileName(finalPath)] = File.ReadAllBytes(finalPath);
        if (File.Exists(aiPath))
            entries[Path.GetFileName(aiPath)] = cleanup[aiPath] = File.ReadAllBytes(aiPath);
        if (EventLoggerAvailable && ReadEvents(charaId) is { } events)
            entries[eventsName] = events;

        var skillPath = Path.Combine(SkillTipsDirectory, $"game{charaId}.json");
        if (File.Exists(skillPath))
        {
            var plan = File.ReadAllBytes(skillPath);
            using var reader = new StreamReader(new MemoryStream(plan));
            if (JObject.Parse(reader.ReadToEnd()).Value<long?>("charaId") == charaId)
                entries[skillName] = cleanup[skillPath] = plan;
        }

        if (entries.Count == 0)
            return false;
        review.merged ??= false;
        review.hasFinalFrame = entries.ContainsKey(Path.GetFileName(finalPath));
        review.entryCount = entries.Count;
        review.packedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        review.sections = new PackSections
        {
            events = entries.ContainsKey(eventsName),
            eventsSource = entries.ContainsKey(eventsName) ? "EventLogger.CurrentRun/LastRun" : null,
            skillPlan = entries.ContainsKey(skillName)
        };
        SetCoverage(review, entries.Keys.Select(name => TurnFilePattern.Match(name))
            .Where(match => match.Success).Select(match => int.Parse(match.Groups[2].Value)));
        entries.Add(metaName, JsonBytes(review));

        Directory.CreateDirectory(GameStatusOutput.PluginDataDirectory);
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            using (var archive = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                foreach (var (name, bytes) in entries)
                {
                    using var output = archive.CreateEntry(name, CompressionLevel.Optimal).Open();
                    output.Write(bytes);
                }
            }
            using (var archive = ZipFile.OpenRead(temporary))
            {
                foreach (var (name, bytes) in entries)
                    if (archive.GetEntry(name) is not { } entry || !ReadEntry(entry).AsSpan().SequenceEqual(bytes))
                        throw new InvalidDataException($"局包校验失败：{name}");
            }
            File.Move(temporary, target, true);
        }
        finally
        {
            File.Delete(temporary);
        }

        foreach (var (path, data) in cleanup)
        {
            try
            {
                if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(data))
                    File.Delete(path);
            }
            catch (Exception error)
            {
                LogFailure(charaId, error);
            }
        }
        return true;
    }

    static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    static ReviewMeta? ReadMeta(ZipArchive archive, long charaId)
    {
        var entry = archive.GetEntry($"game{charaId}_pack.json");
        if (entry is null)
            return null;
        using var reader = new StreamReader(entry.Open());
        var meta = JsonConvert.DeserializeObject<ReviewMeta>(reader.ReadToEnd());
        if (meta is null || meta.charaId != charaId)
            throw new InvalidDataException($"局包元数据与育成 {charaId} 不匹配。");
        return meta;
    }

    static byte[] JsonBytes(object data)
        => Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(data, Formatting.Indented, Settings));

    // EventLogger 是可选插件，只有加载它时才解析跨程序集的类型。
    // 事件快照取自 EventLogger 内存（当前局或上一局），不依赖其落盘文件。
    [MethodImpl(MethodImplOptions.NoInlining)]
    static byte[]? ReadEvents(long charaId)
    {
        var run = EventLoggerPlugin.EventLogger.GetCardEventRun(checked((int)charaId));
        return run is null ? null : JsonBytes(run);
    }

    static void LogFailure(long charaId, Exception error)
    {
        try
        {
            Directory.CreateDirectory(GameStatusOutput.PluginDataDirectory);
            File.AppendAllText(Path.Combine(GameStatusOutput.PluginDataDirectory, "pack_failures.log"),
                $"{DateTimeOffset.UtcNow:O}\t{charaId}\t{error}\n");
        }
        catch (Exception logError)
        {
            System.Diagnostics.Trace.TraceError($"育成 {charaId} 局包错误：{error}，日志写入失败：{logError}");
        }
    }
}
