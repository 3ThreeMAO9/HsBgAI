using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using HsBgAI.Tools;
using HsBgAI.Firestone;
using HsFirestone.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HsBgAI.Ai.Llm
{
    public sealed class LlmChoice
    {
        public string Id;
        /// <summary>upgrade / refresh / hero_power / buy / play / sell / end_turn</summary>
        public string Kind;
        public string Label;
        public int Cost;
        public Card Card;
    }

    /// <summary>
    /// LLM 决策策略：
    ///  - 每步把局面压成紧凑 JSON + 候选动作列表，让模型选一个候选 id
    ///  - 返回非法 id / 超时 / 报错 → 自动回退到原有规则链（BotUtils）
    ///  - 连续失败熔断；相同局面签名在冷却时间内不重复请求
    ///  - 所有决策写 jsonl 日志（decisions-*.jsonl）
    ///  - 每局结束触发"自我检讨"：把名次+决策摘要交给模型总结教训，存 lessons-*.json，
    ///    下次决策时注入 system prompt（限定条数、去重），实现跨局自我纠正
    /// </summary>
    public static class LlmPolicy
    {
        private sealed class DecisionContext
        {
            public string Sig;
            public int Turn;
            public int BattleTurn;
            public int Tier;
            public int Gold;
            public JObject View;
            public List<LlmChoice> Choices;
            public Dictionary<string, string> CompRoles;
        }

        private sealed class LastDecision
        {
            public string Sig;
            public string Status;
            public string Pick;
            public DateTime Time;
        }

        private sealed class DecisionRec
        {
            public int Turn;
            public int BattleTurn;
            public int Tier;
            public int Gold;
            public string Pick;
            public string Kind;
            public string Status;
            public string Reason;
            public int LatencyMs;
            public JObject Scene;
        }

        private sealed class ReviewSnapshot
        {
            public string Uid;
            public int Place;
            public int LastTurn;
            public int LastTier;
            public int Total;
            public Dictionary<string, int> ByKind;
            public int Bad;
            public List<DecisionRec> Recent;
        }

        private sealed class RuleReviewSnapshot
        {
            public string Uid;
            public int Place;
            public int Turn;
            public int Tier;
            public List<DecisionRec> Decisions;
        }

        private static LlmConfig _cfg;
        private static bool _init;
        private static string _dataDir;
        private static string _decisionsFile;
        private static string _lessonsFile;
        private static string _reviewsFile;

        private static readonly object _ioLock = new object();
        private static readonly object _memLock = new object();
        private static List<string> _lessons = new List<string>();
        private static readonly List<DecisionRec> _gameDecisions = new List<DecisionRec>();
        private static string _ruleEndKey = "";
        private static string _ruleSceneKey = "";
        private static string _curGameUid = "";
        private static int _lastTurn;
        private static int _lastTier;

        private static LastDecision _last;
        private static int _consecutiveFailures;
        private static DateTime _circuitUntil = DateTime.MinValue;

        // 同一购物回合内选过 end_turn 的状态签名：状态不变就不再重复问模型
        private static string _endTurnKey = "";
        // 最近一次成功动作的时间：动作提交后等 GameState 刷新再建上下文（避免读到旧铸币/旧场面）
        private static DateTime _lastActionAt = DateTime.MinValue;
        // 本回合执行失败的候选（按 类型:实体id 拉黑），避免模型反复选同一个打不出去的牌
        private static string _badKey = "";
        private static readonly HashSet<string> _badIds = new HashSet<string>();

        // 卖牌节制：每回合最多成功卖出 MaxSellPerTurn 次，且只允许卖满场时身材最弱的 1–2 只（核心/金色保护）
        private const int MaxSellPerTurn = 1;
        private static string _sellTurnKey = "";
        private static int _sellTurnCount;

        private static string _lastShadowSig = "";
        private static List<CompsStrategy> _comps;
        private static DateTime _lastShadowTime = DateTime.MinValue;
        private static string _reviewedGameUid = "";

        public static bool Active => _init && _cfg != null && _cfg.Active;

        /// <summary>默认规则模式：不调模型，只记录规则决策与对局名次供分析学习</summary>
        public static bool RuleActive => _init && _cfg != null && _cfg.RuleMode;

        public static void Initialize()
        {
            if (_init) return;
            _init = true;
            try
            {
                _cfg = LlmConfig.Load(out string path);
                if (_cfg == null)
                {
                    LogPrintUtils.Info("LlmPolicy.Initialize".PadRight(40), "未找到 llm_config.json，LLM 决策未启用（保持原有规则）");
                    return;
                }
                _dataDir = Path.Combine(HsBgAI.pluginMainPath, "Llm");
                Directory.CreateDirectory(_dataDir);
                string suffix = HsBgAI.monitorSuffix ?? "";
                _decisionsFile = Path.Combine(_dataDir, $"decisions{suffix}.jsonl");
                _lessonsFile = Path.Combine(_dataDir, $"lessons{suffix}.json");
                _reviewsFile = Path.Combine(_dataDir, $"reviews{suffix}.jsonl");
                try { Tools.RuleTuning.Init(Path.Combine(_dataDir, $"rule_tuning{suffix}.json")); } catch { }
                LoadLessons();
                if (_cfg.RuleMode)
                {
                    LogPrintUtils.Info("LlmPolicy.Initialize".PadRight(40),
                        $"规则模式：使用插件默认规则链决策（不调用 LLM），记录规则动作与名次供分析，" +
                        $"每局结束自动让 {_cfg.Model} 复盘并微调规则参数（下一局生效），配置={path}");
                    LogPrintUtils.Info("LlmPolicy.RuleTuning".PadRight(40), "当前规则参数：" + Tools.RuleTuning.Summary());
                    return;
                }
                if (!_cfg.Active)
                {
                    LogPrintUtils.Info("LlmPolicy.Initialize".PadRight(40),
                        $"llm_config.json 已找到但未生效（enabled={_cfg.Enabled} mode={_cfg.Mode}）：{path}");
                    return;
                }
                LogPrintUtils.Info("LlmPolicy.Initialize".PadRight(40),
                    $"LLM 决策已启用 mode={_cfg.Mode} model={_cfg.Model} timeout={_cfg.TimeoutMs}ms lessons={_lessons.Count} 配置={path}");
            }
            catch (Exception ex)
            {
                LogPrintUtils.Exception("LlmPolicy.Initialize".PadRight(40), ex);
            }
        }

        // ====================== 入口 ======================

        /// <summary>
        /// 在主流程 ExecuteGameActions 开头调用。返回 true 表示本轮已由 LLM 处理（已执行动作或模型选择结束），
        /// 返回 false 表示交给原有规则链。
        /// </summary>
        public static bool TryAct()
        {
            if (!_init || _cfg == null) return false;
            // 规则模式：直接放行走 MainProcess 里的原有规则链（动作由 RecordRule 记录）
            if (_cfg.RuleMode) return false;
            if (!_cfg.Active) return false;
            if (_cfg.Mode == "shadow") { ShadowTick(); return false; }
            try
            {
                if (DateTime.Now < _circuitUntil) return false;
                EnsureGameTracking();
                // 动作刚提交：等 GameState 刷新（实测英雄技能扣费后约 1 秒内仍读到旧铸币，会选到付不起的牌）
                if (_lastActionAt != DateTime.MinValue && (DateTime.Now - _lastActionAt).TotalSeconds < ActionSettleSec) return true;
                // 本回合已让结束且局面无变化：不再重复调模型，直接等倒计时
                if (IsEndTurnCached()) return true;
                // 升本节奏固化给规则层：到达火石回合表的升本回合且铸币够时，先由规则升本，
                // 不让模型在“买/打小牌”和升本之间犹豫（实测 glm-4-flash 几乎从不主动选 upgrade）。
                if (TryRuleUpgrade()) return true;
                var ctx = BuildContext();
                if (ctx == null) return false;
                _lastTurn = ctx.Turn;
                _lastTier = ctx.Tier;

                if (_last != null && _last.Sig == ctx.Sig &&
                    (DateTime.Now - _last.Time).TotalSeconds < _cfg.RetrySameStateSec)
                {
                    // 同一局面不重复请求：上次让结束就继续等；其它情况回退规则
                    return _last.Status == "ok" && _last.Pick == "end_turn";
                }

                string sys = BuildSystemPrompt();
                string usr = BuildUserPrompt(ctx);
                var res = LlmClient.Chat(_cfg, sys, usr, _cfg.TimeoutMs);
                if (!res.Ok)
                {
                    Record(ctx, "error", "", res.Error, res.LatencyMs, 0, 0);
                    OnFail();
                    _last = new LastDecision { Sig = ctx.Sig, Status = "error", Pick = "", Time = DateTime.Now };
                    return false;
                }

                string pick = null, reason = "";
                string rawPick = "";
                try
                {
                    var jo = JObject.Parse(ExtractJsonObject(res.Content));
                    rawPick = jo.Value<string>("pick")?.Trim() ?? "";
                    pick = NormalizePick(rawPick);
                    reason = (jo.Value<string>("reason") ?? "").Trim();
                }
                catch (Exception pe)
                {
                    Record(ctx, "parse_fail", "", Truncate(res.Content, 60), res.LatencyMs, res.PromptTokens, res.CompletionTokens);
                    OnFail();
                    _last = new LastDecision { Sig = ctx.Sig, Status = "parse_fail", Pick = "", Time = DateTime.Now };
                    return false;
                }

                var choice = ctx.Choices.FirstOrDefault(c => c.Id == pick);
                if (choice == null)
                {
                    Record(ctx, "invalid", rawPick, reason, res.LatencyMs, res.PromptTokens, res.CompletionTokens);
                    OnFail();
                    _last = new LastDecision { Sig = ctx.Sig, Status = "invalid", Pick = rawPick, Time = DateTime.Now };
                    return false;
                }

                _consecutiveFailures = 0;
                if (choice.Kind == "end_turn")
                {
                    Record(ctx, "ok", pick, reason, res.LatencyMs, res.PromptTokens, res.CompletionTokens);
                    _last = new LastDecision { Sig = ctx.Sig, Status = "ok", Pick = "end_turn", Time = DateTime.Now };
                    _endTurnKey = CurrentStateKey();
                    return true;
                }

                bool done = Execute(choice);
                if (done && choice.Kind == "sell") _sellTurnCount++;
                Record(ctx, done ? "ok" : "exec_failed", pick, reason, res.LatencyMs, res.PromptTokens, res.CompletionTokens);
                _last = new LastDecision { Sig = ctx.Sig, Status = done ? "ok" : "exec_failed", Pick = pick, Time = DateTime.Now };
                if (done)
                {
                    _lastActionAt = DateTime.Now;
                    _endTurnKey = "";
                }
                else
                {
                    // 执行失败：本回合拉黑该候选，避免模型 1-2 秒后又选同一张打不出去的牌空转
                    MarkBad(choice);
                }
                return done;
            }
            catch (Exception ex)
            {
                LogPrintUtils.Exception("LlmPolicy.TryAct".PadRight(40), ex);
                return false;
            }
        }

        /// <summary>
        /// 每局结算时由 RewardXpPatcher 调用（place 为最终名次 1~8）。后台线程向模型复盘本局并沉淀 lessons。
        /// </summary>
        public static void OnGameOver(int place)
        {
            if (!_init || _cfg == null) return;
            if (_cfg.RuleMode) { RecordRuleGameOver(place); return; }
            if (!_cfg.Active || _cfg.Mode != "live" || !_cfg.ReviewEnabled) return;
            try
            {
                if (place < 1 || place > 8) return;
                EnsureGameTracking();
                string uid = _curGameUid;
                if (_reviewedGameUid == uid) return;
                _reviewedGameUid = uid;

                ReviewSnapshot snap;
                lock (_memLock)
                {
                    if (_gameDecisions.Count == 0) return;
                    var byKind = new Dictionary<string, int>();
                    int bad = 0;
                    foreach (var d in _gameDecisions)
                    {
                        string k = string.IsNullOrEmpty(d.Kind) ? "?" : d.Kind;
                        byKind[k] = byKind.TryGetValue(k, out int v) ? v + 1 : 1;
                        if (d.Status != "ok") bad++;
                    }
                    snap = new ReviewSnapshot
                    {
                        Uid = uid,
                        Place = place,
                        LastTurn = _lastTurn,
                        LastTier = _lastTier,
                        Total = _gameDecisions.Count,
                        ByKind = byKind,
                        Bad = bad,
                        Recent = _gameDecisions.Skip(Math.Max(0, _gameDecisions.Count - 24)).ToList(),
                    };
                }
                // 结算界面点击不能等网络，放后台
                Task.Run(() => DoReview(snap));
            }
            catch (Exception ex)
            {
                LogPrintUtils.Exception("LlmPolicy.OnGameOver".PadRight(40), ex);
            }
        }

        // ====================== 自我检讨 ======================

        private static void DoReview(ReviewSnapshot s)
        {
            try
            {
                var info = new JObject
                {
                    ["place"] = s.Place,
                    ["turns_played"] = s.LastTurn,
                    ["final_tavern_tier"] = s.LastTier,
                    ["total_decisions"] = s.Total,
                    ["non_ok_decisions"] = s.Bad,
                    ["by_action"] = JObject.FromObject(s.ByKind),
                };
                var recents = new JArray();
                foreach (var d in s.Recent)
                {
                    recents.Add(new JObject
                    {
                        ["turn"] = d.Turn,
                        ["pick"] = d.Pick,
                        ["status"] = d.Status,
                        ["reason"] = d.Reason,
                    });
                }
                info["recent_decisions"] = recents;

                string system = "你是酒馆战棋的高分段复盘教练。根据本局最终名次与 LLM 的操作记录，总结最多2条下次能直接执行的改进教训。" +
                                "重点检查：是否只顾单卡质量而忽视种族搭配/阵容方向、升本与刷新节奏是否合理、铸币是否浪费。" +
                                "只输出 JSON：{\"summary\":\"不超过30字\",\"lessons\":[\"...\"]}。" +
                                "lessons 每条不超过40字、必须具体可执行；如果看不出明确错误，lessons 输出空数组。不要输出其他内容。";
                string user = "本局信息（JSON）：\n" + info.ToString(Formatting.None);
                int reviewTimeout = Math.Max(8000, _cfg.TimeoutMs * 4);
                var res = LlmClient.Chat(_cfg, system, user, reviewTimeout);
                if (!res.Ok)
                {
                    AppendReviewLog(new JObject
                    {
                        ["time"] = NowStr(), ["game"] = s.Uid, ["place"] = s.Place,
                        ["status"] = "error", ["error"] = res.Error,
                    });
                    return;
                }

                JObject jo;
                try { jo = JObject.Parse(ExtractJsonObject(res.Content)); }
                catch
                {
                    AppendReviewLog(new JObject
                    {
                        ["time"] = NowStr(), ["game"] = s.Uid, ["place"] = s.Place,
                        ["status"] = "parse_fail", ["raw"] = Truncate(res.Content, 120),
                    });
                    return;
                }

                string summary = (jo.Value<string>("summary") ?? "").Trim();
                var lessons = new List<string>();
                if (jo["lessons"] is JArray arr)
                {
                    foreach (var t in arr)
                    {
                        string l = (t?.ToString() ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
                        if (l.Length == 0 || lessons.Contains(l)) continue;
                        if (l.Length > 60) l = l.Substring(0, 60);
                        lessons.Add(l);
                        if (lessons.Count >= 2) break;
                    }
                }

                AppendReviewLog(new JObject
                {
                    ["time"] = NowStr(), ["game"] = s.Uid, ["place"] = s.Place, ["status"] = "ok",
                    ["summary"] = summary,
                    ["lessons"] = new JArray(lessons.Cast<object>().ToArray()),
                    ["latency_ms"] = res.LatencyMs,
                    ["prompt_tokens"] = res.PromptTokens,
                    ["completion_tokens"] = res.CompletionTokens,
                });
                if (lessons.Count > 0) MergeLessons(lessons);
            }
            catch (Exception ex)
            {
                try { LogPrintUtils.Exception("LlmPolicy.DoReview".PadRight(40), ex); } catch { }
            }
        }

        private static void LoadLessons()
        {
            try
            {
                if (!File.Exists(_lessonsFile)) return;
                var arr = JArray.Parse(File.ReadAllText(_lessonsFile, Encoding.UTF8));
                var list = new List<string>();
                foreach (var t in arr)
                {
                    string l = t?.ToString()?.Trim();
                    if (string.IsNullOrEmpty(l)) continue;
                    list.RemoveAll(e => e == l || CommonSubstringLen(e, l) >= 8);
                    list.Add(l);
                }
                lock (_memLock) _lessons = list;
            }
            catch (Exception ex)
            {
                LogPrintUtils.Warning("LlmPolicy.LoadLessons".PadRight(40), $"读取 lessons 失败：{ex.Message}");
            }
        }

        private static void MergeLessons(List<string> news)
        {
            lock (_memLock)
            {
                foreach (var l in news)
                {
                    if (string.IsNullOrEmpty(l)) continue;
                    // 近似去重：与已有条目存在 ≥8 字连续公共片段则视为同一类教训，用新条目替换（保留最新）
                    _lessons.RemoveAll(e => e == l || CommonSubstringLen(e, l) >= 8);
                    _lessons.Add(l);
                }
                int max = Math.Max(0, _cfg.MaxLessons);
                if (_lessons.Count > max)
                    _lessons = _lessons.Skip(_lessons.Count - max).ToList();
                try
                {
                    var ja = new JArray();
                    foreach (var l in _lessons) ja.Add(l);
                    File.WriteAllText(_lessonsFile, ja.ToString(Formatting.Indented), new UTF8Encoding(false));
                }
                catch (Exception ex)
                {
                    LogPrintUtils.Warning("LlmPolicy.MergeLessons".PadRight(40), $"保存 lessons 失败：{ex.Message}");
                }
            }
        }

        private static int CommonSubstringLen(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0;
            int[] prev = new int[b.Length + 1];
            int best = 0;
            for (int i = 1; i <= a.Length; i++)
            {
                int[] cur = new int[b.Length + 1];
                for (int j = 1; j <= b.Length; j++)
                {
                    if (a[i - 1] == b[j - 1])
                    {
                        cur[j] = prev[j - 1] + 1;
                        if (cur[j] > best) best = cur[j];
                    }
                }
                prev = cur;
            }
            return best;
        }

        private static void AppendReviewLog(JObject o)
        {
            try
            {
                lock (_ioLock)
                {
                    File.AppendAllText(_reviewsFile, o.ToString(Formatting.None) + "\n", new UTF8Encoding(false));
                }
            }
            catch { }
        }

        // ====================== 影子模式 ======================

        private static void ShadowTick()
        {
            try
            {
                EnsureGameTracking();
                var ctx = BuildContext();
                if (ctx == null) return;
                _lastTurn = ctx.Turn;
                _lastTier = ctx.Tier;
                if (_lastShadowSig == ctx.Sig && (DateTime.Now - _lastShadowTime).TotalSeconds < _cfg.RetrySameStateSec) return;
                _lastShadowSig = ctx.Sig;
                _lastShadowTime = DateTime.Now;

                string sys = BuildSystemPrompt();
                string usr = BuildUserPrompt(ctx);
                var ids = ctx.Choices.Select(c => c.Id).ToList();
                int turn = ctx.Turn, battleTurn = ctx.BattleTurn, tier = ctx.Tier, gold = ctx.Gold;

                Task.Run(() =>
                {
                    var res = LlmClient.Chat(_cfg, sys, usr, _cfg.TimeoutMs);
                    if (!res.Ok)
                    {
                        RecordRaw(turn, battleTurn, tier, gold, "shadow_error", "", res.Error, res.LatencyMs, 0, 0);
                        return;
                    }
                    string pick = null, reason = "";
                    try
                    {
                        var jo = JObject.Parse(ExtractJsonObject(res.Content));
                        pick = jo.Value<string>("pick")?.Trim();
                        reason = (jo.Value<string>("reason") ?? "").Trim();
                    }
                    catch { }
                    bool valid = !string.IsNullOrEmpty(pick) && ids.Contains(pick);
                    RecordRaw(turn, battleTurn, tier, gold, valid ? "shadow_ok" : "shadow_invalid",
                        pick ?? "", reason, res.LatencyMs, res.PromptTokens, res.CompletionTokens);
                });
            }
            catch (Exception ex)
            {
                LogPrintUtils.Exception("LlmPolicy.ShadowTick".PadRight(40), ex);
            }
        }

        // ====================== 局面 / 候选 ======================

        private static void EnsureGameTracking()
        {
            string uid;
            try { uid = HsBgAI.GameUid ?? ""; } catch { uid = ""; }
            if (uid == _curGameUid) return;
            _curGameUid = uid;
            lock (_memLock) _gameDecisions.Clear();
            _last = null;
            _lastShadowSig = "";
            _endTurnKey = "";
            _lastActionAt = DateTime.MinValue;
            _badKey = "";
            _badIds.Clear();
            _sellTurnKey = "";
            _sellTurnCount = 0;
        }

        // 动作提交后等待 GameState 稳定的时间（秒）
        private const double ActionSettleSec = 1.2;

        private static string CurrentStateKey()
        {
            try
            {
                int hand = GameInfoUtils.OwnHands?.Count ?? 0;
                int board = GameInfoUtils.OwnMinions?.Count ?? 0;
                return _curGameUid + "|" + GameInfoUtils.TurnCounter + "|" + GameInfoUtils.BattleTurnCounter + "|" +
                       GameInfoUtils.OwnTavernTier + "|" + GameInfoUtils.OwnMana + "|" + hand + "|" + board;
            }
            catch { return ""; }
        }

        private static bool IsEndTurnCached()
        {
            if (string.IsNullOrEmpty(_endTurnKey)) return false;
            string key = CurrentStateKey();
            return key.Length > 0 && key == _endTurnKey;
        }

        private static bool IsBad(string kind, Card card)
        {
            try
            {
                if (card?.GetEntity() == null || _badIds.Count == 0) return false;
                return _badIds.Contains(kind + ":" + card.GetEntity().GetEntityId());
            }
            catch { return false; }
        }

        private static void MarkBad(LlmChoice c)
        {
            try
            {
                int id = c.Card?.GetEntity()?.GetEntityId() ?? 0;
                string key = c.Kind + ":" + id;
                if (_badIds.Add(key))
                    LogPrintUtils.Info("LlmPolicy.Blacklist".PadRight(40), $"本回合拉黑候选 {c.Id} {c.Label}（执行失败，不再列出）");
            }
            catch { }
        }

        private static DecisionContext BuildContext()
        {
            var gs = GameState.Get();
            if (gs == null) return null;
            var options = gs.GetOptionsPacket()?.List;
            if (options == null || options.Count == 0) return null;

            var board = GameInfoUtils.OwnMinions ?? new List<Card>();
            var hand = GameInfoUtils.OwnHands ?? new List<Card>();
            var shop = GameInfoUtils.GetBuyOrSellCards(1) ?? new List<Card>();
            int gold = GameInfoUtils.OwnMana;
            int tier = GameInfoUtils.OwnTavernTier;
            int turn = GameInfoUtils.TurnCounter;
            int battleTurn = GameInfoUtils.BattleTurnCounter;

            var choices = new List<LlmChoice>();
            // 每回合清空"执行失败候选"黑名单
            string badKeyNow = _curGameUid + "|" + turn + "|" + battleTurn;
            if (_badKey != badKeyNow) { _badKey = badKeyNow; _badIds.Clear(); }
            if (_sellTurnKey != badKeyNow) { _sellTurnKey = badKeyNow; _sellTurnCount = 0; }

            // 热门阵容与角色先算：用于场内保护（热门阵容核心牌不给卖，避免模型拆核心）
            var hotComps = BuildCompInfo(board, hand, out var compRoles);

            // 卖牌候选资格：仅当开启卖牌、场面已满(>=7)、本回合还没卖过时，才开放给“身材最弱的 2 只、非核心、非金色”
            // 实测 glm-4-flash 会为了“腾格补核心”反复卖 b1（15:55-16:01 一回合卖 7 次），必须用代码卡住。
            var sellAllowedEids = new HashSet<int>();
            if (_cfg.AllowSell && _sellTurnCount < MaxSellPerTurn && board.Count >= 7)
            {
                var ranked = new List<(int eid, int stat)>();
                foreach (var c in board)
                {
                    var be = c?.GetEntity();
                    if (be == null) continue;
                    try
                    {
                        string cid = be.GetCardId();
                        if (!string.IsNullOrEmpty(cid) && compRoles != null && compRoles.TryGetValue(cid, out var role) &&
                            role != null && role.StartsWith("核心")) continue;
                        ranked.Add((be.GetEntityId(), be.GetRealTimeAttack() + be.GetCurrentHealth()));
                    }
                    catch { }
                }
                foreach (var r in ranked.OrderBy(x => x.stat).Take(2)) sellAllowedEids.Add(r.eid);
            }

            var boardArr = new JArray();
            var handArr = new JArray();
            var shopArr = new JArray();
            var sig = new StringBuilder();
            sig.Append(_curGameUid).Append('|').Append(turn).Append('|').Append(battleTurn).Append('|').Append(gold).Append('|').Append(tier).Append('|');

            // --- 场面 ---
            int bi = 0;
            foreach (var c in board)
            {
                if (c?.GetEntity() == null) continue;
                bi++;
                string id = "b" + bi;
                var e = c.GetEntity();
                boardArr.Add(CardView(c, id, true));
                sig.Append("B").Append(e.GetEntityId());
                try { sig.Append(':').Append(e.GetRealTimeAttack()).Append('/').Append(e.GetCurrentHealth()); } catch { }
                if (_cfg.AllowSell && _sellTurnCount < MaxSellPerTurn && sellAllowedEids.Contains(e.GetEntityId()) &&
                    HasOption(options, c) && !IsBad("sell", c))
                {
                    choices.Add(new LlmChoice
                    {
                        Id = "sell:" + id,
                        Kind = "sell",
                        Label = $"卖出 {SafeName(e)}（+{SafeSellGold(e)} 铸币）",
                        Cost = 0,
                        Card = c,
                    });
                }
            }

            // --- 手牌 ---
            bool boardFull = (GameInfoUtils.OwnMinions?.Count ?? 0) >= 7;
            int hi = 0;
            foreach (var c in hand)
            {
                if (c?.GetEntity() == null) continue;
                int cost = CardCost(c);
                if (cost > gold) continue;
                hi++;
                string id = "h" + hi;
                handArr.Add(CardView(c, id, false));
                sig.Append("H").Append(c.GetEntity().GetEntityId()).Append(':').Append(cost);
                // 满场时随从牌不列为可打出候选：原 PlayChosenCard 会先自动卖一个随从凑位，
                // 导致模型无意识拆自己的场面（实测日志 15:21:32 被卖“厄运先知”）。法术不受影响。
                bool skipFullBoardMinion = boardFull;
                if (skipFullBoardMinion)
                {
                    try { skipFullBoardMinion = c.GetEntity().IsMinion(); } catch { skipFullBoardMinion = true; }
                }
                if (!skipFullBoardMinion && HasOption(options, c) && !IsBad("play", c))
                {
                    choices.Add(new LlmChoice
                    {
                        Id = "play:" + id,
                        Kind = "play",
                        Label = $"打出 {SafeName(c.GetEntity())}（{cost}费）{(c.GetEntity().IsMinion() ? "随从" : "法术")}",
                        Cost = cost,
                        Card = c,
                    });
                }
            }

            // --- 商店 ---
            int si = 0;
            foreach (var c in shop)
            {
                if (c?.GetEntity() == null) continue;
                int cost = CardCost(c);
                if (cost > gold) continue;
                si++;
                string id = "s" + si;
                shopArr.Add(CardView(c, id, false));
                sig.Append("S").Append(c.GetEntity().GetEntityId()).Append(':').Append(cost);
                if (HasOption(options, c) && !IsBad("buy", c))
                {
                    choices.Add(new LlmChoice
                    {
                        Id = "buy:" + id,
                        Kind = "buy",
                        Label = $"购买 {SafeName(c.GetEntity())}（{cost}费）",
                        Cost = cost,
                        Card = c,
                    });
                }
            }

            // --- 升本 ---
            var upCard = GameInfoUtils.UpgradeButtonCard;
            int upgradeCost = 0;
            bool hasUpgrade = upCard?.GetEntity() != null;
            bool upgradeAffordable = false;
            if (hasUpgrade)
            {
                try
                {
                    upgradeCost = upCard.GetEntity().GetCost();
                    upgradeAffordable = upCard.HasEnoughManaToPlay() && gold >= upgradeCost;
                }
                catch { }
            }
            if (hasUpgrade && upgradeAffordable && HasOption(options, upCard))
            {
                choices.Add(new LlmChoice
                {
                    Id = "upgrade",
                    Kind = "upgrade",
                    Label = $"升级酒馆到 {tier + 1} 星（{upgradeCost}费）",
                    Cost = upgradeCost,
                    Card = upCard,
                });
                sig.Append("U").Append(upgradeCost);
            }

            // --- 刷新 ---
            var refCard = GameInfoUtils.RefreshButtonCard;
            int refreshCost = 0;
            bool hasRefresh = refCard?.GetEntity() != null;
            if (hasRefresh)
            {
                refreshCost = CardCost(refCard);
                if (refreshCost <= gold && HasOption(options, refCard) && !IsBad("refresh", refCard))
                {
                    choices.Add(new LlmChoice
                    {
                        Id = "refresh",
                        Kind = "refresh",
                        Label = $"刷新商店（{refreshCost}费）",
                        Cost = refreshCost,
                        Card = refCard,
                    });
                    sig.Append("R").Append(refreshCost);
                }
            }

            // --- 英雄技能 ---
            var hpCard = GameInfoUtils.OwnHeroAbility;
            Card hpCardSafe = hpCard;
            if (hpCardSafe?.GetEntity() != null)
            {
                try
                {
                    var he = hpCardSafe.GetEntity();
                    int hpCost = CardCost(hpCardSafe);
                    bool hpAvailable = he.GetTag(GAME_TAG.EXHAUSTED) == 0 && hpCost <= gold && HasOption(options, hpCardSafe) && !IsBad("hero_power", hpCardSafe);
                    if (hpAvailable)
                    {
                        choices.Add(new LlmChoice
                        {
                            Id = "hero_power",
                            Kind = "hero_power",
                            Label = $"使用英雄技能 {SafeName(he)}（{hpCost}费）",
                            Cost = hpCost,
                            Card = hpCardSafe,
                        });
                        sig.Append("P").Append(hpCost);
                    }
                }
                catch { }
            }

            // 只剩"结束"一个候选时没必要调模型
            if (choices.Count == 0) return null;

            choices.Add(new LlmChoice { Id = "end_turn", Kind = "end_turn", Label = "不操作/结束回合（等倒计时结束）", Cost = 0 });

            // 精简局面 JSON：字段名尽量短、去掉模型用不到的信息（card_id/tier/场上牌的文本等），
            // 候选动作的说明已合并到 BuildUserPrompt 的一行文本里，这里不再重复放 upgrade_cost/refresh_cost。
            var view = new JObject
            {
                ["turn"] = turn,
                ["tier"] = tier,
                ["gold"] = gold,
                ["hero"] = HeroView(),
                ["power"] = HeroPowerView(),
                ["board"] = boardArr,
                ["hand"] = handArr,
                ["shop"] = shopArr,
                ["comp"] = BuildComp(boardArr, handArr),
            };
            var hotCompsView = hotComps;
            if (hotCompsView.Count > 0) view["hot_comps"] = hotCompsView;

            return new DecisionContext
            {
                Sig = sig.ToString(),
                Turn = turn,
                BattleTurn = battleTurn,
                Tier = tier,
                Gold = gold,
                View = view,
                Choices = choices,
                CompRoles = compRoles,
            };
        }

        /// <summary>场上+手牌各种族数量统计（按数量降序），帮助模型识别当前阵容方向</summary>
        private static JObject BuildComp(JArray board, JArray hand)
        {
            var counts = new Dictionary<string, int>();
            foreach (var arr in new[] { board, hand })
            {
                foreach (var t in arr)
                {
                    if (t["tribes"] is not JArray races) continue;
                    foreach (var r in races)
                    {
                        string k = r?.ToString() ?? "";
                        if (k.Length == 0) continue;
                        counts[k] = counts.TryGetValue(k, out int v) ? v + 1 : 1;
                    }
                }
            }
            var o = new JObject();
            foreach (var kv in counts.OrderByDescending(kv => kv.Value)) o[kv.Key] = kv.Value;
            return o;
        }

        /// <summary>火石热门阵容（CompsStrategies.json，经 FirestoneClient 加载）</summary>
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
        /// 用火石热门阵容给当前局面定方向：按场上/手牌命中的核心牌打分，取最接近的 2 个阵容，
        /// 输出还缺的核心/配件，并给候选牌标注所属阵容与角色（CompRoles: cardId -> "核心/可选:阵容名"）。
        /// </summary>
        private static JArray BuildCompInfo(List<Card> board, List<Card> hand, out Dictionary<string, string> roles)
        {
            roles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var result = new JArray();
            var comps = GetComps();
            if (comps.Count == 0 || board == null) return result;

            var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in board.Concat(hand ?? new List<Card>()))
            {
                try
                {
                    string id = c?.GetEntity()?.GetCardId();
                    if (!string.IsNullOrEmpty(id)) owned.Add(id);
                }
                catch { }
            }
            if (owned.Count == 0) return result;

            var ranked = new List<KeyValuePair<CompsStrategy, double>>();
            foreach (var comp in comps)
            {
                double score = 0;
                int hits = 0;
                foreach (var cc in comp.cards)
                {
                    if (cc == null || string.IsNullOrEmpty(cc.cardId)) continue;
                    if (!owned.Contains(cc.cardId)) continue;
                    hits++;
                    score += CompStatusWeight(cc.status);
                }
                if (hits > 0) ranked.Add(new KeyValuePair<CompsStrategy, double>(comp, score + hits * 0.1));
            }

            foreach (var kv in ranked.OrderByDescending(kv => kv.Value).Take(2))
            {
                var comp = kv.Key;
                var matched = new JArray();
                var cores = new JArray();
                var addons = new JArray();
                foreach (var cc in comp.cards)
                {
                    if (cc == null || string.IsNullOrEmpty(cc.cardId)) continue;
                    string role = cc.status == "CORE" ? "核心" : "可选";
                    if (!roles.ContainsKey(cc.cardId)) roles[cc.cardId] = role + ":" + comp.name;
                    var target = owned.Contains(cc.cardId) ? matched : (cc.status == "CORE" ? cores : (cc.status == "ADDON" || cc.status == "RECOMMENDED") ? addons : null);
                    if (target != null && target.Count < 5) target.Add(cc.name ?? cc.cardId);
                }
                result.Add(new JObject
                {
                    ["name"] = comp.name,
                    ["power"] = comp.powerLevel ?? "",
                    ["matched"] = matched,
                    ["cores"] = cores,
                    ["addons"] = addons,
                });
            }
            return result;
        }

        private static JObject HeroView()
        {
            var o = new JObject();
            try
            {
                var hero = GameInfoUtils.OwnHero;
                if (hero != null)
                {
                    o["name"] = hero.GetName() ?? "";
                    o["hp"] = SafeHealth(hero, true);
                }
            }
            catch { }
            return o;
        }

        private static JObject HeroPowerView()
        {
            var o = new JObject();
            try
            {
                var hp = GameInfoUtils.OwnHeroAbility;
                if (hp?.GetEntity() != null)
                {
                    var e = hp.GetEntity();
                    o["name"] = e.GetName() ?? "";
                    o["cost"] = CardCost(hp);
                }
            }
            catch { }
            return o;
        }

        /// <summary>
        /// 精简卡牌视图：id/name/atk/hp + （手牌与商店）cost/text + tribes/kw。
        /// 去掉 card_id、tier、场上牌文本（对决策贡献小，却是 prompt token 的最大来源）。
        /// </summary>
        private static JObject CardView(Card card, string id, bool onBoard)
        {
            var e = card.GetEntity();
            var o = new JObject { ["id"] = id };
            try { o["name"] = e.GetName() ?? ""; } catch { o["name"] = ""; }
            if (!onBoard) { try { o["cost"] = CardCost(card); } catch { } }
            try { o["atk"] = e.GetRealTimeAttack(); } catch { }
            try { o["hp"] = SafeHealth(e, onBoard); } catch { }
            try
            {
                var races = e.GetRaces();
                if (races != null && races.Count > 0)
                    o["tribes"] = new JArray(GameInfoUtils.ConvertRaceCN(races));
            }
            catch { }
            try
            {
                var kws = Keywords(e);
                if (kws.Count > 0) o["kw"] = kws;
            }
            catch { }
            if (!onBoard)
            {
                try
                {
                    string text = (e.GetCardTextInHand() ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
                    if (text.Length > 40) text = text.Substring(0, 40) + "…";
                    if (text.Length > 0) o["text"] = text;
                }
                catch { }
            }
            return o;
        }

        private static JArray Keywords(Entity e)
        {
            var k = new JArray();
            try
            {
                if (e.HasTag(GAME_TAG.TAUNT)) k.Add("嘲讽");
                if (e.HasTag(GAME_TAG.DIVINE_SHIELD)) k.Add("圣盾");
                if (e.HasTag(GAME_TAG.POISONOUS)) k.Add("剧毒");
                if (e.HasTag(GAME_TAG.REBORN)) k.Add("复生");
                if (e.HasTag(GAME_TAG.DEATHRATTLE)) k.Add("亡语");
                if (e.HasTag(GAME_TAG.WINDFURY)) k.Add("风怒");
                if (e.HasTag(GAME_TAG.PREMIUM)) k.Add("金色");
            }
            catch { }
            return k;
        }

        private static int CardCost(Card c)
        {
            try
            {
                var e = c.GetEntity();
                if (e == null) return 0;
                int rt = e.GetRealTimeCost();
                return rt > 0 ? rt : e.GetCost();
            }
            catch { return 0; }
        }

        private static int SafeHealth(Entity e, bool onBoard)
        {
            try
            {
                if (onBoard)
                {
                    int hp = e.GetCurrentHealth();
                    if (hp != 0) return hp;
                }
                return e.GetHealth();
            }
            catch { return 0; }
        }

        private static string SafeName(Entity e)
        {
            try { return e?.GetName() ?? "?"; } catch { return "?"; }
        }

        private static int SafeSellGold(Entity e)
        {
            try
            {
                int g = e.GetTag(GAME_TAG.BACON_SELL_VALUE);
                if (g > 0) return g;
            }
            catch { }
            return 1;
        }

        private static bool HasOption(List<Network.Options.Option> options, Card card)
        {
            if (card == null || options == null) return false;
            try { return GameInfoUtils.GetOptionIndexFromCard(options, card) >= 0; }
            catch { return false; }
        }

        // ====================== 执行 ======================

        /// <summary>
        /// 规则层升本优先：火石英雄曲线 DetermineUpgradeRound 判定当前回合应该升本、且铸币够时，
        /// 直接走 BotUtils.Upgrade 完成升本并记为一次决策（pick=upgrade, 0 token）。
        /// </summary>
        private static bool TryRuleUpgrade()
        {
            try
            {
                if (GameInfoUtils.UpgradeButtonCard?.GetEntity() == null) return false;
                if (!FirestoneClient.Instance.DetermineUpgradeRound(GameInfoUtils.BattleTurnCounter, GameInfoUtils.OwnTavernTier)) return false;
                int oldTier = GameInfoUtils.OwnTavernTier;
                int turn = GameInfoUtils.TurnCounter;
                int battleTurn = GameInfoUtils.BattleTurnCounter;
                int gold = GameInfoUtils.OwnMana;
                if (!BotUtils.Upgrade()) return false;
                LogPrintUtils.Info("LlmPolicy.RuleUpgrade".PadRight(40), $"火石回合表判定本回合（或补升）升本，规则层直升 {oldTier}→{oldTier + 1} 星（不调用模型）");
                RecordRaw(turn, battleTurn, oldTier, gold, "ok", "upgrade", "规则升本[火石回合表]", 0, 0, 0, BuildRuleScene());
                _last = new LastDecision
                {
                    Sig = "rule-upgrade|" + battleTurn + "|" + oldTier,
                    Status = "ok",
                    Pick = "upgrade",
                    Time = DateTime.Now,
                };
                _lastActionAt = DateTime.Now;
                _endTurnKey = "";
                return true;
            }
            catch (Exception ex)
            {
                LogPrintUtils.Exception("LlmPolicy.RuleUpgrade".PadRight(40), ex);
                return false;
            }
        }

        private static bool Execute(LlmChoice c)
        {
            LogPrintUtils.Info("LlmPolicy.Execute".PadRight(40), $"执行 LLM 选择：{c.Id} {c.Label}");
            try
            {
                switch (c.Kind)
                {
                    case "upgrade": return BotUtils.Upgrade();
                    case "refresh": return BotUtils.RefreshChosen();
                    case "hero_power": return BotUtils.UseHeroPower();
                    case "buy": return BotUtils.BuyChosenCard(c.Card);
                    case "play": return BotUtils.PlayChosenCard(c.Card);
                    case "sell": return BotUtils.SellChosenCard(c.Card);
                    default: return false;
                }
            }
            catch (Exception ex)
            {
                LogPrintUtils.Exception("LlmPolicy.Execute".PadRight(40), ex);
                return false;
            }
        }

        private static string BuildSystemPrompt()
        {
            var sb = new StringBuilder();
            sb.Append("你是酒馆战棋高分段教练。根据局面和候选动作，选出当前唯一最优的下一步。");
            sb.Append("核心原则：以火石热门阵容 hot_comps 与种族协同、核心随从联动定方向，阵容搭配优先于单卡质量与节奏。");
            sb.Append("只输出 JSON：{\"pick\":\"<候选id>\",\"reason\":\"≤20字中文理由\"}，不要其他字段或换行。");
            List<string> lessons;
            lock (_memLock) lessons = _lessons.ToList();
            if (lessons.Count > 0)
            {
                sb.Append("\n过往复盘教训（优先遵守）：\n");
                foreach (var l in lessons) sb.Append("- ").Append(l).Append('\n');
            }
            return sb.ToString();
        }

        /// <summary>候选动作压缩成一行一个的纯文本：id + 费用 + 阵容角色（卡名/种族/关键词在局面的 board/hand/shop 里按 id 查）</summary>
        private static string BuildChoiceLines(DecisionContext ctx)
        {
            var lines = new List<string>(ctx.Choices.Count);
            foreach (var c in ctx.Choices)
            {
                var sb = new StringBuilder(c.Id);
                if (c.Cost > 0) sb.Append(' ').Append(c.Cost).Append('费');
                if (c.Kind == "upgrade") sb.Append(" 升").Append(ctx.Tier + 1).Append("星");
                try
                {
                    var e = c.Card?.GetEntity();
                    if (e != null && c.Kind != "upgrade" && c.Kind != "refresh")
                    {
                        if (c.Kind == "sell") sb.Append(" +").Append(SafeSellGold(e));
                        string cid = e.GetCardId();
                        if (!string.IsNullOrEmpty(cid) && ctx.CompRoles != null && ctx.CompRoles.TryGetValue(cid, out string compRole))
                            sb.Append(" [").Append(compRole).Append(']');
                    }
                }
                catch { }
                lines.Add(sb.ToString());
            }
            return string.Join("\n", lines);
        }

        private static string BuildUserPrompt(DecisionContext ctx)
        {
            return "局面：\n" + ctx.View.ToString(Formatting.None) +
                   "\n\n候选动作（只能选一个 id；buy:s*=买商店牌 play:h*=打手牌 sell:b*=卖场上牌 upgrade=升本 refresh=刷新 hero_power=技能 end_turn=不操作/结束；[核心:阵容名] 表示该牌是该热门阵容的核心；pick 只填冒号到字母数字的 id 本身，如 buy:s1，不要带费用/空格/中文标注）：\n" +
                   BuildChoiceLines(ctx) +
                   "\n\n规则（按优先级）：\n" +
                   "1. 优先围绕 hot_comps 补 cores（还缺的核心），候选里的 [核心:...] 就是可补的核心牌；不要为单卡评分放弃核心。\n" +
                   "2. hot_comps 为空或匹配少：顺着 comp 的种族方向选能成型的核心牌开局，不做只看身材的贪心选择。\n" +
                   "3. 升本：tier 明显低于 turn/3（酒馆等级落后）且 gold 够时，优先选 upgrade 升酒馆等级——高星核心更强，低星小牌不值钱；血量≤10 才先保战力。\n" +
                   "4. 铸币效率：别把手牌低价值小牌/0费法术每回合都打光；留钱升本、凑三连或找核心。\n" +
                   "5. 卖出要极其慎重（永久移除，代码已限制每回合最多卖 1 次，且只列出满场时身材最弱的 1–2 只、不含核心牌）：" +
                   "只有确定能换入更强的核心/大身材随从时才卖；禁止为了“腾格”“凑三连”反复又卖又买；卖完别拿小牌乱填格子。reason 必须支持 pick，卖前核对卡名。\n" +
                   "只选一个当前最该做的动作。";
        }

        // ====================== 规则模式：场面身材快照（分析用） ======================

        /// <summary>规则模式：当前场面/手牌/商店整理成带身材（攻/血）的 JSON 快照，写入日志与 decisions，供复盘</summary>
        private static JObject BuildRuleScene()
        {
            var scene = new JObject();
            try
            {
                int heroHp = 0;
                try { var hero = GameInfoUtils.OwnHero; if (hero != null) heroHp = SafeHealth(hero, true); } catch { }
                scene["hp"] = heroHp;

                var board = new JArray();
                try
                {
                    var mins = GameInfoUtils.OwnMinions;
                    if (mins != null)
                    {
                        foreach (var c in mins)
                        {
                            var e = c?.GetEntity();
                            if (e == null) continue;
                            var o = new JObject { ["n"] = SafeName(e) };
                            try { o["atk"] = e.GetRealTimeAttack(); } catch { }
                            try { o["hp"] = SafeHealth(e, true); } catch { }
                            try { o["star"] = e.GetTechLevel(); } catch { }
                            try { var kw = Keywords(e); if (kw.Count > 0) o["kw"] = kw; } catch { }
                            board.Add(o);
                        }
                    }
                }
                catch { }
                scene["board"] = board;

                var hand = new JArray();
                try
                {
                    var hs = GameInfoUtils.OwnHands;
                    if (hs != null)
                    {
                        foreach (var c in hs)
                        {
                            var e = c?.GetEntity();
                            if (e == null) continue;
                            var o = new JObject { ["n"] = SafeName(e), ["cost"] = CardCost(c) };
                            try
                            {
                                if (e.IsMinion())
                                {
                                    o["atk"] = e.GetRealTimeAttack();
                                    o["hp"] = SafeHealth(e, false);
                                }
                            }
                            catch { }
                            hand.Add(o);
                        }
                    }
                }
                catch { }
                scene["hand"] = hand;

                var shop = new JArray();
                try
                {
                    var shopCards = GameInfoUtils.GetBuyOrSellCards(1);
                    if (shopCards != null)
                    {
                        foreach (var c in shopCards)
                        {
                            var e = c?.GetEntity();
                            if (e == null) continue;
                            var o = new JObject { ["n"] = SafeName(e), ["cost"] = CardCost(c) };
                            try { o["atk"] = e.GetRealTimeAttack(); } catch { }
                            try { o["hp"] = SafeHealth(e, false); } catch { }
                            shop.Add(o);
                        }
                    }
                }
                catch { }
                scene["shop"] = shop;
            }
            catch { }
            return scene;
        }

        private static string FormatSceneCards(JArray arr)
        {
            if (arr == null || arr.Count == 0) return "-";
            var sb = new StringBuilder();
            foreach (var t in arr)
            {
                if (sb.Length > 0) sb.Append(", ");
                string n = t["n"]?.ToString() ?? "?";
                string body = (t["atk"] != null && t["hp"] != null) ? $" {t["atk"]}/{t["hp"]}" : "";
                string cost = t["cost"] != null ? $"({t["cost"]}费)" : "";
                var kw = t["kw"] as JArray;
                string kws = kw != null && kw.Count > 0 ? "[" + string.Join("", kw.Select(x => x.ToString())) + "]" : "";
                sb.Append(n).Append(body).Append(cost).Append(kws);
            }
            return sb.ToString();
        }

        /// <summary>快照转一行可读文本：回x 本x 币x 血x | 场[n]: 名 攻/血[关键字], ... | 店: ... | 手: ...</summary>
        public static string FormatRuleScene(JObject scene, int battleTurn, int tier, int gold)
        {
            var sb = new StringBuilder();
            sb.Append($"回{battleTurn} 本{tier} 币{gold} 血{scene?["hp"] ?? 0}");
            sb.Append(" | 场[").Append((scene?["board"] as JArray)?.Count ?? 0).Append("]: ").Append(FormatSceneCards(scene?["board"] as JArray));
            sb.Append(" | 店: ").Append(FormatSceneCards(scene?["shop"] as JArray));
            sb.Append(" | 手: ").Append(FormatSceneCards(scene?["hand"] as JArray));
            return sb.ToString();
        }

        /// <summary>规则模式：每回合第一次进入操作时把回合开始的场面身材写一行到游戏日志（watch 里带 LlmPolicy 字样会直接显示）</summary>
        public static void LogRuleSceneIfNew()
        {
            if (!_init || _cfg == null || !_cfg.RuleMode) return;
            try
            {
                EnsureGameTracking();
                int turn = 0, battleTurn = 0, tier = 0, gold = 0;
                try
                {
                    turn = GameInfoUtils.TurnCounter;
                    battleTurn = GameInfoUtils.BattleTurnCounter;
                    tier = GameInfoUtils.OwnTavernTier;
                    gold = GameInfoUtils.OwnMana;
                }
                catch { }
                string key = _curGameUid + ":" + turn + ":" + battleTurn;
                if (key == _ruleSceneKey) return;
                _ruleSceneKey = key;
                var scene = BuildRuleScene();
                LogPrintUtils.Info("LlmPolicy.RuleScene".PadRight(40), "场面 " + FormatRuleScene(scene, battleTurn, tier, gold));
            }
            catch { }
        }

        // ====================== 规则模式记录（分析用） ======================

        /// <summary>
        /// 规则模式（mode=rule）：MainProcess 默认规则链每成功执行一个动作，由 ExecuteGameActions 调用，
        /// 写入与 LLM 相同的 decisions 日志（status=ok, source=rule, 0 token），便于后续统计分析、
        /// 对比规则层与模型决策的差异。不调用模型、不影响规则本身。
        /// </summary>
        public static void RecordRule(string kind)
        {
            if (!_init || _cfg == null || !_cfg.RuleMode) return;
            try
            {
                EnsureGameTracking();
                int turn = 0, battleTurn = 0, tier = 0, gold = 0;
                try
                {
                    turn = GameInfoUtils.TurnCounter;
                    battleTurn = GameInfoUtils.BattleTurnCounter;
                    tier = GameInfoUtils.OwnTavernTier;
                    gold = GameInfoUtils.OwnMana;
                }
                catch { }
                string detail = "";
                string reason;
                if (kind == "end_turn")
                {
                    // 同一回合只记一次结束回合：等待倒计时期间会被反复调用，避免日志刷屏
                    string key = _curGameUid + ":" + turn + ":" + battleTurn;
                    if (key == _ruleEndKey) return;
                    _ruleEndKey = key;
                    // 结束回合没有具体卡牌：不能用上一步残留的 LastRuleInfo
                    reason = "规则:结束回合";
                    // 本方法在进入战斗瞬间调用，此时 TURN 已从 2N-1 变为 2N；回合标签仍对齐本回合操作记录（2N-1）
                    if (battleTurn > 0) turn = battleTurn * 2 - 1;
                }
                else
                {
                    try { detail = BotUtils.LastRuleInfo ?? ""; } catch { }
                    reason = "规则" + (string.IsNullOrEmpty(detail) ? "" : ":" + detail);
                }
                RecordRaw(turn, battleTurn, tier, gold, "ok", kind ?? "?", reason, 0, 0, 0, BuildRuleScene());
            }
            catch (Exception ex)
            {
                try { LogPrintUtils.Exception("LlmPolicy.RecordRule".PadRight(40), ex); } catch { }
            }
        }

        /// <summary>
        /// 规则模式对局结束：快照本局决策，后台调用模型复盘（summary/lessons），
        /// 并让模型按本局数据微调 RuleTuning 规则参数（下一局热加载生效）。
        /// </summary>
        private static void RecordRuleGameOver(int place)
        {
            try
            {
                if (place < 1 || place > 8) return;
                // 注意：不要在这里 EnsureGameTracking（新一局 uid 变化会清空 _gameDecisions），先做快照
                string uid = _curGameUid;
                if (string.IsNullOrEmpty(uid)) { try { uid = HsBgAI.GameUid ?? ""; } catch { } }
                int turn = 0, tier = 0;
                try { turn = GameInfoUtils.TurnCounter; tier = GameInfoUtils.OwnTavernTier; } catch { }
                List<DecisionRec> copy;
                lock (_memLock) copy = new List<DecisionRec>(_gameDecisions);
                var snap = new RuleReviewSnapshot { Uid = uid, Place = place, Turn = turn, Tier = tier, Decisions = copy };
                try
                {
                    LogPrintUtils.Info("LlmPolicy.RuleGameOver".PadRight(40),
                        $"规则模式对局结束：第{place}名，第{turn}回合，{tier}星，动作{snap.Decisions.Count}条，开始自动复盘...");
                }
                catch { }
                if (_cfg == null || !_cfg.ReviewEnabled || string.IsNullOrEmpty(_cfg.ApiKey) || _cfg.ApiKey.Length < 10)
                {
                    AppendRuleGameOverSimple(snap, "未开启自动复盘或未配置 api_key");
                    return;
                }
                Task.Run(() => DoRuleReview(snap));
            }
            catch (Exception ex)
            {
                try { LogPrintUtils.Exception("LlmPolicy.RecordRuleGameOver".PadRight(40), ex); } catch { }
            }
        }

        private static void AppendRuleGameOverSimple(RuleReviewSnapshot s, string note)
        {
            try
            {
                AppendReviewLog(new JObject
                {
                    ["time"] = NowStr(),
                    ["game"] = s.Uid,
                    ["place"] = s.Place,
                    ["status"] = "ok",
                    ["summary"] = $"默认规则对局（名次{s.Place}，第{s.Turn}回合，{s.Tier}星）" + (string.IsNullOrEmpty(note) ? "" : $"；{note}"),
                    ["lessons"] = new JArray(),
                    ["source"] = "rule",
                    ["latency_ms"] = 0,
                    ["prompt_tokens"] = 0,
                    ["completion_tokens"] = 0,
                });
            }
            catch { }
        }

        private static LlmConfig CloneCfgForReview(int maxTokens, int timeoutMs)
        {
            return new LlmConfig
            {
                Enabled = _cfg.Enabled,
                Mode = _cfg.Mode,
                BaseUrl = _cfg.BaseUrl,
                ApiKey = _cfg.ApiKey,
                Model = _cfg.Model,
                EnableThinking = _cfg.EnableThinking,
                TimeoutMs = timeoutMs,
                MaxTokens = maxTokens,
                ReviewEnabled = _cfg.ReviewEnabled,
                MaxLessons = _cfg.MaxLessons,
                AllowSell = _cfg.AllowSell,
                CircuitFailures = _cfg.CircuitFailures,
                CircuitCooldownSec = _cfg.CircuitCooldownSec,
                RetrySameStateSec = _cfg.RetrySameStateSec,
                ConfigPath = _cfg.ConfigPath,
            };
        }

        private static JArray LoadRecentResults(int max)
        {
            var arr = new JArray();
            try
            {
                if (string.IsNullOrEmpty(_reviewsFile) || !File.Exists(_reviewsFile)) return arr;
                var lines = File.ReadAllLines(_reviewsFile, Encoding.UTF8);
                for (int i = lines.Length - 1; i >= 0 && arr.Count < max; i--)
                {
                    string l = lines[i].Trim();
                    if (l.Length == 0) continue;
                    try
                    {
                        var r = JObject.Parse(l);
                        if (r["status"]?.ToString() != "ok") continue;
                        arr.Add(new JObject
                        {
                            ["time"] = r["time"]?.ToString() ?? "",
                            ["place"] = r["place"]?.DeepClone() ?? 0,
                            ["summary"] = Truncate(r["summary"]?.ToString() ?? "", 50),
                        });
                    }
                    catch { }
                }
            }
            catch { }
            return arr;
        }

        private static string FormatRuleReasonForReview(string reason)
        {
            if (string.IsNullOrEmpty(reason)) return "";
            string s = reason.StartsWith("规则:", StringComparison.Ordinal) ? reason.Substring(3) : reason;
            return Truncate(s, 70);
        }

        /// <summary>规则模式自动复盘：读本局决策统计+近期名次+当前参数，让模型给出结论与调参，写入 reviews 并应用到 RuleTuning。</summary>
        private static void DoRuleReview(RuleReviewSnapshot s)
        {
            try
            {
                var byKind = new Dictionary<string, int>();
                var endTurnGold = new List<int>();
                foreach (var d in s.Decisions)
                {
                    string k = string.IsNullOrEmpty(d.Kind) ? "?" : d.Kind;
                    byKind[k] = byKind.TryGetValue(k, out int v) ? v + 1 : 1;
                    if (k == "end_turn") endTurnGold.Add(d.Gold);
                }
                var info = new JObject
                {
                    ["place"] = s.Place,
                    ["turns_played"] = s.Turn,
                    ["final_tavern_tier"] = s.Tier,
                    ["total_actions"] = s.Decisions.Count,
                    ["by_action"] = JObject.FromObject(byKind),
                };
                if (endTurnGold.Count > 0)
                {
                    int waste = endTurnGold.Count(g => g >= 2);
                    var detail = new JArray();
                    foreach (var d in s.Decisions)
                    {
                        if (d.Kind == "end_turn" && d.Gold >= 1)
                            detail.Add($"回{(d.BattleTurn > 0 ? d.BattleTurn : d.Turn)}:剩{d.Gold}币");
                    }
                    info["end_turn_gold"] = new JObject
                    {
                        ["end_turn_count"] = endTurnGold.Count,
                        ["avg_leftover"] = Math.Round(endTurnGold.Average(), 2),
                        ["max_leftover"] = endTurnGold.Max(),
                        ["turns_leftover_ge2"] = waste,
                        ["detail"] = detail,
                    };
                }
                // 末次场面（带身材）
                DecisionRec lastScene = null;
                for (int i = s.Decisions.Count - 1; i >= 0; i--)
                {
                    if (s.Decisions[i].Scene != null) { lastScene = s.Decisions[i]; break; }
                }
                if (lastScene?.Scene != null)
                {
                    try
                    {
                        info["last_scene"] = Truncate(FormatRuleScene(lastScene.Scene, lastScene.BattleTurn, lastScene.Tier, lastScene.Gold), 500);
                    }
                    catch { }
                }
                // 最近 45 条动作
                var recent = new JArray();
                int start = Math.Max(0, s.Decisions.Count - 45);
                for (int i = start; i < s.Decisions.Count; i++)
                {
                    var d = s.Decisions[i];
                    recent.Add($"回{(d.BattleTurn > 0 ? d.BattleTurn : d.Turn)} 本{d.Tier} 币{d.Gold} {d.Kind} {FormatRuleReasonForReview(d.Reason)}");
                }
                info["recent_actions"] = recent;
                info["recent_results_newest_first"] = LoadRecentResults(8);

                string system =
                    "你是酒馆战棋规则机器人的复盘教练。机器人靠固定规则+可调参数打牌，不能执行任意指令；你每局只能在复盘后微调下列参数来改进它。\n" +
                    "根据本局数据、近期名次和当前参数，找出最致命的1-2个问题：\n" +
                    "1) summary：不超过40字的本局结论；\n" +
                    "2) lessons：最多2条、每条不超过45字、下次可直接执行的具体教训；\n" +
                    "3) tuning：只写需要微调的参数（最多3个），值为调整后的新绝对值；没有把握或不应改就输出 {}。\n" +
                    "调参原则：必须由数据支撑（例如 end_turn_gold 显示大量铸币闲置→提高 refresh_max 或降低 refresh_reserve；升本明显过晚→调低 upgrade5_turn/upgrade6_turn；刷新很多却越刷越弱→提高 buy_threshold；频繁卖牌换小牌→提高 sell_margin；阵容不聚焦→提高 core_bonus/support_bonus；凑对子/三连慢→提高 pair_bonus/triple_bonus）。\n" +
                    "不要同时反向调整；不确定就不改。站位/选目标/出牌顺序属于代码逻辑，参数改不了，若发现问题写进 lessons 供人工参考。\n" +
                    "只输出 JSON：{\"summary\":\"...\",\"lessons\":[\"...\"],\"tuning\":{\"参数名\":数值}}，不要输出其他内容。";

                string user =
                    "本局数据（JSON）：\n" + info.ToString(Formatting.None) + "\n\n" +
                    "当前规则参数（可调，参数名必须与左边完全一致）：\n" + Tools.RuleTuning.DescribeForPrompt() + "\n" +
                    "可用参数名仅有：buy_threshold, core_bonus, support_bonus, triple_bonus, pair_bonus, stat_weight, sell_margin, refresh_max, refresh_reserve, save_for_upgrade, upgrade5_turn, upgrade6_turn（不得出现其他 key，值必须是数字）。\n" +
                    "要求：tuning 里只允许出现上面列出的参数名，值为新绝对值；一次最多改3项；无把握输出 {}。";

                int reviewTimeout = Math.Max(15000, _cfg.TimeoutMs * 4);
                var rc = CloneCfgForReview(Math.Max(600, _cfg.MaxTokens), reviewTimeout);
                var res = LlmClient.Chat(rc, system, user, reviewTimeout);
                if (!res.Ok)
                {
                    AppendReviewLog(new JObject
                    {
                        ["time"] = NowStr(), ["game"] = s.Uid, ["place"] = s.Place, ["status"] = "error",
                        ["error"] = res.Error, ["source"] = "rule", ["latency_ms"] = res.LatencyMs,
                    });
                    try
                    {
                        LogPrintUtils.Warning("LlmPolicy.RuleReview".PadRight(40),
                            $"自动复盘失败（第{s.Place}名）：{res.Error}，本局参数不变");
                    }
                    catch { }
                    return;
                }

                JObject jo;
                try { jo = JObject.Parse(ExtractJsonObject(res.Content)); }
                catch
                {
                    AppendReviewLog(new JObject
                    {
                        ["time"] = NowStr(), ["game"] = s.Uid, ["place"] = s.Place, ["status"] = "parse_fail",
                        ["raw"] = Truncate(res.Content, 200), ["source"] = "rule", ["latency_ms"] = res.LatencyMs,
                        ["prompt_tokens"] = res.PromptTokens, ["completion_tokens"] = res.CompletionTokens,
                    });
                    try { LogPrintUtils.Warning("LlmPolicy.RuleReview".PadRight(40), $"自动复盘解析失败（第{s.Place}名）：{Truncate(res.Content, 80)}"); } catch { }
                    return;
                }

                string summary = (jo.Value<string>("summary") ?? "").Trim();
                if (summary.Length == 0) summary = $"默认规则对局（名次{s.Place}，第{s.Turn}回合，{s.Tier}星）";
                if (summary.Length > 80) summary = summary.Substring(0, 80);
                var lessons = new List<string>();
                if (jo["lessons"] is JArray arr)
                {
                    foreach (var t in arr)
                    {
                        string l = (t?.ToString() ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
                        if (l.Length == 0 || lessons.Contains(l)) continue;
                        if (l.Length > 70) l = l.Substring(0, 70);
                        lessons.Add(l);
                        if (lessons.Count >= 2) break;
                    }
                }

                // 调参：模型只被允许改 RuleTuning 白名单参数，且单次变动受限（见 RuleTuning.ApplyModelTuning）
                JObject tuningReq = null;
                try
                {
                    if (jo["tuning"] is JObject tj) tuningReq = tj;
                }
                catch { }
                JObject changes = Tools.RuleTuning.ApplyModelTuning(tuningReq);

                AppendReviewLog(new JObject
                {
                    ["time"] = NowStr(), ["game"] = s.Uid, ["place"] = s.Place, ["status"] = "ok",
                    ["summary"] = summary,
                    ["lessons"] = new JArray(lessons.Cast<object>().ToArray()),
                    ["tuning_requested"] = tuningReq ?? new JObject(),
                    ["tuning_changes"] = changes,
                    ["tuning_after"] = Tools.RuleTuning.SnapshotJson(),
                    ["source"] = "rule",
                    ["latency_ms"] = res.LatencyMs,
                    ["prompt_tokens"] = res.PromptTokens,
                    ["completion_tokens"] = res.CompletionTokens,
                });
                if (lessons.Count > 0) MergeLessons(lessons);

                string chgText = "无";
                if (changes.HasValues)
                {
                    var parts = new List<string>();
                    foreach (var p in changes.Properties())
                    {
                        var o = p.Value as JObject;
                        parts.Add($"{p.Name} {o?["from"]}→{o?["to"]}");
                    }
                    chgText = string.Join(", ", parts);
                }
                try
                {
                    LogPrintUtils.Info("LlmPolicy.RuleReview".PadRight(40),
                        $"自动复盘 第{s.Place}名 回{s.Turn} 本{s.Tier} | {summary} | 教训: {(lessons.Count > 0 ? string.Join("；", lessons) : "-")} | 调参: {chgText} ({res.LatencyMs}ms)");
                    if (changes.HasValues)
                        LogPrintUtils.Info("LlmPolicy.RuleTuning".PadRight(40), "下一局生效：" + Tools.RuleTuning.Summary());
                }
                catch { }
            }
            catch (Exception ex)
            {
                try { LogPrintUtils.Exception("LlmPolicy.DoRuleReview".PadRight(40), ex); } catch { }
            }
        }

        // ====================== 记录 / 熔断 ======================

        private static void Record(DecisionContext ctx, string status, string pick, string reason,
            int latencyMs, int promptTokens, int completionTokens)
        {
            RecordRaw(ctx.Turn, ctx.BattleTurn, ctx.Tier, ctx.Gold, status, pick, reason, latencyMs, promptTokens, completionTokens);
        }

        private static void RecordRaw(int turn, int battleTurn, int tier, int gold, string status, string pick,
            string reason, int latencyMs, int promptTokens, int completionTokens, JObject scene = null)
        {
            bool rule = RuleActive;
            try
            {
                var rec = new JObject
                {
                    ["time"] = NowStr(),
                    ["game"] = _curGameUid,
                    ["turn"] = turn,
                    ["battle_turn"] = battleTurn,
                    ["tier"] = tier,
                    ["gold"] = gold,
                    ["status"] = status,
                    ["pick"] = pick ?? "",
                    ["reason"] = reason ?? "",
                    ["latency_ms"] = latencyMs,
                    ["prompt_tokens"] = promptTokens,
                    ["completion_tokens"] = completionTokens,
                };
                if (rule) rec["source"] = "rule";
                if (scene != null) rec["scene"] = scene;
                lock (_ioLock)
                {
                    File.AppendAllText(_decisionsFile, rec.ToString(Formatting.None) + "\n", new UTF8Encoding(false));
                }
            }
            catch { }

            try
            {
                lock (_memLock)
                {
                    _gameDecisions.Add(new DecisionRec
                    {
                        Turn = turn,
                        BattleTurn = battleTurn,
                        Tier = tier,
                        Gold = gold,
                        Pick = pick ?? "",
                        Kind = KindOf(pick),
                        Status = status,
                        Reason = reason ?? "",
                        LatencyMs = latencyMs,
                        Scene = scene,
                    });
                    if (_gameDecisions.Count > 400) _gameDecisions.RemoveAt(0);
                }
            }
            catch { }

            try
            {
                LogPrintUtils.Info("LlmPolicy.Decide".PadRight(40),
                    $"{(rule ? "Rule" : "LLM")} {status} turn={turn} pick={pick} reason={reason} ({latencyMs}ms)");
            }
            catch { }
        }

        private static string KindOf(string pick)
        {
            if (string.IsNullOrEmpty(pick)) return "";
            int idx = pick.IndexOf(':');
            return idx > 0 ? pick.Substring(0, idx) : pick;
        }

        private static void OnFail()
        {
            try
            {
                _consecutiveFailures++;
                if (_consecutiveFailures >= _cfg.CircuitFailures)
                {
                    _consecutiveFailures = 0;
                    _circuitUntil = DateTime.Now.AddSeconds(_cfg.CircuitCooldownSec);
                    LogPrintUtils.Warning("LlmPolicy.Circuit".PadRight(40),
                        $"LLM 连续失败 {_cfg.CircuitFailures} 次，熔断 {_cfg.CircuitCooldownSec}s，期间全部回退规则策略");
                }
            }
            catch { }
        }

        private static string ExtractJsonObject(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            int i = s.IndexOf('{');
            int j = s.LastIndexOf('}');
            return i >= 0 && j > i ? s.Substring(i, j - i + 1) : s.Trim();
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ");
            return s.Length <= max ? s : s.Substring(0, max);
        }

        /// <summary>
        /// 容错提取候选 id：模型常把候选行后缀一起抄进 pick，如 "buy:s3 1费"、"sell:b1 +1"、"pick=buy:s2"。
        /// 截取开头的 [字母/数字/:/_] 作为 id（"pick=" 前缀会先剥掉）。仍然非法的值原样返回，交由调用方记 invalid。
        /// </summary>
        private static string NormalizePick(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = raw.Trim();
            foreach (var prefix in new[] { "pick=", "pick:", "pick：" })
            {
                if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    s = s.Substring(prefix.Length).Trim();
                    break;
                }
            }
            // 去掉包裹的引号/括号
            s = s.Trim('"', '\'', '`', '“', '”', '‘', '’', '[', ']', '(', ')', '（', '）', ' ', '\t', '\r', '\n');
            int i = 0;
            while (i < s.Length)
            {
                char ch = s[i];
                bool ok = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == ':' || ch == '_';
                if (!ok) break;
                i++;
            }
            return i > 0 ? s.Substring(0, i).ToLowerInvariant() : "";
        }

        private static string NowStr() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    }
}
