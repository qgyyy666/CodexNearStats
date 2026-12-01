using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace DesktopMonitor.Nearby
{
    internal static class Projection
    {
        private sealed class ColorName
        {
            internal readonly string Name;internal readonly Color Color;
            internal ColorName(string name, string rgb){Name=name;Color=ColorTranslator.FromHtml(rgb);}
        }
        private static readonly Dictionary<string, ColorName> styles = new Dictionary<string,ColorName>(StringComparer.Ordinal);
        private static readonly Color[] palette={Color.FromArgb(110,164,244),Color.FromArgb(218,164,91),Color.FromArgb(157,140,210),Color.FromArgb(83,178,157),Color.FromArgb(212,140,166),Color.FromArgb(125,158,173)};
        static Projection()
        {
            Define("system-text","可见系统文本","#68AD93");Define("mcp-declarations","MCP 声明","#DF9978");
            Define("host-declarations","宿主工具声明","#A890CF");Define("other-declarations","其他工具声明","#AE9EA2");
            Define("deferred-declarations","检索工具声明","#AD89AF");Define("tool-catalog","工具目录","#96A97B");
            Define("global-rules","全局规则","#61AFAD");Define("project-rules","项目规则","#5DA29B");
            Define("workspace","工作指令","#7CB4A5");Define("environment","环境说明","#8BABB3");
            Define("skills","技能说明","#DBAE59");Define("skill-body","技能内容","#BCA361");
            Define("agent-rules","智能体定义","#D286A3");Define("workflow","扩展与工作流","#979DB2");
            Define("developer","开发者文本","#91A6BE");Define("user","用户消息","#6A9CEA");
            Define("assistant","助手消息","#83AEE5");Define("reasoning-summary","可见推理摘要","#BAB1D8");
            Define("tool-call","工具调用","#CBA268");Define("tool-output","工具结果","#E3B97E");
            Define("agent-message","智能体间消息","#CE9EAE");Define("compact-summary","压缩摘要","#879FBC");
        }
        internal static int? Percent(DesktopMonitor.SessionData s)
        {
            if(s==null||s.Context<0||!(s.Capacity>0)||!s.Context.HasValue)return null;
            double n=100d*Math.Min(s.Context.Value,s.Capacity.Value)/s.Capacity.Value;
            return (int)Math.Floor(n+0.5d);
        }
        internal static IndicatorSnapshot Empty(string note)
        { return new IndicatorSnapshot{ContextNote=note,UsageNote="等待可核实的本地会话读数"}; }
        internal static IndicatorSnapshot FromAsynchronousSample(DesktopMonitor.SessionData s,int nativePercent)
        {
            var v=From(s);
            v.NativePercent=nativePercent;v.ContextUsed=null;v.ContextLimit=null;v.ContextEstimated=false;
            v.PartsFromLastSample=v.ContextSegments.Length>0;
            v.ContextNote=v.PartsFromLastSample?"原圆环 "+nativePercent+"% · 构成取自"+(s.ContextAt.HasValue?s.ContextAt.Value.ToLocalTime().ToString("MM-dd HH:mm:ss"):"最近本地采样")+"。":
                "当前百分比来自原圆环 · 本地构成暂无可核实的采样";
            return v;
        }
        internal static IndicatorSnapshot From(DesktopMonitor.SessionData s)
        {
            if(s==null||!s.Loaded)return Empty("正在读取当前对话的本地日志");
            var v=new IndicatorSnapshot{ContextUsed=s.Context,ContextLimit=s.Capacity,ContextEstimated=s.ContextEstimated};
            var rows=new List<IndicatorSegment>();int unknown=0;
            foreach(var c in s.Composition ?? new DesktopMonitor.CompositionRow[0])
            {
                if(c==null)continue;
                if(!c.Tokens.HasValue){unknown++;continue;}
                if(c.Tokens.Value<=0)continue;
                ColorName style;string label=c.Label;
                if(String.IsNullOrWhiteSpace(label))continue;
                if(styles.TryGetValue(c.Key??"",out style))rows.Add(new IndicatorSegment(style.Name,c.Tokens.Value,style.Color));
                else
                {
                    uint h=2166136261;foreach(char ch in c.Key??label)h=unchecked((h^ch)*16777619);
                    rows.Add(new IndicatorSegment(label,c.Tokens.Value,palette[h%(uint)palette.Length]));
                }
            }
            v.ContextSegments=rows.OrderByDescending(r=>r.Tokens).ToArray();
            v.ContextNote="已记录压缩 "+s.Compressions.ToString("N0")+" 次 · "+(unknown>0?"可见分项为估算，另有不可观测项":"可见分项按 UTF-8 字节估算");
            if(s.Total!=null){v.TotalInput=s.Total.Input;v.TotalOutput=s.Total.Output;v.TotalReasoning=s.Total.Reasoning;v.CacheHit=s.Total.Cached;v.CacheMiss=s.Total.Miss;}
            v.UsageNote=(s.Partial||s.AttributionUncertain?"已观测小计":"本对话累计")+" · "+(s.UsageAt.HasValue?s.UsageAt.Value.ToLocalTime().ToString("MM-dd HH:mm:ss"):"暂无用量快照");
            if(s.UsageCompatibility!=null) {
                switch(s.UsageCompatibility){
                    case "usage-fields":v.UsageNote="部分用量字段缺失 · 仅显示有记录的项";break;
                    case "usage-unobserved":v.UsageNote="尚未观察到可核实的用量记录";break;
                    case "usage-conflict":v.UsageNote="用量记录不一致 · 未核实的项显示为 —";break;
                    case "composition-shape":v.ContextNote="可见内容结构待核实 · 暂无法分项";break;
                    case "context-shape":v.ContextNote="上下文采样字段待核实";break;
                    case "log-incomplete-line":v.UsageNote="等待完整日志行";break;
                    default:v.UsageNote="本地记录格式或覆盖有缺口 · 仅显示可核实项";break;
                }
                if(!s.ContextAt.HasValue&&v.ContextSegments.Length==0)v.ContextNote="本地上下文采样待核实";
            }
            return v;
        }
        // Protocol keys are stable. Translate only labels which have a known identity.
        private static void Define(string key,string label,string color){styles[key]=new ColorName(label,color);}
    }
}
