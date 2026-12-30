# EventLoggerPlugin

`EventLoggerPlugin` records event, training, succession, and race statistics in its own workspace.

Its manifest declares optional linkage to `LegendScenarioAnalyzer`, `RamenScenarioAnalyzer`, `PioneerScenarioAnalyzer`, and `FestaScenarioAnalyzer`. EventLogger tracks Legend (scenario ID `10`), Pioneer (`11`), Ramen (`14`), and Festa (`15`) sessions. Ramen, Pioneer, and Festa display integrations capture immutable data for `(single_mode_chara_id, turn)` and update the producer-owned `EventLogger` Extra section for that display ID. Legend display integration is disabled. Missing analyzers do not prevent EventLogger from loading or using its own workspace; each display bridge is guarded by `IPluginContext.IsPluginAvailable`.

Pioneer tracking covers `start`, `load`, `change_short_cut`, `check_event`, `check_point`, `continue`, `exec_command`, `finish_claw_crane`, `gain_skills`, `pioneer_complete`, `pioneer_live`, `planning`, `race_end`, `race_entry`, `race_out`, and `shima_training_exec`. Training records include scenario gains, summer commands, failed-training results, and training-level progress. Island training is recorded as command `3101` separately from the five regular training types. Session changes clear event, inheritance, and race statistics. Pioneer Extra shows card events, training failures, event counts, inheritance gains, and race wins; history retains the captured statistics for its own character and turn.

Complete succession choices from `check_event`, `exec_command`, and `load` are published by priority `3` analyzers after `EventResponseAnalyzer` (priority `2`). Candidates render side by side through native Terminal.Gui Line and Label views in a square-bordered table with 52-column content cells; each candidate lists skill Hint changes before white-factor names without displaying factor source positions. The outer table exposes only a horizontal scrollbar, while each candidate's Hint rows and white-factor rows use separate native vertical scroll views (four total). Hint rows receive spare height first while each factor region keeps at least six content rows; wheel input is consumed only by the hovered detail region with a visible vertical scrollbar, or by the outer table with a visible horizontal scrollbar. Incomplete succession data does not create the panel or switch workspaces.

An `effect_type`-only succession event records its baseline and reports the revised five-stat gain together with the skill-point gain in the linked ScenarioAnalyzer `Extra` rows after the following response.

轮次快照的 `SingleModeCharaId` 标识当前统计所属的育成。调用 `ResetSession` 或 `ResetAndStartSession` 时，ID 与统计一起重置。切换到由其他插件管理的育成时，先清除上一局统计，等待该插件建立会话。消费方只应在 ID 为正且与目标育成一致时使用快照中的统计。

与 SendGameStatusPlugin `2026.12.30` 联动时，需使用包含 `SingleModeCharaId` 与已还原五维的 `InheritStatusPt` 的 EventLoggerPlugin `2026.12.30`。从源码构建时，以 SendGameStatusPlugin 固定的子模块提交为准。

轮次快照的 `KeyEvents` 记录友人首次点击事件与携带支援卡的连续事件；`SkillPtSpent` 按相邻状态的技能点减少量累计。普通、Pioneer 与 Festa 的 `gain_skills` 响应更新消耗统计，重复响应不重复累计。`IsAfterTraining(turn)` 表示该回合已发出行动请求，包含训练、休息和 Pioneer 岛训练，不表示行动成功。

训练请求与结果通过 `GameHttpHeaders.RequestId` 关联；普通、Pioneer 岛训练与 Festa 共用一条待匹配训练记录。响应 ID 不匹配时继续解析响应，不消费其他请求的训练记录，也不将训练失败归入未知回合。会话重置及插件卸载时清空待匹配记录。Festa 只在匹配成功后按请求回合记录响应中的原始指令。演目稽古（`5101–5105`）与普通训练（含合宿 `601–605`）分别累计到 `ActTrainingCounts` 和 `NormalTrainingCounts`。成功（`result_state == 2`）计数，失败（`1`）标记训练失败。同回合重复帧不重复计数。

继承收益显示改为逐次数值着色：每次继承各自按阈值取色（`<180` 红、`180–359` 亮青、`≥360` 亮绿，可在 `EventConstants.InheritStatsRedBelow` / `InheritStatsGreenFrom` 配置），PT 保持亮青；Festa、Ramen、Legend、Pioneer 四个面板统一。

轮次快照的 `InheritStatusPt` 按继承顺序记录每次继承的五维与剩余技能点增量 `[速, 耐, 力, 根, 智, PT]`：五维取协议表示值，结算时把继承前后各自经 `ScoreUtils.ReviseOver1200` 还原为真实值再作差（超过 1200 的部分不再减半），PT 直接作差；该次继承无基线时为 `null`。`InheritStats` 仍是修正后的总属性增量，显示与颜色口径不变。

Festa 接收开局、载入、事件、稽古、教诲装备、检查点、演出、比赛及学技能响应。`5101–5105` 映射到五种训练，按完整命令 ID 合并 home 与 Festa 增量；可执行稽古优先，否则取普通训练，与 Festa 面板口径一致。连续事件根据 Host 名字库的支援卡类型排除友人卡（含 `30323`），并保留特殊卡排除规则。

Festa 联动使用 `deps/FestaScenarioAnalyzer` 源码依赖、manifest 软依赖与延迟桥接；Festa 不反向引用 EventLogger。配套版本为 EventLoggerPlugin `2026.12.29` 和 FestaScenarioAnalyzer `2026.11.5`。附加区域及其历史显示连续事件、训练失败、事件数、继承收益和胜场；无内容不占位，同键更新不增加历史或未读。任一插件单独安装可使用自身功能。

2026-11-01 隔离回放验证 36 次稽古映射、55 次训练收益、17 场比赛与两次技能消费（8,470、1,163，累计 9,633）。六张支援卡中的友人 `30323` 不计入连续事件，总量为 15。

同一待处理事件及数值状态重复返回时，等待事件推进后结算。将每份响应重复回放一次，事件数保持 127，技能消费及继承收益与正常回放一致。

## 连续事件记录

携带支援卡的连续事件只保留内存快照（`CardEventLogRun`，`schemaVersion: 1`，`CurrentRun`/`LastRun`），按 `single_mode_chara_id` 分组，不再写盘。同一局同一卡片的同一段只记一次。手动选择只在对应事件推进、响应与请求 ID 匹配后判定提前结束；缺失或越界的选项不判为提前结束。`finish` 响应标记完成回合。

其他插件可用 `EventLogger.GetCardEventRun(int runId)` 获取该局的内存快照（当前局或上一局），无记录时返回 `null`。局包由 SendGameStatusPlugin 打包时写入 `game{id}_events.json`。

连续事件概率按可触发回合估算。剧本 6、13 使用 35%，Festa 使用 31% 且额外排除第 2、3、13、69 回合，其余剧本使用 30%。卡片 30244、30258、30270、30300、30324 按一段计算，其余按稀有度计算。

## Build

要求 Host SDK 和运行中的 Host 至少为 `2026.11.1.2`；转发器须在请求及对应响应中提供相同的 `X-Hachimi-Request-Id`。

Host SDK `2026.10.31.1` 对应的 Host 使用 Terminal.Gui `2.5.0`，无法加载依赖 Terminal.Gui `2.4.17` 的已归档 `LegendScenarioAnalyzer v2026.9.26` 正式 ZIP。Legend 为可选联动，本插件不要求安装该 ZIP。

The plugin references the `UmamusumeResponseAnalyzer` NuGet package and pins linked plugin sources with Git submodules. From the repository root after cloning:

```powershell
git -c core.longpaths=true submodule update --init --recursive
dotnet build .\EventLoggerPlugin.csproj -c Release -m:1 -p:RuntimeIdentifier=win-x64 -p:SelfContained=false -p:PlatformTarget=AnyCPU -p:DeployUraPluginToLocalAppDataOnBuild=false
```

## 验证与发布

在 Windows 仓库根执行 `act workflow_dispatch --artifact-server-path "$env:TEMP/ura-act-artifacts"`。本地与 GitHub 使用同一份 workflow；版本 tag 触发 GitHub Release 发布。环境要求、共用 workflow 本地映射和发布规则见 [URA plugin workflows](https://github.com/URA-Plugins/.github/blob/v1/README.md)。
