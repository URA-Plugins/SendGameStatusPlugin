# SendGameStatusPlugin

将育成状态写成 JSON，供本机 AI 程序读取。插件不连接或启动 AI。未运行 AI 时仍可记录育成数据。

## 回合帧

`PluginData/SendGameStatusPlugin/thisTurn.json` 保存最近一次状态，`game<育成ID>_turn<回合>.json` 保存历史帧。回合从 0 开始，同一回合的后续帧追加 `_2`、`_3` 等序号。重启后跳过已存在的文件。回合帧和最新状态都通过临时文件替换写入，连续 10 次写入失败会抛出 `IOException`。

支持 L'Arc、U.A.F.、大丰食祭、机械、传说、温泉、拉面和骏大祭。各剧本按响应内容和可用的插件决定是否输出。回合帧按响应中的正数 `single_mode_chara_id` 分局，历史 `game0` 文件不参与归档和清理。

依赖 EventLogger 的回合数据、终局帧及事件归档需要 EventLoggerPlugin 2026.12.30（含还原五维后的 `InheritStatusPt` 快照）或更高版本。源码构建使用仓库固定的子模块提交。仅在统计快照与响应的育成 ID 一致时，通用回合数据和终局帧才写入 `skillPtSpent`、`inheritGains` 和 `inheritStatusPt`，否则省略这些字段。`inheritStatusPt` 按继承顺序与 `inheritGains` 对齐，每项为 `[速, 耐, 力, 根, 智, PT]`：五维取继承前后协议表示值各经 `ReviseOver1200` 还原为真实值再作差（1200 以上部分不再减半），PT 直接作差；该次继承无基线时对应元素为 `null`。

- `baseGame` 提供体力、干劲、属性及上限、技能点、支援卡、训练和事件等信息。`charaEffects` 保存去重后的正数状态 ID，`isIll` 只判断疾病。`skillHints` 记录候选技能 ID 和提示等级，数据库不可用或无候选项时省略。
- 拉面剧本为 `scenarioId=14`。`source` 区分读档 `load`、指令 `command`、待选事件 `event` 和结算等特殊状态 `special`。可读取 RamenScenarioAnalyzer 快照时补充地区、诀窍增量与检查点分数。未品尝时 `last_ramen=-1`。
- 骏大祭为 `scenarioId=15`，同时需要 EventLoggerPlugin 和 FestaScenarioAnalyzer。只使用育成 ID 和回合都与响应一致的 `FestaScenarioState.Snapshot()`。缺少主页训练数据或有效快照时跳过该帧。

### 骏大祭字段

| 字段 | 含义 |
|---|---|
| `festa.acts` | 演目类型、进度、等级、升级需求、教诲 ID、转成 ID、友人出行增量 |
| `maxActLevel`、`campRemain`、`checkPoints` | 演目最高等级、合宿剩余回合、检查点与结果原值 |
| `kensan`、`assistSupportLeft`、`fatigueRecovery` | 逐训练位追加稽古标记、状态 47 是否生效（0 或 1）、状态 45 是否生效 |
| `festa.persons` | 有演目归属的成员，含 `targetId`、`actType`、`origin`。来源为 card、friend、guest、yayoi 或 reporter |
| `baseGame.personDistribution` | 采用快照中的训练位，每位最多 5 人。与 `targetId` 共用编号，支援卡 0～5、理事长 6、记者 7、NPC 保留原 ID。锁定位置为 -1 |
| `festa.trainLevelTotal` | 按速、耐、力、根、智排列。读档和指令帧以普通训练等级更新本局基准，只有演目稽古时沿用已观测值。没有基准、事件帧及结算帧均填 0 |
| `baseGame.trainLevelCount` | EventLogger 统计的成功普通训练次数。601～605 按合宿普通训练处理，5101～5105 为演目稽古 |
| `baseGame.training` | 仅骏大祭输出，以启用的训练指令 ID 为键，无可用指令时为空对象。每项包含失败率和两个七维数组 |

`training` 的 `lower` 来自主页，`upper` 来自剧本加成。两数组依次为速度、耐力、力量、根性、智力、技能点和体力，保留协议原始增量，体力负数表示消耗。

## 终局与玩家动作

`single_mode*/check_event` 或 `single_mode*/load` 返回育成结束态（`state` 为 2 或 3）且无待选事件时，写入 `game<育成ID>_finalScore.json`。每局保留首次终局帧，避免购入技能后覆盖原技能点。终局帧不改写 `thisTurn.json`。已存在的分段包不阻止续玩时写终局帧。

终局帧含 `actionSchemaVersion=1` 和 `actions`。按到达顺序记录本次进程捕获的 `exec_command`、`check_event` 和 `race_entry` 请求。每项包含零基 `turn`、`endpoint` 和请求公共字段原值，`current_turn` 已换算为 `turn`。RequestId 只用于内存去重。重启或中途读档时，之前的动作可能缺失。

单选自动确认和玩家主动选择首项都可能出现 `choice_number=0`。插件从 check_event、load、exec_command 和 continue 的响应中记录同一事件 ID 所见的最大选项数。已知最大值不超过 1 时排除该动作，未知时保留。尚未用实机数据确认所有自动事件都能观察到选项数。

## 局包与清理

| 时机 | 包名 | 完整性与原因 |
|---|---|---|
| 收到带本局育成 ID 的 finish 响应 | `game<育成ID>.zip` | `complete=true`，`normal_end` |
| 切换到另一局 | `game<育成ID>_part.zip` | `complete=false`，`switched` |
| 启动时留下的散帧已确认不属于当前局 | `game<育成ID>_part.zip` | `complete=false`，`stale` |

启动时只登记遗留回合帧，继续原局时不提前归档。finish 只处理响应指定的育成 ID，重复或迟到的 finish 不触发其他局的切换归档。插件退出或卸载不打包。已有完整包和旧 `records/` 归档不重打。

包内保存回合帧、终局帧和存在的 `game<育成ID>_ai-decision.json`。可用时按育成 ID 从 EventLogger 的内存快照（`CurrentRun`/`LastRun`）读取单局事件，写为 `game<育成ID>_events.json`。若 `PluginData/SkillTipsResponseAnalyzer/game<育成ID>.json` 存在且内含相同的 `charaId`，将其收录为 `game<育成ID>_skillplan.json`。

续玩时校验分段包的育成 ID 和完整性。同回合旧帧保留，新帧按序号追加。终局、事件、AI 标记和技能建议等单份数据使用最新内容。终局帧的 `review` 是写入时的摘要，包内 `game<育成ID>_pack.json` 则按最终条目计算回合范围、帧数、缺失回合、终局帧及跨插件数据是否存在，并记录读档时间线、版本、打包原因和时间。

先生成临时 ZIP，回读并逐条核对内容，再替换目标文件。只清理已收录且原件内容未变的回合帧、AI 标记和技能交接文件，合并成功后清理旧分段包。保留 `thisTurn.json`、终局帧和 EventLogger 原始日志。归档失败时保留原件，错误写入 `pack_failures.log`。

## 构建

仓库通过 NuGet 包引用 Host API，通过 Git submodule 固定 EventLoggerPlugin、RamenScenarioAnalyzer 与 FestaScenarioAnalyzer 源码。克隆后在仓库根执行：

```powershell
git -c core.longpaths=true submodule update --init --recursive
dotnet build .\SendGameStatusPlugin.csproj -c Release -m:1 -p:RuntimeIdentifier=win-x64 -p:SelfContained=false -p:PlatformTarget=AnyCPU -p:DeployUraPluginToLocalAppDataOnBuild=false
```

## 验证与发布

在 Windows 仓库根执行 `act workflow_dispatch --artifact-server-path "$env:TEMP/ura-act-artifacts"`。本地与 GitHub 使用同一份 workflow；版本 tag 触发 GitHub Release 发布。环境要求、共用 workflow 本地映射和发布规则见 [URA plugin workflows](https://github.com/URA-Plugins/.github/blob/v1/README.md)。
