using System.Collections.Frozen;

namespace EventLoggerPlugin
{
    /// <summary>
    /// 剧本级差异规则。缺省 = 全局基线，未登记的剧本行为与旧版一致。
    /// </summary>
    internal sealed class ScenarioRules
    {
        /// <summary>每回合进入「支援卡连续事件」的概率。</summary>
        public double CardEventProbability { get; init; } = 0.30;

        /// <summary>在全局 <see cref="EventConstants.ExcludedTurns"/> 之外追加的不可触发回合（1-based）。</summary>
        public IReadOnlySet<int> AdditionalExcludedTurns { get; init; } = FrozenSet<int>.Empty;
    }

    /// <summary>剧本规则表：概率与不可触发回合按剧本分；特殊卡段数与剧本无关，仍在 <see cref="EventConstants"/>。</summary>
    internal static class ScenarioRuleTable
    {
        public static readonly ScenarioRules Default = new();

        public static readonly IReadOnlyDictionary<int, ScenarioRules> ByScenario =
            new Dictionary<int, ScenarioRules>
            {
                [6] = new() { CardEventProbability = 0.35 },
                [13] = new() { CardEventProbability = 0.35 },
                [15] = new()
                {
                    CardEventProbability = 0.31,
                    AdditionalExcludedTurns = new[] { 2, 3, 13, 69 }.ToFrozenSet(),
                },
            };

        public static ScenarioRules Get(int scenarioId)
            => ByScenario.TryGetValue(scenarioId, out var rules) ? rules : Default;

        /// <summary>该剧本下此回合是否不可触发连续事件。</summary>
        public static bool IsTurnExcluded(int scenarioId, int turn)
            => EventConstants.ExcludedTurns.Contains(turn)
               || Get(scenarioId).AdditionalExcludedTurns.Contains(turn);

        /// <summary>闭区间 [fromTurn, toTurn] 内可触发连续事件的回合数。</summary>
        public static int CountAvailableTurns(int scenarioId, int fromTurn, int toTurn)
        {
            var count = 0;
            for (var turn = fromTurn; turn <= toTurn; turn++)
                if (!IsTurnExcluded(scenarioId, turn))
                    count++;
            return count;
        }
    }
}
