using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SmartOepnv.AppShared.Sev;
using SmartOepnv.Core;
using SmartOepnv.Core.RoutePackage;

namespace SmartOepnv.AppShared.Views;

public partial class SevTimetableView : UserControl
{
    private SevTimetable? plan;
    private string source="";
    private DateTime modified;
    private readonly List<(SevAssignment Auto, TextBox Course, TextBox First)> fields=new();
    private SevAssignment[] selection=[];
    private bool review;

    public SevTimetableView()
    {
        InitializeComponent();
        Order.Text=DateTime.Today.ToString("'A'ddMMyyyy'R'");
    }

    private async void OpenPdf(object sender,RoutedEventArgs e)
    {
        var dialog=new OpenFileDialog{Filter="PDF-Fahrplan|*.pdf"};
        if(dialog.ShowDialog()!=true)return;
        IsEnabled=false;
        try
        {
            Clear();
            plan=null;
            Hint.Text="";
            SourceLabel.Text=Path.GetFileName(dialog.FileName);
            Info.Text="Fahrplan wird gelesen …";
            source=dialog.FileName;
            modified=File.GetLastWriteTimeUtc(source);
            plan=await Task.Run(()=>SevTimetable.Read(source));
            Order.Text=plan.Date.ToString("'A'ddMMyyyy'R'");
            Hint.Text=$"{plan.Line} · {plan.Date:dd.MM.yyyy} · {plan.Trips.Count} Fahrten · Wagen {string.Join(", ",plan.Buses)}";
            if(Buses.Text.Length>0) Match(sender,e);
            else Info.Text="Wagennummern eingeben und Routen abgleichen.";
        }
        catch(Exception ex){Info.Text=ex.Message;}
        finally{IsEnabled=true;}
    }

    private void Clear()
    {
        fields.Clear();
        Mappings.Children.Clear();
        Preview.ItemsSource=null;
        Save.IsEnabled=false;
    }

    private void ResetSelection(object sender,TextChangedEventArgs e)
    {
        if(plan==null)return;
        Clear();
        Info.Text="Bitte Routen abgleichen.";
    }

    private void Match(object sender,RoutedEventArgs e)
    {
        Clear();
        if(plan==null){Info.Text="Bitte zuerst eine PDF auswählen.";return;}
        try
        {
            var buses=Regex.Split(Buses.Text.Trim(),@"(?:\s+und\s+|[,;+\s]+)",RegexOptions.IgnoreCase)
                .Select(s=>int.TryParse(s,out var n)?n:0).Distinct().ToArray();
            if(buses.Length>12 || buses.Any(b=>!plan.Buses.Contains(b)))
                throw new InvalidDataException("Bitte bis zu zwölf der oben aufgeführten Wagen auswählen.");
            var routes=new List<SevRoute>();
            var editor=AppServices.Routes.Editor;
            if(editor!=null)
            foreach(var key in editor.RouteNames)
            {
                var route=RouteDisplayHelper.Parse(key);
                if(!int.TryParse(route.TripNumber,out var id) || !route.LineCourse.StartsWith(plan.LineCode+"/")) continue;
                var timed=editor.GetStops(key).Where(s=>!s.IsWaypoint && !string.IsNullOrWhiteSpace(s.Time)).ToList();
                routes.Add(new(route.LineCourse,id,route.Name,timed.FirstOrDefault()?.Time??"",timed.LastOrDefault()?.Time??""));
            }
            var next=Math.Max(1,routes.Select(r=>r.Number).DefaultIfEmpty().Max()+1);
            foreach(var bus in buses)
            {
                var auto=plan.Suggest(bus,routes);
                var count=plan.Ordered(bus).Length;
                var row=new WrapPanel{Margin=new Thickness(0,3,0,3)};
                void Label(string s)=>row.Children.Add(new TextBlock{Text=s,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,10,0)});
                TextBox Input(string value)
                {
                    var box=new TextBox{Text=value,Width=85,Margin=new Thickness(0,0,18,0)};
                    box.TextChanged+=(_,_)=>Refresh();
                    row.Children.Add(box);
                    return box;
                }
                Label($"Wagen {bus}     Linie/Kurs");
                var course=Input(auto.Course);
                Label("Erste Route");
                var first=Input((auto.First==0?next:auto.First).ToString());
                if(auto.First==0) next+=count;
                Label(auto.Matches==0?"Kurs bitte ergänzen":$"{auto.Matches} von {count} passend");
                fields.Add((auto,course,first));
                Mappings.Children.Add(row);
            }
            Refresh();
        }
        catch(Exception ex){Clear();Info.Text=ex.Message;}
    }

    private void Refresh()
    {
        if(plan==null)return;
        Save.IsEnabled=false;
        Preview.ItemsSource=null;
        var list=new List<SevAssignment>();
        var numbers=new HashSet<(string,int)>();
        review=false;
        foreach(var (auto,course,start) in fields)
        {
            var key=course.Text.Trim();
            var trips=plan.Ordered(auto.Bus);
            if(!Regex.IsMatch(key,@"^\d{3}/\d{2}$") || !int.TryParse(start.Text,out var first) || first<1 || first>100000-trips.Length)
            {Info.Text="Bitte Linie/Kurs (z. B. 004/02) und eine gültige Startnummer eintragen.";return;}
            for(int i=0;i<trips.Length;i++)
                if(!numbers.Add((key,first+i))){Info.Text="Doppelte Routennummer im selben Kurs. Bitte korrigieren.";return;}
            review|=auto.Matches!=trips.Length || key!=auto.Course || first!=auto.First;
            list.Add(auto with {Course=key,First=first});
        }
        selection=list.ToArray();
        Preview.ItemsSource=list.SelectMany(a=>plan.Ordered(a.Bus).Select((t,i)=>new{
            a.Bus,a.Course,Number=a.First+i,Start=t.Times[0]+(t.Minute>=1440?" +1":""),End=t.Times[^1]+(t.Minute>t.Arrival?" +1":""),
            Direction=plan.Directions[t.Direction]})).ToArray();
        Info.Text=$"{numbers.Count} Fahrten · "+(review?"Bitte die vorgeschlagenen Nummern prüfen.":"Alle Fahrten zugeordnet.");
        Save.IsEnabled=list.Count>0;
    }

    private async void Export(object sender,RoutedEventArgs e)
    {
        if(plan==null || !Save.IsEnabled)return;
        var order=Order.Text.Trim();
        if(order.Length==0 || order.IndexOfAny(Path.GetInvalidFileNameChars())>=0){Info.Text="Bitte eine gültige Auftragsnummer eintragen.";return;}
        if(review && MessageBox.Show(Window.GetWindow(this),"Die Nummern sind teilweise manuell oder neu vergeben. PDF mit der angezeigten Zuordnung erstellen?",
            "Routennummern prüfen",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        var dialog=new SaveFileDialog{Filter="PDF|*.pdf",FileName=plan.Line.Replace(" ","")+"_"+order+"_Wagen_"+string.Join("_",selection.Select(a=>a.Bus))+".pdf"};
        if(dialog.ShowDialog()!=true)return;
        IsEnabled=false;
        try
        {
            if(File.GetLastWriteTimeUtc(source)!=modified)throw new IOException("Die Quelle wurde geändert. Bitte neu einlesen.");
            await SevTimetablePdf.Export(source,dialog.FileName,plan,selection,order);
            Info.Text="Gespeichert · "+dialog.FileName;
        }
        catch(Exception ex){Info.Text=ex.Message;}
        finally{IsEnabled=true;}
    }
}
