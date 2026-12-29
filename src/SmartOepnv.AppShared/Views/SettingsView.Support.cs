using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using SmartOepnv.Core;

namespace SmartOepnv.AppShared.Views;

public partial class SettingsView
{
    static readonly HttpClient SupportHttp=new(new HttpClientHandler {AllowAutoRedirect=false,UseCookies=false})
        {Timeout=TimeSpan.FromSeconds(18)};

    static async Task<JsonElement> SupportRequest(string url,string key,string action,object data)
    {
        if(!Uri.TryCreate(url.TrimEnd('/')+"/v1/support/"+action,UriKind.Absolute,out var uri) ||
           uri.Scheme!="https" || uri.UserInfo+uri.Query+uri.Fragment!="")
            throw new InvalidOperationException("Bitte die vollständige HTTPS-Betriebsadresse eingeben.");
        using var request=new HttpRequestMessage(HttpMethod.Post,uri){Content=JsonContent.Create(data)};
        if(key.Length>0) request.Headers.Authorization=new("Bearer",key);
        using var reply=await SupportHttp.SendAsync(request);
        if(!reply.IsSuccessStatusCode) throw new InvalidOperationException((int)reply.StatusCode switch {
            403=>"Keine Berechtigung oder Freigabe abgelaufen.",
            404 or 401=>"Betriebsadresse und Serverversion prüfen. Support benötigt das Serverupdate.",
            _=>"Serverantwort "+(int)reply.StatusCode});
        return action=="revoke" ? default : await reply.Content.ReadFromJsonAsync<JsonElement>();
    }
    void SupportStatus(object sender,RoutedEventArgs e)=>_=ManageSupport("status");
    void CreateSupport(object sender,RoutedEventArgs e)=>_=ManageSupport("create");
    void RevokeSupport(object sender,RoutedEventArgs e)=>_=ManageSupport("revoke");
    bool supportBusy;
    async Task ManageSupport(string action)
    {
        if(supportBusy || !IsLoaded || AppServices.PlanerSession?.IsLoggedIn!=true) return;
        var s=AppServices.Dropbox.Settings;
        SupportCode.Clear();
        SupportCode.Visibility=Visibility.Collapsed;
        SupportUrl.Text=s.UseServer?s.ServerUrl:"";
        if(!s.UseServer){SupportInfo.Text="Freigaben sind erst im Serverbetrieb verfügbar.";return;}
        var url=s.ServerUrl;
        var key=s.ServerKey;
        var minutes=new[]{30,120,1440,-1}[Math.Max(Duration.SelectedIndex,0)];
        if(action=="create" && MessageBox.Show(Window.GetWindow(this),
            $"Diagnose für {url} {(minutes<0?"dauerhaft bis zum Widerruf":minutes+" Minuten ab jetzt")} freigeben? Fehlerprotokoll: {(AllowLogs.IsChecked==true?"ja":"nein")}. Eine bestehende Freigabe wird ersetzt.",
            "Smart ÖPNV Support",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        supportBusy=true;
        try
        {
            var result=await SupportRequest(url,key,action,new {minutes,logs=AllowLogs.IsChecked==true});
            if(!IsLoaded || AppServices.Dropbox.Settings.ServerUrl!=url || AppServices.PlanerSession?.IsLoggedIn!=true)return;
            if(action=="create")
            {
                SupportCode.Text=result.GetProperty("code").GetString();
                SupportCode.Visibility=Visibility.Visible;
                SupportInfo.Text="Code einmalig innerhalb von 10 Minuten zusammen mit der Betriebsadresse an den Support geben. Nur hier sichtbar.";
            }
            else if(action=="revoke") SupportInfo.Text="Zugang und Einmalcode widerrufen.";
            else
            {
                var g=result.GetProperty("grant");
                var state="Kein Zugriff freigegeben.";
                if(g.ValueKind==JsonValueKind.Object)
                {
                    var end=g.GetProperty("until").GetDateTime();
                    state=(g.GetProperty("redeemBy").ValueKind==JsonValueKind.Null?"Aktiv":"Code noch offen")+
                      (end.Year==9999?" bis zum Widerruf":" bis "+end.ToLocalTime().ToString("g"))+
                      (g.GetProperty("logs").GetBoolean()?" · mit Fehlerprotokoll":" · nur Diagnose");
                }
                SupportInfo.Text=state+"\n\nLetzte Aktionen (UTC)\n"+string.Join("\n",result.GetProperty("history").EnumerateArray().Select(x=>x.GetString()));
            }
        }
        catch(Exception ex){SupportInfo.Text=ex.Message;}
        finally{supportBusy=false;}
    }

    void ConnectSupport(object sender,RoutedEventArgs e)
    {
        var panel=new StackPanel{Margin=new Thickness(24)};
        var dialog=new Window{Owner=Window.GetWindow(this),Title="Smart ÖPNV · Support",Content=panel,
            Width=690,Height=565,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        var url=new TextBox();
        var code=new PasswordBox();
        var report=new TextBox{IsReadOnly=true,TextWrapping=TextWrapping.Wrap,Height=195,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        var connect=new Button{Content="Einmalcode einlösen",Margin=new Thickness(0,12,8,12)};
        var logs=new Button{Content="Fehlerprotokoll",IsEnabled=false};
        var remember=new CheckBox{Content="Dauerfreigabe für dieses Windows-Konto verschlüsselt speichern"};
        var forget=new Button{Content="Lokal vergessen",Margin=new Thickness(8,0,0,0)};
        var buttons=new WrapPanel();
        buttons.Children.Add(connect);buttons.Children.Add(logs);
        panel.Children.Add(new TextBlock{Text="Betriebsadresse des Kunden (HTTPS inkl. Betriebspfad)"});
        panel.Children.Add(url);panel.Children.Add(new TextBlock{Text="Einmalcode",Margin=new Thickness(0,10,0,0)});
        buttons.Children.Add(forget);
        panel.Children.Add(code);panel.Children.Add(remember);panel.Children.Add(buttons);panel.Children.Add(report);
        report.Text="Bei gespeicherter Dauerfreigabe die gleiche Betriebsadresse eintragen und das Codefeld leer lassen.";
        string token="",address="";
        var home=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Smart-OEPNV","Support");
        string FileName()=>Path.Combine(home,Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url.Text.Trim().TrimEnd('/'))))+".bin");
        forget.Click+=(_,_)=>{
            try{
                if(File.Exists(FileName()))File.Delete(FileName());
                token="";url.IsEnabled=code.IsEnabled=remember.IsEnabled=true;logs.IsEnabled=false;
                connect.Content="Einmalcode einlösen";
                report.Text="Lokaler Zugang entfernt. Die Freigabe kann der Kunde widerrufen.";
            }catch(Exception){report.Text="Lokaler Zugang konnte nicht entfernt werden.";}
        };
        async Task Query(bool readLogs)
        {
            buttons.IsEnabled=false;
            try
            {
                if(token=="")
                {
                    address=url.Text.Trim().TrimEnd('/');
                    var file=FileName();
                    var entropy=Encoding.UTF8.GetBytes(address);
                    url.IsEnabled=code.IsEnabled=remember.IsEnabled=false;
                    JsonElement g;
                    if(code.Password.Length==0 && File.Exists(file))
                        g=JsonSerializer.Deserialize<JsonElement>(ProtectedData.Unprotect(File.ReadAllBytes(file),entropy,DataProtectionScope.CurrentUser));
                    else
                    {
                        if(code.Password.Trim().Length!=24)throw new InvalidOperationException("Bitte den 24-stelligen Einmalcode eingeben.");
                        g=await SupportRequest(address,"","redeem",new {code=code.Password.Trim().ToUpperInvariant()});
                        if(remember.IsChecked==true && g.GetProperty("until").GetDateTime().Year==9999)
                        {
                            Directory.CreateDirectory(home);
                            File.WriteAllBytes(file,ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(g),entropy,DataProtectionScope.CurrentUser));
                        }
                    }
                    token=g.GetProperty("token").GetString()!;
                    code.Clear();code.IsEnabled=url.IsEnabled=false;
                    logs.IsEnabled=g.GetProperty("logs").GetBoolean();
                    connect.Content="Diagnose aktualisieren";
                }
                var r=await SupportRequest(address,token,readLogs?"logs":"diagnose",new {});
                report.Text=readLogs ? "Fehlerprotokoll (UTC)\n"+string.Join("\n",r.EnumerateArray().Select(x=>x.GetProperty("at")+"  "+x.GetProperty("message"))) :
                    $"CPU   {r.GetProperty("cpu").GetDouble():N1} %\nRAM   {r.GetProperty("ram").GetDouble():N0} MiB\nFreier Speicher   {r.GetProperty("freeGb").GetDouble():N1} GB\nAktive Clients   {r.GetProperty("online")}\nFehler in 24 Stunden   {r.GetProperty("errors")}";
            }
            catch(Exception ex){report.Text=ex.Message;}
            finally{buttons.IsEnabled=true;if(token=="")url.IsEnabled=code.IsEnabled=remember.IsEnabled=true;}
        }
        connect.Click+=async (_,_)=>await Query(false);
        logs.Click+=async (_,_)=>await Query(true);
        dialog.ShowDialog();
    }
}
