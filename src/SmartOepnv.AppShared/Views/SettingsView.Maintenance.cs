using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Text.Json;
using SmartOepnv.Core;
using SmartOepnv.Core.Dropbox;

namespace SmartOepnv.AppShared.Views;

public partial class SettingsView
{
    private bool managing;
    private async void CheckHealth(object sender,RoutedEventArgs e) => await RefreshUsage();
    private void ClearHealth()
    {
        HealthRows.Children.Clear();
        ManageTools.Visibility=Visibility.Collapsed;
    }

    private void AddHealth(string title,string text,int state)
    {
        var row=new DockPanel { Margin=new Thickness(0,4,0,4) };
        var color=state switch {0=>Brushes.SeaGreen,1=>Brushes.DarkOrange,2=>Brushes.IndianRed,_=>Brushes.Gray};
        row.Children.Add(new TextBlock { Text="●",Width=22,Foreground=color });
        row.Children.Add(new TextBlock { Text=title,FontWeight=FontWeights.SemiBold,Width=164 });
        row.Children.Add(new TextBlock { Text=text,TextWrapping=TextWrapping.Wrap });
        HealthRows.Children.Add(row);
    }

    private void DrawHealth(JsonElement report)
    {
        ClearHealth();
        double N(string key)=>report.GetProperty(key).GetDouble();
        int Level(double percent)=>percent>=95?2:percent>=80?1:0;
        AddHealth("Server","Erreichbar",0);
        AddHealth("CPU des Dienstes",$"{N("cpu"):F1} %",Level(N("cpu")));
        AddHealth("Arbeitsspeicher",$"{N("ram"):N0} von {N("ramLimit"):N0} MiB Dienstlimit",Level(100*N("ram")/N("ramLimit")));
        var disk=report.TryGetProperty("totalGb",out var total)
            ? $"{total.GetDouble()-N("freeGb"):N1} von {total.GetDouble():N1} GB belegt" : $"{N("disk"):F1} % belegt";
        AddHealth("Datenträger",disk+$" · {N("freeGb"):N1} GB frei"+(N("disk")>80?" · wenig Speicher":""),Level(N("disk")));
        AddHealth("TLS-Zertifikat","HTTPS-Verbindung erfolgreich geprüft",0);
        if (!report.TryGetProperty("maintenance",out var m))
        {
            AddHealth("Wartung","Serverversion unterstützt keine Wartungsdaten",3);
            return;
        }
        var blocked=m.GetProperty("blocked").EnumerateArray().Select(x=>x.GetString()!).ToHashSet();
        var tablets=m.GetProperty("tablets").EnumerateArray().Select(x=>x.GetString()!).ToHashSet();
        var count=report.GetProperty("clients").EnumerateArray().Count(x=>
            x.GetProperty("online").GetBoolean() && tablets.Contains(x.GetProperty("name").GetString()!) &&
            !blocked.Contains(x.GetProperty("name").GetString()!));
        AddHealth("Tablets",$"{count} von {tablets.Count} online · {tablets.Count(blocked.Contains)} gesperrt",
            tablets.Count==0?3:count==tablets.Count?0:1);
        var task=m.GetProperty("task").GetString();
        var failure=m.GetProperty("lastFailure").GetString();
        var last=m.GetProperty("lastSuccess");
        bool configured=m.GetProperty("backupConfigured").GetBoolean(),ready=m.GetProperty("backupReady").GetBoolean();
        var info=!configured?"Nicht eingerichtet":!ready?"Sicherungsspeicher fehlt":task!=null?task+" läuft":
            failure??(last.ValueKind==JsonValueKind.Null?"Noch keine geprüfte Sicherung":"Geprüft am "+Time(last));
        var old=last.ValueKind==JsonValueKind.Null || report.GetProperty("serverTime").GetDateTime()-last.GetDateTime()>TimeSpan.FromHours(26);
        AddHealth("Datensicherung",info,!configured?3:!ready||failure!=null?2:old||task!=null?1:0);
        if(m.TryGetProperty("lastRestore",out var restored) && restored.ValueKind==JsonValueKind.String)
            AddHealth("Wiederherstellung","Zuletzt erfolgreich am "+Time(restored),0);
        if(configured)AddHealth("Sicherungszeit",$"Täglich um {m.GetProperty("backupHour").GetInt32():00}:00 Uhr ({m.GetProperty("timeZone")})",3);
        int errors=m.GetProperty("recentErrors").GetInt32();
        AddHealth("Fehlerprotokoll",$"{errors} erfasste Dienstfehler in 24 Stunden",errors==0?0:2);
        var update=m.GetProperty("update").GetString()??"Unbekannt";
        AddHealth("Serverupdate",update,update.Contains("Fehler")?2:3);
        if(ManagedDevice.IsDropDownOpen)return;
        var selected=ManagedDevice.SelectedValue as string;
        ManagedDevice.ItemsSource=m.GetProperty("devices").EnumerateArray().Select(x=>{
            var name=x.GetProperty("name").GetString()!;
            return new {Name=name,Label=name+(blocked.Contains(name)?" (gesperrt)":"")};
        }).OrderBy(x=>x.Name).ToList();
        ManagedDevice.SelectedValue=selected;
        ManageTools.Visibility=AppServices.PlanerSession?.IsLoggedIn==true ? Visibility.Visible:Visibility.Collapsed;
    }

    private async void Manage(object sender,RoutedEventArgs e)
    {
        if (managing || AppServices.PlanerSession?.IsLoggedIn!=true || !AppServices.IsPlannerApp) return;
        var s=AppServices.Dropbox.Settings;
        if(!s.UseServer)return;
        var owner=Window.GetWindow(this);
        var op=(string)((Button)sender).Tag;
        string? value=null;
        string key=s.ServerKey;
        bool Confirm(string message)=>MessageBox.Show(owner,message,"Serververwaltung · "+s.FolderPath,
            MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes;
        managing=true;
        ManageTools.IsEnabled=false;
        try
        {
            ActionResult.Text="";
            if(op=="logs")
            {
                var log=await SyncTransport.ManageAsync(s.ServerUrl,key,op);
                var lines=log.EnumerateArray().Select(x=>Time(x.GetProperty("at"))+"  "+x.GetProperty("message")).ToArray();
                var box=new TextBox {Text=lines.Length==0?"Keine erfassten Fehler.":string.Join(Environment.NewLine,lines),
                    Margin=new Thickness(16),IsReadOnly=true,TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
                new Window {Owner=owner,Title="Fehlerprotokoll · letzte 30 Tage",Width=620,Height=380,
                    WindowStartupLocation=WindowStartupLocation.CenterOwner,Content=box}.ShowDialog();
                return;
            }
            if(op is "block" or "unblock")
            {
                value=ManagedDevice.SelectedValue as string;
                if(value==null) { ActionResult.Text="Bitte Gerät auswählen.";return; }
                if(!Confirm($"Zugang für {value} {(op=="block"?"sperren":"freigeben")}?"))return;
            }
            if(op is "restore" or "update")
            {
                var panel=new StackPanel {Margin=new Thickness(20)};
                var window=new Window {Owner=owner,Width=490,SizeToContent=SizeToContent.Height,Content=panel,
                    Title=op=="restore"?"Datenstand auswählen":"Update vormerken",WindowStartupLocation=WindowStartupLocation.CenterOwner};
                var password=new PasswordBox();
                var list=new ComboBox {DisplayMemberPath="Label",SelectedValuePath="Id"};
                if(op=="restore")
                {
                    var all=await SyncTransport.ManageAsync(s.ServerUrl,key,"list");
                    var items=all.EnumerateArray().Select(x=>new {Id=x.GetProperty("id").GetString(),
                        Label=x.GetProperty("created").GetDateTime().ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss")+
                            $" · {x.GetProperty("size").GetInt64()/1e6:N1} MB"}).ToList();
                    if(items.Count==0) {ActionResult.Text="Keine Sicherung verfügbar.";return;}
                    list.ItemsSource=items; list.SelectedIndex=0;
                    panel.Children.Add(list);
                }
                else
                {
                    panel.Children.Add(new TextBlock {TextWrapping=TextWrapping.Wrap,
                        Text="Verwaltungsschlüssel für "+new Uri(s.ServerUrl).Host+" eingeben. Das freigegebene Update betrifft alle Betriebe auf diesem Server."});
                    panel.Children.Add(password);
                }
                var ok=new Button {Content="Weiter",Margin=new Thickness(0,12,0,0)};
                ok.Click+=(_,_)=>window.DialogResult=true; panel.Children.Add(ok);
                if(window.ShowDialog()!=true)return;
                if(op=="restore")
                {
                    value=list.SelectedValue as string;
                    if(value==null || !Confirm($"Alle Betriebsdateien durch den Stand {list.Text} ersetzen? Auch aktuelle Zeiten und Aufträge werden zurückgesetzt. Alle Geräte und Schreibzugriffe vorher pausieren. Eine Rückfallkopie wird erstellt. Danach alle Anwendungen neu starten."))return;
                }
                else
                {
                    key=password.Password.Trim();password.Clear();
                    if(key.Length<32) {ActionResult.Text="Verwaltungsschlüssel fehlt.";return;}
                    if(!Confirm("Freigegebenes Serverupdate im nächsten Wartungsfenster für alle Betriebe vormerken?"))return;
                }
            }
            var active=AppServices.Dropbox.Settings;
            if(!active.UseServer || active.ServerUrl!=s.ServerUrl || active.ServerKey!=s.ServerKey || AppServices.PlanerSession?.IsLoggedIn!=true)return;
            await SyncTransport.ManageAsync(s.ServerUrl,key,op,value);
            ActionResult.Text=op switch {"block"=>"Zugang gesperrt.","unblock"=>"Zugang freigegeben.",
                "update"=>"Update vorgemerkt.","restore"=>"Wiederherstellung beauftragt. Status abwarten und anschließend neu starten.",
                _=>"Sicherung beauftragt. Status wird automatisch aktualisiert."};
            await RefreshUsage();
        }
        catch(Exception ex){ActionResult.Text="Wartungsauftrag prüfen. "+ex.Message;}
        finally {managing=false;ManageTools.IsEnabled=true;}
    }
}
