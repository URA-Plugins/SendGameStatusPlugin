using Gallop;
using UmamusumeResponseAnalyzer.Plugin;

namespace SendGameStatusPlugin;

public partial class SendGameStatusPlugin : IPlugin
{
    IPluginContext? pluginContext;

    const string RamenCommandEndpointRegex =
        "^/umamusume/single_mode_ramen/(?:change_short_cut|exec_command|finish_claw_crane|gain_skills|race_end|race_entry|race_out|ramen_live|select_region|tasting|uraf_effect_apply)$";

    const string RamenLoadEndpoint = "/umamusume/single_mode_ramen/load";

    const string RamenCheckEventEndpoint = "/umamusume/single_mode_ramen/check_event";

    // 骏大祭：change_short_cut、finish_claw_crane 不带 home_info，无法构造 base 段，故不注册。
    // fusion_advice 没有育成身份与训练信息，等下一份完整响应。
    const string FestaCommandEndpointRegex =
        "^/umamusume/single_mode_festa/(?:attach_advice|check_event|check_point|continue|festa_live|gain_skills|race_entry|race_out)$";

    public void Initialize(IPluginContext context)
    {
        pluginContext = context;
        GameStatusOutput.Configure(Path.Combine("PluginData", "SendGameStatusPlugin"));
        // 上一进程遗留的散帧先只登记、不打包：等确定「活动局不是它」时才收口。
        GamePack.EventLoggerAvailable = context.IsPluginAvailable("EventLoggerPlugin");
        GamePackBoundary.Initialize();

        // Legend 维持原 priority=2 注册。
        context.Analyzers.Register<SingleModeLegendCheckEventResponse>(
            AnalyzerKind.Response,
            [EndpointPattern.Regex(
                "^/umamusume/single_mode_legend/(?:change_short_cut|check_event|cm_end|continue|exec_command|finish_claw_crane|gain_skills|legend_race_continue|legend_race_end|legend_race_entry|legend_race_out|legend_race_start|popularity_end|race_end|race_entry|race_out)$")],
            invocation => AnalyzeLegend(invocation.Payload),
            priority: 2);
        context.Analyzers.Register<SingleModeLegendLoadResponse>(
            AnalyzerKind.Response,
            [EndpointPattern.Exact("/umamusume/single_mode_legend/load")],
            invocation => AnalyzeLegendLoad(invocation.Payload),
            priority: 2);

        // 拉面杯：注册 3 种 response（Load / ExecCommand / CheckEvent），统一走中间类型 RamenResponse，再交给 AnalyzeRamen。
        RegisterAnalyzer<SingleModeRamenLoadResponse>(
            EndpointPattern.Exact(RamenLoadEndpoint),
            resp => AnalyzeRamen(RamenResponse.FromLoad(resp)));
        RegisterAnalyzer<SingleModeRamenExecCommandResponse>(
            EndpointPattern.Regex(RamenCommandEndpointRegex),
            resp => AnalyzeRamen(RamenResponse.FromExecCommand(resp)));
        RegisterAnalyzer<SingleModeRamenCheckEventResponse>(
            EndpointPattern.Exact(RamenCheckEventEndpoint),
            resp => AnalyzeRamen(RamenResponse.FromCheckEvent(resp)));

        // 骏大祭：4 种 response（Load / Start / ExecCommand / CheckEvent），
        // 统一走中间类型 FestaResponse，再交给 AnalyzeFesta。
        RegisterAnalyzer<SingleModeFestaLoadResponse>(
            EndpointPattern.Exact("/umamusume/single_mode_festa/load"),
            resp => AnalyzeFesta(FestaResponse.FromLoad(resp)));
        RegisterAnalyzer<SingleModeFestaStartResponse>(
            EndpointPattern.Exact("/umamusume/single_mode_festa/start"),
            resp => AnalyzeFesta(FestaResponse.FromStart(resp)));
        RegisterAnalyzer<SingleModeFestaExecCommandResponse>(
            EndpointPattern.Exact("/umamusume/single_mode_festa/exec_command"),
            resp => AnalyzeFesta(FestaResponse.FromExecCommand(resp)));
        RegisterAnalyzer<SingleModeFestaCheckEventResponse>(
            EndpointPattern.Regex(FestaCommandEndpointRegex),
            resp => AnalyzeFesta(FestaResponse.FromCheckEvent(resp)));

        // 终局帧：育成结束·点技能前单独写一份 game{charaId}_finalScore.json。用通用 response 类型 +
        // wildcard（同 SkillTipsResponseAnalyzer），全剧本共用；是否解析由 umaai 侧按
        // scenarioId 决定。终局帧不进决策链路，故独立于上面的回合快照注册。
        RegisterAnalyzer<SingleModeCheckEventResponse>(
            EndpointPattern.Wildcard("/umamusume/single_mode*/check_event"),
            resp => AnalyzeGameEnd(resp.data?.chara_info, resp.data?.unchecked_event_array));
        RegisterAnalyzer<SingleModeLoadResponse>(
            EndpointPattern.Wildcard("/umamusume/single_mode*/load"),
            resp => AnalyzeGameEnd(
                resp.data?.single_mode_load_common?.chara_info,
                resp.data?.single_mode_load_common?.unchecked_event_array,
                isLoad: true));

        // 开新局：切局最早能观测到的点，用来及时把上一局收口成不完整局包，
        // 不必等新局第一帧。通用 DTO 对剧本专属的 *_data_set 字段宽容（同 exec_command / continue）。
        RegisterAnalyzer<SingleModeStartResponse>(
            EndpointPattern.Wildcard("/umamusume/single_mode*/start"),
            ObserveStart);

        // 正常结束：finish 端点收口完整局包（game{id}.zip）。推迟到这里是为了等
        // SkillTips 的技能建议交接文件写完；EventLogger 的 finish 分析器（priority -1）
        // 也已先封存本局连续事件快照。
        RegisterAnalyzer<SingleModeFinishResponse>(
            EndpointPattern.Wildcard("/umamusume/single_mode*/finish"),
            AnalyzeFinish);

        // 事件选项数观察：请求侧没有选项数，只有响应侧的
        // unchecked_event_array[].event_contents_info.choice_array.Length 能区分
        // 「玩家选了第 0 项」与「仅一个选项、客户端自动确认」。
        // check_event / load 已由上面的 AnalyzeGameEnd 顺带观察；这里补两个通用注册，
        // 覆盖「指令 / 赛程之后弹出一串事件」的串首，wildcard 全剧本共用。
        // 各剧本 exec_command / continue 响应的 unchecked_event_array 层级一致，
        // 通用 DTO 对剧本专属的 *_data_set 字段宽容（formatter 对未知 key 直接 Skip）。
        // handler 只喂内存观察表：不写任何文件、不动 TurnSequence、不进决策链路。
        RegisterAnalyzer<SingleModeExecCommandResponse>(
            EndpointPattern.Wildcard("/umamusume/single_mode*/exec_command"),
            resp => ObserveEventChoices(resp.data?.unchecked_event_array));
        RegisterAnalyzer<SingleModeContinueResponse>(
            EndpointPattern.Wildcard("/umamusume/single_mode*/continue"),
            resp => ObserveEventChoices(resp.data?.unchecked_event_array));

        // 玩家动作采集：只在进程内累积，正常终局时随终局帧一次性落盘，不写中间文件。
        // 各剧本专属 Request 的 MessagePack 结构与通用类型一致（同名同类型的
        // xxx_request_common），故用通用类型 + wildcard 全剧本共用（同 EventLogger 的做法）。
        context.Analyzers.Register<SingleModeExecCommandRequest>(
            AnalyzerKind.Request,
            [EndpointPattern.Wildcard("/umamusume/single_mode*/exec_command")],
            invocation => RecordAction("exec_command",
                invocation.Payload.single_mode_exec_command_request_common, invocation.Headers.RequestId),
            priority: 2);
        context.Analyzers.Register<SingleModeCheckEventRequest>(
            AnalyzerKind.Request,
            [EndpointPattern.Wildcard("/umamusume/single_mode*/check_event")],
            invocation => RecordAction("check_event",
                invocation.Payload.single_mode_check_event_request_common, invocation.Headers.RequestId),
            priority: 2);
        context.Analyzers.Register<SingleModeRaceEntryRequest>(
            AnalyzerKind.Request,
            [EndpointPattern.Wildcard("/umamusume/single_mode*/race_entry")],
            invocation => RecordAction("race_entry",
                invocation.Payload.single_mode_race_entry_request_common, invocation.Headers.RequestId),
            priority: 2);
    }

    /// <summary>
    /// 开新局响应：先把上一局收口（局数变化才打包），再让内存动作表 / 读档表切到新局。
    /// </summary>
    static ValueTask ObserveStart(SingleModeStartResponse response)
    {
        var charaInfo = response.data?.single_mode_start_common?.chara_info;
        if (charaInfo is null)
            return ValueTask.CompletedTask;

        GamePackBoundary.ObserveGame(charaInfo.single_mode_chara_id);
        ActionLog.ObserveGame(charaInfo.single_mode_chara_id);
        LoadLog.ObserveGame(charaInfo.single_mode_chara_id);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// 正常结束收口：finish 端点打完整局包。
    /// 打包时收集回合帧、终局帧、ai-decision、EventLogger 连续事件快照与
    /// SkillTips 技能建议交接文件。局包内容验证通过后只清理与归档完全一致的源文件。
    /// </summary>
    static ValueTask AnalyzeFinish(SingleModeFinishResponse response)
    {
        var chara = response.data?.single_mode_finish_common?.chara_info;
        // 无法确认育成 ID 时不能结束另一局或清理其散帧。
        if (chara is null || chara.single_mode_chara_id <= 0)
            return ValueTask.CompletedTask;

        var charaId = chara.single_mode_chara_id;
        // finish 可能迟到，只结算响应明确指定的局，不影响正在记录的另一局。
        var loads = LoadLog.Snapshot(charaId);
        var turn = Math.Max(0, chara.turn - 1);
        GamePack.PackGame(charaId, complete: true, GamePack.ReasonNormalEnd, loads, turn);
        return ValueTask.CompletedTask;
    }

    static ValueTask RecordAction(string endpoint, object? common, Guid requestId)
    {
        ActionLog.Record(endpoint, common, requestId);
        return ValueTask.CompletedTask;
    }

    static ValueTask ObserveEventChoices(SingleModeEventInfo[]? events)
    {
        ActionLog.ObserveEvents(events);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// 注册单个 response 类型的 Analyzer；handler 在 Initialize 之后由插件实例负责调用。
    /// priority 固定为 2，保证 RamenScenarioAnalyzer (priority=1) 先跑、先写状态。
    /// </summary>
    public void RegisterAnalyzer<TResponse>(
        EndpointPattern pattern,
        Func<TResponse, ValueTask> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        var context = pluginContext
            ?? throw new InvalidOperationException(
                "SendGameStatusPlugin.RegisterAnalyzer 必须在 Initialize 之后调用。");

        context.Analyzers.Register<TResponse>(
            AnalyzerKind.Response,
            [pattern],
            invocation => handler(invocation.Payload),
            priority: 2);
    }
}
