using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Web.Script.Serialization;
using DesktopMonitor.Nearby;

// Offscreen entry point for the redacted aggregate written by render_sample.py.
internal static class RenderSample
{
    public sealed class Segment
    {
        public string Label { get; set; }
        public string Rgb { get; set; }
        public long Tokens { get; set; }
    }

    public sealed class Agent
    {
        public string Label { get; set; }
        public long? Reasoning { get; set; }
        public long? Output { get; set; }
    }

    private static int Main(string[] args)
    {
        if (args.Length != 2) return 2;
        var serializer = new JavaScriptSerializer();
        var fields = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(args[0]));
        var reason = (IDictionary<string, object>)fields["Reasoning"];
        var segments = new List<IndicatorSegment>();
        foreach (var item in (IEnumerable)fields["ContextSegments"])
        {
            var s = serializer.ConvertToType<Segment>(item);
            segments.Add(new IndicatorSegment(s.Label, s.Tokens, ColorTranslator.FromHtml(s.Rgb)));
        }
        var agents = new List<IndicatorAgent>();
        foreach (var item in (IEnumerable)reason["Agents"])
        {
            var a = serializer.ConvertToType<Agent>(item);
            agents.Add(new IndicatorAgent(a.Label, a.Reasoning, a.Output));
        }
        fields.Remove("ContextSegments");
        reason.Remove("Agents");
        var data = serializer.ConvertToType<IndicatorSnapshot>(fields);
        data.ContextSegments = segments.ToArray();
        data.Reasoning.Agents = agents.ToArray();
        var areas = new[] { new Size(790, 820), new Size(307, 490), new Size(302, 250), new Size(238, 180) };
        var names = new[] { "regular", "compact", "brief", "minimum" };
        for (int i = 0; i < areas.Length; i++)
        {
            var size = areas[i];
            var icon = new Rectangle(size.Width - 22, size.Height - 20, 16, 16);
            var p = IndicatorGeometry.Card(icon, new Rectangle(Point.Empty, size), 1f, data);
            if (p == null) throw new InvalidOperationException("No safe card fit the " + names[i] + " test area.");
            foreach (bool dark in new[] { false, true })
            {
                string name = "hover-" + names[i] + (dark ? "-dark" : "-light") + ".png";
                using (var bmp = new Bitmap(p.Bounds.Width, p.Bounds.Height, PixelFormat.Format32bppPArgb))
                {
                    using (var g = Graphics.FromImage(bmp)) IndicatorArt.DrawCard(g, p, data, dark);
                    bmp.Save(Path.Combine(args[1], name), ImageFormat.Png);
                }
                Console.WriteLine("{0}  {1}x{2}  {3}", name, p.Bounds.Width, p.Bounds.Height, p.Reason.View);
            }
        }
        return 0;
    }
}
