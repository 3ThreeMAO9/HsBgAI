using BepInEx.Configuration;

namespace HsBgAI
{
    public class PluginConfig
    {
        /// <summary>
        /// 是否启用插件
        /// </summary>
        public static ConfigEntry<bool> enablePlugin;
        /// <summary>
        /// 是否启用自动运行
        /// </summary>
        public static ConfigEntry<bool> enableAutoRun;
        /// <summary>
        /// 前四摆烂
        /// </summary>
        public static ConfigEntry<bool> lazzyAfterTop4;
        /// <summary>
        /// 是否启用自动领取奖励
        /// </summary>
        public static ConfigEntry<bool> enableClaimReward;
        /// <summary>
        /// 维持分段，-1表示不维持
        /// </summary>
        public static ConfigEntry<int> battlegroundsLevelCap;

        /// <summary>
        /// 阵容优先策略：有机械优先机械自动机，无机械有龙优先虚空幼龙，都没有走原版。默认开启。
        /// </summary>
        public static ConfigEntry<bool> enableCompStrategy;
        /// <summary>
        /// 目标阵容核心卡（CORE）加权：等价于把该卡的平均名次下调多少，越大越优先
        /// </summary>
        public static ConfigEntry<float> compCoreWeight;
        /// <summary>
        /// 目标阵容补充卡（ADDON）加权
        /// </summary>
        public static ConfigEntry<float> compAddonWeight;
        /// <summary>
        /// 目标阵容循环卡（CYCLE）加权
        /// </summary>
        public static ConfigEntry<float> compCycleWeight;
        /// <summary>
        /// 核心卡卖出保护：场面满时优先卖非阵容卡，避免把刚到手的核心卡卖掉。默认开启。
        /// </summary>
        public static ConfigEntry<bool> enableSellProtect;
        /// <summary>
        /// 是否连补充卡（ADDON，如瑞文戴尔）一起保护
        /// </summary>
        public static ConfigEntry<bool> protectAddonCards;
        /// <summary>
        /// 阵容站位：亡语引擎靠左、倍率件靠右。默认开启。
        /// </summary>
        public static ConfigEntry<bool> enableCompPosition;
        /// <summary>
        /// 有龙时是否启用虚空幼龙阵容。默认关闭：
        /// 实战 3 局名次 2/6/7（均值 5.0、净 −36），且 12 张加权卡里 5 张是时光扭曲变体、
        /// 3 张 CORE 全在高本，有效加权面太窄。关闭后「有机械→机械，否则原版」。
        /// </summary>
        public static ConfigEntry<bool> enableDragonComp;
        /// <summary>
        /// 升本辅助：Firestone 的 basic 曲线只写到第 7 回合，5/6 本永远不升。
        /// 开启后补上 5/6 本兜底，并允许"错过就补"的追赶。默认开启。
        /// </summary>
        public static ConfigEntry<bool> enableUpgradeAssist;
        /// <summary>
        /// 第几回合起允许补升 5 本
        /// </summary>
        public static ConfigEntry<int> upgradeTurn5;
        /// <summary>
        /// 第几回合起允许补升 6 本
        /// </summary>
        public static ConfigEntry<int> upgradeTurn6;

        /// <summary>
        /// 反空转：刚买进来的随从，在 N 回合内不优先卖掉（避免买了就卖、卖了又买，每次亏 3 块）
        /// </summary>
        public static ConfigEntry<bool> enableAntiChurn;

        /// <summary>
        /// 刚买入的保护回合数（默认 2：本回合 + 下一回合内不卖）
        /// </summary>
        public static ConfigEntry<int> freshProtectTurns;

        /// <summary>
        /// 同一张卡买过又卖掉后，N 回合内不再重复购买（默认 3；场上/手牌仍有同卡时不受限，用于凑三连）
        /// </summary>
        public static ConfigEntry<int> noRebuyTurns;

        /// <summary>
        /// 命中机械阵容时的最高酒馆等级（默认 5：机械星元机核心最高 5 星，6 本无必需牌）
        /// </summary>
        public static ConfigEntry<int> mechTavernCap;

        /// <summary>
        /// 设置绑定
        /// </summary>
        /// <param name="config"></param>
        public static void ConfigBind(ConfigFile config)
        {
            enablePlugin = config.Bind($"{PluginInfo.PLUGIN_GUID}配置", "EnablePlugin", true, "是否启用插件");
            enableAutoRun = config.Bind($"{PluginInfo.PLUGIN_GUID}配置", "EnableAutoRun", false, "是否启用自动运行");
            lazzyAfterTop4 = config.Bind($"战旗配置", "LazzyAfterTop4", false, "前四摆烂");
            enableClaimReward = config.Bind($"{PluginInfo.PLUGIN_GUID}配置", "EnableClaimReward", false, "是否启用自动领取奖励");
            battlegroundsLevelCap = config.Bind($"战旗配置", "BattlegroundsLevelCap", -1, "维持分段");

            // ===== 独立改造项目：阵容优先策略（默认开启；未命中阵容时行为与原版完全一致） =====
            enableCompStrategy = config.Bind($"战旗配置", "EnableCompStrategy", true, "有机械优先机械自动机，无机械有龙优先虚空幼龙，都没有走原版默认策略");
            compCoreWeight = config.Bind($"战旗配置", "CompCoreWeight", 1.5f, "目标阵容核心卡权重（降低等效平均名次，越大越优先）");
            compAddonWeight = config.Bind($"战旗配置", "CompAddonWeight", 0.5f, "目标阵容补充卡权重");
            compCycleWeight = config.Bind($"战旗配置", "CompCycleWeight", 0.3f, "目标阵容循环卡权重");
            enableSellProtect = config.Bind($"战旗配置", "EnableSellProtect", true, "场面满时保护阵容核心卡不被优先卖掉（全是核心卡时仍会卖最弱的，避免卡住）");
            protectAddonCards = config.Bind($"战旗配置", "ProtectAddonCards", true, "是否连补充卡（ADDON，如瑞文戴尔）一起保护");
            enableCompPosition = config.Bind($"战旗配置", "EnableCompPosition", true, "阵容站位：亡语引擎/圣盾件靠左先死，倍率件(瑞文戴尔/附魔师)靠右最后被打");
            enableDragonComp = config.Bind($"战旗配置", "EnableDragonComp", false, "有龙时是否启用虚空幼龙阵容（默认关闭：实战均值5.0名次、净-36分）");
            enableUpgradeAssist = config.Bind($"战旗配置", "EnableUpgradeAssist", true, "升本辅助：basic曲线只到第7回合，补上5/6本兜底与错过追赶（关掉即回到原版：永不升5本以上）");
            upgradeTurn5 = config.Bind($"战旗配置", "UpgradeTurn5", 8, "第几回合起允许补升5本");
            upgradeTurn6 = config.Bind($"战旗配置", "UpgradeTurn6", 10, "第几回合起允许补升6本");
            enableAntiChurn = config.Bind($"战旗配置", "EnableAntiChurn", true, "反空转：刚买的不立刻卖、刚卖过的不马上再买（关掉即回到只按优先级+身材卖）");
            freshProtectTurns = config.Bind($"战旗配置", "FreshProtectTurns", 2, "刚买入的随从保护回合数（2=本回合与下一回合内不优先卖掉）");
            noRebuyTurns = config.Bind($"战旗配置", "NoRebuyTurns", 3, "买过又卖掉的卡多少回合内不再买（场上/手牌还有同卡时不受限，用于凑三连）");
            mechTavernCap = config.Bind($"战旗配置", "MechTavernCap", 5, "机械星元机阵容封顶酒馆等级（核心最高5星，设6即恢复可升6本）");
        }
    }
}