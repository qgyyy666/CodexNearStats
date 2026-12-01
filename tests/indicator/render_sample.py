"""Render a pre-aggregated IndicatorSnapshot JSON to eight production card PNGs.

Usage: python render_sample.py SNAPSHOT.json NEW_OUTPUT_DIRECTORY
Accepts the public IndicatorSnapshot fields; counts keep their nullable semantics.
Only recognized labels and model settings reach the rasterizer. No UI or session
file is opened. This utility never includes a conversation name, identifier or note.
"""
import json
import os
from decimal import Decimal
from pathlib import Path
import re
import subprocess
import sys
import tempfile


HERE = Path(__file__).resolve().parent
SOURCE = HERE.parents[1] / "src" / "nearby"
MODEL = re.compile(r"(?:gpt-[1-9](?:\.\d{1,2}){0,2}(?:-(?:astra|sol|terra|luna|codex|max|mini|nano|pro|preview|turbo|chat|latest)){0,3}|o[134](?:-mini|-pro)?)\Z")
EFFORT = {"minimal", "low", "medium", "high", "xhigh", "max", "ultra", "混合", "未知"}
SPEED = {"default", "standard", "normal", "fast", "priority", "ultrafast", "标准", "快速", "混合", "未知"}
STATE = {"进行中", "已完成", "已结束", "已中止", "已取消", "已中断", "待核实", "核对中", "等待中", "等待回执", "未知"}
SCOPE = {"本轮", "当前轮", "当前用户轮", "当前子轮", "最近已完成轮", "最近已完成用户轮", "最近已完成子轮",
         "最近结束轮", "最近已结束轮", "已选轮次"}
ORIGIN = {"请求", "请求记录", "轮设置", "轮次设置", "回执", "用量回执"}
LABELS = {
    "可见系统文本": "#68AD93", "MCP 声明": "#DF9978", "宿主工具声明": "#A890CF", "其他工具声明": "#AE9EA2",
    "检索工具声明": "#AD89AF", "工具目录": "#96A97B", "全局规则": "#61AFAD", "项目规则": "#5DA29B",
    "工作指令": "#7CB4A5", "环境说明": "#8BABB3", "技能说明": "#DBAE59", "技能内容": "#BCA361",
    "智能体定义": "#D286A3", "扩展与工作流": "#979DB2", "开发者文本": "#91A6BE", "用户消息": "#6A9CEA",
    "助手消息": "#83AEE5", "可见推理摘要": "#BAB1D8", "工具调用": "#CBA268", "工具结果": "#E3B97E",
    "智能体间消息": "#CE9EAE", "压缩摘要": "#879FBC",
}


def count(src, key):
    n = src.get(key)
    return n if type(n) is int and 0 <= n <= 2**63 - 1 else None


def setting(value, accepted):
    if not isinstance(value, str):
        return None
    name, _, origin = value.strip().partition(" · ")
    allowed = accepted.fullmatch(name) if isinstance(accepted, re.Pattern) else name in accepted
    return (name + (" · " + origin if origin in ORIGIN else "")) if allowed else None


def rows(src, key):
    v = src.get(key)
    if v is None:
        return []
    if not isinstance(v, list):
        raise ValueError(key + " must be an array")
    return v


def redacted(src):
    if not isinstance(src, dict):
        raise ValueError("Expected a projected IndicatorSnapshot object")
    d = {k: count(src, k) for k in ("ContextUsed", "ContextLimit", "TotalInput", "TotalOutput", "TotalReasoning", "CacheHit", "CacheMiss")}
    native = count(src, "NativePercent")
    d.update(ContextEstimated=src.get("ContextEstimated") is True, PartsFromLastSample=src.get("PartsFromLastSample") is True,
             NativePercent=native if native is not None and native <= 100 else None, ContextSegments=[])
    for item in rows(src, "ContextSegments"):
        if isinstance(item, dict) and count(item, "Tokens") is not None:
            raw = item.get("Label")
            name = raw if isinstance(raw, str) and raw in LABELS else "其他可见分项"
            d["ContextSegments"].append({"Label": name, "Tokens": count(item, "Tokens"), "Rgb": LABELS.get(name, "#858E9A")})
    if d["ContextSegments"]:
        d["ContextNote"] = "可见分项按 UTF-8 字节估算"
    usage = src.get("UsageNote")
    if isinstance(usage, str):
        d["UsageNote"] = next((s for s in ("本对话累计", "已观测小计") if usage.startswith(s)), "用量覆盖待核实")
    r = src.get("Reasoning")
    if not isinstance(r, dict):
        raise ValueError("Expected a projected Reasoning object")
    safe = {k: count(r, k) for k in ("Compressions", "Reasoning", "Output", "LastReasoning", "LastOutput", "Requests", "PeakReasoning")}
    for key, accepted in (("Model", MODEL), ("Effort", EFFORT), ("Speed", SPEED), ("LastModel", MODEL), ("LastEffort", EFFORT)):
        safe[key] = setting(r.get(key), accepted)
    for key, choices in (("State", STATE), ("Scope", SCOPE)):
        safe[key] = r.get(key) if isinstance(r.get(key), str) and r[key] in choices else None
    mean = r.get("MeanReasoning")
    safe["MeanReasoning"] = count(r, "MeanReasoning")
    if isinstance(mean, Decimal) and mean.is_finite() and 0 <= mean <= 2**63 - 1:
        if not mean:
            safe["MeanReasoning"] = 0
        elif mean.as_tuple().exponent >= -28 and len(mean.as_tuple().digits) <= 29:
            safe["MeanReasoning"] = format(mean, "f")
    safe["ShareUnavailable"] = r.get("ShareUnavailable") is True
    if safe["ShareUnavailable"]:
        safe["Note"] = "推理占比暂无可核实读数"
    safe["Agents"] = []
    for index, item in enumerate(rows(r, "Agents"), 1):
        if not isinstance(item, dict):
            continue
        name = item.get("Label")
        if name not in ("主智能体", "已观测子智能体", "已观测主子合计"):
            name = "智能体 " + str(index)
        safe["Agents"].append({"Label": name, "Reasoning": count(item, "Reasoning"), "Output": count(item, "Output")})
    d["Reasoning"] = safe
    return d


def main():
    if len(sys.argv) != 3:
        raise SystemExit(__doc__)
    source, output = (Path(arg).resolve() for arg in sys.argv[1:])
    if source.stat().st_size > 256 * 1024:
        raise SystemExit("Expected an aggregated snapshot of at most 256 KiB")
    safe = redacted(json.loads(source.read_text(encoding="utf-8-sig"), parse_float=Decimal))
    if output.exists() and (not output.is_dir() or any(output.iterdir())):
        raise SystemExit("The output directory must be new or empty")
    output.mkdir(parents=True, exist_ok=True)
    compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
    with tempfile.TemporaryDirectory(prefix="nearstats-preview-") as name:
        tmp = Path(name)
        record = tmp / "aggregate.json"
        record.write_text(json.dumps(safe, ensure_ascii=False, allow_nan=False), encoding="utf-8")
        exe = tmp / "RenderSample.exe"
        subprocess.run([str(compiler), "/nologo", "/langversion:5", "/platform:x64", "/warnaserror+", "/codepage:65001",
                        "/r:System.Drawing.dll", "/r:System.Web.Extensions.dll", "/out:" + str(exe),
                        str(SOURCE / "IndicatorGeometry.cs"), str(SOURCE / "IndicatorArt.cs"), str(HERE / "RenderSample.cs")], check=True)
        subprocess.run([str(exe), str(record), str(output)], check=True)


if __name__ == "__main__":
    main()
