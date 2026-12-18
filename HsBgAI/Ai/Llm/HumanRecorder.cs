using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx;
using Hearthstone;
using Newtonsoft.Json.Linq;
using HsBgAI.Tools;

namespace HsBgAI.Ai.Llm
{
    /// <summary>
    /// 人工示范录制：玩家手动打牌时（MainProcess 未运行），每 0.25s 轮询一次商店阶段局面，
    /// 对比前后状态推断玩家的操作（买/打/卖/升本/刷新/技能/三连），写入 BepInEx/HsAI/Llm/human-{uid}.jsonl。
    /// 只读状态、不改游戏；不调用任何 LLM。可通过 llm_config.json 的 record_human=false 关闭。
    /// </summary>
    public static class HumanRecorder
    {
        private const double PollSec = 0.25;

        private class CardSnap
        {
            public int Eid;
            public string CardId = "";
            public string Name = "";
            public int Atk, Hp, Cost;
            public int Tier;
            public List<string> Tribes;
        }

        private class Snap
        {
            public int Turn, Tier, Gold, Hp;
            public List<CardSnap> Board = new List<CardSnap>();
            public List<CardSnap> Hand = new List<CardSnap>();
            public List<CardSnap> Shop = new List<CardSnap>();
            public string Sig = "";
        }

        private static bool _enabled;
        private static string _file = "";
        private static object _ioLock = new object();
        private static DateTime _lastPoll = DateTime.MinValue;
        private static Snap _prev;
        private static string _game = "";
        private static int _lastTurn = -1;
        private static bool _gameEnded = true;

        public static void Initialize()
        {
            try
            {
                _file = Path.Combine(HsBgAI.pluginMainPath, "Llm", $"human{HsBgAI.monitorSuffix}.jsonl");
                var dir = Path.GetDirectoryName(_file);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                var cfg = Path.Combine(Paths.ConfigPath, "llm_config.json");
                bool on = true;
                if (File.Exists(cfg))
                {
                    try
                    {
                        var j = JObject.Parse(File.ReadAllText(cfg, Encoding.UTF8));
                        on = j.Value<bool?>("record_human") ?? true;
                    }
                    catch { on = true; }
                }
                _enabled = on;
                if (on)
                    LogPrintUtils.Info("HumanRecorder.Initialize".PadRight(40), $"人工示范录制已开启（不启动 AI 时自动记录），文件={_file}");
            }
            catch (Exception ex)
            {
                _enabled = false;
                LogPrintUtils.Warning("HumanRecorder.Initialize".PadRight(40), "初始化失败: " + ex.Message);
            }
        }

        /// <summary>由 HsBgAI.Update 每帧调用，内部节流。</summary>
        public static void Tick()
        {
            if (!_enabled) return;
            var now = DateTime.UtcNow;
            if ((now - _lastPoll).TotalSeconds < PollSec) return;
            _lastPoll = now;
            try
            {
                // 只有“未启动挂机 AI + 处于商店阶段”才视为人工操作
                if (MainProcess.Instance.Running) { _prev = null; return; }
                if (GameState.Get() == null || !GameInfoUtils.IsBattlegroundShoppingPhase) { _prev = null; return; }

                var cur = Capture();
                if (cur == null) return;
                if (_prev == null)
                {
                    if (_gameEnded || _lastTurn < 0 || cur.Turn < _lastTurn || string.IsNullOrEmpty(_game))
                    {
                        _game = Guid.NewGuid().ToString("N").Substring(0, 8);
                        _gameEnded = false;
                        Emit(new JObject { ["event"] = "game_start", ["game"] = _game });
                    }
                    _lastTurn = cur.Turn;
                    _prev = cur;
                    return;
                }
                if (cur.Turn < _prev.Turn || cur.Turn < _lastTurn)
                {
                    // 新的一局
                    _game = Guid.NewGuid().ToString("N").Substring(0, 8);
                    _gameEnded = false;
                    _prev = cur;
                    _lastTurn = cur.Turn;
                    Emit(new JObject { ["event"] = "game_start", ["game"] = _game });
                    return;
                }
                _lastTurn = cur.Turn;
                if (cur.Sig == _prev.Sig) return;
                Infer(_prev, cur);
                _prev = cur;
            }
            catch { }
        }

        /// <summary>结算时由 RewardXpPatcher 调用，记录本局名次。</summary>
        public static void OnGameOver(int place)
        {
            if (!_enabled) return;
            try
            {
                _gameEnded = true;
                _prev = null;
                if (place >= 1 && place <= 8)
                {
                    Emit(new JObject { ["event"] = "game_over", ["game"] = _game, ["place"] = place });
                }
            }
            catch { }
        }

        // ====================== 局面快照 ======================

        private static Snap Capture()
        {
            try
            {
                var board = GameInfoUtils.OwnMinions ?? new List<Card>();
                var hand = GameInfoUtils.OwnHands ?? new List<Card>();
                var shop = GameInfoUtils.GetBuyOrSellCards(1) ?? new List<Card>();

                var s = new Snap
                {
                    Turn = GameInfoUtils.TurnCounter,
                    Tier = GameInfoUtils.OwnTavernTier,
                    Gold = GameInfoUtils.OwnMana,
                    Hp = HeroHp(),
                };
                foreach (var c in board) { var cs = SnapCard(c, true); if (cs != null) s.Board.Add(cs); }
                foreach (var c in hand) { var cs = SnapCard(c, false); if (cs != null) s.Hand.Add(cs); }
                foreach (var c in shop) { var cs = SnapCard(c, false); if (cs != null) s.Shop.Add(cs); }
                s.Sig = string.Join("|", new[]
                {
                    s.Turn.ToString(), s.Tier.ToString(), s.Gold.ToString(), s.Hp.ToString(),
                    string.Join(",", s.Board.Select(x => x.Eid + ":" + x.CardId + ":" + x.Atk + "/" + x.Hp)),
                    string.Join(",", s.Hand.Select(x => x.Eid + ":" + x.CardId + ":" + x.Cost)),
                    string.Join(",", s.Shop.Select(x => x.Eid + ":" + x.CardId + ":" + x.Cost)),
                });
                return s;
            }
            catch { return null; }
        }

        private static int HeroHp()
        {
            try
            {
                var e = GameInfoUtils.OwnHero;
                if (e == null) return 0;
                int hp = e.GetCurrentHealth();
                if (hp != 0) return hp;
                return e.GetHealth();
            }
            catch { return 0; }
        }

        private static CardSnap SnapCard(Card c, bool onBoard)
        {
            try
            {
                var e = c?.GetEntity();
                if (e == null) return null;
                var cs = new CardSnap
                {
                    Eid = e.GetEntityId(),
                    CardId = e.GetCardId() ?? "",
                    Name = e.GetName() ?? "?",
                    Tier = onBoard ? 0 : e.GetTechLevel(),
                    Cost = onBoard ? 0 : e.GetRealTimeCost(),
                };
                if (cs.Cost <= 0 && !onBoard) { try { cs.Cost = e.GetCost(); } catch { } }
                if (onBoard)
                {
                    cs.Atk = e.GetRealTimeAttack();
                    cs.Hp = e.GetCurrentHealth();
                    if (cs.Hp == 0) { try { cs.Hp = e.GetHealth(); } catch { } }
                }
                try
                {
                    var races = e.GetRaces();
                    if (races != null && races.Count > 0) cs.Tribes = GameInfoUtils.ConvertRaceCN(races);
                }
                catch { }
                return cs;
            }
            catch { return null; }
        }

        // ====================== 动作推断 ======================

        private static void Infer(Snap p, Snap c)
        {
            int dGold = c.Gold - p.Gold;
            var acts = new List<JObject>();

            // 1) 升本
            if (c.Tier > p.Tier)
                acts.Add(Action("upgrade", null, dGold, p, c));

            // 2) 卖牌 / 三连：前一回合场上实体消失
            var removedBoard = p.Board.Where(pb => c.Board.All(cb => cb.Eid != pb.Eid)).ToList();
            if (removedBoard.Count >= 2 && removedBoard.GroupBy(x => x.CardId).Any(g => g.Count() >= 2))
            {
                // 三只同名合成金色：记录一次三连
                foreach (var g in removedBoard.GroupBy(x => x.CardId))
                {
                    if (g.Count() >= 2) acts.Add(Action("triple", g.First(), 0, p, c));
                    else acts.Add(Action("sell", g.First(), 0, p, c));
                }
            }
            else
            {
                foreach (var r in removedBoard) acts.Add(Action("sell", r, 0, p, c));
            }

            // 3) 手牌新增：买的牌（或发现的牌）
            foreach (var h in c.Hand.Where(ch => p.Hand.All(ph => ph.Eid != ch.Eid)))
            {
                bool fromShop = p.Shop.Any(sh => sh.CardId == h.CardId);
                acts.Add(Action(fromShop ? "buy" : "gain_hand", h, 0, p, c));
            }

            // 4) 场上新增：打出的随从（同一实体从手牌上场）或战吼/亡语召唤的衍生随从
            foreach (var b in c.Board.Where(cb => p.Board.All(pb => pb.Eid != cb.Eid)))
            {
                bool fromHand = p.Hand.Any(ph => ph.Eid == b.Eid) ||
                                (p.Hand.Any(ph => ph.CardId == b.CardId) && c.Hand.Count < p.Hand.Count);
                acts.Add(Action(fromHand ? "play" : "summon", b, 0, p, c));
            }

            // 5) 刷新：商店卡牌集合变了且不是买走了某张
            bool shopChanged = !SameCards(p.Shop, c.Shop);
            bool boughtFromShop = acts.Any(a => (string)a["action"] == "buy") ||
                                  acts.Any(a => (string)a["action"] == "triple") ||
                                  // 买后立刻打出：商店少了一张、场上多了同名牌、铸币下降
                                  (acts.Any(a => (string)a["action"] == "play") &&
                                   p.Shop.Any(sh => c.Shop.All(cs => cs.CardId != sh.CardId)));
            if (shopChanged && !boughtFromShop && dGold < 0 && acts.Count == 0)
                acts.Add(Action("refresh", null, dGold, p, c));
            else if (shopChanged && !p.Shop.Any(sh => c.Shop.Any(cs => cs.CardId == sh.CardId)) &&
                     dGold <= -1 && !acts.Any(a => (string)a["action"] == "buy"))
                acts.Add(Action("refresh", null, dGold, p, c));

            // 6) 英雄技能：金币减少但什么都没变
            if (acts.Count == 0 && dGold < 0 && !shopChanged)
                acts.Add(Action("hero_power", null, dGold, p, c));

            foreach (var a in acts)
            {
                a["game"] = _game;
                Emit(a);
            }
        }

        private static bool SameCards(List<CardSnap> a, List<CardSnap> b)
        {
            if (a.Count != b.Count) return false;
            var x = a.Select(z => z.CardId + "#" + z.Eid).OrderBy(z => z).ToList();
            var y = b.Select(z => z.CardId + "#" + z.Eid).OrderBy(z => z).ToList();
            return x.SequenceEqual(y);
        }

        private static JObject Action(string kind, CardSnap card, int goldDelta, Snap p, Snap c)
        {
            var o = new JObject
            {
                ["event"] = "action",
                ["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ["action"] = kind,
                ["turn"] = c.Turn,
                ["tier"] = c.Tier,
                ["gold_before"] = p.Gold,
                ["gold_after"] = c.Gold,
                ["gold_delta"] = goldDelta,
                ["hp_before"] = p.Hp,
                ["hp_after"] = c.Hp,
            };
            if (card != null)
            {
                o["card"] = card.Name;
                o["card_id"] = card.CardId;
                if (card.Atk + card.Hp > 0) o["stats"] = card.Atk + "/" + card.Hp;
            }
            o["board"] = CardsToJson(c.Board);
            o["hand"] = CardsToJson(c.Hand);
            o["shop"] = CardsToJson(c.Shop);
            return o;
        }

        private static JArray CardsToJson(List<CardSnap> list)
        {
            var arr = new JArray();
            foreach (var x in list)
            {
                var o = new JObject { ["n"] = x.Name, ["id"] = x.CardId };
                if (x.Atk + x.Hp > 0) o["s"] = x.Atk + "/" + x.Hp;
                if (x.Cost > 0) o["c"] = x.Cost;
                if (x.Tribes != null && x.Tribes.Count > 0) o["t"] = x.Tribes[0];
                arr.Add(o);
            }
            return arr;
        }

        private static void Emit(JObject o)
        {
            try
            {
                if (string.IsNullOrEmpty(_file)) return;
                var rec = new JObject { ["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") };
                foreach (var p in o.Properties()) if (p.Name != "time") rec[p.Name] = p.Value;
                lock (_ioLock)
                {
                    File.AppendAllText(_file, rec.ToString(Newtonsoft.Json.Formatting.None) + "\n", new UTF8Encoding(false));
                }
            }
            catch { }
        }
    }
}
