# -*- coding: utf-8 -*-
"""逐局复盘数据提取器。

只读现网的两个数据源，不改游戏、不碰面板：
  - comp_history.csv —— 插件结算埋点（名次/阵容/种族池/执行计数）
  - HsBgAI@YYYY-MM-DD.log —— 完整决策日志（买卖/升本/反空转）

每局按结算时间回溯 WINDOW_MIN 分钟内的日志行，统计客观指标。
输出 JSON 到 stdout；--pending 只输出尚未写入 review_log.md 的局。
"""
import os
import re
import sys
import json
import glob
from datetime import datetime, timedelta
from collections import Counter

CSV_PATH = r"F:\Hearthstone\BepInEx\HsAI\comp_history.csv"
LOG_ROOT = r"F:\Hearthstone\BepInEx\HsAI\GameLog"
REVIEW_LOG = os.path.join(os.path.dirname(os.path.abspath(__file__)), "review_log.md")
WINDOW_MIN = 35

RE_TS = re.compile(r"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})")
RE_BUY = re.compile(r"购买卡牌【(.+?)】")
RE_SELL = re.compile(r"卖出卡牌【(.+?)】")
RE_COMP = re.compile(r"目标阵容【(.+?)】，已加权 (\d+) 张卡")


def read_csv():
    rows = []
    if not os.path.exists(CSV_PATH):
        return rows
    with open(CSV_PATH, "r", encoding="utf-8-sig") as f:
        lines = [ln.strip() for ln in f if ln.strip()]
    header = lines[0].split(";") if lines else []
    idx = {name: i for i, name in enumerate(header)}
    for ln in lines[1:]:
        p = ln.split(";")
        def g(name, default=""):
            i = idx.get(name)
            return p[i] if i is not None and i < len(p) else default
        rows.append({
            "time": g("time"), "uid": g("uid"), "place": g("place"),
            "comp": g("comp"), "races": g("races"), "weighted": g("weighted"),
            "core_bought": g("coreBought", "0"), "comp_sold": g("compSold", "0"),
            "anchor_sold": g("anchorSold", "0"),
        })
    return rows


def read_log_lines():
    """[(datetime, 行)]，全量排序。"""
    out = []
    if not os.path.isdir(LOG_ROOT):
        return out
    for acct in os.listdir(LOG_ROOT):
        d = os.path.join(LOG_ROOT, acct)
        if not os.path.isdir(d):
            continue
        for path in glob.glob(os.path.join(d, "HsBgAI@*.log")):
            try:
                with open(path, "r", encoding="utf-8", errors="replace") as f:
                    for ln in f:
                        m = RE_TS.match(ln)
                        if m:
                            try:
                                out.append((datetime.strptime(m.group(1), "%Y-%m-%d %H:%M:%S"), ln))
                            except ValueError:
                                pass
            except OSError:
                pass
    out.sort(key=lambda x: x[0])
    return out


def reviewed_uids():
    if not os.path.exists(REVIEW_LOG):
        return set()
    with open(REVIEW_LOG, "r", encoding="utf-8") as f:
        return set(re.findall(r"uid[=:：]\s*([0-9A-Fa-f]{16,})", f.read()))


def main():
    rows = read_csv()
    log = read_log_lines()
    done = reviewed_uids()
    pending_only = "--pending" in sys.argv

    result = []
    for r in rows:
        try:
            end = datetime.strptime(r["time"], "%Y-%m-%d %H:%M:%S")
        except Exception:
            continue
        start = end - timedelta(minutes=WINDOW_MIN)
        window = [ln for ts, ln in log if start <= ts <= end]

        buys, sells, evidence = [], [], []
        anti, cap5 = 0, 0
        upgrades = []
        for ln in window:
            for m in RE_BUY.finditer(ln):
                buys.append(m.group(1))
            for m in RE_SELL.finditer(ln):
                sells.append(m.group(1))
            if "反空转" in ln:
                anti += 1
                evidence.append(ln.strip())
            if "5本封顶" in ln:
                cap5 += 1
            if "可升" in ln and ("曲线" in ln or "可升本" in ln):
                upgrades.append(ln.split(":")[-1].strip())
            m = RE_COMP.search(ln)
            if m:
                evidence.append("命中" + m.group(1) + "，加权" + m.group(2) + "张")
            if "有龙但龙阵容已关闭" in ln:
                evidence.append("有龙已关，走原版")

        bc = Counter(buys)
        item = {
            "time": r["time"], "uid": r["uid"], "place": r["place"],
            "comp": r["comp"], "races": r["races"], "weighted": r["weighted"],
            "core_bought": r["core_bought"], "comp_sold": r["comp_sold"],
            "anchor_sold": r["anchor_sold"],
            "reviewed": r["uid"] in done,
            "buy_count": len(buys), "sell_count": len(sells),
            "repeat_buys": [{"card": k, "n": v} for k, v in bc.items() if v >= 2],
            "anti_churn": anti, "cap5": cap5,
            "upgrades": upgrades[-6:],
            "evidence": evidence[:10],
        }
        result.append(item)

    if pending_only:
        result = [x for x in result if not x["reviewed"]]
    print(json.dumps({"generated_at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"), "games": result},
                     ensure_ascii=False, indent=1))


if __name__ == "__main__":
    main()
