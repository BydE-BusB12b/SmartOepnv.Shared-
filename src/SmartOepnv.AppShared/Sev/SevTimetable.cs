using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;

namespace SmartOepnv.AppShared.Sev;

internal sealed record SevTrip(int Bus,int Direction,int Minute,string[] Times)
{
    internal int Arrival => SevTimetable.Minutes(Times[^1]);
}
internal sealed record SevRoute(string Course,int Number,string Name,string Start,string End);
internal sealed record SevAssignment(int Bus,string Course,int First,int Matches);
internal sealed class SevTimetable
{
    internal string Line="";
    internal DateTime Date;
    internal string[] Directions=new string[2];
    internal float[][] Centers=new float[2][];
    internal List<SevTrip> Trips=new();
    internal int[] Buses=>Trips.Select(t=>t.Bus).Distinct().Order().ToArray();
    internal string LineCode=>int.Parse(Regex.Match(Line,@"\d+").Value).ToString("000");
    internal static int Minutes(string text)=>TimeOnly.TryParseExact(text.Trim(),"HH:mm",CultureInfo.InvariantCulture,DateTimeStyles.None,out var t)?t.Hour*60+t.Minute:-1;
    private sealed record Glyph(double X,double Y,string Text);
    private static string Text(IEnumerable<Glyph> g)=>string.Concat(g.OrderBy(x=>x.X).Select(x=>x.Text)).Trim();
    private static InvalidDataException Bad(int page)=>new($"Seite {page} entspricht nicht dem unterstützten NRW-Busnotverkehrsplan mit zwei Richtungstabellen. Bitte die ursprüngliche Text-PDF wählen.");

    internal static SevTimetable Read(string file)
    {
        using var pdf=PdfDocument.Open(file);
        var plan=new SevTimetable();
        var last=new[]{-1,-1};
        var day=new int[2];
        var labels=new List<string>[2];
        int page=0;
        foreach(var p in pdf.GetPages())
        {
            page++;
            if(Math.Abs(p.Width/p.Height-1.414)>0.015) throw Bad(page);
            var chars=p.Letters.Select(l=>new Glyph((l.GlyphRectangle.Left+l.GlyphRectangle.Right)*475/p.Width,
                (p.Height-l.StartBaseLine.Y)*950/p.Width,l.Value)).ToList();
            var head=Text(chars.Where(x=>x.Y is >75 and <114 && x.X is >360 and <745));
            var meta=Regex.Match(head,@"(.+?)Gültig:\s*(\d{2}\.\d{2}\.\d{4})$");
            if(!meta.Success || !DateTime.TryParseExact(meta.Groups[2].Value,"dd.MM.yyyy",CultureInfo.InvariantCulture,DateTimeStyles.None,out var date)) throw Bad(page);
            var line=meta.Groups[1].Value.Trim();
            if(!Regex.IsMatch(line,@"^[A-Za-z ]*\d{1,3}[A-Za-z]?$") || (page>1 && (line!=plan.Line || date!=plan.Date))) throw Bad(page);
            plan.Date=date;plan.Line=line;
            for(int d=0;d<2;d++)
            {
                double y=d==0?188.5:373.5;
                var title=Text(chars.Where(x=>Math.Abs(x.Y-(y-26))<4));
                if(!title.Contains('→') || (page>1 && title!=plan.Directions[d])) throw Bad(page);
                plan.Directions[d]=title;
                var header=chars.Where(x=>Math.Abs(x.Y-y)<4 && x.X>427 && x.X<924 && !string.IsNullOrWhiteSpace(x.Text)).OrderBy(x=>x.X).ToList();
                var cols=new List<List<Glyph>>();
                foreach(var ch in header)
                {
                    if(cols.Count==0 || ch.X-cols[^1][^1].X>10) cols.Add(new());
                    cols[^1].Add(ch);
                }
                if(cols.Count==0 || cols.Count>14) throw Bad(page);
                var rows=chars.Where(x=>x.X>70 && x.Y>y+6 && x.Y<y+115 && !string.IsNullOrWhiteSpace(x.Text))
                    .GroupBy(x=>(int)Math.Round((x.Y-y+2)/12.1)).OrderBy(g=>g.Key).ToList();
                if(rows.Count<2 || rows.Count>9 || rows.Any(r=>r.Key<1 || r.Key>9)) throw Bad(page);
                var stops=rows.Select(r=>Text(r.Where(x=>x.X<198))).ToList();
                if(page==1)
                {
                    labels[d]=stops;
                    plan.Centers[d]=rows.Select(r=>(float)r.Average(x=>x.Y)-2.4f).ToArray();
                }
                else if(!labels[d].SequenceEqual(stops)) throw Bad(page);
                foreach(var col in cols)
                {
                    if(!int.TryParse(Text(col),out var bus) || bus<1) throw Bad(page);
                    var center=col.Average(x=>x.X);
                    var times=rows.Select(r=>Text(r.Where(x=>Math.Abs(x.X-center)<16.5))).ToArray();
                    var start=Minutes(times[0]);
                    if(start<0 || Minutes(times[^1])<0 || times.Any(t=>Minutes(t)<0 && t is not ("" or "|" or "–" or "-"))) throw Bad(page);
                    if(start<last[d]-720) day[d]+=1440;
                    else if(start<last[d]) throw Bad(page);
                    last[d]=start;
                    plan.Trips.Add(new(bus,d,day[d]+start,times));
                }
            }
        }
        if(page==0) throw Bad(1);
        return plan;
    }

    internal SevTrip[] Ordered(int bus)=>Trips.Where(t=>t.Bus==bus).OrderBy(t=>t.Minute).ToArray();

    internal SevAssignment Suggest(int bus,IReadOnlyList<SevRoute> routes)
    {
        static int Delta(int a,int b)=>b<0?1440:Math.Min(Math.Abs(a-b),1440-Math.Abs(a-b));
        static string Normal(string text)=>Regex.Replace(text.ToLowerInvariant(),@"[^\p{L}\d]","");
        var trips=Ordered(bus);
        var candidates=routes.Where(r=>r.Course.StartsWith(LineCode+"/",StringComparison.Ordinal)).ToList();
        var votes=new Dictionary<(string Course,int First),HashSet<int>>();
        for(var i=0;i<trips.Length;i++)
        {
            var t=trips[i];
            var ends=Directions[t.Direction].Split('→').Select(Normal).ToArray();
            foreach(var r in candidates)
            {
                var name=Normal(r.Name);
                if(r.Number<=i || Delta(t.Minute%1440,Minutes(r.Start))>4 || Delta(t.Arrival,Minutes(r.End))>4 ||
                   !name.Contains(ends[0]) || name.LastIndexOf(ends[^1],StringComparison.Ordinal)<=name.IndexOf(ends[0],StringComparison.Ordinal)) continue;
                var key=(r.Course,r.Number-i);
                if(!votes.ContainsKey(key)) votes[key]=new();
                votes[key].Add(i);
            }
        }
        var best=votes.OrderByDescending(x=>x.Value.Count).ToList();
        if(best.Count==0 || best.Count>1 && best[0].Value.Count==best[1].Value.Count)
            return new(bus,"",0,0);
        return new(bus,best[0].Key.Course,best[0].Key.First,best[0].Value.Count);
    }
}
