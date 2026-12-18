using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace HsBgAI.Tools
{
    /// <summary>
    /// 规则可调参数（“自动复盘→调参→下一局生效”闭环的落点）。
    /// 规则逻辑本身编译在 DLL 里，模型不能改代码；这里把关键阈值/权重抽成 JSON，
    /// 每局结束由 LLM 复盘后按小步长改写，规则读取时自动热加载（下一局即生效）。
    /// 文件：BepInEx/HsAI/Llm/rule_tuning{suffix}.json；删除文件即恢复默认值。
    /// </summary>
    public static class RuleTuning
    {
        public sealed class Knob
        {
            public string Key;
            public double Default;
            public double Min;
            public double Max;
            public bool IsInt;
            public string Desc;
        }

        private static readonly Knob[] Knobs =
        {
            new Knob { Key = "buy_threshold", Default = 2.8, Min = 1.5, Max = 5.0, Desc = "买牌评分阈值，越高越挑剔（低分杂牌不买）" },
            new Knob { Key = "core_bonus", Default = 6.0, Min = 2.0, Max = 12.0, Desc = "命中热门阵容核心牌的加分" },
            new Knob { Key = "support_bonus", Default = 2.5, Min = 0.5, Max = 8.0, Desc = "命中阵容配件/推荐牌的加分" },
            new Knob { Key = "triple_bonus", Default = 7.0, Min = 2.0, Max = 15.0, Desc = "已有2张、买下即三连的加分" },
            new Knob { Key = "pair_bonus", Default = 2.0, Min = 0.5, Max = 8.0, Desc = "已有1张、买下凑对子的加分" },
            new Knob { Key = "stat_weight", Default = 0.25, Min = 0.05, Max = 0.6, Desc = "随从身材(攻+血)每点的评分权重" },
            new Knob { Key = "sell_margin", Default = 0.5, Min = 0.0, Max = 3.0, Desc = "满场换牌门槛（卖出已改回原版，规则侧不使用，保留兼容）" },
            new Knob { Key = "refresh_max", Default = 2, Min = 0, Max = 5, IsInt = true, Desc = "每回合最多刷新商店次数" },
            new Knob { Key = "refresh_reserve", Default = 2, Min = 0, Max = 4, IsInt = true, Desc = "刷新后至少保留的铸币（刷新条件：钱-刷新费>=该值）" },
            new Knob { Key = "save_for_upgrade", Default = 1, Min = 0, Max = 1, IsInt = true, Desc = "1=该升本但钱不够时攒钱不买牌；0=不攒钱" },
            new Knob { Key = "upgrade5_turn", Default = 9, Min = 6, Max = 14, IsInt = true, Desc = "默认升5星的回合（火石曲线未覆盖5星）" },
            new Knob { Key = "upgrade6_turn", Default = 11, Min = 8, Max = 18, IsInt = true, Desc = "默认升6星的回合（火石曲线未覆盖6星）" },
        };

        private static readonly Dictionary<string, Knob> KnobMap = Knobs.ToDictionary(k => k.Key, k => k, StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, double> Values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        private static readonly object LockObj = new object();
        private static string _file = "";
        private static DateTime _lastWriteUtc = DateTime.MinValue;
        private static DateTime _lastCheckUtc = DateTime.MinValue;

        static RuleTuning()
        {
            RestoreDefaults();
        }

        public static void Init(string file)
        {
            lock (LockObj)
            {
                _file = file ?? "";
                RestoreDefaults();
                LoadFromDiskLocked();
            }
            try
            {
                if (!string.IsNullOrEmpty(_file))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_file));
                }
            }
            catch { }
        }

        private static void RestoreDefaults()
        {
            Values.Clear();
            foreach (var k in Knobs) Values[k.Key] = k.Default;
        }

        private static void LoadFromDiskLocked()
        {
            try
            {
                if (string.IsNullOrEmpty(_file) || !File.Exists(_file))
                {
                    RestoreDefaults();
                    _lastWriteUtc = DateTime.MinValue;
                    return;
                }
                _lastWriteUtc = File.GetLastWriteTimeUtc(_file);
                var jo = JObject.Parse(File.ReadAllText(_file, Encoding.UTF8));
                foreach (var k in Knobs)
                {
                    var t = jo[k.Key];
                    double v = k.Default;
                    if (t != null && t.Type != JTokenType.Null)
                    {
                        try { v = t.Value<double>(); } catch { v = k.Default; }
                    }
                    Values[k.Key] = Normalize(k, v);
                }
            }
            catch
            {
                RestoreDefaults();
            }
        }

        private static double Normalize(Knob k, double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) v = k.Default;
            v = Math.Max(k.Min, Math.Min(k.Max, v));
            if (k.IsInt) v = Math.Round(v);
            return v;
        }

        /// <summary>文件被外部改动/删除时热加载（规则每回合同步状态时调用，节流 1.5 秒）</summary>
        public static void RefreshIfChanged()
        {
            if (string.IsNullOrEmpty(_file)) return;
            DateTime now = DateTime.UtcNow;
            if ((now - _lastCheckUtc).TotalSeconds < 1.5) return;
            lock (LockObj)
            {
                _lastCheckUtc = now;
                try
                {
                    if (!File.Exists(_file))
                    {
                        if (_lastWriteUtc != DateTime.MinValue)
                        {
                            RestoreDefaults();
                            _lastWriteUtc = DateTime.MinValue;
                        }
                        return;
                    }
                    var t = File.GetLastWriteTimeUtc(_file);
                    if (t != _lastWriteUtc) LoadFromDiskLocked();
                }
                catch { }
            }
        }

        public static double Get(string key)
        {
            lock (LockObj)
            {
                return Values.TryGetValue(key, out double v) ? v : (KnobMap.TryGetValue(key, out var k) ? k.Default : 0);
            }
        }

        public static double BuyThreshold => Get("buy_threshold");
        public static double CoreBonus => Get("core_bonus");
        public static double SupportBonus => Get("support_bonus");
        public static double TripleBonus => Get("triple_bonus");
        public static double PairBonus => Get("pair_bonus");
        public static double StatWeight => Get("stat_weight");
        public static double SellMargin => Get("sell_margin");
        public static int RefreshMax => (int)Get("refresh_max");
        public static int RefreshReserve => (int)Get("refresh_reserve");
        public static bool SaveForUpgrade => Get("save_for_upgrade") >= 0.5;
        public static int Upgrade5Turn => (int)Get("upgrade5_turn");
        public static int Upgrade6Turn => (int)Get("upgrade6_turn");

        /// <summary>当前全部参数快照（写入文件/日志用）</summary>
        public static JObject SnapshotJson()
        {
            lock (LockObj)
            {
                var o = new JObject();
                foreach (var k in Knobs)
                {
                    double v = Values[k.Key];
                    if (k.IsInt) o[k.Key] = (int)Math.Round(v);
                    else o[k.Key] = Math.Round(v, 3);
                }
                return o;
            }
        }

        /// <summary>给模型看的参数说明（当前值+范围+含义）</summary>
        public static string DescribeForPrompt()
        {
            var sb = new StringBuilder();
            lock (LockObj)
            {
                foreach (var k in Knobs)
                {
                    double v = Values[k.Key];
                    sb.Append("- ").Append(k.Key).Append(" = ")
                      .Append(k.IsInt ? ((int)Math.Round(v)).ToString() : v.ToString("0.###"))
                      .Append("（范围 ").Append(k.Min.ToString("0.###")).Append("~").Append(k.Max.ToString("0.###"))
                      .Append("）：").Append(k.Desc).AppendLine();
                }
            }
            return sb.ToString();
        }

        public static string Summary()
        {
            lock (LockObj)
            {
                return $"买牌阈值{Values["buy_threshold"]:0.##} 核心+{Values["core_bonus"]:0.##} 配件+{Values["support_bonus"]:0.##} " +
                       $"三连+{Values["triple_bonus"]:0.##} 对子+{Values["pair_bonus"]:0.##} 身材×{Values["stat_weight"]:0.##} " +
                       $"卖牌门槛+{Values["sell_margin"]:0.##} 刷新{Values["refresh_max"]:0}次/留{Values["refresh_reserve"]:0}币 " +
                       $"攒钱升本{(Values["save_for_upgrade"] >= 0.5 ? "开" : "关")} 升5星T{Values["upgrade5_turn"]:0} 升6星T{Values["upgrade6_turn"]:0}";
            }
        }

        /// <summary>
        /// 应用模型复盘给出的调参（只接受已知参数名；单次每项变动受限：浮点最多跨范围15%，整数最多±1；
        /// 一次最多改3项）。返回 {"key":{"from":旧,"to":新}}，无变化返回空对象。
        /// </summary>
        public static JObject ApplyModelTuning(JObject tuning, int maxKnobs = 3)
        {
            var changes = new JObject();
            if (tuning == null) return changes;
            lock (LockObj)
            {
                int applied = 0;
                foreach (var prop in tuning.Properties())
                {
                    if (applied >= maxKnobs) break;
                    if (!KnobMap.TryGetValue(prop.Name, out var k)) continue;
                    double proposed;
                    try
                    {
                        if (prop.Value.Type == JTokenType.Null) continue;
                        proposed = prop.Value.Value<double>();
                    }
                    catch { continue; }
                    if (double.IsNaN(proposed) || double.IsInfinity(proposed)) continue;

                    double oldV = Values[k.Key];
                    double newV = Math.Max(k.Min, Math.Min(k.Max, proposed));
                    double maxStep = (k.Max - k.Min) * 0.15;
                    if (k.IsInt)
                    {
                        newV = Math.Round(newV);
                        if (Math.Abs(newV - oldV) > 1.0) newV = oldV + Math.Sign(newV - oldV);
                        if (k.Max - k.Min <= 1.0) newV = newV >= 0.5 ? 1 : 0; // 0/1 开关允许直接切换
                    }
                    else
                    {
                        maxStep = Math.Max(0.05, maxStep);
                        if (newV - oldV > maxStep) newV = oldV + maxStep;
                        else if (oldV - newV > maxStep) newV = oldV - maxStep;
                        newV = Math.Round(newV, 2);
                    }
                    newV = Normalize(k, newV);
                    if (Math.Abs(newV - oldV) < 1e-6) continue;
                    Values[k.Key] = newV;
                    changes[k.Key] = new JObject
                    {
                        ["from"] = k.IsInt ? (JToken)(int)Math.Round(oldV) : Math.Round(oldV, 3),
                        ["to"] = k.IsInt ? (JToken)(int)Math.Round(newV) : Math.Round(newV, 3),
                    };
                    applied++;
                }
                if (changes.HasValues) SaveLocked();
            }
            return changes;
        }

        private static void SaveLocked()
        {
            if (string.IsNullOrEmpty(_file)) return;
            try
            {
                var o = new JObject
                {
                    ["_desc"] = "规则可调参数：每局结束由 LLM 复盘自动微调，下一局热加载生效；删除本文件恢复默认",
                    ["_updated"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                };
                foreach (var k in Knobs)
                {
                    double v = Values[k.Key];
                    if (k.IsInt) o[k.Key] = (int)Math.Round(v);
                    else o[k.Key] = Math.Round(v, 3);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(_file));
                File.WriteAllText(_file, o.ToString(Newtonsoft.Json.Formatting.Indented), new UTF8Encoding(false));
                _lastWriteUtc = File.GetLastWriteTimeUtc(_file);
            }
            catch { }
        }
    }
}
