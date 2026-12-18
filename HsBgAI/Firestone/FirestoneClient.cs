using Assets;
using BepInEx;
using HsBgAI.Tools;
using HsFirestone.Models;
using Newtonsoft.Json;

namespace HsBgAI.Firestone
{
    public class FirestoneClient
    {
        public HeroStatsData? heroStatsData;
        public HeroStrategies? heroStrategies;
        public List<CompsStrategy>? compsStrategies;
        public CardStatsData? cardStatsData;

        private static string strategyDataPath = Path.Combine(Paths.BepInExRootPath, PluginInfo.PARENT_PLUGIN_GUID, "StrategyData");
        private string heroStatsDataPath = Path.Combine(strategyDataPath, "HeroStats.json");
        private string heroStrategiesPath = Path.Combine(strategyDataPath, "HeroStrategies.json");
        private string compsStrategiesPath = Path.Combine(strategyDataPath, "CompsStrategies.json");
        private string cardStatsDataPath = Path.Combine(strategyDataPath, "CardStats.json");
        /// <summary>
        /// cardId → CardStat 的快速查找缓存，数据加载后一次性构建
        /// </summary>
        private Dictionary<string, CardStat> _cardStatDict;

        private FirestoneClient()
        {
            // 创建策略文件夹
            if (!Directory.Exists(strategyDataPath)) Directory.CreateDirectory(strategyDataPath);

            // 获取本地缓存数据
            heroStatsData = LoadLocal<HeroStatsData>(heroStatsDataPath);
            compsStrategies = LoadLocal<List<CompsStrategy>>(compsStrategiesPath);
            heroStrategies = LoadLocal<HeroStrategies>(heroStrategiesPath);

            cardStatsData = LoadLocal<CardStatsData>(cardStatsDataPath);
            if (cardStatsData != null)
            {
                // 一次性构建查找字典，避免每次 GetBestCard 时重建
                _cardStatDict = cardStatsData.cardStats
                    .Where(c => !string.IsNullOrEmpty(c.cardId))
                    .ToDictionary(c => c.cardId, c => c);
            }
        }

        /// <summary>
        /// 读取并反序列化本地 JSON 文件；文件不存在或解析失败时返回 null
        /// </summary>
        private static T? LoadLocal<T>(string path) where T : class
        {
            if (!File.Exists(path)) return null;
            try
            {
                return JsonConvert.DeserializeObject<T>(File.ReadAllText(path));
            }
            catch (Exception ex)
            {
                // 单个 JSON 损坏时只跳过该份数据，不影响其它数据加载与 AI 启动
                LogPrintUtils.Exception("FirestoneClient.LoadLocal", ex);
                return null;
            }
        }

        private static readonly Lazy<FirestoneClient> _lazy =
            new Lazy<FirestoneClient>(() => new FirestoneClient(), isThreadSafe: true);

        public static FirestoneClient Instance => _lazy.Value;

        /// <summary>
        /// 获取英雄选择统计
        /// </summary>
        /// <param name="statsParams"></param>
        public List<HeroStats> GetHeroPickStats(BattlegroundsHeroPickStatsParams statsParams)
        {
            List<HeroStats> heroStats = new List<HeroStats>();
            if (heroStatsData != null)
            {
                // 根据 statsParams 的 heroCardIds 筛选 heroStatsData.heroStats.heroCardId
                var filteredHeroStats = heroStatsData.heroStats
                    .Where(h => statsParams.heroCardIds.Contains(h.heroCardId))
                    .Select(h =>
                        {
                            HeroStats hs = h.CreateNewHeroStats();
                            hs.tribeStats = [.. hs.tribeStats.Where(t => statsParams.battlegroundsRaces.Contains(t.tribe))];
                            // 种族过滤后可能为空，Average 对空序列会抛 InvalidOperationException
                            hs.averagePositionByTribe = hs.tribeStats.Count > 0
                                ? hs.tribeStats.Average(t => t.averagePosition)
                                : null;
                            return hs;
                        })
                    .ToList();
                heroStats.AddRange(filteredHeroStats);
            }
            return heroStats;
        }

        /// <summary>
        /// 获取选择卡牌的最合适的卡牌
        /// </summary>
        /// <param name="choices"></param>
        /// <returns></returns>
        public Entity GetBestCard(List<Entity> choices)
        {
            if (choices == null || choices.Count == 0)
                return null;
            if (_cardStatDict == null)
                return choices.FirstOrDefault();

            // ===== 独立改造项目：阵容优先策略（机械 > 龙 > 原版）=====
            // GameState 取不到、开关关闭或未命中阵容时 IsActive 返回 false，自动回退原版逻辑
            bool compActive = CompStrategyHelper.IsActive(GameState.Get());

            Entity bestEntity = null;
            double? bestPlacement = double.MaxValue;

            foreach (var entity in choices)
            {
                var cardId = entity.GetCardId();
                if (string.IsNullOrEmpty(cardId)) continue;

                // 使用预缓存字典查找
                if (_cardStatDict.TryGetValue(cardId, out var stat))
                {
                    var placement = stat.averagePlacement;
                    if (!placement.HasValue) continue;

                    // 阵容加权：核心/补充/循环卡的等效名次下调，越小越优先
                    double score = placement.Value;
                    if (compActive)
                    {
                        double bonus = CompStrategyHelper.GetBonus(cardId);
                        if (bonus > 0)
                            score = placement.Value - bonus;
                    }

                    if (score < bestPlacement)
                    {
                        bestPlacement = score;
                        bestEntity = entity;
                    }
                }
            }

            return bestEntity ?? choices.FirstOrDefault(); // 保底返回第一个选项
        }

        /// <summary>
        /// 升级辅助日志的节流：同一回合只打一次
        /// </summary>
        private static int _assistLogTurn = -1;

        /// <summary>
        /// 根据当前酒馆等级，判断当前回合是否是该英雄的最佳升本回合
        /// </summary>
        /// <param name="currTurn"></param>
        /// <param name="currLevel"></param>
        /// <returns></returns>
        public bool DetermineUpgradeRound(int currTurn, int currLevel)
        {
            if (heroStrategies == null || currLevel > 6) return false;

            var basicCurve = heroStrategies.curves?.Find(x => x.id == "basic");
            if (basicCurve == null) return false;

            // ===== 独立改造项目：升本辅助（A. 断头兜底 + B. 错过追赶）=====
            // 原版只做"回合 + 等级精确匹配"，而 basic 曲线只写到第 7 回合，
            // 导致第 8 回合起 5/6 本永远不升；且错过一次就永久作废。
            bool assist = PluginConfig.enableUpgradeAssist == null || PluginConfig.enableUpgradeAssist.Value;
            if (assist)
            {
                // A. 断头兜底：曲线没有规则之后，到点就补升 5/6 本
                int turn5 = PluginConfig.upgradeTurn5 != null ? PluginConfig.upgradeTurn5.Value : 8;
                int turn6 = PluginConfig.upgradeTurn6 != null ? PluginConfig.upgradeTurn6.Value : 10;
                if (currLevel <= 4 && currTurn >= turn5)
                {
                    AssistLog(currTurn, currLevel, "曲线断头，补升5本");
                    return true;
                }
                if (currLevel == 5 && currTurn >= turn6)
                {
                    AssistLog(currTurn, currLevel, "曲线断头，补升6本");
                    return true;
                }

                // B. 错过追赶：取"已经过去的回合"里最高的目标等级，还没升到就补
                if (basicCurve.steps != null)
                {
                    int target = 0;
                    foreach (var s in basicCurve.steps)
                    {
                        if (s == null || s.turn > currTurn || s.actions == null) continue;
                        foreach (var a in s.actions)
                        {
                            if (a != null && a.type == "level" && a.param > target)
                                target = a.param;
                        }
                    }
                    // 曲线本身有 bug（toki 曲线写了不存在的 level 7），超过 6 的目标直接忽略
                    if (target > 6) target = 0;
                    if (target > currLevel)
                    {
                        AssistLog(currTurn, currLevel, $"曲线目标{target}本，追赶");
                        return true;
                    }
                }
            }

            // 原版逻辑：精确匹配当前回合 + 下一等级
            var step = basicCurve.steps?.Find(x => x.turn == currTurn);
            if (step?.actions == null || step.actions.Count == 0) return false;

            return step.actions.Any(a => a.type == "level" && a.param == currLevel + 1);
        }

        /// <summary>
        /// 升本辅助判定日志（同回合只打一次，避免刷屏）
        /// </summary>
        private static void AssistLog(int turn, int level, string reason)
        {
            if (_assistLogTurn == turn) return;
            _assistLogTurn = turn;
            LogPrintUtils.Info("[升本辅助]", $"第{turn}回合 当前{level}本 → {reason}，可升{level + 1}本");
        }
    }
}