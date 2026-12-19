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
                    if (placement.HasValue && placement < bestPlacement)
                    {
                        bestPlacement = placement;
                        bestEntity = entity;
                    }
                }
            }

            return bestEntity ?? choices.FirstOrDefault(); // 保底返回第一个选项
        }

        /// <summary>
        /// 火石卡牌平均名次（越小越好）；没有该卡数据时返回 null
        /// </summary>
        public double? GetAveragePlacement(string cardId)
        {
            if (string.IsNullOrEmpty(cardId) || _cardStatDict == null) return null;
            return _cardStatDict.TryGetValue(cardId, out var stat) ? stat.averagePlacement : null;
        }

        /// <summary>
        /// 根据当前酒馆等级，判断当前回合是否是该英雄的最佳升本回合
        /// </summary>
        /// <param name="currTurn"></param>
        /// <param name="currLevel"></param>
        /// <returns></returns>
        /// 火石 basic 曲线只定义了 2/5/7 回合升到 2/3/4 星，没有 5/6 星；用默认节奏兜底
        private const int DefaultUpgrade5Turn = 9;
        private const int DefaultUpgrade6Turn = 11;

        /// <summary>
        /// 当前回合是否应该升本（补升制）：
        ///  - 火石 basic 曲线里“升到下一星”的目标回合已到达（turn &lt;= 当前回合）即允许升本；
        ///    错过原始回合（被战斗/重连/买牌花光铸币耽误）后，以后每回合都可补升，不再永久卡星。
        ///  - 5/6 星曲线未定义，按默认回合（第 9 / 11 回合）兜底。
        /// 是否付得起铸币仍由调用方（Upgrade / TryRuleUpgrade）检查。
        /// </summary>
        public bool DetermineUpgradeRound(int currTurn, int currLevel)
        {
            // 原版模式：严格按火石 basic 曲线“本回合升到下一星”，错过即不补升（与上游 5e831f9 一致）
            if (RuntimeMode.UseOriginal)
            {
                if (heroStrategies == null || currLevel > 6) return false;
                var basicCurve = heroStrategies.curves?.Find(x => x.id == "basic");
                if (basicCurve == null) return false;
                var step = basicCurve.steps?.Find(x => x.turn == currTurn);
                if (step?.actions == null || step.actions.Count == 0) return false;
                return step.actions.Any(a => a.type == "level" && a.param == currLevel + 1);
            }
            if (currLevel >= 6) return false;
            int nextLevel = currLevel + 1;
            if (nextLevel == 5) return currTurn >= RuleTuning.Upgrade5Turn;
            if (nextLevel == 6) return currTurn >= RuleTuning.Upgrade6Turn;

            var steps = heroStrategies?.curves?.Find(x => x.id == "basic")?.steps;
            if (steps == null || steps.Count == 0) return false;

            bool hasRule = false;
            int targetTurn = int.MaxValue;
            foreach (var step in steps)
            {
                if (step?.actions == null || step.actions.Count == 0) continue;
                foreach (var a in step.actions)
                {
                    if (a == null || a.type != "level" || a.param != nextLevel) continue;
                    hasRule = true;
                    if (step.turn < targetTurn) targetTurn = step.turn;
                }
            }
            if (!hasRule) return false;
            return currTurn >= targetTurn;
        }
    }
}