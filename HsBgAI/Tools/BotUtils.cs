using System.Reflection;
using System.Text;
using Assets;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using Hearthstone.DataModels;
using Hearthstone.Progression;
using Hearthstone.UI;
using HsBgAI.Enums;
using HsBgAI.Firestone;
using HsFirestone.Models;
using PegasusShared;
using PegasusUtil;

namespace HsBgAI.Tools
{
    public class BotUtils
    {
        /// <summary>规则链最近一次成功动作的细节（卡牌名/目标/升本星级），供规则模式分析日志使用</summary>
        public static string LastRuleInfo = "";

        // ====================== 规则模式经济/卖牌/刷新状态 ======================
        private static string _ruleTurnKey = "";
        private static int _ruleSellCount;      // 仅统计/日志用，不限制次数
        private static int _ruleRefreshCount;
        private static string _saveLogKey = "";
        /// <summary>本回合刚从手牌打出的随从 entityId：不得再被满场换牌当成“最弱可卖”卖掉，
        /// 否则会 play→sell→play 循环（回9 连打带卖 3 张、白丢一只 16/18 旱地元素）</summary>
        private static readonly HashSet<int> _rulePlayedThisTurn = new HashSet<int>();

        /// <summary>每回合重置卖牌/刷新计数（以 对局GameUid + 战旗回合数 为键）；同时检查规则参数文件是否被复盘更新</summary>
        private static void SyncRuleTurnState()
        {
            RuleTuning.RefreshIfChanged();
            string key;
            try { key = (HsBgAI.GameUid ?? "") + "|" + GameInfoUtils.BattleTurnCounter; }
            catch { key = ""; }
            if (key != _ruleTurnKey)
            {
                _ruleTurnKey = key;
                _ruleSellCount = 0;
                _ruleRefreshCount = 0;
                _rulePlayedThisTurn.Clear();
            }
        }

        private static int CardCost(Card card)
        {
            try
            {
                var e = card?.GetEntity();
                if (e == null) return int.MaxValue;
                int rt = e.GetRealTimeCost();
                return rt > 0 ? rt : e.GetCost();
            }
            catch { return int.MaxValue; }
        }

        /// <summary>
        /// 是否处于“攒钱升本”状态：火石回合表判定该升本、但当前铸币不够升本费用。
        /// 此时本回合不再买牌/刷新/放技能，只打 0 费牌，攒够下回合直接升。
        /// </summary>
        public static bool IsSavingForUpgrade()
        {
            try
            {
                SyncRuleTurnState();
                if (!RuleTuning.SaveForUpgrade) return false;
                var up = GameInfoUtils.UpgradeButtonCard;
                if (up?.GetEntity() == null) return false;
                if (!FirestoneClient.Instance.DetermineUpgradeRound(GameInfoUtils.BattleTurnCounter, GameInfoUtils.OwnTavernTier))
                    return false;
                int cost = up.GetEntity().GetCost();
                if (cost <= 0) cost = up.GetEntity().GetRealTimeCost();
                if (cost <= 0) return false;
                // 下回合最大铸币也够不着就不攒，避免永远不买牌
                if (cost > GameInfoUtils.OwnMaxMana + 1) return false;
                bool saving = GameInfoUtils.OwnMana < cost;
                if (saving && _saveLogKey != _ruleTurnKey)
                {
                    _saveLogKey = _ruleTurnKey;
                    LogPrintUtils.Info(Utils.GetCallingMethod(),
                        $"攒钱升本：当前 {GameInfoUtils.OwnMana}/{cost} 币，本回合不买牌/不刷新/不放技能");
                }
                return saving;
            }
            catch { return false; }
        }

        /// <summary>
        /// 判断当前是否投降
        /// </summary>
        /// <param name="score"></param>
        /// <param name="base_rank"></param>
        /// <returns></returns>
        public static ConcedeState CheckConcedeState(int score, out int base_rank)
        {
            // 基准分段的起点
            int baseSegment = score / 500 * 500;
            int upperLimit = baseSegment + 350;  // 当段基准+350
            int lowerLimit = baseSegment + 100;  // 基准值
            base_rank = baseSegment;
            if (score >= upperLimit)
            {
                return ConcedeState.START;  // 大于当段基准+350，开始投降
            }
            else if (score <= lowerLimit)
            {
                return ConcedeState.STOP;   // 低于基准，停止投降
            }
            else
            {
                return ConcedeState.CONTINUE;  // 其余情况保持状态
            }
        }

        /// <summary>
        /// 进入酒馆战旗
        /// </summary>
        public static void EnterBattleGrounds(bool running)
        {
            if (SceneMgr.Get().GetMode() != SceneMgr.Mode.HUB && SceneMgr.Get().GetMode() != SceneMgr.Mode.BACON)
            {
                LogPrintUtils.Info(Utils.GetCallingMethod(), "当前不在主页面");
                return;
            }
            if (GameMgr.Get().IsFindingGame())
            {
                LogPrintUtils.Info(Utils.GetCallingMethod(), "已在搜索游戏");
                return;
            }
            if (!running)
            {
                LogPrintUtils.Info(Utils.GetCallingMethod(), "用户主动停止插件运行...");
                return;
            }
            GameMgr.Get().FindGame(GameType.GT_BATTLEGROUNDS, FormatType.FT_WILD, 3459, 0, 0L, null, null, false, null, null, 0L, GameType.GT_UNKNOWN, 0);
            return;
        }

        /// <summary>
        /// 选择英雄
        /// </summary>
        /// <returns></returns>
        public static async UniTask<bool> ChooseHero()
        {
            var mulliganManager = MulliganManager.Get();
            if (mulliganManager == null)
                return false;
            var cards = mulliganManager.GetStartingCards();
            if (cards == null || cards.Count == 0)
                return false;
            var gameState = GameState.Get();
            if (gameState == null)
            {
                LogPrintUtils.Warning(Utils.GetCallingMethod(), "GameState is null（对局尚未开始或已结束）");
                return false;
            }
            LogPrintUtils.Info(Utils.GetCallingMethod(), $"英雄池【{string.Join(", ", cards.Select(card => card.GetEntity().GetName()))}】");
            LogPrintUtils.Info(Utils.GetCallingMethod(), $"种族池【{string.Join(", ", GameInfoUtils.ConvertRaceCN(gameState.GetAvailableRacesInBattlegroundsExcludingAmalgam()))}】");
            string[] heroCardIdArr = [.. cards
                .Where(x => !x.GetEntity().HasTag(GAME_TAG.BACON_LOCKED_MULLIGAN_HERO))
                .Select(x => x.GetEntity().GetCardId())];
            var HeroPickStatsParams = new BattlegroundsHeroPickStatsParams
            {
                heroCardIds = [.. heroCardIdArr],
                battlegroundsRaces = [.. gameState.GetAvailableRacesInBattlegroundsExcludingAmalgam().Select(x => (int)x)]
            };
            // 获取英雄选择数据
            var BattlegroundsHeroPickStats = FirestoneClient.Instance.GetHeroPickStats(HeroPickStatsParams);
            if (BattlegroundsHeroPickStats == null)
            {
                if (cards[1].GetEntity().IsHero())
                {
                    mulliganManager.ToggleHoldState(cards[1]);
                    var methodInfo = typeof(MulliganManager).GetMethod("OnMulliganButtonReleased", BindingFlags.NonPublic | BindingFlags.Instance);
                    methodInfo.Invoke(MulliganManager.Get(), [null]);
                    Traverse.Create(mulliganManager).Method("OnMulliganButtonReleased", new object[] { null }).GetValue();
                    LogPrintUtils.Info(Utils.GetCallingMethod(), $"英雄选择【{cards[1].GetEntity().GetName()}】");
                }
            }
            else
            {
                var list = new List<(Card card, float? AveragePosition, float? AveragePositionByTribe)>();
                foreach (var x in BattlegroundsHeroPickStats)
                {
                    var card = cards.Where(y => y.GetEntity().GetCardId() == x.heroCardId).FirstOrDefault();
                    LogPrintUtils.Info(Utils.GetCallingMethod(), $"英雄【{card.GetEntity().GetName()}】 平均排名【{x.averagePosition}】 当前种族平均排名【{x.averagePositionByTribe}】");
                    list.Add((card, x.averagePosition, x.conservativePositionEstimate));
                }
                var bestHero = list.OrderBy(x => x.AveragePosition).ThenBy(x => x.AveragePositionByTribe).FirstOrDefault();
                if (!bestHero.Equals(default((Card card, double AveragePosition, double AveragePositionByTribe))))
                {
                    mulliganManager.ToggleHoldState(bestHero.card);
                    await UniTask.Delay(3000);
                    var methodInfo = typeof(MulliganManager).GetMethod("OnMulliganButtonReleased", BindingFlags.NonPublic | BindingFlags.Instance);
                    methodInfo.Invoke(MulliganManager.Get(), [null]);
                    Traverse.Create(mulliganManager).Method("OnMulliganButtonReleased", new object[] { null }).GetValue();
                    LogPrintUtils.Info(Utils.GetCallingMethod(), $"英雄选择【{bestHero.card.GetEntity()?.GetName()}】");
                }
            }
            return false;
        }

        /// <summary>
        /// 选择卡牌
        /// </summary>
        /// <returns></returns>
        public static bool ChooseBattlegroundCard()
        {
            GameState gameState = GameState.Get();
            if (gameState == null || !gameState.IsInChoiceMode())
                return false;
            var entities = gameState.GetFriendlyEntityChoices()?.Entities?
                .Select(id => gameState.GetEntity(id))
                .Where(e => e != null) // 过滤无效实体
                .ToList() ?? new List<Entity>();
            if (entities.Count >= 1)
            {
                var entity = FirestoneClient.Instance.GetBestCard(entities);
                var nameList = entities.Select(entity => entity.GetName()).ToList();
                LogPrintUtils.Info(Utils.GetCallingMethod(), $"卡牌多选一 [{string.Join(",", nameList)}] => 选择【{entity.GetName()}】");
                gameState.AddChosenEntity(entity);
                gameState.SendChoices();
            }
            else LogPrintUtils.Info(Utils.GetCallingMethod(), "卡牌多选一不存在!");
            return true;
        }

        /// <summary>
        /// 卖出所有卡牌
        /// </summary>
        /// <returns></returns>
        public static bool SellAllCard()
        {
            GameState gameState = GameState.Get();
            if (gameState == null)
            {
                LogPrintUtils.Warning(Utils.GetCallingMethod(), "GameState is null（对局尚未开始或已结束）");
                return false;
            }
            List<Card> sellCards = GameInfoUtils.GetBuyOrSellCards(2);
            if (sellCards == null || sellCards.Count == 0)
                return false;
            if (GameInfoUtils.OwnMinions == null || GameInfoUtils.OwnHands == null)
                return false;
            var options = gameState.GetOptionsPacket()?.List;
            if (options == null) return false;

            bool anySold = false;
            foreach (Card card in sellCards)
            {
                if (TrySellCard(gameState, options, card))
                    anySold = true;
            }
            return anySold;
        }

        /// <summary>
        /// 升本
        /// </summary>
        /// <returns></returns>
        public static bool Upgrade()
        {
            if (!TryGetOptions(out var gameState, out var options)) return false;
            if (GameInfoUtils.UpgradeButtonCard == null) return false;
            bool canUpgrade = FirestoneClient.Instance.DetermineUpgradeRound(GameInfoUtils.BattleTurnCounter, GameInfoUtils.OwnTavernTier);
            if (!canUpgrade)
            {
                if (HsBgAI.upgradePrintTurn1 != GameInfoUtils.BattleTurnCounter)
                {
                    HsBgAI.upgradePrintTurn1 = GameInfoUtils.BattleTurnCounter;
                    LogPrintUtils.Info(Utils.GetCallingMethod(), $"当前第{GameInfoUtils.BattleTurnCounter}回合，不是{GameInfoUtils.OwnHero.GetName()}的最佳升{GameInfoUtils.OwnTavernTier + 1}本回合...");
                }
                return false;
            }
            if (HsBgAI.upgradePrintTurn2 != GameInfoUtils.BattleTurnCounter)
            {
                HsBgAI.upgradePrintTurn2 = GameInfoUtils.BattleTurnCounter;
                LogPrintUtils.Info(Utils.GetCallingMethod(), $"可用:{GameInfoUtils.OwnMana} 需求:{GameInfoUtils.UpgradeButtonCard.GetEntity().GetCost()} 可升本:{GameInfoUtils.UpgradeButtonCard.HasEnoughManaToPlay()}");
            }
            if (!GameInfoUtils.UpgradeButtonCard.HasEnoughManaToPlay())
                return false;
            int optionIndex = GameInfoUtils.GetOptionIndexFromCard(options, GameInfoUtils.UpgradeButtonCard);
            if (optionIndex == -1)
                return false;
            LastRuleInfo = $"升{GameInfoUtils.OwnTavernTier + 1}星";
            SubmitOption(gameState, optionIndex);
            return true;
        }

        /// <summary>
        /// 购买卡牌
        /// </summary>
        /// <returns></returns>
        public static bool BuyCard()
        {
            if (!TryGetOptions(out var gameState, out var options)) return false;
            SyncRuleTurnState();
            if (IsSavingForUpgrade()) return false;
            List<Card> buyCards = GameInfoUtils.GetBuyOrSellCards(1);
            if (buyCards == null || buyCards.Count == 0)
                return false;

            // 买牌按评分挑，而不是从左到右买第一张：
            // 能成三连/对子的牌、当前热门阵容核心优先，其次火石平均名次/身材；杂牌低于阈值不买，钱留给刷新/技能/升本
            var ctx = RuleHeuristics.BuildCompContext(GameInfoUtils.OwnMinions, GameInfoUtils.OwnHands);
            int mana = GameInfoUtils.OwnMana;
            Card chosen = null;
            double bestScore = double.MinValue;
            foreach (Card card in buyCards)
            {
                var e = card?.GetEntity();
                if (e == null) continue;
                int c = CardCost(card);
                // 酒馆战棋里买入的随从/酒馆法术从手牌打出不再花铸币（日志已证实 0 币仍能打出），
                // 之前“预留同额打出费”会让 4 币时买不了 3 费牌、金币白留到回合结束，这里只判买不买得起
                if (c > mana) continue;
                if (GameInfoUtils.GetOptionIndexFromCard(options, card) < 0) continue;
                if (!RuleHeuristics.IsWorthBuying(e, ctx)) continue;
                double s = RuleHeuristics.CardScore(e, ctx);
                if (s > bestScore) { bestScore = s; chosen = card; }
            }
            if (chosen == null) return false;

            int optionIndex = GameInfoUtils.GetOptionIndexFromCard(options, chosen);
            if (optionIndex < 0) return false;
            int subOptionId = -1;
            if (!GameInfoUtils.PlayOption(options[optionIndex], out int targetEntityId, out subOptionId, cardsList =>
            {
                var result_card = RuleHeuristics.PickTarget(chosen, cardsList);
                return (result_card != null, result_card);
            }))
            {
                return false;
            }
            var targetEntity = gameState.GetEntity(targetEntityId);
            LogPrintUtils.Info(Utils.GetCallingMethod(), $"购买卡牌【{targetEntity.GetName()}】（评分{bestScore:F1}）");
            LastRuleInfo = targetEntity.GetName() ?? "";
            SubmitOption(gameState, optionIndex, targetEntityId, subOptionId);
            return true;
        }

        /// <summary>
        /// 购买指定的卡牌（LLM 选中后调用）
        /// </summary>
        public static bool BuyChosenCard(Card card)
        {
            if (card?.GetEntity() == null) return false;
            if (!TryGetOptions(out var gameState, out var options)) return false;
            int optionIndex = GameInfoUtils.GetOptionIndexFromCard(options, card);
            if (optionIndex < 0) return false;
            int subOptionId = -1;
            if (!GameInfoUtils.PlayOption(options[optionIndex], out int targetEntityId, out subOptionId, cardsList =>
            {
                var result_card = RuleHeuristics.PickTarget(card, cardsList);
                bool noTargetNeeded = cardsList == null || cardsList.Count == 0;
                return (result_card != null || noTargetNeeded, result_card);
            }))
            {
                return false;
            }
            var targetEntity = gameState.GetEntity(targetEntityId);
            string name = targetEntity?.GetName() ?? card.GetEntity().GetName();
            LogPrintUtils.Info(Utils.GetCallingMethod(), $"购买卡牌【{name}】（LLM 选择）");
            SubmitOption(gameState, optionIndex, targetEntityId, subOptionId);
            return true;
        }

        /// <summary>
        /// 打出指定的手牌（LLM 选中后调用）
        /// </summary>
        public static bool PlayChosenCard(Card card)
        {
            if (card?.GetEntity() == null) return false;
            if (!TryGetOptions(out var gameState, out var options)) return false;
            SyncRuleTurnState();
            var entity = card.GetEntity();
            var ownMinions = GameInfoUtils.OwnMinions;
            if (ownMinions != null && ownMinions.Count >= 7 && entity.IsMinion())
            {
                // 满场时不再帮 LLM 自动卖随从凑位：直接拒绝，回退规则层（避免模型顺手拆核心/场面）
                LogPrintUtils.Info(Utils.GetCallingMethod(), "场面已满，无法打出随从（LLM 选择被拒绝）");
                return false;
            }
            int optionIndex = GameInfoUtils.GetOptionIndexFromCard(options, card);
            if (optionIndex < 0)
            {
                LogPrintUtils.Warning(Utils.GetCallingMethod(),
                    $"打出失败：找不到选项 卡={entity.GetName()}({entity.GetCardId()}) 选项数={options.Count}");
                return false;
            }
            var opt = options[optionIndex];
            if (!GameInfoUtils.PlayOption(opt, out int targetEntityId, out int subOptionId, cards =>
            {
                var result = RuleHeuristics.PickTarget(card, cards);
                bool noTargetNeeded = cards == null || cards.Count == 0;
                return (result != null || noTargetNeeded, result);
            }))
            {
                LogPrintUtils.Warning(Utils.GetCallingMethod(),
                    $"打出失败：PlayOption 失败 卡={entity.GetName()}({entity.GetCardId()}) PlayError={opt.Main.PlayErrorInfo.PlayError} " +
                    $"目标数={opt.Main.Targets?.Count ?? 0} 子选项数={opt.Subs?.Count ?? 0} 费用={entity.GetCost()} 铸币={GameInfoUtils.OwnMana}");
                return false;
            }
            int pos = entity.IsMinion() ? RuleHeuristics.ChooseInsertPosition(card, ownMinions) : 0;
            var targetEntity = gameState.GetEntity(targetEntityId);
            var targetInfo = targetEntity != null ? $" 目标【{targetEntity.GetName()}】" : "";
            LogPrintUtils.Info(Utils.GetCallingMethod(), $"使用卡牌【{entity.GetName()}】{targetInfo}{(entity.IsMinion() ? $" 站位={pos}" : "")}（LLM 选择）");
            if (entity.IsMinion()) _rulePlayedThisTurn.Add(entity.GetEntityId());
            SubmitOption(gameState, optionIndex, targetEntityId, subOptionId, pos);
            return true;
        }

        /// <summary>
        /// 卖出指定的随从（LLM 选中后调用）：目标选中所选卡本身，而不是规则里的"身材最小"
        /// </summary>
        public static bool SellChosenCard(Card card)
        {
            if (card?.GetEntity() == null) return false;
            if (!TryGetOptions(out var gameState, out var options)) return false;
            var entity = card.GetEntity();
            int cardEntityId = entity.GetEntityId();

            // 真正的卖牌入口是卖牌区（ZoneMoveMinionHoverTarget，slot=2）的选项，再在目标列表中选要卖的随从，
            // 与规则层 TrySellCard 同一路径；之前直接用场上随从自己的选项"无目标直接提交"是空操作（假成功）。
            var sellArea = GameInfoUtils.GetBuyOrSellCards(2);
            var diag = new StringBuilder();
            if (sellArea != null && sellArea.Count > 0)
            {
                foreach (var areaCard in sellArea)
                {
                    if (areaCard?.GetEntity() == null) continue;
                    int idx = GameInfoUtils.GetOptionIndexFromCard(options, areaCard);
                    if (idx < 0)
                    {
                        diag.Append("[无选项]");
                        continue;
                    }
                    var opt = options[idx];
                    var err = opt.Main.PlayErrorInfo.PlayError;
                    if (err != PlayErrors.ErrorType.NONE)
                    {
                        diag.Append($"[PlayError={err}]");
                        continue;
                    }
                    if (GameInfoUtils.PlayOption(opt, out int targetId, out int subId, cardsList =>
                    {
                        var t = cardsList?.FirstOrDefault(c => c?.GetEntity() != null && c.GetEntity().GetEntityId() == cardEntityId);
                        return (t != null, t);
                    }))
                    {
                        var targetEntity = gameState.GetEntity(targetId);
                        LogPrintUtils.Info(Utils.GetCallingMethod(), $"卖出卡牌【{targetEntity?.GetName() ?? entity.GetName()}】（LLM 选择）");
                        SubmitOption(gameState, idx, targetId, subId);
                        return true;
                    }
                    diag.Append($"[无该目标 目标数={opt.Main.Targets?.Count ?? 0} 子={opt.Subs?.Count ?? 0}]");
                }
            }
            else
            {
                diag.Append("[卖牌区为空]");
            }
            LogPrintUtils.Warning(Utils.GetCallingMethod(),
                $"卖出失败：卖牌区无法卖出所选卡 卡={entity.GetName()}({entity.GetCardId()}) 卖牌区数={sellArea?.Count ?? 0} {diag}");
            return false;
        }

        /// <summary>
        /// 刷新商店（LLM 选中后调用）：允许花光铸币，不保留规则里的"至少剩1币"限制
        /// </summary>
        public static bool RefreshChosen()
        {
            if (!TryGetOptions(out var gameState, out var options)) return false;
            if (GameInfoUtils.RefreshButtonCard == null) return false;
            var entity = GameInfoUtils.RefreshButtonCard.GetEntity();
            int cost = entity.GetRealTimeCost();
            if (cost <= 0) cost = entity.GetCost();
            if (GameInfoUtils.OwnMana < cost) return false;
            int optionIndex = GameInfoUtils.GetOptionIndexFromCard(options, GameInfoUtils.RefreshButtonCard);
            if (optionIndex < 0) return false;
            LogPrintUtils.Info(Utils.GetCallingMethod(), $"刷新商店...（LLM 选择，{cost}费）");
            SubmitOption(gameState, optionIndex);
            return true;
        }

        /// <summary>
        /// 满场面卖随从（不限制每回合次数）：
        ///  - 攒钱升本期间不卖；
        ///  - 场面必须已满 7 只，且手上有买得起、能打出的随从；
        ///  - 只卖场上最弱且不受保护的随从（核心/对子/嘲讽/亡语/复生不卖）；
        ///  - 手牌最强的随从必须明显强于最弱可卖随从才卖，避免无意义换牌。
        /// 防乱卖靠“更强才换 + 保护门禁”，不再用次数硬上限。
        /// </summary>
        public static bool SellCardWhenFull()
        {
            if (!TryGetOptions(out var gameState, out var options)) return false;
            SyncRuleTurnState();
            if (IsSavingForUpgrade()) return false;
            List<Card> ownMinions = GameInfoUtils.OwnMinions;
            List<Card> ownHands = GameInfoUtils.OwnHands;
            if (ownMinions == null || ownHands == null) return false;
            if (ownMinions.Count < 7) return false;

            var ctx = RuleHeuristics.BuildCompContext(ownMinions, ownHands);
            int mana = GameInfoUtils.OwnMana;
            Card bestHand = null;
            double bestScore = double.MinValue;
            foreach (var h in ownHands)
            {
                var he = h?.GetEntity();
                if (he == null || !he.IsMinion()) continue;
                if (CardCost(h) > mana) continue;
                if (GameInfoUtils.GetOptionIndexFromCard(options, h) < 0) continue;
                double s = RuleHeuristics.CardScore(he, ctx);
                if (s > bestScore) { bestScore = s; bestHand = h; }
            }
            if (bestHand == null) return false;
            return TrySellWeakestFor(gameState, options, bestHand, ctx);
        }

        /// <summary>为手牌 handCard 腾格：卖掉场上最弱的可卖随从（需明显弱于手牌；不限每回合次数）</summary>
        private static bool TrySellWeakestFor(GameState gameState, List<Network.Options.Option> options, Card handCard, RuleHeuristics.CompContext ctx)
        {
            var boardAll = GameInfoUtils.OwnMinions;
            if (boardAll == null || boardAll.Count < 7) return false;
            // 本回合刚从手牌打出的随从不能被当成“最弱可卖”：满场时打一张→下一轮立刻卖→再打下一张，
            // 会形成 play→sell 循环（2026-12-18 BB5C3C2E 回9：发射机/催眠/蛛魔 打完即卖，还赔上一只 16/18 旱地元素）
            var board = boardAll.Where(c => c?.GetEntity() != null && !_rulePlayedThisTurn.Contains(c.GetEntity().GetEntityId())).ToList();
            var weakest = RuleHeuristics.PickWeakestSellable(board, ctx);
            if (weakest?.GetEntity() == null)
            {
                if (board.Count < boardAll.Count)
                {
                    LogPrintUtils.Info(Utils.GetCallingMethod(),
                        $"场面已满，但可卖候选全是本回合刚打出的随从（{_rulePlayedThisTurn.Count} 张受保护），不卖");
                }
                return false;
            }

            var handEntity = handCard?.GetEntity();
            if (handEntity == null) return false;
            double handScore = RuleHeuristics.CardScore(handEntity, ctx);
            double boardScore = RuleHeuristics.CardScore(weakest.GetEntity(), ctx);
            if (handScore <= boardScore + RuleTuning.SellMargin)
            {
                LogPrintUtils.Info(Utils.GetCallingMethod(),
                    $"场面已满，但手牌【{handEntity.GetName()}】({handScore:F1}) 不比最弱可卖【{weakest.GetEntity().GetName()}】({boardScore:F1}) 强，不卖");
                return false;
            }

            List<Card> sellCards = GameInfoUtils.GetBuyOrSellCards(2);
            if (sellCards == null || sellCards.Count == 0) return false;
            int targetId = weakest.GetEntity().GetEntityId();
            foreach (Card areaCard in sellCards)
            {
                if (TrySellCard(gameState, options, areaCard, targetId))
                {
                    _ruleSellCount++;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 尝试卖出指定卡牌。preferTargetId 指定要卖的随从，找不到时退回身材最小的。
        /// </summary>
        /// <param name="gameState"></param>
        /// <param name="options"></param>
        /// <param name="card"></param>
        /// <returns></returns>
        private static bool TrySellCard(GameState gameState, List<Network.Options.Option> options, Card card, int preferTargetId = 0)
        {
            int optionIndex = GameInfoUtils.GetOptionIndexFromCard(options, card);
            if (optionIndex < 0) return false;

            // 卖怪卖指定目标（最弱可卖随从）；只有调用方没指定（SellAllCard 摆烂）时才退回“身材最小”
            if (!GameInfoUtils.PlayOption(options[optionIndex], out int targetEntityId, out int subOptionId, cardsList =>
            {
                var t = preferTargetId != 0 && cardsList != null
                    ? cardsList.FirstOrDefault(c => c?.GetEntity()?.GetEntityId() == preferTargetId)
                    : null;
                if (t == null && preferTargetId == 0 && cardsList != null)
                {
                    t = cardsList.Where(c => c?.GetEntity() != null)
                        .OrderBy(c => c.GetEntity().GetCurrentHealth() + c.GetEntity().GetATK())
                        .FirstOrDefault();
                }
                return (t != null, t);
            }))
            {
                return false;
            }
            // 指定了要卖的随从却没匹配上（典型：状态滞后仍在按旧场面挑，或 PlayOption 走 Subs 分支不调用回调）：
            // 绝不能退而卖列表里“身材最小”的随从——那会绕过保护规则，把核心/亡语/复生/大身材一个个卖光
            if (preferTargetId != 0 && targetEntityId != preferTargetId)
            {
                LogPrintUtils.Info(Utils.GetCallingMethod(),
                    $"卖牌目标已不在可选列表（场面状态可能滞后），本次不卖 target={preferTargetId} got={targetEntityId}");
                return false;
            }

            var targetEntity = gameState.GetEntity(targetEntityId);
            LogPrintUtils.Info(Utils.GetCallingMethod(), $"卖出卡牌【{targetEntity.GetName()}】");
            LogPrintUtils.Info(Utils.GetCallingMethod(), $"剩余铸币：{GameInfoUtils.OwnMana}");
            LastRuleInfo = targetEntity.GetName() ?? "";
            SubmitOption(gameState, optionIndex, targetEntityId, subOptionId);
            return true;
        }

        /// <summary>
        /// 出牌
        /// </summary>
        /// <returns></returns>
        public static bool PlayCard()
        {
            if (!TryGetOptions(out var gameState, out var options)) return false;
            SyncRuleTurnState();
            List<Card> ownHands = GameInfoUtils.OwnHands;
            if (ownHands == null) return false;
            var ownMinions = GameInfoUtils.OwnMinions;
            if (ownMinions == null || GameInfoUtils.EnemyMinions == null)
                return false;
            // 出牌顺序：先经济/发现 → 再铺场/召唤 → 普通 → 消耗 → 全队增益（同优先级保持手牌原顺序）
            bool saving = IsSavingForUpgrade();
            foreach (Card ownHandCard in ownHands.Where(c => c != null).OrderBy(c => RuleHeuristics.PlayPriority(c)))
            {
                var entity = ownHandCard.GetEntity();
                if (entity == null)
                {
                    LogPrintUtils.Error(Utils.GetCallingMethod(), $"发现空实体手牌: {ownHandCard}");
                    continue;
                }
                // 攒钱升本期间只打 0 费牌，其他手牌留到下回合
                if (saving && CardCost(ownHandCard) > 0) continue;
                if (ownMinions.Count >= 7 && entity.IsMinion())
                {
                    // 满场不再自动卖随从凑位：交给规则链的 SellCardWhenFull 按“更强才换”节制处理
                    LogPrintUtils.Info(Utils.GetCallingMethod(), $"场面已满，跳过随从【{entity.GetName()}】");
                    continue;
                }

                int optionIndex = GameInfoUtils.GetOptionIndexFromCard(options, ownHandCard);
                if (optionIndex < 0)
                    continue;

                if (!GameInfoUtils.PlayOption(options[optionIndex], out int targetEntityId, out int subOptionId, cards =>
                {
                    var result = RuleHeuristics.PickTarget(ownHandCard, cards);
                    // 无目标牌（位面望远镜/酒馆法术等走 Main 且 Targets 为空的选项）必须放行：
                    // 之前只判 result != null 会把所有无目标手牌判成“打不出”，金币白花、整回合空转
                    bool noTargetNeeded = cards == null || cards.Count == 0;
                    return (result != null || noTargetNeeded, result);
                }))
                {
                    continue;
                }
                int pos = entity.IsMinion() ? RuleHeuristics.ChooseInsertPosition(ownHandCard, ownMinions) : 0;
                var targetEntity = gameState.GetEntity(targetEntityId);
                string targetInfo = targetEntity != null ? $" 目标【{targetEntity.GetName()}】" : "";
                LogPrintUtils.Info(Utils.GetCallingMethod(), $"使用卡牌【{entity.GetName()}】{targetInfo}{(entity.IsMinion() ? $" 站位={pos}" : "")}");
                LastRuleInfo = (entity.GetName() ?? "") + (targetEntity != null ? "→" + targetEntity.GetName() : "");
                if (entity.IsMinion()) _rulePlayedThisTurn.Add(entity.GetEntityId());
                SubmitOption(gameState, optionIndex, targetEntityId, subOptionId, pos);
                return true;
            }
            return false;
        }

        /// <summary>
        /// 刷新商店：旧规则要求敌方场面为空且留 1 币，整局几乎不触发；
        /// 改为“没有值得买的牌 + 余钱还够再买一只（刷新后剩 ≥2 币）时主动刷新”，每回合最多 2 次。
        /// </summary>
        /// <returns></returns>
        public static bool Refresh()
        {
            if (!TryGetOptions(out var gameState, out var options)) return false;
            if (GameInfoUtils.RefreshButtonCard?.GetEntity() == null) return false;
            SyncRuleTurnState();
            if (IsSavingForUpgrade()) return false;
            if (_ruleRefreshCount >= RuleTuning.RefreshMax) return false;

            int cost = CardCost(GameInfoUtils.RefreshButtonCard);
            if (cost <= 0) cost = 1;
            int mana = GameInfoUtils.OwnMana;
            if (mana - cost < RuleTuning.RefreshReserve) return false;

            // 商店里还有买得起且值得买的牌 → 先买，不刷新
            var ctx = RuleHeuristics.BuildCompContext(GameInfoUtils.OwnMinions, GameInfoUtils.OwnHands);
            var shop = GameInfoUtils.GetBuyOrSellCards(1);
            if (shop != null)
            {
                foreach (var c in shop)
                {
                    var e = c?.GetEntity();
                    if (e == null) continue;
                    if (CardCost(c) > mana) continue;
                    if (GameInfoUtils.GetOptionIndexFromCard(options, c) < 0) continue;
                    if (RuleHeuristics.IsWorthBuying(e, ctx)) return false;
                }
            }

            int optionIndex = GameInfoUtils.GetOptionIndexFromCard(options, GameInfoUtils.RefreshButtonCard);
            if (optionIndex < 0)
                return false;
            LogPrintUtils.Info(Utils.GetCallingMethod(), $"刷新商店...（无值得买的牌，余{mana}币，本回合第{_ruleRefreshCount + 1}次）");
            LastRuleInfo = "刷新商店";
            _ruleRefreshCount++;
            SubmitOption(gameState, optionIndex);
            return true;
        }

        /// <summary>
        /// 使用英雄技能
        /// </summary>
        /// <returns></returns>
        public static bool UseHeroPower()
        {
            if (!TryGetOptions(out var gameState, out var options)) return false;
            var ownHeroAbility = GameInfoUtils.OwnHeroAbility;
            if (ownHeroAbility == null) return false;
            SyncRuleTurnState();
            if (IsSavingForUpgrade()) return false;
            int optionIndex = GameInfoUtils.GetOptionIndexFromCard(options, ownHeroAbility);
            if (optionIndex == -1) return false;
            if (ownHeroAbility.GetEntity().GetTag(GAME_TAG.EXHAUSTED) != 0 || GameInfoUtils.OwnMana < ownHeroAbility.GetEntity().GetRealTimeCost()) return false;
            if (!GameInfoUtils.PlayOption(options[optionIndex], out int targetEntityId, out int subOptionId, cards =>
            {
                var result = GameInfoUtils.GetBestTargetByUseHeroPower(cards);
                return (true, result);
            }))
            {
                return false;
            }
            if (ownHeroAbility.GetEntity().GetCardId() == "BG20_HERO_301p" && options.Count < 2)
                return false;
            var targetEntity = gameState.GetEntity(targetEntityId);
            LogPrintUtils.Info(Utils.GetCallingMethod(), $"使用英雄技能【{ownHeroAbility.GetEntity().GetName()}】 目标 【{targetEntity?.GetName()}】");
            LastRuleInfo = ownHeroAbility.GetEntity().GetName() ?? "";
            SubmitOption(gameState, optionIndex, targetEntityId, -1);
            return true;
        }

        /// <summary>
        /// 判断己方有能打出的卡牌
        /// </summary>
        /// <returns></returns>
        public static bool HandCardCanPlay()
        {
            GameState gameState = GameState.Get();
            if (gameState == null)
            {
                LogPrintUtils.Warning(Utils.GetCallingMethod(), "GameState is null（对局尚未开始或已结束）");
                return false;
            }
            var hands = GameInfoUtils.OwnHands;
            if (hands == null || hands.Count == 0) return false;
            foreach (var item in hands)
            {
                var entity = item.GetEntity();
                if (entity == null) continue;
                LogPrintUtils.Info(Utils.GetCallingMethod(), $"手牌 {entity.GetCardId()} {entity.GetName()}");
            }
            var optionsPacket = gameState.GetOptionsPacket();
            if (optionsPacket == null) return false;
            var options = optionsPacket.List;
            if (options == null)
                return false;
            int canPlayCount = 0;
            foreach (var ownHandCard in hands)
            {
                if (!GameInfoUtils.CardIsCanBeUsed(ownHandCard)) continue;
                int optionIndex = GameInfoUtils.GetOptionIndexFromCard(options, ownHandCard);
                if (optionIndex < 0)
                    continue;
                var option = options[optionIndex];
                // 如果有subOption
                if (option.Subs != null && option.Subs.Count != 0)
                {
                    for (int i = 0; i < option.Subs.Count; i++)
                    {
                        // 如果不需要目标，直接释放
                        if (option.Subs[i].Targets.Count == 0)
                            canPlayCount++;
                        foreach (var target in option.Subs[i].Targets)
                        {
                            if (option.Subs[i].IsValidTarget(target.ID))
                            {
                                canPlayCount++;
                            }
                        }
                    }
                }
            }
            return canPlayCount > 0;
        }

        /// <summary>
        /// 刷新未完成的任务
        /// </summary>
        public async static UniTask RefreshUnfinishedQuest()
        {
            LogPrintUtils.Info(Utils.GetCallingMethod(), $"刷新未完成的任务...");
            QuestManager quest = QuestManager.Get();
            Random random = new Random();
            if (quest != null)
            {
                // 每日任务
                QuestListDataModel questDay = quest.CreateActiveQuestsDataModel(QuestPool.QuestPoolType.DAILY, QuestPool.RewardTrackType.GLOBAL, true);

                // 筛选0进度每日任务
                List<QuestDataModel> questValidDay = new List<QuestDataModel>();
                foreach (QuestDataModel item in questDay.Quests)
                {
                    if (item == null) break;
                    if (item.QuestId > 0 && item.Progress == 0 && item.Quota > 0 && item.RerollCount > 0)
                    {
                        questValidDay.Add(item);
                    }
                }

                // 随机更换1个每日任务
                if (questValidDay.Count > 0)
                {
                    int idx = random.Next(questValidDay.Count);
                    QuestDataModel questRe = questValidDay[idx];
                    quest.RerollQuest(questRe.QuestId);
                    await UniTask.Delay(2000);
                    LogPrintUtils.Info(Utils.GetCallingMethod(), $"随机更换无法完成的每日任务{questRe.QuestId}：{questRe.Description}");
                }

                // 每周任务
                QuestListDataModel quesWeek = quest.CreateActiveQuestsDataModel(QuestPool.QuestPoolType.WEEKLY, QuestPool.RewardTrackType.GLOBAL, true);

                // 筛选0进度每周任务
                List<QuestDataModel> questValidWeek = new List<QuestDataModel>();
                foreach (QuestDataModel item in quesWeek.Quests)
                {
                    if (item == null) break;
                    if (item.QuestId > 0 && item.Progress == 0 && item.Quota > 0 && item.RerollCount > 0)
                    {
                        questValidWeek.Add(item);
                    }
                }

                // 随机更换1个每周任务
                if (questValidWeek.Count > 0)
                {
                    int idx = random.Next(questValidWeek.Count);
                    QuestDataModel questRe = questValidWeek[idx];
                    quest.RerollQuest(questRe.QuestId);
                    await UniTask.Delay(2000);
                    LogPrintUtils.Info(Utils.GetCallingMethod(), $"随机更换无法完成的每周任务{questRe.QuestId}：{questRe.Description}");
                }
            }
        }

        /// <summary>
        /// 领取成就
        /// </summary>
        public async static UniTask ClaimAchievementReward()
        {
            LogPrintUtils.Info(Utils.GetCallingMethod(), "领取成就...");
            DataModelList<AchievementDataModel> dataModelList = AchievementManager.Get().GetRecentlyCompletedAchievements().GetCurrentSortedAchievements().SortByStatusThenClaimedDate().ToDataModelList<AchievementDataModel>();
            var completedList = dataModelList.Where(achievement => achievement.Status == AchievementManager.AchievementStatus.COMPLETED).ToList();
            foreach (AchievementDataModel achievementDataModel in completedList)
            {
                var chooseOneRewardItemId = 0;
                RewardListDataModel rewardListDataModel = achievementDataModel.RewardList;
                if (rewardListDataModel != null && rewardListDataModel.ChooseOne)
                {
                    foreach (RewardItemDataModel rewardItemDataModel in rewardListDataModel.Items)
                    {
                        RewardItemDbfRecord rewardItemDbfRecord = GameDbf.RewardItem.GetRecord(rewardItemDataModel.AssetId);
                        var isClaimed = rewardItemDataModel.Card?.Owned ?? false;
                        LogPrintUtils.Info(Utils.GetCallingMethod(), $"[领取成就] 多选一 => assetid:{rewardItemDataModel.AssetId} type:{rewardItemDbfRecord.RewardType} name:{rewardItemDbfRecord.CardRecord?.Name.GetString()} {(isClaimed ? "已领取" : "未领取")}");
                        if (!isClaimed) chooseOneRewardItemId = rewardItemDataModel.AssetId;
                    }
                }
                AchievementManager.Get().ClaimAchievementReward(achievementDataModel.ID, chooseOneRewardItemId);
                LogPrintUtils.Info(Utils.GetCallingMethod(), $"[领取成就] {achievementDataModel.ID}:{achievementDataModel.Name} 选择:{chooseOneRewardItemId}");
                await UniTask.Delay(2000);
            }
        }

        /// <summary>
        /// 领取战令奖励
        /// </summary>
        /// <returns></returns>
        public static async UniTask ClaimBattlePassReward()
        {
            LogPrintUtils.Info(Utils.GetCallingMethod(), "领取战令奖励...");
            foreach (Global.RewardTrackType rewardTrackType in Enum.GetValues(typeof(Global.RewardTrackType)))
            {
                // NONE 不是有效奖励轨道，查询它会触发 RewardTrackManager 的错误日志
                if (rewardTrackType == Global.RewardTrackType.NONE) continue;

                var reward = RewardTrackManager.Get()?.GetRewardTrack(rewardTrackType);
                if (null != reward)
                {
                    // 付费免费
                    foreach (RewardTrackPaidType paidType in ProgressUtils.AllValidRewardTrackPaidType)
                    {
                        // 校验是否有付费免费授权
                        if (false == reward.HasOwnedRewardTrackPaidType(paidType))
                            continue;
                        // 每等级遍历
                        for (int i = 1; i <= reward.TrackDataModel.Level; ++i)
                        {
                            var levelReward = reward.GetRewardTrackLevelRecord(i);
                            RewardListDbfRecord rewardListRecord = ProgressUtils.GetRewardListRecord(levelReward, paidType);
                            ProgressUtils.GetRewardListAssetId(levelReward, paidType);
                            //如果本级没有奖励 过
                            if (null == rewardListRecord || rewardListRecord.RewardItems.Count <= 0 || rewardListRecord.Locked)
                                continue;

                            //如果领取过了 过
                            var m_rewardTrackLevelState = (PlayerState<PlayerRewardTrackLevelState>)Traverse.Create(reward).Field("m_rewardTrackLevelState").GetValue();
                            PlayerRewardTrackLevelState state = m_rewardTrackLevelState.GetState(levelReward.Level);
                            if (ProgressUtils.HasClaimedRewardTrackReward(ProgressUtils.GetRewardStatus(state, paidType)))
                            {
                                continue;
                            }
                            int chooseOneRewardItemId = 0;
                            RewardListDataModel rewardListDataModel = RewardUtils.CreateRewardListDataModelFromRewardListId(rewardListRecord.ID);
                            if (rewardListDataModel != null && rewardListDataModel.ChooseOne)
                            {
                                foreach (RewardItemDataModel rewardItemDataModel in rewardListDataModel.Items)
                                {
                                    RewardItemDbfRecord rewardItemDbfRecord = GameDbf.RewardItem.GetRecord(rewardItemDataModel.AssetId);
                                    var isClaimed = rewardItemDataModel.Card?.Owned ?? false;
                                    LogPrintUtils.Info(Utils.GetCallingMethod(), $"[领取成就] 多选一 => assetid:{rewardItemDataModel.AssetId} type:{rewardItemDbfRecord.RewardType} name:{rewardItemDbfRecord.CardRecord?.Name.GetString()} {(isClaimed ? "已领取" : "未领取")}");
                                    if (!isClaimed) chooseOneRewardItemId = rewardItemDataModel.AssetId;
                                }
                            }
                            reward.ClaimReward(reward.RewardTrackId, levelReward.Level, paidType, chooseOneRewardItemId);
                            LogPrintUtils.Info(Utils.GetCallingMethod(), $"[奖励领取] 领取奖励 通行证[{rewardTrackType}] 付费类型[{paidType}] 等级{i} {rewardListRecord.Description.GetString()} {ProgressUtils.GetRewardStatus(m_rewardTrackLevelState.GetState(levelReward.Level), paidType)} 选择:{chooseOneRewardItemId}");
                            await UniTask.Delay(2000);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// 获取当前段位信息
        /// </summary>
        /// <param name="visualsFormatType"></param>
        /// <returns></returns>
        public static string GetRankInfo(VisualsFormatType visualsFormatType)
        {
            string result = "未知";

            RankMgr rank = RankMgr.Get();
            if (rank != null)
            {
                MedalInfoTranslator translator = rank.GetLocalPlayerMedalInfo();
                TranslatedMedalInfo medalInfoData;
                switch (visualsFormatType)
                {
                    case VisualsFormatType.VFT_STANDARD:
                        medalInfoData = translator.GetCurrentMedal(FormatType.FT_STANDARD);
                        break;
                    case VisualsFormatType.VFT_WILD:
                        medalInfoData = translator.GetCurrentMedal(FormatType.FT_WILD);
                        break;
                    case VisualsFormatType.VFT_TWIST:
                        medalInfoData = translator.GetCurrentMedal(FormatType.FT_TWIST);
                        break;
                    default:
                        medalInfoData = translator.GetCurrentMedal(FormatType.FT_WILD);
                        break;
                }
                StringBuilder stringBuilder = new StringBuilder();
                string text = medalInfoData.GetRankName();
                string text2 = medalInfoData.IsLegendRank() ? medalInfoData.legendIndex + "名" : $" {medalInfoData.earnedStars}星";
                stringBuilder.Append($"{text}{text2} {medalInfoData.seasonWins}(W) {medalInfoData.seasonGames - medalInfoData.seasonWins}(L) {((medalInfoData.seasonGames > 0) ? $"{100f * (float)medalInfoData.seasonWins / (float)medalInfoData.seasonGames:0.00}%" : "0.00%")}");
                result = stringBuilder.ToString();
            }
            return result;
        }

        /// <summary>
        /// 获取并验证 GameState 与 OptionsPacket
        /// </summary>
        private static bool TryGetOptions(out GameState gameState, out List<Network.Options.Option> options)
        {
            gameState = GameState.Get();
            if (gameState == null)
            {
                LogPrintUtils.Warning(Utils.GetCallingMethod(), "GameState is null（对局尚未开始或已结束）");
                options = null;
                return false;
            }
            var packet = gameState.GetOptionsPacket();
            if (packet == null)
            {
                options = null;
                return false;
            }
            options = packet.List;
            return options != null && options.Count > 0;
        }

        /// <summary>
        /// 提交选项并发送
        /// </summary>
        private static void SubmitOption(GameState gameState, int optionIndex, int targetEntityId = 0, int subOption = -1, int position = 0)
        {
            gameState.SetSelectedOption(optionIndex);
            gameState.SetSelectedSubOption(subOption);
            gameState.SetSelectedOptionTarget(targetEntityId);
            gameState.SetSelectedOptionPosition(position);
            gameState.SendOption();
        }
    }
}