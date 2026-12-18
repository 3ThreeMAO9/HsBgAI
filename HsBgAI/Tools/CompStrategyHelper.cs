using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Assets;
using BepInEx;
using Newtonsoft.Json.Linq;

namespace HsBgAI.Tools
{
    /// <summary>
    /// 多阵容优先策略（独立改造项目新增）。
    /// 优先级：本局种族池有机械 → 定向 mech_automaton（机械自动机）；
    ///         无机械但有龙   → 定向 dragon_end_of_turn（虚空幼龙）；
    ///         两者都没有     → 完全走原版默认策略。
    /// 由 EnableCompStrategy 开关控制（默认开启）。未命中时所有决策回退原版逻辑。
    /// 卡表从 Firestone 的 CompsStrategies.json 实时读取，不硬编码任何卡。
    /// </summary>
    public static class CompStrategyHelper
    {
        private const string COMP_MECH = "mech_automaton";
        private const string COMP_DRAGON = "dragon_end_of_turn";

        /// <summary>
        /// 锚点卡（硬核心）：整套阵容的地基，卖掉等于整套推倒重建。
        /// Firestone 数据只有 CORE/ADDON/CYCLE 三级，没有"谁最关键"的字段，
        /// 所以这里按机制指定，且只放少数几张，避免过度保护导致场面僵死。
        ///   mech_automaton      → BG_TTN_401 祖先自动机（阵容名即它：成长引擎，全靠亡语叠属性）
        ///                       → BG25_354 瑞文戴尔（整套唯一的亡语倍率件，卖掉伤害直接掉一档）
        ///   dragon_end_of_turn  → BG26_ICC_901 德拉卡里附魔师（回合结束触发两次，整套的倍率地基）
        /// </summary>
        private static readonly Dictionary<string, string[]> AnchorCards =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                { COMP_MECH, new[] { "BG_TTN_401", "BG25_354" } },
                { COMP_DRAGON, new[] { "BG26_ICC_901" } },
            };

        /// <summary>
        /// 不保护清单：这些卡虽然被标成 CORE，但机制上是随用随换的工具件，
        /// 满场面时应该优先卖掉腾位置，保护它们反而拖慢成型。
        ///   BG_DEEP_015 义肢假手（亡语贴磁力，买回来就能再用，不需要保）
        /// </summary>
        private static readonly Dictionary<string, string[]> IgnoreProtect =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                { COMP_MECH, new[] { "BG_DEEP_015" } },
            };

        /// <summary>
        /// 站位规则（独立改造项目新增）。
        /// 战棋从左往右依次攻击：先死的随从先触发亡语，倍率件越靠右越安全。
        /// 只用两档值，避免猜错位置枚举导致提交被服务器拒绝：
        ///   0 = 默认（追加到最右端）
        ///   1 = 最左端
        /// </summary>
        private static readonly Dictionary<string, string[]> PlaceLeft =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                // 亡语引擎 / 圣盾嘲讽件，靠左先死先触发、先挨刀
                { COMP_MECH, new[] { "BG_TTN_401", "BGS_012", "BG_BOT_911" } },
                { COMP_DRAGON, new[] { "BG37_011", "BG32_821" } },
            };

        private static readonly Dictionary<string, string[]> PlaceRight =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                // 倍率件，放最右最后才被打
                { COMP_MECH, new[] { "BG25_354" } },
                { COMP_DRAGON, new[] { "BG26_ICC_901" } },
            };

        private static readonly object _sync = new object();        private static string _raceKey;
        private static string _activeCompId;
        private static Dictionary<string, double> _weights = new Dictionary<string, double>();

        // 本局状态留档用（结算时写入 comp_history.csv）
        private static string _racesText = "";
        private static int _weightedCount = 0;
        private static string _lastWrittenUid;

        // 执行质量埋点：本局买到几张核心、卖掉几张阵容卡、是否卖掉过锚点卡
        private static string _statUid;
        private static int _coreBought;
        private static int _compSold;
        private static int _anchorSold;

        // 反空转：本局买入的随从实体 → 买入回合；卡号 → 最近一次卖出回合
        private static readonly Dictionary<int, int> _freshBuys = new Dictionary<int, int>();
        private static readonly Dictionary<string, int> _lastSellTurn =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>本局种族池文本（中文，/ 分隔）；用于结算留档</summary>
        public static string ActiveRacesText
        {
            get { return _racesText; }
        }

        /// <summary>本局被加权的卡牌数量；0 表示走原版</summary>
        public static int ActiveWeightedCount
        {
            get { return _weightedCount; }
        }

        /// <summary>开关是否开启</summary>
        public static bool Enabled
        {
            get { return PluginConfig.enableCompStrategy != null && PluginConfig.enableCompStrategy.Value; }
        }

        /// <summary>本局命中的目标阵容 ID；null 表示走原版</summary>
        public static string ActiveCompId
        {
            get { return _activeCompId; }
        }

        /// <summary>
        /// 判断本局是否启用阵容加权。种族池在一局内固定，用签名缓存，换局自动重算。
        /// 任何异常或数据缺失都返回 false，保证回退原版。
        /// </summary>
        public static bool IsActive(GameState gameState)
        {
            if (!Enabled || gameState == null)
            {
                _activeCompId = null;
                return false;
            }

            List<string> racesCN;
            try
            {
                var races = gameState.GetAvailableRacesInBattlegroundsExcludingAmalgam();
                if (races == null || races.Count == 0)
                {
                    _activeCompId = null;
                    return false;
                }
                racesCN = GameInfoUtils.ConvertRaceCN(races);
            }
            catch (Exception ex)
            {
                LogPrintUtils.Exception("[阵容策略] 读取种族池失败", ex);
                _activeCompId = null;
                return false;
            }

            if (racesCN == null || racesCN.Count == 0)
            {
                _activeCompId = null;
                return false;
            }

            racesCN.Sort();
            string key = string.Join(",", racesCN.ToArray());
            lock (_sync)
            {
                if (!string.Equals(key, _raceKey, StringComparison.Ordinal))
                {
                    _raceKey = key;
                    Resolve(racesCN);
                }
            }
            return _activeCompId != null && _weights.Count > 0;
        }

        /// <summary>按优先级确定本局目标阵容并载入加权表</summary>
        private static void Resolve(List<string> racesCN)
        {
            _activeCompId = null;
            _weights = new Dictionary<string, double>();
            _weightedCount = 0;

            string target = null;
            bool dragonEnabled = PluginConfig.enableDragonComp == null || PluginConfig.enableDragonComp.Value;
            if (racesCN.Contains("机械")) target = COMP_MECH;
            else if (racesCN.Contains("龙") && dragonEnabled) target = COMP_DRAGON;

            string raceText = string.Join("/", racesCN.ToArray());
            _racesText = raceText;

            if (target == null)
            {
                bool hasDragon = racesCN.Contains("龙");
                LogPrintUtils.Info("[阵容策略]", hasDragon
                    ? "本局种族池【" + raceText + "】有龙但龙阵容已关闭，走原版默认策略"
                    : "本局种族池【" + raceText + "】既无机械也无龙，走原版默认策略");
                return;
            }

            var weights = LoadCompWeights(target);
            if (weights == null || weights.Count == 0)
            {
                LogPrintUtils.Warning("[阵容策略]", "目标阵容【" + target + "】卡表加载失败，回退原版默认策略");
                return;
            }

            _activeCompId = target;
            _weights = weights;
            _weightedCount = weights.Count;
            LogPrintUtils.Info("[阵容策略]", "本局种族池【" + raceText + "】→ 目标阵容【" + target + "】，已加权 " + weights.Count + " 张卡");
        }

        /// <summary>
        /// 结算时把本局阵容信息追加到 HsAI\comp_history.csv，供战绩面板回看。
        /// 不改动 HsMod 的 bg_session.csv，避免影响微信推送与现有统计。
        /// 同一局（按 GameUid）只写一次。
        /// </summary>
        public static void WriteGameHistory(int place)
        {
            try
            {
                string uid = HsBgAI.GameUid;
                if (!string.IsNullOrEmpty(uid) && string.Equals(uid, _lastWrittenUid, StringComparison.Ordinal))
                    return;

                string dir = Path.Combine(Paths.BepInExRootPath, PluginInfo.PARENT_PLUGIN_GUID);
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "comp_history.csv");

                const string HEADER = "time;uid;place;comp;races;weighted;coreBought;compSold;anchorSold";

                string comp = _activeCompId == null ? "original" : _activeCompId;
                string races = string.IsNullOrEmpty(_racesText) ? "-" : _racesText;
                string newRow = string.Format("{0:yyyy-MM-dd HH:mm:ss};{1};{2};{3};{4};{5};{6};{7};{8}",
                    DateTime.Now, uid, place, comp, races, _weightedCount, _coreBought, _compSold, _anchorSold);

                // 旧版表头只有 6 列：整表重写一次，旧行补 0，避免新旧格式混在一起
                var lines = new List<string>();
                if (File.Exists(path))
                {
                    foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
                    {
                        var ln = raw.Trim();
                        if (ln.Length == 0 || ln.StartsWith("time;", StringComparison.Ordinal)) continue;
                        var parts = ln.Split(';');
                        if (parts.Length < 9)
                            parts = parts.Concat(Enumerable.Repeat("0", 9 - parts.Length)).ToArray();
                        lines.Add(string.Join(";", parts.Take(9)));
                    }
                }
                lines.Insert(0, HEADER);
                lines.Add(newRow);
                File.WriteAllLines(path, lines, new UTF8Encoding(false));
                _statUid = uid;
                _lastWrittenUid = uid;

                LogPrintUtils.Info("[阵容策略]", "本局结算留档：名次" + place + " / 阵容【" + comp + "】/ 种族池【" + races
                    + "】/ 核心买入" + _coreBought + " / 阵容卡卖出" + _compSold + " / 锚点卖出" + _anchorSold);
            }
            catch (Exception ex)
            {
                LogPrintUtils.Exception("[阵容策略] 写入阵容历史失败", ex);
            }
        }

        /// <summary>从 CompsStrategies.json 读取指定阵容的卡表，按 CORE/ADDON/CYCLE 赋权</summary>
        private static Dictionary<string, double> LoadCompWeights(string compId)
        {
            var result = new Dictionary<string, double>();
            try
            {
                string path = Path.Combine(Paths.BepInExRootPath, PluginInfo.PARENT_PLUGIN_GUID, "StrategyData", "CompsStrategies.json");
                if (!File.Exists(path))
                {
                    LogPrintUtils.Warning("[阵容策略]", "未找到阵容数据: " + path);
                    return result;
                }

                var arr = JArray.Parse(File.ReadAllText(path));
                var comp = arr.FirstOrDefault(x =>
                    string.Equals((string)x["compId"], compId, StringComparison.OrdinalIgnoreCase));
                var cards = comp == null ? null : comp["cards"] as JArray;
                if (cards == null) return result;

                foreach (var c in cards)
                {
                    string cardId = (string)c["cardId"];
                    string status = (string)c["status"];
                    double w = 0.0;
                    switch (status)
                    {
                        case "CORE":
                            w = PluginConfig.compCoreWeight.Value;
                            break;
                        case "ADDON":
                            w = PluginConfig.compAddonWeight.Value;
                            break;
                        case "CYCLE":
                            w = PluginConfig.compCycleWeight.Value;
                            break;
                        default:
                            break;
                    }
                    if (string.IsNullOrEmpty(cardId) || w <= 0) continue;
                    // 同一张卡可能同时被标为 CORE 与 CYCLE，取较高权重
                    if (!result.ContainsKey(cardId) || w > result[cardId]) result[cardId] = w;
                }
            }
            catch (Exception ex)
            {
                LogPrintUtils.Exception("[阵容策略] 加载卡表失败", ex);
            }
            return result;
        }

        /// <summary>返回某卡的加权值；非目标阵容卡返回 0</summary>
        public static double GetBonus(string cardId)
        {
            if (string.IsNullOrEmpty(cardId)) return 0.0;
            return _weights.TryGetValue(cardId, out var w) ? w : 0.0;
        }

        /// <summary>
        /// 该卡是否属于本局目标阵容、且需要保护不被优先卖出。
        /// CORE 卡始终保护；ADDON 卡由 ProtectAddonCards 控制（瑞文戴尔这类倍率件）。
        /// CYCLE 卡只是填充，不保护。
        /// </summary>
        public static bool IsProtectedCard(string cardId)
        {
            return GetSellPriority(cardId) > 0;
        }

        /// <summary>
        /// 卖出优先级（数值越小越先卖）：
        ///   0 = 非阵容卡 / 阵容未命中（随便卖）
        ///   1 = 阵容普通件（CORE、ADDON）
        ///   2 = 锚点卡（硬核心，最后才动）
        /// 全部返回 0 时表示保护未启用，行为与改版前一致。
        /// </summary>
        public static int GetSellPriority(string cardId)
        {
            if (string.IsNullOrEmpty(cardId)) return 0;
            if (_activeCompId == null) return 0;
            if (PluginConfig.enableSellProtect != null && !PluginConfig.enableSellProtect.Value) return 0;

            double w = GetBonus(cardId);
            if (w <= 0) return 0;

            // 工具件不保护：优先卖掉腾位置
            if (IgnoreProtect.TryGetValue(_activeCompId, out var ignores) && ignores != null)
            {
                foreach (var id in ignores)
                {
                    if (string.Equals(id, cardId, StringComparison.OrdinalIgnoreCase))
                        return 0;
                }
            }

            // 锚点卡：无论如何最后卖
            if (AnchorCards.TryGetValue(_activeCompId, out var anchors) && anchors != null)
            {
                foreach (var id in anchors)
                {
                    if (string.Equals(id, cardId, StringComparison.OrdinalIgnoreCase))
                        return 2;
                }
            }

            double coreW = PluginConfig.compCoreWeight != null ? PluginConfig.compCoreWeight.Value : 1.5f;
            if (w >= coreW - 0.0001) return 1;

            bool protectAddon = PluginConfig.protectAddonCards == null || PluginConfig.protectAddonCards.Value;
            double addonW = PluginConfig.compAddonWeight != null ? PluginConfig.compAddonWeight.Value : 0.5f;
            return (protectAddon && w >= addonW - 0.0001) ? 1 : 0;
        }

        /// <summary>本局锚点卡名称，用于日志</summary>
        public static string AnchorCardsText()
        {
            if (_activeCompId != null && AnchorCards.TryGetValue(_activeCompId, out var a) && a != null)
                return string.Join(",", a);
            return "-";
        }

        /// <summary>
        /// 出牌时的插入位置：返回 1 = 最左端，0 = 默认（追加到最右）。
        /// 阵容未命中或开关关闭时一律返回 0，行为与原版一致。
        /// </summary>
        public static int GetPlayPosition(string cardId)
        {
            if (string.IsNullOrEmpty(cardId)) return 0;
            if (_activeCompId == null) return 0;
            if (PluginConfig.enableCompPosition != null && !PluginConfig.enableCompPosition.Value) return 0;

            if (PlaceLeft.TryGetValue(_activeCompId, out var left) && left != null)
            {
                foreach (var id in left)
                    if (string.Equals(id, cardId, StringComparison.OrdinalIgnoreCase)) return 1;
            }
            // PlaceRight 命中即 0；表存在只为表达意图，便于以后改多档
            return 0;
        }

        /// <summary>站位意图文字，用于日志</summary>
        public static string DescribePosition(int position)
        {
            return position == 1 ? "最左" : "默认最右";
        }

        /// <summary>换局时清零埋点计数（按 GameUid 判断）</summary>
        private static void EnsureStatGame()
        {
            string uid = HsBgAI.GameUid;
            if (string.Equals(uid, _statUid, StringComparison.Ordinal)) return;
            _statUid = uid;
            _coreBought = 0;
            _compSold = 0;
            _anchorSold = 0;
            _freshBuys.Clear();
            _lastSellTurn.Clear();
        }

        /// <summary>记录买到的阵容卡（CORE 级才计入核心数）</summary>
        public static void RecordBuy(string cardId)
        {
            if (string.IsNullOrEmpty(cardId) || _activeCompId == null) return;
            double w = GetBonus(cardId);
            if (w <= 0) return;
            EnsureStatGame();
            double coreW = PluginConfig.compCoreWeight != null ? PluginConfig.compCoreWeight.Value : 1.5f;
            if (w >= coreW - 0.0001) _coreBought++;
        }

        /// <summary>记录卖出的阵容卡（锚点卡单独计数，用于判断保护是否失效）</summary>
        public static void RecordSell(string cardId)
        {
            if (string.IsNullOrEmpty(cardId) || _activeCompId == null) return;
            if (GetBonus(cardId) <= 0) return;
            EnsureStatGame();
            if (GetSellPriority(cardId) == 2) _anchorSold++;
            else _compSold++;
        }

        // ===================== 反空转（v8） =====================
        // 现象：单局买入 20 次、卖出 17 次，救援机器人买 2 卖 2、复活的骑兵买 2 卖 1。
        // 根因：场面满时"买→腾位→卖"的循环里不认"这张是刚买的"，同一张卡反复买进卖出，每次白亏 3 块。
        // 处理：刚买的随从在 freshProtectTurns 回合内排到卖出队尾；
        //       买过又卖掉（场上/手牌都已无此卡）的卡号，noRebuyTurns 回合内不再买。

        /// <summary>反空转总开关</summary>
        private static bool AntiChurnOn()
        {
            return PluginConfig.enableAntiChurn == null || PluginConfig.enableAntiChurn.Value;
        }

        /// <summary>记录买入（实体 + 卡号 + 回合），供卖出侧判断"这张是刚买的"</summary>
        public static void NotePurchase(int entityId, string cardId)
        {
            EnsureStatGame();
            int turn = GameInfoUtils.BattleTurnCounter;
            if (entityId > 0) _freshBuys[entityId] = turn;
        }

        /// <summary>记录卖出（卡号 → 回合），供买入侧判断"这张是不是刚卖掉的"</summary>
        public static void NoteSell(string cardId)
        {
            if (string.IsNullOrEmpty(cardId)) return;
            EnsureStatGame();
            _lastSellTurn[cardId] = GameInfoUtils.BattleTurnCounter;
        }

        /// <summary>该随从是否刚买入（未满保护回合数）；用于卖出时排到队尾</summary>
        public static bool IsFreshPurchase(int entityId)
        {
            if (!AntiChurnOn() || entityId <= 0) return false;
            int turns = PluginConfig.freshProtectTurns != null ? PluginConfig.freshProtectTurns.Value : 2;
            if (turns <= 0) return false;
            if (!_freshBuys.TryGetValue(entityId, out int buyTurn)) return false;
            return GameInfoUtils.BattleTurnCounter - buyTurn < turns;
        }

        /// <summary>
        /// 该卡号是否"最近买过、且已经不在场上/手牌里"（=买了又卖掉）。
        /// 命中则该卡本轮不再买入，避免"卖了又买回来"的循环。
        /// 若场上或手牌还有同卡，说明在凑三连，不拦。
        /// </summary>
        public static bool IsChurnCard(string cardId)
        {
            if (!AntiChurnOn() || string.IsNullOrEmpty(cardId)) return false;
            int turns = PluginConfig.noRebuyTurns != null ? PluginConfig.noRebuyTurns.Value : 3;
            if (turns <= 0) return false;

            // 以"卖出时间"为准：卖出后 N 回合内不再买回同一张卡
            // （旧版按"买入时间"记，买→卖→再买跨了 N 回合就漏判，实测气泡枪手买2卖2没拦住）
            if (!_lastSellTurn.TryGetValue(cardId, out int sellTurn)) return false;
            if (GameInfoUtils.BattleTurnCounter - sellTurn >= turns) return false;

            // 真凑三连放行：手上/场上已有 ≥2 张同名卡，买了才能合成金卡
            // （旧版 ≥1 就放行，导致"手里正好有一张马上要被卖的旧卡"也被误判成凑三连）
            return OwnCountOf(cardId) < 2;
        }

        /// <summary>场上与手牌中该卡号的数量</summary>
        public static int OwnCountOf(string cardId)
        {
            if (string.IsNullOrEmpty(cardId)) return 0;
            int n = 0;
            var minions = GameInfoUtils.OwnMinions;
            if (minions != null)
            {
                foreach (var c in minions)
                {
                    var e = c == null ? null : c.GetEntity();
                    if (e != null && string.Equals(e.GetCardId(), cardId, StringComparison.OrdinalIgnoreCase)) n++;
                }
            }
            var hands = GameInfoUtils.OwnHands;
            if (hands != null)
            {
                foreach (var c in hands)
                {
                    var e = c == null ? null : c.GetEntity();
                    if (e != null && string.Equals(e.GetCardId(), cardId, StringComparison.OrdinalIgnoreCase)) n++;
                }
            }
            return n;
        }
    }
}
