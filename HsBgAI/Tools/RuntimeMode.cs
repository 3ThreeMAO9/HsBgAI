using System;
using System.IO;
using BepInEx;

namespace HsBgAI.Tools
{
    /// <summary>
    /// 运行时逻辑切换 flag：读 BepInEx/config/use_original_logic.txt
    ///   1 / true / original / orig / on  -> 原版逻辑（上游 5e831f9）
    ///   0 / false / current（默认）      -> 当前改造版（LLM + 规则启发式）
    /// 带 2 秒缓存：改文件后最多 2 秒生效，无需重启炉石。
    /// </summary>
    public static class RuntimeMode
    {
        private static bool _useOriginal;
        private static DateTime _lastCheck = DateTime.MinValue;
        private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(2);
        private static string _flagPath;

        public static string FlagPath
        {
            get
            {
                if (_flagPath == null)
                {
                    try { _flagPath = Path.Combine(Paths.ConfigPath, "use_original_logic.txt"); }
                    catch { _flagPath = "use_original_logic.txt"; }
                }
                return _flagPath;
            }
        }

        public static bool UseOriginal
        {
            get
            {
                var now = DateTime.Now;
                if (now - _lastCheck < CacheTtl) return _useOriginal;
                _lastCheck = now;
                bool val = false;
                try
                {
                    var p = FlagPath;
                    if (File.Exists(p))
                    {
                        string s = (File.ReadAllText(p) ?? "").Trim().ToLowerInvariant();
                        val = s == "1" || s == "true" || s == "original" || s == "orig" || s == "on";
                    }
                }
                catch { }
                _useOriginal = val;
                return val;
            }
        }
    }
}
