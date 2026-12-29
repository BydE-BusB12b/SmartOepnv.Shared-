using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SmartOepnv.Core;
using SmartOepnv.Core.Dropbox;
namespace SmartOepnv.AppShared.Views;

internal sealed class DispatchStatusWindow : Window
{
    readonly CancellationTokenSource stop=new();
    readonly StackPanel rows=new();
    readonly TextBlock note=new(){Margin=new Thickness(0,12,0,0),TextWrapping=TextWrapping.Wrap};
    public static void Open(DependencyObject source)
    {
        if(!AppServices.Dropbox.Settings.UseServer)return;
        new DispatchStatusWindow{Owner=GetWindow(source)}.Show();
    }
    DispatchStatusWindow()
    {
        Title="Smart ÖPNV · Zustellstatus";Width=810;Height=520;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty,"SmartSurfaceBrush");
        SetResourceReference(ForegroundProperty,"SmartForegroundBrush");
        var panel=new DockPanel{Margin=new Thickness(20)};
        var header=new TextBlock{Text="Leitstellenmeldungen · letzte 24 Stunden",FontSize=21,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,0,0,12)};
        DockPanel.SetDock(header,Dock.Top);panel.Children.Add(header);
        DockPanel.SetDock(note,Dock.Bottom);panel.Children.Add(note);
        panel.Children.Add(new ScrollViewer{Content=rows,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        Content=panel;
        Closed+=(_,_)=>stop.Cancel();
        Loaded+=async (_,_)=>await Refresh();
    }
    static string Time(long ms)=>DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("HH:mm:ss");
    async Task Refresh()
    {
        var settings=AppServices.Dropbox.Settings;
        while(!stop.IsCancellationRequested)
        {
            try
            {
                var current=AppServices.Dropbox.Settings;
                if(!current.UseServer || current.ServerUrl!=settings.ServerUrl || current.ServerKey!=settings.ServerKey){Close();return;}
                var list=await LiveDispatch.StatusAsync(settings,stop.Token);
                if(stop.IsCancellationRequested)return;
                rows.Children.Clear();
                foreach(var e in list)
                {
                    var (label,color)=e.State switch {
                        "accepted"=>("Vom Server angenommen",Brushes.DodgerBlue),
                        "received"=>("Vom Tablet empfangen · "+Time(e.Received),Brushes.MediumSeaGreen),
                        "confirmed"=>("✓ Vom Fahrer bestätigt · "+Time(e.Confirmed),Brushes.SeaGreen),
                        "expired"=>("Abgelaufen · kein Empfang bestätigt",Brushes.IndianRed),
                        _=>("Fahrzeug nicht erreicht · Bestätigung ausstehend",Brushes.DarkOrange)};
                    var vehicle=AppServices.Routes.Editor?.RegisteredVehicles.FirstOrDefault(x=>ZblMessageService.NormalizePhone(x.PhoneNumber)==e.Phone);
                    var line=new DockPanel{Margin=new Thickness(0,7,0,7)};
                    line.Children.Add(new TextBlock{Width=95,Text=Time(e.Accepted)});
                    line.Children.Add(new TextBlock{Width=210,Text=vehicle==null?e.Phone:$"KOM {vehicle.KomNumber} · {vehicle.Name}",TextTrimming=TextTrimming.CharacterEllipsis,ToolTip=e.Phone});
                    line.Children.Add(new TextBlock{Text="●  "+label,Foreground=color,FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap});
                    rows.Children.Add(line);
                }
                note.Text=$"{list.Length} Meldungen · Stand {DateTime.Now:T} · Neueste 250 Einträge. Zustellfrist 3 Minuten. Ältere Tablets liefern hier keine Fahrerbestätigung.";
            }
            catch(OperationCanceledException) when(stop.IsCancellationRequested){return;}
            catch(Exception){note.Text="Status nicht aktuell. Verbindung und Serverversion prüfen.";}
            try{await Task.Delay(2500,stop.Token);}catch(OperationCanceledException){return;}
        }
    }
}
