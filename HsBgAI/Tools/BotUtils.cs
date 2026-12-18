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

            // ===== 机械星元机封顶：核心卡最高5星，6本没有这套需要的牌 =====
            // 只在命中 mech_automaton 时生效；原版局/其他阵容照常升6本。
            if (CompStrategyHelper.IsActive(gameState) &&
                string.Equals(CompStrategyHelper.ActiveCompId, "mech_automaton", StringComparison.Ordinal))
            {
                int cap = PluginConfig.mechTavernCap != null ? PluginConfig.mechTavernCap.Value : 5;
                if (GameInfoUtils.OwnTavernTier >= cap)
                {
                    if (HsBgAI.upgradePrintTurn1 != GameInfoUtils.BattleTurnCounter)
                    {
                        HsBgAI.upgradePrintTurn1 = GameInfoUtils.BattleTurnCounter;
                        LogPrintUtils.Info(Utils.GetCallingMethod(),
                            $"当前第{GameInfoUtils.BattleTurnCounter}回合，机械星元机已到{GameInfoUtils.OwnTavernTier}本封顶，不再升级（核心最高5星）");
                    }
                    return false;
                }
            }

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
            List<Card> buyCards = GameInfoUtils.GetBuyOrSellCards(1);
            if (buyCards == null || buyCards.Count == 0)
                return false;

            // ===== 独立改造项目：阵容优先策略（机械 > 龙 > 原版）=====
            // 未命中阵容 / 开关关闭时不排序，保持原版"买第一个能买的"逻辑
            if (CompStrategyHelper.IsActive(gameState))
            {
                // ===== 反空转：买过又卖掉的卡，N 回合内不再买（场上/手牌还有同卡时不受限，凑三连不受影响）=====
                int before = buyCards.Count;
                buyCards = buyCards
                    .Where(c =>
                    {
                        var ce = c.GetEntity();
                        return ce == null || !CompStrategyHelper.IsChurnCard(ce.GetCardId());
                    })
                    .ToList();
                if (buyCards.Count < before)
                    LogPrintUtils.Info(Utils.GetCallingMethod(),
                        $"反空转：跳过 {before - buyCards.Count} 张刚买过又卖掉的卡");

                if (buyCards.Count == 0)
                    return false;

                var fc = FirestoneClient.Instance;
                buyCards = buyCards
                    .OrderByDescending(card =>
                    {
                        var e = card.GetEntity();
                        if (e == null) return 0.0;
                        double bonus = CompStrategyHelper.GetBonus(e.GetCardId());
                        // 结合 Firestone 平均名次：名次越小越好，转换为打分（越大越好）
                        double statScore = 0.0;
                        if (fc.cardStatsData != null && fc.cardStatsData.cardStats != null)
                        {
                            var stat = fc.cardStatsData.cardStats.FirstOrDefault(s => s.cardId == e.GetCardId());
                            if (stat != null && stat.averagePlacement.HasValue)
                                statScore = 6.0 - stat.averagePlacement.Value;
                        }
                        return bonus + statScore;
                    })
                    .ToList();
            }

            foreach (Card card in buyCards)
            {
                int optionIndex = GameInfoUtils.GetOptionIndexFromCard(options, card);
                if (optionIndex < 0)
                    continue;
                int subOptionId = -1;
                if (!GameInfoUtils.PlayOption(options[optionIndex], out int targetEntityId, out subOptionId, cardsList =>
                {
                    var result_card = cardsList.FirstOrDefault();
                    return (result_card != null, result_card);
                }))
                {
                    continue;
                }
                var targetEntity = gameState.GetEntity(targetEntityId);
                LogPrintUtils.Info(Utils.GetCallingMethod(), $"购买卡牌【{targetEntity.GetName()}】");
                SubmitOption(gameState, optionIndex, targetEntityId, subOptionId);
                // 执行质量埋点：记录买到的是不是本局阵容核心卡
                CompStrategyHelper.RecordBuy(targetEntity != null ? targetEntity.GetCardId() : null);
                // 反空转：记下这局买入的实体与回合，供卖出侧"刚买的不卖"判断
                CompStrategyHelper.NotePurchase(targetEntityId, targetEntity != null ? targetEntity.GetCardId() : null);
                return true;
            }
            return false;
        }

        /// <summary>
        /// 满场面卖随从
        /// </summary>
        /// <returns></returns>
        public static bool SellCardWhenFull()
        {
            if (!TryGetOptions(out var gameState, out var options)) return false;
            List<Card> sellCards = GameInfoUtils.GetBuyOrSellCards(2);
            if (sellCards == null) return false;
            List<Card> ownMinions = GameInfoUtils.OwnMinions;
            List<Card> ownHands = GameInfoUtils.OwnHands;
            if (ownMinions == null || ownHands == null) return false;
            if (ownMinions.Count < 7 || !ownHands.Any(x => x.GetEntity().IsMinion()))
                return false;

            // ===== 独立改造项目：核心卡卖出保护 =====
            // 场面满时优先卖不契合阵容的随从，避免把刚买到的核心卡卖掉。
            // 若 7 个随从全是阵容卡，则保护失效、仍按身材卖最弱的，保证不会卡死。
            bool protect = CompStrategyHelper.IsActive(gameState) && CompStrategyHelper.Enabled;

            if (protect)
                LogPrintUtils.Info(Utils.GetCallingMethod(),
                    $"场面满，按保护优先级选卖（锚点卡【{CompStrategyHelper.AnchorCardsText()}】优先保留）");

            foreach (Card card in sellCards)
            {
                if (TrySellCard(gameState, options, card, protect))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 尝试卖出指定卡牌（卖身材最小的）
        /// </summary>
        /// <param name="gameState"></param>
        /// <param name="options"></param>
        /// <param name="card"></param>
        /// <returns></returns>
        private static bool TrySellCard(GameState gameState, List<Network.Options.Option> options, Card card)
        {
            return TrySellCard(gameState, options, card, false);
        }

        /// <summary>
        /// 尝试卖出指定卡牌（卖身材最小的）
        /// </summary>
        /// <param name="gameState"></param>
        /// <param name="options"></param>
        /// <param name="card"></param>
        /// <param name="protectCompCards">true 时跳过本局目标阵容的核心/补充卡</param>
        /// <returns></returns>
        private static bool TrySellCard(GameState gameState, List<Network.Options.Option> options, Card card, bool protectCompCards)
        {
            int optionIndex = GameInfoUtils.GetOptionIndexFromCard(options, card);
            if (optionIndex < 0) return false;

            // 卖怪卖身材最小的，必须有目标
            if (!GameInfoUtils.PlayOption(options[optionIndex], out int targetEntityId, out int subOptionId, cardsList =>
            {
                var candidates = cardsList;
                if (protectCompCards)
                {
                    // 优先卖非阵容卡 → 再卖普通阵容件 → 最后才动锚点卡（祖先自动机等）
                    // 同一优先级内：刚买入未满 N 回合的排后面（反空转），再按身材从小到大
                    // 全是锚点卡时照常卖最弱的，不会卡死
                    var ranked = cardsList
                        .OrderBy(c =>
                        {
                            var ce = c.GetEntity();
                            if (ce == null) return -1;
                            int pr = CompStrategyHelper.GetSellPriority(ce.GetCardId());
                            bool fresh = CompStrategyHelper.IsFreshPurchase(ce.GetEntityId());
                            return pr * 2 + (fresh ? 1 : 0);
                        })
                        .ThenBy(c => (c.GetEntity() == null ? 0 : c.GetEntity().GetCurrentHealth() + c.GetEntity().GetATK()))
                        .ToList();
                    candidates = ranked;
                }
                else
                {
                    candidates = [.. cardsList.OrderBy(c => c.GetEntity().GetCurrentHealth() + c.GetEntity().GetATK())];
                }
                cardsList = candidates;
                var result = cardsList.FirstOrDefault();
                return (result != null, result);
            }))
            {
                return false;
            }

            var targetEntity = gameState.GetEntity(targetEntityId);
            LogPrintUtils.Info(Utils.GetCallingMethod(), $"卖出卡牌【{targetEntity.GetName()}】");
            if (protectCompCards && CompStrategyHelper.IsFreshPurchase(targetEntityId))
                LogPrintUtils.Info(Utils.GetCallingMethod(), "（这张是本回合刚买入的，场上已无更合适的对象）");
            LogPrintUtils.Info(Utils.GetCallingMethod(), $"剩余铸币：{GameInfoUtils.OwnMana}");
            SubmitOption(gameState, optionIndex, targetEntityId, subOptionId);
            // 执行质量埋点：只统计"满场腾位置"造成的卖出，摆烂清场不计
            if (protectCompCards)
                CompStrategyHelper.RecordSell(targetEntity != null ? targetEntity.GetCardId() : null);
            // 反空转：所有卖出都记（含摆烂清场），供买入侧判断"这张是不是刚卖掉的"
            CompStrategyHelper.NoteSell(targetEntity != null ? targetEntity.GetCardId() : null);
            return true;
        }

        /// <summary>
        /// 出牌
        /// </summary>
        /// <returns></returns>
        public static bool PlayCard()
        {
            if (!TryGetOptions(out var gameState, out var options)) return false;
            List<Card> ownHands = GameInfoUtils.OwnHands;
            if (ownHands == null) return false;
            var ownMinions = GameInfoUtils.OwnMinions;
            if (ownMinions == null || GameInfoUtils.EnemyMinions == null)
                return false;

            // 站位校验用：打印当前场面从左到右的顺序，配合"使用卡牌...站位【最左】"即可确认落位
            if (CompStrategyHelper.IsActive(gameState) && PluginConfig.enableCompPosition.Value && ownMinions.Count > 0)
                LogPrintUtils.Info(Utils.GetCallingMethod(),
                    $"当前场面顺序：{string.Join(" | ", ownMinions.Select(c => c.GetEntity()?.GetName() ?? "?"))}");

            foreach (Card ownHandCard in ownHands.Where(c => c != null))
            {
                var entity = ownHandCard.GetEntity();
                if (entity == null)
                {
                    LogPrintUtils.Error(Utils.GetCallingMethod(), $"发现空实体手牌: {ownHandCard}");
                    continue;
                }
                if (ownMinions.Count >= 7 && entity.IsMinion())
                {
                    LogPrintUtils.Info(Utils.GetCallingMethod(), "场面满了，先卖一个随从");
                    SellCardWhenFull();
                }

                int optionIndex = GameInfoUtils.GetOptionIndexFromCard(options, ownHandCard);
                if (optionIndex < 0)
                    continue;

                if (!GameInfoUtils.PlayOption(options[optionIndex], out int targetEntityId, out int subOptionId, cards =>
                {
                    var result = cards.FirstOrDefault();
                    return (true, result);
                }))
                {
                    continue;
                }
                // ===== 独立改造项目：阵容站位 =====
                // 亡语引擎/圣盾件插最左（先死先触发、先挨刀），倍率件走默认最右（最后被打）
                int position = 0;
                if (entity.IsMinion() && CompStrategyHelper.IsActive(gameState))
                    position = CompStrategyHelper.GetPlayPosition(entity.GetCardId());

                var targetEntity = gameState.GetEntity(targetEntityId);
                var targetInfo = targetEntity != null ? $" 目标【{targetEntity.GetName()}】" : "";
                var posInfo = position != 0 ? $" 站位【{CompStrategyHelper.DescribePosition(position)}】" : "";
                LogPrintUtils.Info(Utils.GetCallingMethod(), $"使用卡牌【{entity.GetName()}】{targetInfo}{posInfo}");
                SubmitOption(gameState, optionIndex, targetEntityId, subOptionId, position);
                return true;
            }
            return false;
        }

        /// <summary>
        /// 刷新商店
        /// </summary>
        /// <returns></returns>
        public static bool Refresh()
        {
            if (!TryGetOptions(out var gameState, out var options)) return false;
            if (GameInfoUtils.RefreshButtonCard == null) return false;
            List<Card> enemyMinions = GameInfoUtils.EnemyMinions;
            if (enemyMinions == null) return false;
            if (enemyMinions.Count > 0 || GameInfoUtils.OwnMana - GameInfoUtils.RefreshButtonCard.GetEntity().GetCost() <= 0)
                return false;
            int optionIndex = GameInfoUtils.GetOptionIndexFromCard(options, GameInfoUtils.RefreshButtonCard);
            if (optionIndex < 0)
                return false;
            LogPrintUtils.Info(Utils.GetCallingMethod(), $"刷新商店...");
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