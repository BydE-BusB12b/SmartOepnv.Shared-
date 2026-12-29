using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SmartOepnv.Core.Dropbox;

internal static class DropboxSupplementMerge
{
    internal static string Kind(string name) =>
        Regex.Match(name, @"^(zeitwirtschaft|gps_trace|verkauf)_[0-9+]+\.json$").Groups[1].Value switch
        {
            "" when name == "maengelkarte.json" => "maengelkarte",
            "" when Regex.IsMatch(name, @"^(location_chat_[0-9+]+|(mailchat|soschat|zbl_message)\([0-9+]+\))\.json$") => "archive",
            var kind => kind
        };

    private static JsonObject Parse(byte[] bytes) =>
        JsonNode.Parse(bytes.AsSpan().StartsWith(new byte[]{239,187,191}) ? bytes.AsSpan(3) : bytes.AsSpan())!.AsObject();

    internal static (byte[]? Data,string Note) Merge(string name, byte[] source, byte[]? target, byte[]? baseline)
    {
        try { return MergeValid(name,source,target,baseline); }
        catch(InvalidOperationException e) when(e.Message.StartsWith("Konflikt ·",StringComparison.Ordinal))
        {
            return (null,e.Message);
        }
    }

    private static (byte[]? Data,string Note) MergeValid(string name, byte[] source, byte[]? target, byte[]? baseline)
    {
        var kind = Kind(name);
        if (kind == "") return (null,"Geschützt");
        var src = Parse(source);
        var old = baseline == null ? null : Parse(baseline);
        var dst = target == null ? new JsonObject() : Parse(target);
        if (JsonNode.DeepEquals(src,dst) || JsonNode.DeepEquals(src,old)) return (null,"Kein Nachtrag");
        if (kind == "archive") return target==null ? (source,"Archivieren · keine Zustellung") : (null,"Konflikt · Archivdatei weicht ab");
        if (target == null && old != null) return (null,"Konflikt · auf Server gelöscht");
        int added=0, changed=0;
        var gps=kind=="gps_trace";
        var stamp=gps?"updatedAt":"updatedAtMs";
        var time=src[stamp]!.GetValue<long>();
        if (time<=0 || (!gps && src["type"]?.ToString()!=kind)) throw new InvalidDataException();
        foreach(var field in new[]{"type","phone","devicePhone","personnelNumber","v","periodResetAtMs"})
            if(target!=null && !JsonNode.DeepEquals(src[field],dst[field]))
                return (null,"Konflikt · Kennung oder Abrechnungszeitraum");
        if (target!=null && kind=="verkauf" && dst["locked"]?.GetValue<bool>()==true)
            return (null,"Konflikt · Verkauf gesperrt");

        static string Key(JsonNode? item,string field)
        {
            var key=item?[field]?.ToString();
            if(string.IsNullOrWhiteSpace(key)) throw new InvalidDataException();
            return key;
        }

        void Rows(JsonObject from,JsonObject to,JsonObject? before,string field,string id)
        {
            var rows=from[field]!.AsArray();
            if(to[field]==null) to[field]=new JsonArray();
            var output=to[field]!.AsArray();
            var existing=output.ToDictionary(x=>Key(x,id));
            var original=(before?[field]?.AsArray()??new JsonArray()).ToDictionary(x=>Key(x,id));
            var seen=new HashSet<string>();
            foreach(var row in rows)
            {
                var key=Key(row,id);
                if(!seen.Add(key)) throw new InvalidDataException();
                original.TryGetValue(key,out var prior);
                if(JsonNode.DeepEquals(prior,row)) continue;
                if(existing.TryGetValue(key,out var current))
                {
                    if(JsonNode.DeepEquals(current,row)) continue;
                    if(prior==null || !JsonNode.DeepEquals(prior,current) || current!["locked"]?.GetValue<bool>()==true)
                        throw new InvalidOperationException("Konflikt · abweichender oder gesperrter Eintrag");
                    current!.ReplaceWith(row!.DeepClone());
                    changed++;
                }
                else
                {
                    if(prior!=null) throw new InvalidOperationException("Konflikt · Eintrag auf Server gelöscht");
                    output.Add(row!.DeepClone());
                    added++;
                }
            }
        }

        switch(kind)
        {
            case "zeitwirtschaft":
                if(target==null) dst["drivers"]=new JsonObject();
                var drivers=dst["drivers"]!.AsObject();
                foreach(var (key,driver) in src["drivers"]!.AsObject())
                {
                    var previous=old?["drivers"]?[key]?.AsObject();
                    var person=drivers[key]?.AsObject();
                    if(person==null)
                    {
                        if(JsonNode.DeepEquals(driver,previous)) continue;
                        if(previous!=null) return (null,"Konflikt · Personal auf Server entfernt");
                        person=driver!.DeepClone().AsObject();
                        person["entries"]=new JsonArray();
                        drivers[key]=person;
                    }
                    if(!JsonNode.DeepEquals(driver!["personnelNumber"],person["personnelNumber"]))
                        return (null,"Konflikt · Personalnummer");
                    Rows(driver.AsObject(),person,previous,"entries","id");
                }
                break;
            case "verkauf":
                Rows(src,dst,old,"sales","id");
                if(src["salesDayDates"] is JsonArray dates)
                {
                    dst["salesDayDates"]??=new JsonArray();
                    var days=dst["salesDayDates"]!.AsArray();
                    foreach(var date in dates)
                        if(!days.Any(x=>JsonNode.DeepEquals(x,date))) days.Add(date?.DeepClone());
                }
                if(src["firstSaleAtMs"] is JsonValue first && first.GetValue<long>()>0 &&
                   (dst["firstSaleAtMs"]==null || dst["firstSaleAtMs"]!.GetValue<long>()==0 ||
                    first.GetValue<long>()<dst["firstSaleAtMs"]!.GetValue<long>()))
                    dst["firstSaleAtMs"]=first.DeepClone();
                break;
            case "maengelkarte":
                Rows(src,dst,old,"entries","id");
                break;
            case "gps_trace":
                if(target==null) dst["days"]=new JsonArray();
                var output=dst["days"]!.AsArray();
                var byDay=output.ToDictionary(x=>Key(x,"d"));
                var previousDays=(old?["days"]?.AsArray()??new JsonArray()).ToDictionary(x=>Key(x,"d"));
                foreach(var day in src["days"]!.AsArray())
                {
                    var d=Key(day,"d");
                    previousDays.TryGetValue(d,out var prior);
                    if(JsonNode.DeepEquals(day,prior)) continue;
                    if(!byDay.TryGetValue(d,out var current))
                    {
                        if(prior!=null) return (null,"Konflikt · GPS-Tag auf Server entfernt");
                        current=new JsonObject { ["d"]=day!["d"]!.DeepClone(), ["p"]=new JsonArray() };
                        output.Add(current);
                        byDay.Add(d,current);
                    }
                    Rows(day!.AsObject(),current!.AsObject(),prior?.AsObject(),"p","t");
                    Sort(current,"p","t");
                }
                Sort(dst,"days","d");
                if(src["events"]!=null)
                {
                    Rows(src,dst,old,"events","t");
                    Sort(dst,"events","t");
                }
                break;
        }
        if(target==null) return (source,"Neue Datei");
        if(added+changed==0) return (null,"Kein Nachtrag");
        dst[stamp]=Math.Max(time,dst[stamp]!.GetValue<long>());
        return (JsonSerializer.SerializeToUtf8Bytes(dst),$"{added} neu · {changed} aktualisiert");
    }

    private static void Sort(JsonNode owner,string field,string key)
    {
        var array=owner[field]!.AsArray();
        var ordered=array.OrderBy(x=>x![key]!.ToString().Length).ThenBy(x=>x![key]!.ToString(),StringComparer.Ordinal).ToList();
        array.Clear();
        foreach(var row in ordered) array.Add(row);
    }
}
