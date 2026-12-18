using System.Text.RegularExpressions;
using HsBgAI.Firestone;
using HsFirestone.Models;

namespace HsBgAI.Tools
{
    /// <summary>
    /// 规则启发式：解决两件事
    /// 1) 目标选择：不再把 targets.FirstOrDefault() 当答案，而是按“增益给最肥的、消耗给最弱的、伤害给最贵的”挑
    /// 2) 站位/顺序：上场的随从按角色插到队首或队尾；手牌按“先经济→再铺场→后增益”的优先级打
    /// </summary>
    public static class RuleHeuristics
    {
        private static readonly Regex DamageRx = new Regex(@"造成\s*(\d+)\s*点伤害", RegexOptions.Compiled);

        // ====================== 目标选择 ======================

        public static Card PickTarget(Card source, List<Card> targets)
        {
            if (targets == null || targets.Count == 0) return null;
            if (targets.Count == 1) return targets[0];

            string text = CardText(source);
            bool negative = IsNegativeText(text);

            var friendly = new List<Card>();
            var enemy = new List<Card>();
            var other = new List<Card>();
            foreach (var c in targets)
            {
                if (c == null || c.GetEntity() == null) continue;
                int s = SideOf(c);
                if (s == 0) friendly.Add(c);
                else if (s == 1) enemy.Add(c);
                else other.Add(c);
            }

            // 商店阶段绝大多数目标都是己方随从：增益给最值钱的，消耗/伤害给最不值钱的
            if (friendly.Count > 0 && enemy.Count == 0 && other.Count == 0)
            {
                if (negative)
                    return friendly.OrderBy(c => TargetValue(c.GetEntity())).First();
                return friendly.OrderByDescending(c => TargetValue(c.GetEntity())).First();
            }

            // 目标是敌方（或混合）：伤害/消灭打价值最高的；若都没法直接击杀，打攻击最高的
            if (negative)
            {
                var pool = enemy.Count > 0 ? enemy : other.Count > 0 ? other : friendly;
                return PickForNegative(pool, text);
            }

            // 正向效果优先给自己人，其次给价值最高的
            var good = friendly.Count > 0 ? friendly : other.Count > 0 ? other : enemy;
            return good.OrderByDescending(c => TargetValue(c.GetEntity())).First();
        }

        private static Card PickForNegative(List<Card> pool, string text)
        {
            if (pool.Count == 0) return null;
            // “造成X点伤害”：优先打能打死的里面价值最高的，其次打价值最高的
            var m = DamageRx.Match(text ?? "");
            if (m.Success && int.TryParse(m.Groups[1].Value, out int dmg))
            {
                var killable = pool.Where(c => CurHp(c.GetEntity()) <= dmg).ToList();
                if (killable.Count > 0)
                    return killable.OrderByDescending(c => TargetValue(c.GetEntity())).First();
            }
            return pool.OrderByDescending(c => TargetValue(c.GetEntity())).First();
        }

        /// <summary>是否“负面/破坏性”效果（打伤害、消灭、吞噬友方等）</summary>
        public static bool IsNegativeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string[] negs = { "消灭", "摧毁", "吞噬", "吃掉", "移除", "献祭", "牺牲", "造成", "伤害", "冻结", "沉默", "变形成", "destroy", "deal", "damage", "remove" };
            foreach (var w in negs)
                if (text.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        /// <summary>场上随从的“价值”：身材 + 关键字 + 星级，用于增益目标/被消耗目标/威胁排序</summary>
        public static double TargetValue(Entity e)
        {
            if (e == null) return 0;
            double atk = Safe(() => e.GetRealTimeAttack());
            double hp = CurHp(e);
            double v = atk * 1.15 + hp;
            try
            {
                if (e.HasTag(GAME_TAG.DIVINE_SHIELD)) v += 2.0;
                if (e.HasTag(GAME_TAG.WINDFURY)) v += 2.5;
                if (e.HasTag(GAME_TAG.POISONOUS)) v += 2.0;
                if (e.HasTag(GAME_TAG.REBORN)) v += 1.5;
                if (e.HasTag(GAME_TAG.DEATHRATTLE)) v += 1.0;
                if (e.HasTag(GAME_TAG.TAUNT)) v += 0.5;
                v += Safe(() => e.GetTechLevel()) * 0.5;
            }
            catch { }
            return v;
        }

        // ====================== 站位（插入位置） ======================

        /// <summary>
        /// 场上随从的插入位置。GameState.SetSelectedOptionPosition 用的是 1 起始的战场位次：
        /// 1 = 最左，board.Count + 1 = 最右（追加）。
        /// 规则：前排型（嘲讽 / 亡语 / 复生 / 风怒 / 攻击触发）插队首；普通随从追加队尾，不打扰已有顺序；
        /// 若队首已经是嘲讽，新嘲讽放队尾，避免两只嘲讽相邻被劈。
        /// </summary>
        public static int ChooseInsertPosition(Card card, List<Card> board)
        {
            if (card?.GetEntity() == null) return 0;
            int count = board?.Count ?? 0;
            if (count <= 0) return 1;
            var e = card.GetEntity();
            bool taunt = Has(e, GAME_TAG.TAUNT);
            bool front = taunt || Has(e, GAME_TAG.DEATHRATTLE) || Has(e, GAME_TAG.REBORN)
                         || Has(e, GAME_TAG.WINDFURY) || TextHasAttackTrigger(e);
            if (!front) return count + 1;

            bool firstIsTaunt = board != null && board.Count > 0 && board[0]?.GetEntity() != null
                                && Has(board[0].GetEntity(), GAME_TAG.TAUNT);
            if (taunt && firstIsTaunt) return count + 1;
            return 1;
        }

        private static bool TextHasAttackTrigger(Entity e)
        {
            try
            {
                string t = e.GetCardTextInHand() ?? "";
                return t.IndexOf("攻击时", StringComparison.Ordinal) >= 0
                       || t.IndexOf("每当本随从攻击", StringComparison.Ordinal) >= 0
                       || t.IndexOf("after this attacks", StringComparison.OrdinalIgnoreCase) >= 0
                       || t.IndexOf("when this attacks", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        // ====================== 出牌顺序 ======================

        /// <summary>手牌出牌优先级，越小越先打：经济/发现 → 铺场/召唤 → 普通 → 消耗 → 全队增益</summary>
        public static int PlayPriority(Card card)
        {
            if (card?.GetEntity() == null) return 40;
            string t = CardText(card);
            if (t.Length == 0) return 40;

            bool economy = t.IndexOf("铸币", StringComparison.Ordinal) >= 0
                           || t.IndexOf("金币", StringComparison.Ordinal) >= 0
                           || t.IndexOf("刷新", StringComparison.Ordinal) >= 0
                           || t.IndexOf("免费", StringComparison.Ordinal) >= 0
                           || t.IndexOf("发现", StringComparison.Ordinal) >= 0
                           || t.IndexOf("gain a gold", StringComparison.OrdinalIgnoreCase) >= 0
                           || t.IndexOf("refresh", StringComparison.OrdinalIgnoreCase) >= 0
                           || t.IndexOf("discover", StringComparison.OrdinalIgnoreCase) >= 0;
            if (economy) return 10;

            bool consume = t.IndexOf("消灭", StringComparison.Ordinal) >= 0
                           || t.IndexOf("吞噬", StringComparison.Ordinal) >= 0
                           || t.IndexOf("吃掉", StringComparison.Ordinal) >= 0
                           || t.IndexOf("献祭", StringComparison.Ordinal) >= 0;
            if (consume) return 55;

            bool boardWide = t.IndexOf("使你的", StringComparison.Ordinal) >= 0
                             || t.IndexOf("你的随从", StringComparison.Ordinal) >= 0
                             || t.IndexOf("所有", StringComparison.Ordinal) >= 0
                             || t.IndexOf("每个", StringComparison.Ordinal) >= 0
                             || t.IndexOf("每有", StringComparison.Ordinal) >= 0
                             || t.IndexOf("all minions", StringComparison.OrdinalIgnoreCase) >= 0
                             || t.IndexOf("for each", StringComparison.OrdinalIgnoreCase) >= 0;
            if (boardWide) return 70;

            bool develop = t.IndexOf("召唤", StringComparison.Ordinal) >= 0
                           || t.IndexOf("复制", StringComparison.Ordinal) >= 0
                           || t.IndexOf("加入手牌", StringComparison.Ordinal) >= 0
                           || t.IndexOf("summon", StringComparison.OrdinalIgnoreCase) >= 0;
            if (develop) return 30;

            return 40;
        }

        // ====================== 买牌/卖牌估值 ======================

        // 买牌评分阈值在 RuleTuning.BuyThreshold（默认 2.8，可由复盘自动微调）

        /// <summary>阵容上下文：当前场+手牌命中的热门阵容核心/配件 + 已有卡牌计数</summary>
        public sealed class CompContext
        {
            public Dictionary<string, int> Counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> Core = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> Support = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        private static List<CompsStrategy> _comps;

        private static List<CompsStrategy> GetComps()
        {
            if (_comps != null) return _comps;
            try
            {
                _comps = FirestoneClient.Instance?.compsStrategies?
                    .Where(c => c != null && !string.IsNullOrWhiteSpace(c.compId) && !string.IsNullOrWhiteSpace(c.name)
                                && c.cards != null && c.cards.Count > 0)
                    .ToList() ?? new List<CompsStrategy>();
            }
            catch { _comps = new List<CompsStrategy>(); }
            return _comps;
        }

        private static int CompStatusWeight(string status)
        {
            switch (status)
            {
                case "CORE": return 3;
                case "ADDON": return 2;
                case "RECOMMENDED": return 2;
                case "CYCLE": return 1;
                case "TIMEWARP": return 1;
                default: return 1;
            }
        }

        /// <summary>
        /// 用场上+手牌命中的火石热门阵容定方向：取最接近的 2 个阵容，标出它们的核心/配件牌。
        /// </summary>
        public static CompContext BuildCompContext(List<Card> board, List<Card> hand)
        {
            var ctx = new CompContext();
            AddCount(ctx, board);
            AddCount(ctx, hand);
            var comps = GetComps();
            if (comps.Count == 0 || ctx.Counts.Count == 0) return ctx;

            var ranked = new List<KeyValuePair<CompsStrategy, double>>();
            foreach (var comp in comps)
            {
                double score = 0;
                int hits = 0;
                foreach (var cc in comp.cards)
                {
                    if (cc == null || string.IsNullOrEmpty(cc.cardId)) continue;
                    if (!ctx.Counts.ContainsKey(cc.cardId)) continue;
                    hits++;
                    score += CompStatusWeight(cc.status);
                }
                if (hits > 0) ranked.Add(new KeyValuePair<CompsStrategy, double>(comp, score + hits * 0.1));
            }
            foreach (var kv in ranked.OrderByDescending(k => k.Value).Take(2))
            {
                foreach (var cc in kv.Key.cards)
                {
                    if (cc == null || string.IsNullOrEmpty(cc.cardId)) continue;
                    if (cc.status == "CORE") ctx.Core.Add(cc.cardId);
                    else if (cc.status == "ADDON" || cc.status == "RECOMMENDED") ctx.Support.Add(cc.cardId);
                }
            }
            return ctx;
        }

        private static void AddCount(CompContext ctx, List<Card> cards)
        {
            if (cards == null) return;
            foreach (var c in cards)
            {
                try
                {
                    string cid = c?.GetEntity()?.GetCardId();
                    if (string.IsNullOrEmpty(cid)) continue;
                    ctx.Counts[cid] = ctx.Counts.TryGetValue(cid, out int v) ? v + 1 : 1;
                }
                catch { }
            }
        }

        /// <summary>
        /// 单卡综合估值：火石平均名次（核心） + 当前热门阵容核心/配件 + 对子/三连潜力 + 身材 + 关键字。
        /// 分数越高越值得买/留。
        /// </summary>
        public static double CardScore(Entity e, CompContext ctx)
        {
            if (e == null) return -999;
            string cid = "";
            try { cid = e.GetCardId() ?? ""; } catch { }

            double score;
            double? placement = null;
            try { placement = FirestoneClient.Instance?.GetAveragePlacement(cid); } catch { }
            // 无数据的卡按“中等”处理，避免新卡永远买不到
            score = placement.HasValue ? (5.0 - placement.Value) * 3.0 : 3.0;

            if (ctx != null && cid.Length > 0)
            {
                if (ctx.Core.Contains(cid)) score += RuleTuning.CoreBonus;
                else if (ctx.Support.Contains(cid)) score += RuleTuning.SupportBonus;
                if (ctx.Counts.TryGetValue(cid, out int n))
                {
                    if (n >= 2) score += RuleTuning.TripleBonus;      // 差一张成三连
                    else if (n == 1) score += RuleTuning.PairBonus;   // 凑对子
                }
            }

            try
            {
                score += (Safe(() => e.GetRealTimeAttack()) + Math.Max(0, CurHp(e))) * RuleTuning.StatWeight;
                if (Has(e, GAME_TAG.DIVINE_SHIELD)) score += 1.0;
                if (Has(e, GAME_TAG.WINDFURY)) score += 1.2;
                if (Has(e, GAME_TAG.POISONOUS)) score += 1.0;
                if (Has(e, GAME_TAG.REBORN)) score += 0.8;
                if (Has(e, GAME_TAG.DEATHRATTLE)) score += 0.5;
                if (Has(e, GAME_TAG.TAUNT)) score += 0.4;
            }
            catch { }
            return score;
        }

        /// <summary>商店里的牌是否值得买：核心牌、能凑对子/三连的牌必买，其余按估值过阈值。</summary>
        public static bool IsWorthBuying(Entity e, CompContext ctx)
        {
            if (e == null) return false;
            string cid = "";
            try { cid = e.GetCardId() ?? ""; } catch { }
            if (ctx != null && cid.Length > 0)
            {
                if (ctx.Core.Contains(cid)) return true;
                if (ctx.Counts.TryGetValue(cid, out int n) && n >= 1) return true;
            }
            return CardScore(e, ctx) >= RuleTuning.BuyThreshold;
        }

        /// <summary>场上随从是否禁止卖出：阵容核心、对子/三连、嘲讽/亡语/复生</summary>
        public static bool IsProtectedSell(Entity e, CompContext ctx)
        {
            if (e == null) return true;
            string cid = "";
            try { cid = e.GetCardId() ?? ""; } catch { }
            if (ctx != null && cid.Length > 0)
            {
                if (ctx.Core.Contains(cid)) return true;
                if (ctx.Counts.TryGetValue(cid, out int n) && n >= 2) return true;
            }
            return Has(e, GAME_TAG.TAUNT) || Has(e, GAME_TAG.DEATHRATTLE) || Has(e, GAME_TAG.REBORN);
        }

        /// <summary>场上最弱的可卖随从（排除受保护牌）；都受保护时返回 null</summary>
        public static Card PickWeakestSellable(List<Card> board, CompContext ctx)
        {
            if (board == null || board.Count == 0) return null;
            Card best = null;
            double bestVal = double.MaxValue;
            foreach (var c in board)
            {
                var e = c?.GetEntity();
                if (e == null) continue;
                if (IsProtectedSell(e, ctx)) continue;
                double v = TargetValue(e);
                if (v < bestVal) { bestVal = v; best = c; }
            }
            return best;
        }

        // ====================== 工具 ======================

        private static string CardText(Card card)
        {
            try
            {
                string t = card?.GetEntity()?.GetCardTextInHand() ?? "";
                return t.Replace("\r", " ").Replace("\n", " ").Trim();
            }
            catch { return ""; }
        }

        private static int SideOf(Card c)
        {
            try
            {
                if (c.GetControllerSide() == Player.Side.FRIENDLY) return 0;
                if (c.GetControllerSide() == Player.Side.OPPOSING) return 1;
            }
            catch { }
            return 2;
        }

        private static bool Has(Entity e, GAME_TAG tag)
        {
            try { return e != null && e.HasTag(tag); } catch { return false; }
        }

        private static int CurHp(Entity e)
        {
            if (e == null) return 0;
            try { return e.GetCurrentHealth(); } catch { return 0; }
        }

        private static T Safe<T>(Func<T> f)
        {
            try { return f(); } catch { return default; }
        }
    }
}
