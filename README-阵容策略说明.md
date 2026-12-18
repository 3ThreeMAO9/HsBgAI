# HsBgAI 阵容优先改造（独立项目）

## 策略：机械 > 龙 > 原版

| 本局种族池 | 目标阵容 | 依据 |
|---|---|---|
| 有**机械** | `mech_automaton`（机械自动机） | 核心卡"每召唤一个同卡 +3/+2"，触发源是召唤，插件买牌即在召唤 |
| 无机械、有**龙** | `dragon_end_of_turn`（虚空幼龙） | 回合结束自动触发，游戏自己结算 |
| 两者都没有 | 原版默认策略 | 全部加权逻辑跳过 |

**默认开启**（`EnableCompStrategy = true`）。排序理由见下文"为什么这么排"。

## 为什么这么排

判断标准只有一条：**核心收益是游戏自动结算的，还是靠插件选目标/控站位的。**

- **机械自动机**：`Ancestral Automaton` 效果是 `Has +3/+2 for each other Ancestral Automaton you've summoned this game`，纯召唤触发；配套 `Auto Assembler` 还会额外召唤自动机，形成"越买越强"的正循环。不需要选目标、不需要站位、不需要留手牌 —— 插件最擅长的正是"不停买牌下随从"。
- **虚空幼龙**：虚空幼龙 / 生火专家 / 暮光截击飞龙 / 达卡莱附魔师全部是回合结束自动触发，插件把牌买齐即可运转。唯一吃不到的是"高效机师"（需手动发动一次），属加速器非必需。
- **被排除的**：手牌鱼（要留手牌+控站位+战吼时序）、机械圣盾（法术必须精准指向圣盾随从，而插件选目标永远取候选第一个）、亡灵溢出（虽标 Easy+S，实际靠"格子放不下"才触发，需要精确控格子数）。

## 改动文件（全部在本独立目录内）

1. **`HsBgAI/PluginConfig.cs`** — 新增 4 个配置项，开关默认**开启**
2. **`HsBgAI/Tools/CompStrategyHelper.cs`**（新建）— 读本局种族池、按优先级选目标阵容、从 `CompsStrategies.json` 载入 CORE/ADDON/CYCLE 加权表；结算时写战绩留档
3. **`HsBgAI/Firestone/FirestoneClient.cs`** — 三选一 `GetBestCard()` 加入阵容加权
4. **`HsBgAI/Tools/BotUtils.cs`** — 商店买牌 `BuyCard()` 按"阵容契合度 + 统计名次"排序
5. **`HsBgAI/Patchers/RewardXpPatcher.cs`** — 游戏结束界面触发 `WriteGameHistory(place)`，把本局阵容写入留档

旧的鱼人专用文件 `MurlocStrategyHelper.cs` 已删除，相关配置键一并移除。

**加权方式**：把目标阵容卡牌的"等效平均名次"下调对应数值（名次越小越优先）。CORE 默认下调 1.5，ADDON 0.5，CYCLE 0.3。

## 每局阵容留档

每局结算时，插件会往 **`F:\Hearthstone\BepInEx\HsAI\comp_history.csv`** 追加一行：

```
time;uid;place;comp;races;weighted
2026-12-13 04:24:51;A1B2...;3;mech_automaton;机械/海盗/龙;8
```

- `comp`：`mech_automaton` / `dragon_end_of_turn` / `original`（原版）
- `races`：本局种族池（中文，`/` 分隔）
- `weighted`：被加权的卡牌数，0 表示走原版
- 同一局按 `GameUid` 去重，只写一次

**不改 `HsMod\bg_session.csv`**，所以微信战报、原有统计全不受影响。决策面板（`/` 首页 → 战绩看板）会按结算时间自动匹配，在"阵容"列显示机械 / 龙 / 原版，并把完整种族池放在鼠标悬停提示里。

## 配置项（写在 `F:\Hearthstone\BepInEx\config\HsBgAI.cfg`）

```ini
[战旗配置]
EnableCompStrategy = true    ; 总开关。false = 完全原版行为
CompCoreWeight = 1.5         ; 核心卡权重，调 0 等于不对核心卡加权
CompAddonWeight = 0.5        ; 补充卡权重
CompCycleWeight = 0.3        ; 循环卡权重
```

同一份 DLL 内即可在线切换与调参，不需要重新编译。中控只写它自己认识的 5 个键，不会覆盖这几项。

## 编译

**已编译通过：0 错误 0 警告**，产物 `output\HsBgAI.dll`（约 108 KB，含阵容留档）。

工程自带免提权安装的 .NET 8 SDK（`_dotnet\`），改代码后双击 **`重新编译.bat`** 即可重建，不依赖系统安装 SDK。

## 安装与回退

- 双击 **`一键切换.bat`**：检查游戏/中控是否已关闭 → 首次把现网 DLL 备份为 `HsBgAI.dll.orig` → 复制新 DLL
- 双击 **`还原原版.bat`**：从 `HsBgAI.dll.orig` 恢复

`.orig` 只在第一次备份时创建，后续反复切换不会覆盖它，原版永远留底。

手动步骤（如果不想用脚本）：关闭炉石和中控 → 备份 `F:\Hearthstone\BepInEx\plugins\HsBgAI.dll` → 只复制 `output\HsBgAI.dll` 覆盖过去（output 里的 `Newtonsoft.Json.dll` 不用动，现网已有同版本）→ 重启。

## 如何确认生效

启动一局后看 BepInEx 日志，每局只会打印一次：

```
[阵容策略] 本局种族池【机械/龙/野兽】→ 目标阵容【mech_automaton】，已加权 7 张卡
```

没有机械也没有龙时会打印：

```
[阵容策略] 本局种族池【...】既无机械也无龙，走原版默认策略
```

## 风险与注意

- **只在有机械或龙的局生效**。两边都没有就是原版，这是设计如此。
- **加权不等于更强**。它改的是"买什么卡"，不改变"买来怎么用"。建议先按默认权重跑几局，再决定是否加大。
- **升级会覆盖**。官方出新版会冲掉改造版 DLL，需重新编译再切换（源码和工具链都在本目录）。
- **版本对应**：源码基线 `7a4954b`（2026-11-28），已含现网 v1.0.15 的关键修复；产物架构 x64 / .NET Framework 4.x，与现网 DLL 一致，可直接替换。
- **未做胜率实测**。适配度排序基于触发机制分析，不是实测数据。

## 卖出保护（v2 增量）

### 为什么需要

加权只影响“买哪张”。场面满 7 个时，原版会**单纯按身材最小**卖掉一个，刚买到的核心卡照样会走。实测一局里义肢假手被卖 2 次、瑞文戴尔被卖 2 次。

### 数据层面的限制

Firestone 的 `CompsStrategies.json` 每张卡只有 `status` 字段：

```
CORE / ADDON / CYCLE / RECOMMENDED / TIMEWARP
```

**没有**重要度、期望张数之类的字段。所以“哪一张最关键”无法从数据自动推导，只能按机制指定。

另外注意：全局 `CardStats.json` 也不能用来判断核心，祖先自动机平均名次 3.69、义肢假手 3.20 —— 前者反而更差，因为它是“没有配套就废”的卡，恰恰说明它必须留住。

### 两级保护

| 级别 | 含义 | 机械（mech_automaton） | 龙（dragon_end_of_turn） |
|---|---|---|---|
| 锚点卡（硬核心） | 整套地基，卖掉等于推倒重建 | `BG_TTN_401` 祖先自动机<br>`BG25_354` 瑞文戴尔（唯一亡语倍率件） | `BG26_ICC_901` 德拉卡里附魔师 |
| 阵容普通件 | CORE 与 ADDON，能再造 | 坎格尔的学徒、自动组装机、原型构建者 | 邪焰召唤者、鳞片君主 + 全部 ADDON |
| 工具件（不保护） | 随用随换，满场优先卖 | `BG_DEEP_015` 义肢假手 | — |
| 非阵容卡 | 随便卖 | 其余随从 | 其余随从 |

场面满时的卖出顺序：**非阵容卡 → 工具件 → 阵容普通件 → 锚点卡**，同级内仍按“生命+攻击”最小优先。7 个随从全是锚点卡时照常卖最弱的，不会卡死。

### 配置

```ini
EnableSellProtect = true    # 总开关，关掉即回到“只按身材卖”
ProtectAddonCards = true    # ADDON（瑞文戴尔这类倍率件）是否一起保护
```

### 日志

```
场面满，按保护优先级选卖（锚点卡【BG_TTN_401,BG25_354】优先保留）
卖出卡牌【吵吵模组】
```

### 回退

现网除 `HsBgAI.dll.orig`（原版）外，另有 `HsBgAI.dll.prev_nosell`（加卖出保护之前的改造版）。

## 站位（v3 增量）

### 数据层没有站位

Firestone 的阵容表每张卡只有 `status`，**没有位置字段**。原版插件也没有摆位逻辑：`BotUtils.SubmitOption()` 的 `position` 参数全工程恒为 0，新随从一律追加到默认位置。

### 规则

| 归类 | 卡 | 位置 |
|---|---|---|
| 亡语引擎 / 圣盾嘲讽件 | 祖先自动机、坎格尔的学徒、吵吵模组；龙的鳞片君主、邪焰召唤者 | 最左（`position = 1`） |
| 倍率件 | 瑞文戴尔、德拉卡里附魔师 | 默认最右（`position = 0`） |
| 其余 | 工具件、填充 | 默认最右 |

战棋从左往右依次攻击：靠左先死、先触发亡语、先挨刀，所以亡语件靠左、倍率件靠右。

### 配置

```ini
EnableCompPosition = true   # 总开关
```

### 校验方法

生效后日志会成对出现：

```
当前场面顺序：吵吵模组 | 义肢假手 | 祖先自动机
使用卡牌【坎格尔的学徒】 站位【最左】
```

下一次打印的「当前场面顺序」里，坎格尔的学徒若出现在**最左**即落位正确；若出现在**左数第 2 位**，说明位置是从 1 开始计数的，把 `GetPlayPosition` 的返回值改成 `0` 即可（届时只需改一行）。

## 升本辅助（v6 增量）

### 原版怎么判断

`BotUtils.Upgrade()` 每轮排第一，调 `FirestoneClient.DetermineUpgradeRound(回合, 当前本数)`：

```csharp
var basicCurve = heroStrategies.curves?.Find(x => x.id == "basic");
var step = basicCurve.steps?.Find(x => x.turn == currTurn);
return step.actions.Any(a => a.type == "level" && a.param == currLevel + 1);
```

回合数 = `(TurnCounter + 1) / 2`。判定通过还要 `HasEnoughManaToPlay()` 才提交。

### 原版的三个坑

| 坑 | 表现 |
|---|---|
| 曲线断头 | `basic` 只写到 t7（升4本）。全部 16 条曲线最长也都是 t7 → **第 8 回合起 5/6 本永远不升** |
| 精确匹配 | `param == currLevel + 1`，错过那次就永久作废（1本时错过 t2，t5 规则是 level 3，`3 ≠ 2` 直接卡死） |
| 曲线写死 | 代码固定 `id == "basic"`，另外 15 条曲线和 125 条英雄提示全部没用上；`heroes[]` 里也只有 tips 文本，没有"该用哪条曲线"的字段 |

`basic` 实际内容：t2→2本、t5→3本、t7→4本，其余回合空。数据里 `toki` 曲线还有 `level 7` 这种不存在的等级。

### 改造

**A. 断头兜底**：`currLevel <= 4 && 回合 >= UpgradeTurn5(8)` → 升 5 本；`currLevel == 5 && 回合 >= UpgradeTurn6(10)` → 升 6 本。

**B. 错过追赶**：取"已过去的回合"中最高目标等级 `target`，只要 `target > currLevel` 就判定可升（不再要求本回合精确对应）。`target > 6` 视为数据 bug 忽略。

两条都在 `EnableUpgradeAssist` 之下；关掉即 100% 回到原版行为。原版精确匹配逻辑保留在后面，兜底不生效时仍走原判断。

### 配置

```ini
EnableUpgradeAssist = true
UpgradeTurn5 = 8
UpgradeTurn6 = 10
```

### 日志

```
[升本辅助] 第8回合 当前4本 → 曲线断头，补升5本，可升5本
[升本辅助] 第9回合 当前4本 → 曲线目标4本，追赶，可升4本
```

原版的「当前第N回合，不是XX的最佳升M本回合...」会明显变少。

### 注意

这条辅助是**全局生效**，不限于命中阵容的对局——因为曲线断头是数据通病，跟打哪套阵容无关。

## 龙阵容关闭（v7，2026-12-13 16:47）

### 依据

策略上线后 13 局分组统计：

| 阵容 | 局数 | 名次 | 均值 | 净分 |
|---|---|---|---|---|
| `mech_automaton` | 9 | 2/1/3/3/4/5/6/3/6 | 3.67 | **+264** |
| `dragon_end_of_turn` | 3 | 2/6/7 | 5.00 | **−36** |
| 原版 | 1 | 7 | 7.00 | −66 |

龙的 12 张加权卡里 5 张是 `TIMEWARP` 时光扭曲变体（权重 0），3 张 CORE 全在高本，实际有效面极窄，却占掉"有龙就选龙"的机会成本。

### 改动

`Resolve()` 里龙分支加开关判断：

```csharp
bool dragonEnabled = PluginConfig.enableDragonComp == null || PluginConfig.enableDragonComp.Value;
if (racesCN.Contains("机械")) target = COMP_MECH;
else if (racesCN.Contains("龙") && dragonEnabled) target = COMP_DRAGON;
```

优先级变为 **机械 > 原版**。日志会明确区分两种情况：

```
本局种族池【元素/恶魔/畸变怪/野兽/龙】有龙但龙阵容已关闭，走原版默认策略
本局种族池【元素/恶魔/海盗/野兽/野猪人】既无机械也无龙，走原版默认策略
```

### 配置

```ini
EnableDragonComp = false   # 改 true 即恢复"机械 > 龙 > 原版"
```

龙阵容的卡表、锚点卡（`BG26_ICC_901` 德拉卡里附魔师）、站位规则全部保留在代码里，开开关即整套恢复。

## 反空转（v8 增量）

### 现象

单局日志：买入 20 次、卖出 17 次，其中 `救援机器人` 买 2 卖 2、`复活的骑兵` 买 2 卖 1、`夺金健将` 买 2 卖 1。每来回一次白亏 3 块铸币。

### 根因

`MainProcess` 的动作顺序是 `Upgrade → BuyCard → SellCardWhenFull → PlayCard`。场面满时必然是"买一张进手 → 腾位卖一张 → 打出去"，而卖出逻辑不认"这张是刚买的"，于是同一张卡反复进出。

### 两条规则

| 规则 | 位置 | 作用 |
|---|---|---|
| 刚买的不卖 | `TrySellCard` 排序键改为 `卖优先级×2 + 是否刚买` | 本回合与下一回合内买入的随从排到同类队尾；真没有别的选择时仍会卖，并打日志说明 |
| 刚卖的不买 | `BuyCard` 买入前过滤 | 买过又卖掉（场上手牌都已无此卡）的卡号，3 回合内不再买 |

卖出优先级组合后的实际顺序（`优先级×2+fresh`）：

```
0 非阵容卡·老   → 1 非阵容卡·刚买 → 2 阵容普通件·老 → 3 阵容普通件·刚买 → 4 锚点卡·老 → 5 锚点卡·刚买
```

**三连不受影响**：`IsChurnCard` 会先查场上+手牌的同卡数量，只要手里还有同名卡就放行（那是在凑三连，不是空转）。

### 配置

```ini
EnableAntiChurn = true     # 总开关，关掉即回到"只按卖优先级+身材"的旧行为
FreshProtectTurns = 2      # 刚买入的保护回合数
NoRebuyTurns = 3           # 买过又卖掉的卡，几回合内不再买
```

### 日志

```
反空转：跳过 1 张刚买过又卖掉的卡
（这张是本回合刚买入的，场上已无更合适的对象）
```

### 注意

`sellCards`/`buyCards` 为空时 `BuyCard` 会直接 return false，所以过滤后如果全被拦下，这一轮就是**不买**（省下 3 块），不会卡流程。

## 机械阵容封顶 5 本（v9 增量）

### 依据

攻略图「机械星元机」的核心卡星级：

| 卡 | 星级 |
|---|---|
| 自动装配机 | 4 星（热修前 3 星） |
| 坎格尔的学徒 | 5 星（早期 6 星，20.4.2 降到 5 星） |
| 提图斯·瑞文戴尔 | 5 星 |
| 星元自动机 | 亡语衍生，不占酒馆 |

**整套最高 5 星，5 本即成型，6 本没有这套需要的牌。** 而 v6 的断头兜底在 `currLevel==5 && turn>=10` 时会花 9 块钱升 6 本，纯浪费——那 9 块够刷新三次找 5 星核心。

### 实现

在 `BotUtils.Upgrade()` 进入 Firestone 判断**之前**加封顶：

```csharp
if (CompStrategyHelper.IsActive(gameState) &&
    CompStrategyHelper.ActiveCompId == "mech_automaton" &&
    GameInfoUtils.OwnTavernTier >= cap)
    return false;   // cap = 5
```

只在命中 `mech_automaton` 时生效；**原版局/其他阵容照常升 6 本**，不受影响。

### 配置

```ini
MechTavernCap = 5    # 设 6 即恢复机械也能升 6 本
```

### 日志

```
当前第10回合，机械星元机已到5本封顶，不再升级（核心最高5星）
```

## 反空转修复（v10，2026-12-13 20:28）

### 首局实测暴露的两处 bug

20:11 那局（v9）「反空转跳过 0 次」，气泡枪手仍然买 2 卖 2。查日志时间线定位到两个原因：

| bug | 旧实现 | 后果 |
|---|---|---|
| 时间基准错 | `_lastBuyTurn[卡号] = 买入回合` | 买→卖→再买若跨了 N 回合，`当前 - 买入回合 >= 3` 就放行，拦不住 |
| 凑三连例外太松 | `OwnCountOf(cardId) == 0` 才拦（即场上/手里有 1 张就放行） | 刚卖掉那张还在手牌待卖时被误判成"凑三连"，直接放行 |

### 修复

1. 改为记录 **卖出** 时间：`_lastSellTurn[卡号] = 卖出回合`（`NoteSell`），`BuyCard` 过滤时看 `当前回合 - 卖出回合 < NoRebuyTurns`
2. 凑三连例外收紧到 **≥2 张** 才放行（真有 2 张才能合成金卡）；`OwnCountOf < 2` 即拦
3. `NoteSell` 埋在 `TrySellCard` 里，覆盖满场腾位与摆烂清场两条路径

配置不变：`EnableAntiChurn = true`、`NoRebuyTurns = 3`。
