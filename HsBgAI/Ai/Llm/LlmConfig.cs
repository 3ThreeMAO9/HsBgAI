using System;
using System.IO;
using System.Text;
using BepInEx;
using Newtonsoft.Json.Linq;

namespace HsBgAI.Ai.Llm
{
    /// <summary>
    /// LLM 决策配置（读 BepInEx/config 下的 llm_config.json）。
    /// 查找顺序：BepInEx/config/llm_config.json → BepInEx/config/{hsunitid}/llm_config.json → BepInEx/HsAI/llm_config.json
    /// 文件不存在或 key 是占位符时视为未启用，插件完全走原有规则逻辑。
    /// </summary>
    public sealed class LlmConfig
    {
        public bool Enabled = true;
        /// <summary>rule（默认规则决策+记录分析，不调模型）/ off / shadow（只看不执行、写日志）/ live（LLM 真实执行）</summary>
        public string Mode = "live";
        public string BaseUrl = "https://dashscope.aliyuncs.com/compatible-mode/v1";
        public string ApiKey = "";
        public string Model = "qwen-plus";
        public bool EnableThinking = false;
        /// <summary>单次决策 HTTP 超时（毫秒）</summary>
        public int TimeoutMs = 1500;
        public int MaxTokens = 120;
        /// <summary>每局结算后是否做自我检讨（复盘生成 lessons）</summary>
        public bool ReviewEnabled = true;
        public int MaxLessons = 6;
        public bool AllowSell = true;
        /// <summary>连续失败多少次后熔断</summary>
        public int CircuitFailures = 3;
        public int CircuitCooldownSec = 600;
        /// <summary>相同局面签名多少秒内不重复请求（防止每 1 秒轮询反复调模型）</summary>
        public int RetrySameStateSec = 6;
        public string ConfigPath = "";

        /// <summary>默认规则模式：完全走插件原有规则链，不调用 LLM，仅记录规则决策与名次用于分析学习</summary>
        public bool RuleMode => Enabled && Mode == "rule";

        public bool Active =>
            Enabled &&
            (Mode == "live" || Mode == "shadow") &&
            !string.IsNullOrWhiteSpace(ApiKey) &&
            !ApiKey.Contains("PUT_YOUR") &&
            !ApiKey.Contains("sk-xxx") &&
            ApiKey.Length > 10;

        public static LlmConfig Load(out string path)
        {
            path = FindConfigPath();
            if (path == null) return null;
            try
            {
                var j = JObject.Parse(File.ReadAllText(path, Encoding.UTF8));
                var cfg = new LlmConfig
                {
                    ConfigPath = path,
                    Enabled = j.Value<bool?>("enabled") ?? true,
                    Mode = (j.Value<string>("mode") ?? "live").Trim().ToLowerInvariant(),
                    BaseUrl = j.Value<string>("base_url") ?? "https://dashscope.aliyuncs.com/compatible-mode/v1",
                    ApiKey = (j.Value<string>("api_key") ?? "").Trim(),
                    Model = j.Value<string>("model") ?? "qwen-plus",
                    EnableThinking = j.Value<bool?>("enable_thinking") ?? false,
                    MaxTokens = j.Value<int?>("max_tokens") ?? 120,
                    ReviewEnabled = j.Value<bool?>("review_enabled") ?? true,
                    MaxLessons = Math.Max(0, j.Value<int?>("max_lessons") ?? 6),
                    AllowSell = j.Value<bool?>("allow_sell") ?? true,
                    CircuitFailures = Math.Max(1, j.Value<int?>("circuit_failures") ?? 3),
                    CircuitCooldownSec = Math.Max(30, j.Value<int?>("circuit_cooldown_sec") ?? 600),
                    RetrySameStateSec = Math.Max(1, j.Value<int?>("retry_same_state_sec") ?? 6),
                };
                if (j["timeout_ms"] != null)
                    cfg.TimeoutMs = Math.Max(300, j.Value<int>("timeout_ms"));
                else if (j["timeout_sec"] != null)
                    cfg.TimeoutMs = Math.Max(300, (int)(j.Value<double>("timeout_sec") * 1000));
                if (cfg.Mode != "live" && cfg.Mode != "shadow" && cfg.Mode != "rule") cfg.Mode = cfg.Mode == "off" ? "off" : "live";
                return cfg;
            }
            catch (Exception ex)
            {
                Tools.LogPrintUtils.Warning("LlmConfig.Load", $"llm_config.json 解析失败：{ex.Message}（按未启用处理）");
                return null;
            }
        }

        private static string FindConfigPath()
        {
            try
            {
                var candidates = new[]
                {
                    Path.Combine(Paths.ConfigPath, "llm_config.json"),
                    string.IsNullOrEmpty(HsBgAI.hsUnitID) ? null : Path.Combine(Paths.ConfigPath, HsBgAI.hsUnitID, "llm_config.json"),
                    Path.Combine(HsBgAI.pluginMainPath, "llm_config.json"),
                };
                foreach (var p in candidates)
                {
                    if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
                }
            }
            catch { }
            return null;
        }
    }
}
