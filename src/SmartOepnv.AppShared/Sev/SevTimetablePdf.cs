using System.IO;
using SkiaSharp;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace SmartOepnv.AppShared.Sev;

internal static class SevTimetablePdf
{
    private static readonly string[] Colors={"A6FFAF","FFF888","AEDBFF","FFD0AD","DFCAFF","A8F5F1","FFBBD5","C9E894","FFD99E","C5C6FF","F0CDBB","B4DCD7"};
    internal static async Task Export(string input,string output,SevTimetable plan,SevAssignment[] assignments,string order)
    {
        if(string.Equals(Path.GetFullPath(input),Path.GetFullPath(output),StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Bitte einen anderen Dateinamen als die Original-PDF wählen.");
        using var source=File.OpenRead(input);
        using var stream=source.AsRandomAccessStream();
        var pdf=await PdfDocument.LoadFromStreamAsync(stream);
        using var page=pdf.GetPage(0);
        using var bitmapStream=new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(bitmapStream,new PdfPageRenderOptions{DestinationWidth=3800,DestinationHeight=2688});
        bitmapStream.Seek(0);
        using var bitmap=SKBitmap.Decode(bitmapStream.AsStreamForRead())??throw new InvalidDataException("PDF konnte nicht gerendert werden.");
        var ids=assignments.SelectMany(a=>plan.Ordered(a.Bus).Select((trip,i)=>(trip,id:a.First+i))).ToDictionary(t=>t.trip,t=>t.id);
        var tables=Enumerable.Range(0,2).Select(d=>plan.Trips.Where(t=>t.Direction==d && ids.ContainsKey(t)).ToArray()).ToArray();
        using(var clean=new SKCanvas(bitmap))
        {
            clean.Scale(bitmap.Width/950f,bitmap.Height/672f);
            using var white=new SKPaint{Color=SKColors.White};
            foreach(var y in new[]{180,364}) clean.DrawRect(427,y,500,123,white);
        }
        using var normal=SKTypeface.FromFamilyName("Calibri");
        using var bold=SKTypeface.FromFamilyName("Calibri",SKFontStyle.Bold);
        using var paint=new SKPaint{IsAntialias=true,TextAlign=SKTextAlign.Center};
        using var fill=new SKPaint();
        using var buffer=new MemoryStream();
        using(var doc=SKDocument.CreatePdf(buffer))
        {
            var count=(tables.Max(t=>t.Length)+13)/14;
            for(var n=0;n<count;n++)
            {
                var c=doc.BeginPage(841.92f,595.32f);
                c.Scale(841.92f/950,595.32f/672);
                c.DrawBitmap(bitmap,new SKRect(0,0,950,672));
                void Box(float x,float y,float w,float h,SKColor color)
                {
                    fill.Color=color;c.DrawRect(x,y,w,h,fill);
                }
                void Label(string text,float x,float y,float width,float size,bool strong=false,SKColor? color=null)
                {
                    paint.Color=color??SKColors.Black;
                    paint.Typeface=strong?bold:normal;
                    paint.TextSize=size;
                    var actual=paint.MeasureText(text);
                    if(actual>width) paint.TextSize*=width/actual;
                    c.DrawText(text,x,y+paint.TextSize*.32f,paint);
                }
                Label("Auftragsnummer "+order,853,59,139,10,true,SKColor.Parse("416895"));
                if(count>1) Label($"{n+1} / {count}",880,612,78,10,true);
                for(var d=0;d<2;d++)
                {
                    var y=d==0?180f:364f;
                    var trips=tables[d].Skip(n*14).Take(14).ToArray();
                    if(trips.Length==0){Box(22,y-33,906,179,SKColors.White);continue;}
                    var width=496f/Math.Max(5,trips.Length);
                    Box(427,y,496,12,SKColor.Parse("97266A"));
                    for(var i=0;i<trips.Length;i++)
                    {
                        var trip=trips[i];
                        var index=Array.FindIndex(assignments,a=>a.Bus==trip.Bus);
                        var color=SKColor.Parse(Colors[index]);
                        float x=427+i*width,mid=x+width/2;
                        Box(x,y-10,width+.05f,10,color);
                        Label(ids[trip].ToString(),mid,y-5,width-3,9,true);
                        Label(trip.Bus.ToString(),mid,y+6,width-3,9,true,SKColors.White);
                        for(var j=0;j<trip.Times.Length;j++)
                        {
                            var center=plan.Centers[d][j];
                            var top=j==0?y+12:(plan.Centers[d][j-1]+center)/2;
                            var bottom=j==trip.Times.Length-1?center+6.2f:(plan.Centers[d][j+1]+center)/2;
                            Box(x,top,width+.05f,bottom-top+.05f,color);
                            if(j%2==1) Box(x,top,width,bottom-top,new SKColor(0,0,0,23));
                            Label(trip.Times[j],mid,center,width-2,8.7f);
                        }
                    }
                    var step=Math.Min(100f,897f/assignments.Length);
                    for(var i=0;i<assignments.Length;i++)
                    {
                        var a=assignments[i];
                        var pos=26+i*step;
                        Box(pos,y+127,step-4,15,SKColor.Parse(Colors[i]));
                        Label($"Wagen {a.Bus}: {a.Course}",pos+(step-4)/2,y+134.5f,step-9,10,true);
                    }
                }
                doc.EndPage();
            }
            doc.Close();
        }
        var tmp=output+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {await File.WriteAllBytesAsync(tmp,buffer.ToArray());File.Move(tmp,output,true);}
        finally {if(File.Exists(tmp)) File.Delete(tmp);}
    }
}
