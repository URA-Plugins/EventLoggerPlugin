using Gallop;
using MathNet.Numerics.Distributions;
using System.Collections.Frozen;
using System.Collections.Immutable;

namespace EventLoggerPlugin
{
    public readonly record struct EventLoggerSnapshot(
        SingleModeChara? CharaInfo,
        SingleModeEventInfo[]? UncheckedEvents,
        SingleModeSelectIndexInfo[]? SelectIndexInfo,
        SingleModeHomeInfo? HomeInfo = null);

    /// <summary>一次继承的增量。Stats 是修正后的总属性增量；StatusPt 是还原为真实值后的五维增量与原始 PT 增量。</summary>
    internal readonly record struct InheritGain(int Stats, int SkillPoints, int[] Limit, int[]? StatusPt);

    sealed class LogValue
    {
        public static readonly LogValue NULL = new();
        public int Stats = 0;
        public int Pt = 0;
        public int Vital = 0;
        static string FormatDelta(int x) => x.ToString("+#;-#;0");
        public string Explain()
        {
            return $">> 属性: {FormatDelta(Stats)}, Pt: {FormatDelta(Pt)}, 体力: {FormatDelta(Vital)}；评分: +{EventStrength}";
        }
        public static LogValue operator -(LogValue a, LogValue b)
        {
            return new LogValue
            {
                Stats = a.Stats - b.Stats,
                Pt = a.Pt - b.Pt,
                Vital = a.Vital - b.Vital
            };
        }

        public bool IsEmpty { get => Stats == 0 && Pt == 0 && Vital == 0; }

        // 事件强度(ES)
        // 暂时按1es = 1属性+1pt, 1体力=2属性估算
        public double EventStrength
        {
            get
            {
                return Stats * 4 + Pt * 2 + Vital * 6;
            }
        }
    }
    sealed class LogEvent
    {
        public LogValue Value = new();
        public int Turn = 0;
        public int StoryId = -1;
        public int EventId = -1;
        public (Guid RequestId, int Number)? PendingChoice;
        public int SelectIndex = -1;    // 返回的选择结果
        public int EventType = 0;
        public int Pt => Value.Pt;
        public int Vital => Value.Vital;
        public int Stats => Value.Stats;
        public double EventStrength => Value.EventStrength;
        public LogEvent() { }
        public LogEvent(LogEvent ev)
        {
            Turn = ev.Turn;
            StoryId = ev.StoryId;
            SelectIndex = ev.SelectIndex;
            EventType = ev.EventType;
            Value = new LogValue
            {
                Pt = ev.Pt,
                Vital = ev.Vital,
                Stats = ev.Stats
            };
        }
    }

    public sealed record LogEventSnapshot(
        int Turn,
        int StoryId,
        int SelectIndex,
        int EventType,
        int Stats,
        int Pt,
        int Vital,
        double EventStrength)
    {
        internal static LogEventSnapshot From(LogEvent value) => new(
            value.Turn,
            value.StoryId,
            value.SelectIndex,
            value.EventType,
            value.Stats,
            value.Pt,
            value.Vital,
            value.EventStrength);
    }

    /// <summary>一条连续事件记录。</summary>
    public sealed class CardEventLogEvent
    {
        public int turn = -1;        // 回合数（1-based）
        public int eventType = 0;    // 事件类型 4-系统，5-马娘，8-支援卡
        public int cardId = -1;      // 支援卡ID eventType=8时生效
        public int rarity = -1;      // 稀有度
        public int step = 0;         // 连续事件步数
        public int seriesCount = -1; // 该卡应有的连续事件段数（特殊卡 1，其余 = 稀有度）
        public bool isFinished = false;
    }

    /// <summary>
    /// 一局连续事件记录（按 single_mode_chara_id 分组）。内存态：不再自行落盘，
    /// 由 SendGameStatusPlugin 打包时按局写入局包 game{id}_events.json。
    /// </summary>
    public sealed class CardEventLogRun
    {
        public int schemaVersion = 1;
        public int runId = -1;        // single_mode_chara_id
        public int scenarioId = 0;    // 剧本ID
        public bool finished = false; // 是否养完（由 single_mode/finish 标记）
        public int finishedTurn = -1; // 养完时的回合
        public List<CardEventLogEvent> events = [];
    }

    sealed class SkillTipInfo
    {
        public string name = ""; // 技能名
        public int old_level = 0;
        public int new_level = 0;
    }

    public static class EventLogger
    {
        static readonly object Gate = new();
        const int MinEventStrength = 25;

        static List<LogEvent> CardEvents = []; // 支援卡事件
        static List<LogEvent> AllEvents = []; // 全部事件（除去排除的）
        static List<int> KeyEvents = [];   // 已发生的关键事件story_id（友人首次点击事件、携带支援卡的支援卡事件）
        static List<CardEventLogEvent> CardEventLog = []; // 本局连续事件明细（内存态，跨插件读取）
        static int CurrentRunId = -1;      // 本局育成 ID（single_mode_chara_id）
        static int CurrentRunScenario;     // 本局剧本 ID
        static bool CurrentRunFinished;    // 本局是否已养完（finish 端点标记）
        static int CurrentRunFinishedTurn = -1;
        static CardEventLogRun? currentRun; // 当前局快照（变化时整体替换）
        static CardEventLogRun? lastRun;    // 上一局封存快照（切局时保留，供打包上一局）
        /// <summary>当前局的连续事件快照；跨插件（SendGameStatusPlugin）读取，不再自行落盘。</summary>
        public static CardEventLogRun? CurrentRun => Volatile.Read(ref currentRun);
        /// <summary>上一局封存的连续事件快照（切局时保留）。</summary>
        public static CardEventLogRun? LastRun => Volatile.Read(ref lastRun);
        static int CardEventCount;   // 连续事件发生数
        static int CardEventFinishCount; // 连续事件完成数
        static int CardEventFinishTurn;  // 如果连续事件全走完，记录回合数
        static int CardEventRemaining;  // 连续事件剩余数
        static int SuccessEventCount;    // 赌狗事件发生数
        static int SuccessEventSelectCount;  // 赌的次数
        static int SuccessEventSuccessCount; // 成功数
        static int CurrentScenario;  // 记录当前剧本，用于判断成功事件
        static int AfterTrainingTurn = -1;   // 最近一次点击指令的回合，-1表示本局尚未行动；任何指令选择后即进入该回合"训练后"状态
        static List<InheritGain> InheritGains = [];   // 两次继承的属性和技能点
        static int[] LastLimit = new int[5];   // 上一帧观测到的五维上限（协议原值），只留一帧
        static int[]? PendingInheritLimit;    // 继承事件出现那一帧之前的五维上限，结算后清空
        static int[] LastStatusPt = new int[6];   // 上一帧观测到的五维表示值（>1200 部分已减半）与剩余技能点，只留一帧
        static int[]? PendingInheritStatusPt;    // 继承事件出现那一帧之前的五维表示值与技能点基线，结算后还原为真实值求差并清空
        static Dictionary<int, SkillTips> lastSkillTips = [];   // 上一次的Hint表
        static Dictionary<int, Gallop.SkillData> lastSkill = [];  // 上一次的技能表
        static Dictionary<string, int> lastProper = [];    // 上一次的适性
        static List<int> raceHistory = [];    // 哪些回合跑了比赛。回合数从1开始

        static LogValue LastValue = new();   // 前一次调用时的总属性
        static LogEvent LastEvent = new();   // 本次调用时已经结束的事件
        static bool IsStart;
        static int sessionCharaId;
        static int InitTurn;    // 调用Init时的起始回合数
        static FrozenSet<int> SeriesCardIDs = FrozenSet<int>.Empty;
        static int vitalSpent;  // 温泉杯统计体力消耗
        static int skillPtSpent; // 本局累计花掉的技能点
        static int LastVital;    // 上一个动作的体力消耗
        static bool captureVitalSpending;    // 是否统计体力消耗的开关
        static EventLoggerRoundSnapshot current = EventLoggerRoundSnapshot.Empty;

        public static EventLoggerRoundSnapshot Current => Volatile.Read(ref current);

        internal static ImmutableArray<InheritGain> CaptureInheritGains()
        {
            lock (Gate)
                return [.. InheritGains];
        }

        public static void ResetSession(EventLoggerSnapshot snapshot, bool isFullGame)
            => ResetStatistics(RequireChara(snapshot), isFullGame);

        internal static void EndSession() => ResetStatistics(null, isFullGame: false);

        static void ResetStatistics(SingleModeChara? chara, bool isFullGame)
        {
            lock (Gate)
            {
                InitLocked(chara);
                GameStats.Reset(isFullGame);
                PublishLocked();
            }
        }

        public static void ResetAndStartSession(
            EventLoggerSnapshot snapshot,
            bool isFullGame,
            bool captureVital = false)
        {
            lock (Gate)
            {
                InitLocked(RequireChara(snapshot));
                GameStats.Reset(isFullGame);
                IsStart = true;
                LastValue = Capture(snapshot);
                captureVitalSpending = captureVital;
                PublishLocked();
            }
        }

        public static void BeginScenarioTurn(EventLoggerSnapshot snapshot, int scenario, int turn)
        {
            lock (Gate)
            {
                GameStats.BeginTurn(scenario, turn);
                UpdateLocked(snapshot);
                PublishLocked();
            }
        }

        internal static void EnsureScenarioTurn(int scenario, int turn)
        {
            lock (Gate)
            {
                if (GameStats.CurrentTurn != turn || GameStats.Scenario != scenario)
                    GameStats.BeginTurn(scenario, turn);
                PublishLocked();
            }
        }

        public static void CommitScenarioTurn(
            int scenario,
            int turn,
            TurnStats stats,
            IReadOnlyDictionary<int, int>? specialBuffs = null)
        {
            lock (Gate)
            {
                GameStats.CommitTurn(scenario, turn, stats, specialBuffs);
                PublishLocked();
            }
        }

        public static void SetVitalCapture(bool enabled, bool reset = false)
        {
            lock (Gate)
            {
                captureVitalSpending = enabled;
                if (reset)
                    vitalSpent = 0;
                PublishLocked();
            }
        }

        // 玩家点击任意指令（训练/休息等，请求期）时调用，标记进入turn回合"训练后"状态
        internal static void MarkAfterTraining(int turn)
        {
            lock (Gate)
            {
                AfterTrainingTurn = turn;
                PublishLocked();
            }
        }

        // 判断turn回合是否已经训练过（执行过指令）。
        // 当前正处于该回合训练后（==）、或该回合已经过去（>，指令必然已执行过）时返回true
        public static bool IsAfterTraining(int turn)
            => Current.AfterTrainingTurn >= turn;

        internal static void MarkTrainingFailed(int turn)
        {
            lock (Gate)
            {
                if (turn >= 0 &&
                    turn < GameStats.Turns.Length &&
                    GameStats.Turns[turn] is { } stats)
                {
                    stats.isTrainingFailed = true;
                    GameStats.RefreshSummary();
                }
                PublishLocked();
            }
        }

        internal static void RecordScenarioEvents(IEnumerable<SingleModeEventInfo> events)
        {
            lock (Gate)
            {
                if (GameStats.CurrentTurn < 0 ||
                    GameStats.CurrentTurn >= GameStats.Turns.Length ||
                    GameStats.Turns[GameStats.CurrentTurn] is not { } stats)
                    return;

                foreach (var eventInfo in events)
                {
                    if (eventInfo.story_id == 830137001)
                        stats.venus_isVenusCountConcerned = false;
                    if (eventInfo.story_id == 830137003)
                        stats.venus_venusEvent = true;
                    if (eventInfo.story_id == 400006112)
                        stats.larc_playerChoiceSS = true;
                    if (eventInfo.story_id == 809043002)
                        stats.larc_zuoyueEvent = 5;
                    if (eventInfo.story_id == 809043003)
                    {
                        stats.larc_zuoyueEvent = FirstSelectIndex(
                            eventInfo.event_contents_info.choice_array[0]) switch
                        {
                            1 => 2,
                            2 => 1,
                            _ => 0,
                        };
                    }
                    if (eventInfo.story_id == 400006115)
                        stats.larc_zuoyueEvent = 4;
                    if (eventInfo.story_id == 809044002)
                        stats.uaf_friendEvent = 5;
                    if (eventInfo.story_id == 809044003)
                        stats.uaf_friendEvent = 1;
                    if (eventInfo.story_id == 830241003)
                        stats.legend_friendClickEvent = true;
                }
                GameStats.RefreshSummary();
                PublishLocked();
            }
        }

        internal static void RecordPlayerChoice(int turn, int trainId)
        {
            lock (Gate)
            {
                if (GameStats.CurrentTurn != 0 && turn != GameStats.CurrentTurn)
                    return;
                if (turn >= 0 && turn < GameStats.Turns.Length && GameStats.Turns[turn] is { } stats)
                {
                    stats.playerChoice = trainId;
                    GameStats.RefreshSummary();
                }
                PublishLocked();
            }
        }

        /// <summary>
        /// 记录 Festa（scenario 15）本回合执行的指令。协议 <c>command_result.command_id</c>
        /// 同时给出原始指令与结果（1 = 失败 / 2 = 成功），据此区分普通训练与演目稽古并累计次数；
        /// 同一回合只记第一次，重复帧不会重复计数。
        /// </summary>
        internal static void RecordFestaCommand(int turn, SingleModeCommandResult result)
        {
            lock (Gate)
            {
                if (result.result_state is not (1 or 2) || (uint)turn >= GameStats.Turns.Length ||
                    GameStats.Turns[turn] is not { rawPlayerChoice: < 0 } stats ||
                    !GameGlobal.ToTrainId.TryGetValue(result.command_id, out var trainId) ||
                    !GameGlobal.ToTrainIndex.TryGetValue(result.command_id, out var slot))
                    return;

                stats.rawPlayerChoice = result.command_id;
                stats.playerChoice = trainId;
                stats.isActTraining = result.command_id is >= 5101 and <= 5105;
                stats.isTrainingFailed = result.result_state == 1;
                if (!stats.isTrainingFailed)
                {
                    var counts = stats.isActTraining ? GameStats.ActTrainingCounts : GameStats.NormalTrainingCounts;
                    counts[slot]++;
                }
                GameStats.RefreshSummary();
                PublishLocked();
            }
        }

        static void PublishLocked()
        {
            Volatile.Write(ref current, new(
                GameStats.IsFullGame,
                GameStats.Scenario,
                GameStats.CurrentTurn,
                [.. GameStats.Turns.Select(x => x is null ? null : TurnStatsSnapshot.From(x))],
                GameStats.MotivationDropCount,
                GameStats.FullSsCount,
                GameStats.SssCount,
                GameStats.ConsecutiveNonSssCount,
                GameStats.SsRivalsSpecialBuffs.ToFrozenDictionary(),
                IsStart,
                InitTurn,
                CurrentScenario,
                [.. CardEvents.Select(LogEventSnapshot.From)],
                [.. AllEvents.Select(LogEventSnapshot.From)],
                [.. KeyEvents],
                CardEventCount,
                CardEventFinishCount,
                CardEventFinishTurn,
                CardEventRemaining,
                SuccessEventCount,
                SuccessEventSelectCount,
                SuccessEventSuccessCount,
                [.. InheritGains.Select(gain => gain.Stats)],
                [.. InheritGains.Select(gain => gain.Limit.ToImmutableArray())],
                [.. InheritGains.Select(gain => gain.StatusPt)],
                [.. raceHistory],
                vitalSpent,
                LastVital,
                captureVitalSpending,
                skillPtSpent,
                AfterTrainingTurn,
                [.. GameStats.NormalTrainingCounts],
                [.. GameStats.ActTrainingCounts])
            {
                SingleModeCharaId = sessionCharaId
            });
        }

        // 获取当前的属性
        static LogValue Capture(EventLoggerSnapshot snapshot)
        {
            var chara = snapshot.CharaInfo;
            if (chara == null) return LogValue.NULL;
            var currentFiveValue = new int[]
            {
                    chara.speed,
                    chara.stamina,
                    chara.power,
                    chara.guts,
                    chara.wiz,
            };
            var currentFiveValueRevised = currentFiveValue.Select(ScoreUtils.ReviseOver1200);
            var totalValue = currentFiveValueRevised.Sum();
            var pt = chara.skill_point;
            var vital = chara.vital;
            CurrentScenario = chara.scenario_id;
            return new LogValue()
            {
                Stats = totalValue,
                Pt = pt,
                Vital = vital
            };
        }

        static SingleModeChara RequireChara(EventLoggerSnapshot snapshot)
            => snapshot.CharaInfo
                ?? throw new InvalidOperationException("EventLogger 需要响应 DTO 的 chara_info。");

        // 这个方法在重复发送第一回合时会被反复调用，需要可重入
        static void InitLocked(SingleModeChara? chara)
        {
            // 切局：先把上一局的连续事件快照留作 LastRun，供 SendGameStatusPlugin 打包上一局。
            if (CurrentRunId > 0 && CurrentRunId != chara.single_mode_chara_id &&
                Volatile.Read(ref currentRun) is { } previous)
                Volatile.Write(ref lastRun, previous);
            CurrentRunId = chara.single_mode_chara_id;
            CurrentRunScenario = chara.scenario_id;
            CurrentRunFinished = false;
            CurrentRunFinishedTurn = -1;
            CardEventLog = [];
            CardEvents = [];
            AllEvents = [];
            KeyEvents = [];
            InheritGains = [];
            raceHistory = [];
            CardEventCount = 0;
            CardEventFinishTurn = 0;
            CardEventFinishCount = 0;
            SuccessEventCount = 0;
            SuccessEventSuccessCount = 0;
            SuccessEventSelectCount = 0;
            CurrentScenario = 0;
            AfterTrainingTurn = -1;
            IsStart = false;
            sessionCharaId = chara?.single_mode_chara_id ?? 0;
            InitTurn = chara?.turn ?? 0;
            // 需要传入SupportCard数组以确认带了哪些卡
            SeriesCardIDs = chara is null ? FrozenSet<int>.Empty
                : chara.support_card_array.Select(x => x.support_card_id).Where(IsSeriesCard).ToFrozenSet();
            CardEventRemaining = SeriesCardIDs.Sum(id => SeriesStepCount(id, id / 10000));
            lastSkill = new Dictionary<int, Gallop.SkillData>();
            lastSkillTips = new Dictionary<int, SkillTips>();
            lastProper = new Dictionary<string, int>();
            vitalSpent = 0;
            skillPtSpent = 0;
            captureVitalSpending = false;
            LastEvent = new LogEvent();
            LastValue = new LogValue();
            LastLimit = chara is null ? new int[5] : CaptureLimit(chara);
            PendingInheritLimit = null;
            LastStatusPt = CaptureStatusPt(chara);
            PendingInheritStatusPt = null;
            LastVital = 0;
            PublishRunLocked();
        }

        // 开始记录属性变化
        internal static void Start(EventLoggerSnapshot snapshot)
        {
            lock (Gate)
            {
                LastValue = Capture(snapshot);
                LastStatusPt = CaptureStatusPt(snapshot.CharaInfo);
                LastEvent = new LogEvent();
                IsStart = true;
                PublishLocked();
            }
        }

        // 结束记录前一个事件的属性变化，并保存
        internal static void Update(EventLoggerSnapshot snapshot, Guid? requestId)
        {
            lock (Gate)
            {
                UpdateLocked(snapshot, requestId);
                PublishLocked();
            }
        }

        internal static void UpdateWhileCapturing(EventLoggerSnapshot snapshot)
        {
            lock (Gate)
            {
                IsStart = true;
                UpdateLocked(snapshot);
                PublishLocked();
            }
        }

        static void UpdateLocked(EventLoggerSnapshot snapshot, Guid? requestId = null)
        {
            var chara = RequireChara(snapshot);
            var uncheckedEvents = snapshot.UncheckedEvents;
            // sanity check
            if (LastEvent == null)
            {
                InitLocked(chara);
                IsStart = true;
            }
            var lastEvent = LastEvent
                ?? throw new InvalidOperationException("EventLogger 初始化后 LastEvent 仍为空。");
            // 获取上一个事件的结果
            var selectedIndex = FirstSelectIndex(snapshot.SelectIndexInfo);
            if (IsStart && selectedIndex is { } index && index != 1)
            {
                lastEvent.SelectIndex = index;
            }

            /*
            // 获取技能表和适性 新版技能插件暂未接入就没有这个功能了
            if (IsStart)
            {
                var currentSkillTip = SkillTipsToDict(chara.skill_tips_array);
                var currentSkill = chara.skill_array.ToDictionary(x => x.skill_id);
                lastSkill = currentSkill;
                lastSkillTips = currentSkillTip;
                lastProper = UpdateProper(chara);
            }
            */

            // 获得上一个动作或事件的属性并保存
            var currentValue = Capture(snapshot);
            var delta = currentValue - LastValue;
            // 继承事件待结算：留住上限与五维/PT 基线（五维是协议表示值，>1200 部分已减半）。效果可能在事件帧当帧就生效，也可能下一帧才生效，
            // 故取「上一帧」与「本帧」的逐项较小值——上限只增不减，较小值一定是继承前那一档。
            // 必须在下面的事件重发早退之前取，否则重发帧会漏掉基线。
            if (uncheckedEvents is { Length: > 0 } && uncheckedEvents[0].story_id == 400000040)
            {
                if (PendingInheritLimit is null)
                    PendingInheritLimit = LowerLimit(LastLimit, CaptureLimit(chara));
                if (PendingInheritStatusPt is null)
                    PendingInheritStatusPt = LowerStatusPt(LastStatusPt, CaptureStatusPt(chara));
            }
            // 选项尚未生效，或同一事件与状态重发时，等待事件推进后再结算。
            if ((lastEvent.PendingChoice is not null || delta.IsEmpty) &&
                lastEvent.Turn == chara.turn && uncheckedEvents is { Length: > 0 } &&
                uncheckedEvents[0].story_id == lastEvent.StoryId)
                return;
            lastEvent.Value = delta;
            // 记录技能点消耗(玩家花掉的pt)：pt比之前的快照减少时累计
            if (lastEvent.Value.Pt < 0)
                skillPtSpent += -lastEvent.Value.Pt;
            // 记录体力消耗(不记录恢复)
            if (captureVitalSpending)
            {
                LastVital = lastEvent.Value.Vital;
                if (LastVital < 0)
                    vitalSpent += Math.Abs(LastVital);
            }
            // 分析事件
            if (IsStart && uncheckedEvents != null)
            {
                // 连续事件在响应结算时统一入账，请求只暂存玩家选择。
                if (EventConstants.FriendFirstEvents.Contains(lastEvent.StoryId))
                    KeyEvents.Add(lastEvent.StoryId);

                if (!EventConstants.ExcludedEvents.Contains(lastEvent.StoryId))
                {
                    if (lastEvent.StoryId / 100000000 == 8)
                    {
                        RecordCardEvent(chara, lastEvent, requestId);
                    }
                    else if (!lastEvent.Value.IsEmpty && lastEvent.Pt >= 0)
                    {
                        // 马娘或系统事件
                        // 过滤掉特判的、不加属性的。
                        // pt<0的是因为点了技能，会干扰统计，也排除掉
                        var st = lastEvent.EventStrength;
                        if (st < 0 || st >= MinEventStrength) // 过滤掉蚊子腿事件（<0是坏事件，需要留着）
                            AllEvents.Add(new LogEvent(lastEvent));
                    }
                }
                else
                {
                    // 分析特殊事件
                    if (lastEvent.StoryId == 400000040)    // 继承
                    {
                        int[] limitGain;
                        if (PendingInheritLimit is { } before)
                        {
                            var now = CaptureLimit(chara);
                            limitGain = new int[5];
                            for (var i = 0; i < 5; i++)
                                limitGain[i] = Math.Max(0, now[i] - before[i]);
                        }
                        else
                            limitGain = [];    // 基线没拿到，留空而不是填 0
                        int[]? statusPtGain = null;
                        if (PendingInheritStatusPt is { } beforeStatusPt)
                        {
                            var now = CaptureStatusPt(chara);
                            statusPtGain = new int[6];
                            // 协议五维是表示值，超过 1200 的部分已减半；继承前后各还原为真实值再作差。
                            // PT 不参与折算，仍直接作差。
                            for (var i = 0; i < 5; i++)
                                statusPtGain[i] = Math.Max(0,
                                    ScoreUtils.ReviseOver1200(now[i]) - ScoreUtils.ReviseOver1200(beforeStatusPt[i]));
                            statusPtGain[5] = Math.Max(0, now[5] - beforeStatusPt[5]);
                        }
                        PendingInheritLimit = null;
                        PendingInheritStatusPt = null;
                        InheritGains.Add(new(lastEvent.Stats, lastEvent.Pt, limitGain, statusPtGain));
                    }
                } // if excludedevents
                var next = uncheckedEvents.FirstOrDefault();
                lastEvent.StoryId = next?.story_id ?? -1;
                lastEvent.EventId = next?.event_id ?? -1;
                lastEvent.PendingChoice = null;
                // 下一事件的选项不属于刚结算的上一事件。
                lastEvent.SelectIndex = FirstSelectIndex(
                    next?.event_contents_info?.choice_array?.FirstOrDefault()?.select_index_info_array) ?? -1;
            } // if isstart
            // 保存当前回合数和story_id到lastEvent，用于下次调用
            LastValue = currentValue;
            LastLimit = CaptureLimit(chara);
            LastStatusPt = CaptureStatusPt(chara);
            lastEvent.Turn = chara.turn;
        }

        /// <summary>五维上限，协议原值（不做 1200 以上不减半换算）。</summary>
        static int[] CaptureLimit(SingleModeChara chara) =>
        [
            chara.max_speed,
            chara.max_stamina,
            chara.max_power,
            chara.max_guts,
            chara.max_wiz
        ];

        /// <summary>逐项取较小值。上限只增不减，用于从两帧里取「继承前」那一档。</summary>
        static int[] LowerLimit(int[] a, int[] b)
        {
            var result = new int[5];
            for (var i = 0; i < 5; i++)
                result[i] = Math.Min(a[i], b[i]);
            return result;
        }

        /// <summary>协议五维表示值（超过 1200 的部分已减半）与剩余技能点；结算时五维经 ScoreUtils.ReviseOver1200 还原为真实值。</summary>
        static int[] CaptureStatusPt(SingleModeChara? chara)
        {
            if (chara is null)
                return new int[6];
            return
            [
                chara.speed,
                chara.stamina,
                chara.power,
                chara.guts,
                chara.wiz,
                chara.skill_point
            ];
        }

        /// <summary>逐项取较小值，用于从两帧里取继承前的五维表示值与技能点基线。</summary>
        static int[] LowerStatusPt(int[] a, int[] b)
        {
            var result = new int[6];
            for (var i = 0; i < 6; i++)
                result[i] = Math.Min(a[i], b[i]);
            return result;
        }

        static Dictionary<int, SkillTips> SkillTipsToDict(SkillTips[] tips)
        {
            return tips.ToDictionary(x => x.group_id * 10 + x.rarity);
        }

        /// <summary>
        /// 将转为Dict的SkillTips数组和现有hint等级比对，得到新增的hint文字结果
        /// </summary>
        static List<SkillTipInfo> AnalyzeSkillTips(Dictionary<int, SkillTips> tipsDict)
        {
            var newTips = new List<SkillTipInfo>();
            // 获取技能Hint更新情况
            if (lastSkillTips != null)
            {
                foreach (var k in tipsDict.Keys)
                {
                    if (!lastSkillTips.ContainsKey(k) || lastSkillTips[k].level != tipsDict[k].level)
                    {
                        var skill = tipsDict[k];
                        var old_level = 0;
                        if (lastSkillTips.TryGetValue(k, out var v))
                        {
                            old_level = v.level;
                        }
                        var name = $"#{skill.group_id}, {skill.rarity}, {skill.level}";
                        newTips.Add(new SkillTipInfo
                        {
                            name = name,
                            old_level = old_level,
                            new_level = skill.level
                        });
                    }
                }
            }
            return newTips;
        }

        /// <summary>发布当前局的连续事件快照（调用方须持有 <see cref="Gate"/>）。</summary>
        static void PublishRunLocked()
            => Volatile.Write(ref currentRun, new CardEventLogRun
            {
                runId = CurrentRunId,
                scenarioId = CurrentRunScenario,
                finished = CurrentRunFinished,
                finishedTurn = CurrentRunFinishedTurn,
                events = [.. CardEventLog],
            });

        /// <summary>记录一条连续事件到内存快照（不再写盘，随局包归档）。</summary>
        static void RecordCardEvent(CardEventLogEvent entry)
        {
            // 同一局同一卡片的同一段只记一次。
            if (CardEventLog.Any(e => e.cardId == entry.cardId && e.step == entry.step))
                return;
            CardEventLog.Add(entry);
            PublishRunLocked();
        }

        /// <summary>按育成 ID 返回当前局或上一局的连续事件内存快照，未记录该局时返回 null。</summary>
        public static CardEventLogRun? GetCardEventRun(int runId)
        {
            lock (Gate)
            {
                if (Volatile.Read(ref currentRun) is { } cur && cur.runId == runId)
                    return cur;
                if (Volatile.Read(ref lastRun) is { } last && last.runId == runId)
                    return last;
                return null;
            }
        }

        /// <summary>标记某局已养完（finish 端点调用）。只更新内存快照，不写文件。</summary>
        public static void NoteRunFinished(int runId, int scenarioId, int turn)
        {
            lock (Gate)
            {
                if (runId <= 0 || runId != CurrentRunId)
                    return;
                CurrentRunScenario = scenarioId;
                CurrentRunFinished = true;
                CurrentRunFinishedTurn = turn;
                PublishRunLocked();
            }
        }

        /// <summary>
        /// 读取适性
        /// </summary>
        /// <param name="chara">当前角色状态</param>
        /// <returns>新的适性数据</returns>
        static Dictionary<string, int> UpdateProper(SingleModeChara chara)
        {
            return new Dictionary<string, int>
            {
                { "短", chara.proper_distance_short },
                { "英", chara.proper_distance_mile },
                { "中", chara.proper_distance_middle },
                { "长", chara.proper_distance_long },
                { "逃", chara.proper_running_style_nige },
                { "追", chara.proper_running_style_oikomi },
                { "差", chara.proper_running_style_sashi },
                { "先", chara.proper_running_style_senko },
                { "芝", chara.proper_ground_turf },
                { "泥", chara.proper_ground_dirt }
            };
        }

        static int FirstSelectIndex(ChoiceArray choice)
        {
            return FirstSelectIndex(choice.select_index_info_array) ?? 0;
        }

        static int? FirstSelectIndex(SingleModeSelectIndexInfo[]? infos)
        {
            return infos?.FirstOrDefault()?.select_index;
        }

        static bool IsSeriesCard(int cardId)
            => cardId / 10000 > 1 && !EventConstants.ExcludedFriendCards.Contains(cardId) &&
                !UmamusumeResponseAnalyzer.Database.Names.GetRequiredSupportCard(cardId).IsFriendCard;

        /// <summary>该卡应有的连续事件段数：特殊卡固定 1 段，其余等于稀有度。</summary>
        static int SeriesStepCount(int cardId, int rarity)
            => EventConstants.CardEventSpecialCount.TryGetValue(cardId, out var count) ? count : rarity;

        internal static void RecordEventChoice(SingleModeCheckEventRequestCommon choice, Guid requestId)
        {
            lock (Gate)
            {
                if (LastEvent.EventId == choice.event_id && LastEvent.Turn == choice.current_turn)
                    LastEvent.PendingChoice = (requestId, choice.choice_number);
            }
        }

        static bool IsEventBreaking(LogEvent entry, Guid? requestId)
        {
            if (!UmamusumeResponseAnalyzer.Database.Events.TryGetValue(entry.StoryId, out var story))
                return false;

            var option = 0;
            var variant = entry.SelectIndex;
            if (entry.PendingChoice is { } choice)
            {
                if (choice.RequestId != requestId || choice.Number <= 0)
                    return false;
                option = choice.Number - 1;
                variant = 0;
            }
            return option < story.Choices.Count && (uint)variant < story.Choices[option].Count &&
                story.Choices[option][variant].SuccessEffectValue?.Extras?.Any(x => x.Contains("打ち切り")) == true;
        }

        static void RecordCardEvent(SingleModeChara chara, LogEvent entry, Guid? requestId)
        {
            var storyId = entry.StoryId;
            var rarity = storyId / 10000000 % 10;
            var step = storyId % 100;
            var cardId = storyId / 1000 % 100000;
            var seriesCount = SeriesStepCount(cardId, rarity);
            if (step <= seriesCount && IsSeriesCard(cardId))
            {
                if (CardEvents.Any(e => e.StoryId == storyId))
                    return;
                if (SeriesCardIDs.Contains(cardId))
                {
                    var finished = step == seriesCount || IsEventBreaking(entry, requestId);
                    RecordCardEvent(new CardEventLogEvent
                    {
                        turn = chara.turn,
                        eventType = 8,
                        cardId = cardId,
                        rarity = rarity,
                        step = step,
                        seriesCount = seriesCount,
                        isFinished = finished
                    });
                    KeyEvents.Add(storyId);
                    CardEventCount++;
                    CardEventRemaining--;
                    if (finished)
                    {
                        CardEventRemaining -= seriesCount - step;
                        if (++CardEventFinishCount == SeriesCardIDs.Count)
                            CardEventFinishTurn = chara.turn;
                    }
                }
                CardEvents.Add(new LogEvent(entry));
            }
            AllEvents.Add(new LogEvent(entry));
        }

        public static List<string> PrintCardEventPerf(int scenario)
        {
            lock (Gate)
                return PrintCardEventPerfLocked(scenario);
        }

        static List<string> PrintCardEventPerfLocked(int scenario)
        {
            var ret = new List<string>();
            if (CardEventCount > 0)
            {
                // https://x.com/Alefrain_ht/status/1811300886737797511/photo/3
                // 回合数不满78的剧本比其他剧本高5%，这部分调整中
                var p = ScenarioRuleTable.Get(scenario).CardEventProbability;
                var n = ScenarioRuleTable.CountAvailableTurns(scenario, InitTurn, GameStats.CurrentTurn);
                //(p(x<=k-1) + p(x<=k)) / 2
                var bn = Binomial.CDF(p, n, CardEventCount);
                var bn_1 = Binomial.CDF(p, n, CardEventCount - 1);

                ret.Add("");
                if (CardEventFinishCount < SeriesCardIDs.Count)
                {
                    // 调试中，暂不加入I18N
                    ret.Add(string.Format("连续事件出现 {0} 次", CardEventCount));
                    ret.Add(string.Format("走完 {0} 张卡", CardEventFinishCount));
                    if (InitTurn != 1 && n > 0)
                        ret.Add(string.Format("连续事件运气: {0}%", ((bn + bn_1) / 2 * 200 - 100).ToString("+#;-#;0")));
                    else
                    {
                        // 从第1回合开始记录则可以计算连续事件走完率
                        var TurnRemaining = ScenarioRuleTable.CountAvailableTurns(scenario, GameStats.CurrentTurn + 1, 78); // 还剩多少可触发回合，不包括本回合
                        // p(x>=k) = 1-p(x<=k-1)
                        double pFinish = 0;
                        if (CardEventRemaining <= 0)
                            pFinish = 1;
                        else if (TurnRemaining > 0)
                            pFinish = 1 - Binomial.CDF(p, TurnRemaining, CardEventRemaining - 1);
                        ret.Add(string.Format("剩余 {0} 个连续事件", CardEventRemaining));
                        ret.Add(string.Format("完成概率: {0}%", (pFinish * 100).ToString("0")));
                    }
                }
                else
                {
                    ret.Add("连续事件全部完成");
                }
            }
            return ret;
        }

        internal static void UpdateRaceHistory(SingleRaceHistory[] history)
        {
            lock (Gate)
            {
                raceHistory = [];
                foreach (var h in history)
                {
                    if (h.result_rank == 1)
                        raceHistory.Add(h.turn);
                }
                PublishLocked();
            }
        }
    }
}
