using System.Windows;
using System.Windows.Threading;
using System.Text.Json;
using SmartOepnv.Core;
using SmartOepnv.Core.Dropbox;
using SmartOepnv.AppShared.ViewModels;
using System.Windows.Controls;

namespace SmartOepnv.AppShared.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        timer.Tick += async (_, _) => await RefreshUsage();
        Loaded += (_, _) => {
            if (!AppServices.IsInitialized) return;
            var settings = AppServices.Dropbox.Settings;
            UseServer.IsChecked = settings.UseServer;
            UseDropbox.IsChecked = !settings.UseServer;
            ServiceAddress.Text = settings.ServerUrl;
            ServiceKey.Clear();
            ShowProvider(settings);
            SupportArea.Visibility=AppServices.IsPlannerApp && Window.GetWindow(this) is not DropboxSetupWindow &&
                AppServices.PlanerSession?.IsLoggedIn==true ? Visibility.Visible : Visibility.Collapsed;
            if (Window.GetWindow(this) is DropboxSetupWindow)
            {
                if (AppServices.IsPlannerApp && !settings.UseServer)
                {
                    TenantPanel.IsExpanded=true;
                    if (settings.ServerUrl.Length>0 && settings.ServerKey.Length==0) UseServer.IsChecked=true;
                }
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded,new Action(()=>{
                    if (IsLoaded) SettingsScroll.ScrollToVerticalOffset(
                        Math.Max(0,ProviderTitle.TranslatePoint(new Point(),SettingsBody).Y-12));
                }));
            }
            if (AppServices.IsPlannerApp) RefreshPairBuses(this,EventArgs.Empty);
            if (Monitor.IsExpanded) {timer.Start(); _=RefreshUsage();}
        };
        Unloaded += (_, _) => { timer.Stop(); SupportCode.Clear(); };
    }

    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(10) };
    private bool updating;

    private void ShowProvider(DropboxSettings s)
    {
        ProviderLabels.Apply(s.UseServer);
        SupplementButton.Visibility=AppServices.IsPlannerApp && s.UseServer ? Visibility.Visible : Visibility.Collapsed;
        TenantPanel.Visibility = AppServices.IsPlannerApp && !s.UseServer ? Visibility.Visible : Visibility.Collapsed;
        TenantFolder.Text = "Aktiver Betriebsordner: " + s.FolderPath;
        PairPanel.Visibility = !AppServices.IsPlannerApp || s.UseServer ? Visibility.Visible : Visibility.Collapsed;
        InvitePanel.Visibility = AppServices.IsPlannerApp ? Visibility.Visible : Visibility.Collapsed;
        RedeemPanel.Visibility = AppServices.IsPlannerApp ? Visibility.Collapsed : Visibility.Visible;
        DropboxAccountPanel.IsEnabled = !s.UseServer;
        ActiveProvider.Text = s.UseServer ? "Aktiv · " + s.ServerUrl : "Aktiv · Dropbox";
        Monitor.Visibility = AppServices.IsPlannerApp ? Visibility.Visible : Visibility.Collapsed;
        ClearHealth();
        ActionResult.Text="";
        ManagedDevice.ItemsSource=null;
        Clients.ItemsSource = null;
        ResourceWarning.Text = "";
        UsageSummary.Text = s.UseServer ? "Messwerte werden beim Öffnen abgerufen." : "Im Dropbox-Modus liegen keine Servermesswerte vor.";
    }

    private System.Threading.CancellationTokenSource? transfer;

    private void OpenSupplement(object sender,RoutedEventArgs e)
    {
        if(!AppServices.IsPlannerApp || transfer!=null) return;
        var store=AppServices.DropboxSettingsStore;
        var saved=store.Load();
        if(!saved.UseServer || saved.ServerUrl.TrimEnd('/')!=ServiceAddress.Text.Trim().TrimEnd('/') ||
           ServiceKey.Password.Length!=0)
        {
            MessageBox.Show(Window.GetWindow(this),"Bitte zuerst die Serververbindung übernehmen.");
            return;
        }
        new DropboxSupplementWindow(store){Owner=Window.GetWindow(this)}.ShowDialog();
    }
    private async void InitializeTenant(object sender,RoutedEventArgs e) => await SetupTenant(false);
    private async void MigrateTenant(object sender,RoutedEventArgs e) => await SetupTenant(true);

    private async Task SetupTenant(bool migrate)
    {
        if (transfer != null || !AppServices.IsPlannerApp || UseServer.IsChecked != true) return;
        var store=AppServices.DropboxSettingsStore;
        var source=store.Load();
        var folder=DropboxConstants.NormalizeFolderPath(source.FolderPath).TrimEnd('/');
        var url=ServiceAddress.Text.Trim().TrimEnd('/');
        var admin=AdminKey.Password.Trim();
        if (admin.Length<32 || !Uri.TryCreate(url,UriKind.Absolute,out var uri) || uri.Scheme!="https" || uri.AbsolutePath!="/")
        {
            TenantProgress.Text="Gemeinsame HTTPS-Adresse ohne Betriebspfad und Verwaltungsschl\u00fcssel eingeben.";
            return;
        }
        if (source.UseServer || (migrate && !source.IsConnected))
        {
            TenantProgress.Text="Bitte zuerst Dropbox im richtigen Betrieb verbinden.";
            return;
        }
        if (DataContext is SettingsViewModel current && DropboxConstants.NormalizeFolderPath(current.FolderPath).TrimEnd('/')!=folder)
        {
            TenantProgress.Text="Bitte zuerst den Betriebsordner speichern.";
            return;
        }
        if (AppServices.PlanerSession?.IsLoggedIn == true)
        {
            TenantProgress.Text="Bitte den Arbeitsstand speichern und abmelden. Im Anmeldefenster unter Dropbox oder Server einrichten fortfahren, damit die aktive Sitzungssperre nicht kopiert wird.";
            return;
        }
        var owner=Window.GetWindow(this);
        var question=migrate
            ? "Den gesamten Dropbox-Ordner inklusive Personal- und Zeitdaten kopieren? Alle schreibenden Ger\u00e4te vorher pausieren. Die Quelle bleibt erhalten."
            : "Leeren Betrieb mit Planer-Dateien initialisieren oder vorhandenen Serverbetrieb verbinden? F\u00fcr einen Dropbox-Umzug stattdessen den Ordner kopieren.";
        if (MessageBox.Show(owner,$"{question}\n\nBetrieb: {folder}\nZiel: {url}","Server einrichten",
            MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
        using var cts=new System.Threading.CancellationTokenSource();
        transfer=cts;
        AdminKey.Clear();
        var api=AppServices.Dropbox;
        var message=new TextBlock {TextWrapping=TextWrapping.Wrap,Margin=new Thickness(16),Text="Vorbereitung ..."};
        var cancel=new Button {Content="Abbrechen",Margin=new Thickness(16)};
        cancel.Click+=(_,_)=>{ cts.Cancel(); cancel.IsEnabled=false; };
        var panel=new StackPanel();
        panel.Children.Add(message);
        panel.Children.Add(cancel);
        var progressWindow=new Window {Owner=owner,Title="Betrieb "+folder,Width=480,Content=panel,
            SizeToContent=SizeToContent.Height,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        progressWindow.Closing+=(_,args)=>{ if (transfer!=null) { args.Cancel=true; cts.Cancel(); } };
        DropboxApiClient.PreparedServer? prepared=null;
        var progress=new Progress<string>(text=>message.Text=text);
        progressWindow.ContentRendered+=async (_,_)=>{
            try
            {
                prepared=await api.PrepareServerAsync(url,admin,folder,migrate,progress,cts.Token);
            }
            catch (OperationCanceledException) { TenantProgress.Text="Abgebrochen oder Zeitlimit erreicht. Verbindung unver\u00e4ndert."; }
            catch (Exception ex) { TenantProgress.Text="Einrichtung fehlgeschlagen: "+ex.Message; }
            finally { transfer=null; progressWindow.Close(); }
        };
        progressWindow.ShowDialog();
        if (prepared==null || !IsLoaded || store!=AppServices.DropboxSettingsStore) return;
        var summary=prepared.Existing ? "Vorhandener Serverbetrieb gefunden. Es wurde nichts kopiert." :
            $"{prepared.Files} Dateien und {prepared.Directories} Unterordner gepr\u00fcft und bereitgestellt.";
        TenantProgress.Text=summary;
        if (MessageBox.Show(owner,$"{summary}\n\n{folder} jetzt mit dem Server verbinden? Bei Nein bleibt die bisherige Verbindung aktiv. Der Betrieb kann sp\u00e4ter mit Betrieb initialisieren verbunden werden.",
            "Einrichtung abgeschlossen",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes) return;
        ServiceAddress.Text=prepared.Url;
        ServiceKey.Password=prepared.Key;
        await ApplyProvider(true);
        if (store.Load().UseServer) ProviderResult.Text=summary+" "+ProviderResult.Text;
    }

    private void PairRoleChanged(object sender,SelectionChangedEventArgs e)
    {
        if (TerminalPanel != null)
            TerminalPanel.Visibility = PairRole.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        if (TabletModePanel != null)
            TabletModePanel.Visibility = PairRole.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PairModeChanged(object sender,SelectionChangedEventArgs e)
    {
        if (FixedBusPanel == null) return;
        FixedBusPanel.Visibility = PairBus.SelectedIndex==2 ? Visibility.Visible : Visibility.Collapsed;
        if (PairBus.SelectedIndex==2) RefreshPairBuses(sender,e);
    }

    private void RefreshPairBuses(object? sender,EventArgs e)
    {
        var old = (FixedBus.SelectedItem as ComboBoxItem)?.Tag as string;
        FixedBus.Items.Clear();
        var editor = AppServices.Routes.Editor;
        if (editor != null)
        foreach (var v in editor.RegisteredVehicles.Where(v=>!string.IsNullOrWhiteSpace(v.KomNumber)).OrderBy(v=>v.KomNumber))
        {
            var number = v.KomNumber.Trim();
            var item = new ComboBoxItem {Content=$"KOM {number} · {v.Name}",Tag=number};
            FixedBus.Items.Add(item);
            if (old == number) FixedBus.SelectedItem = item;
        }
        FixedBusInfo.Text = editor==null ? "Bitte zuerst die Betriebsdaten im Planer laden." :
            FixedBus.Items.Count==0 ? "Für diesen Betrieb ist kein Fahrzeug mit KOM-Nummer verfügbar. Bitte in der Fahrzeugverwaltung anlegen und speichern." :
            "Das Tablet übernimmt das gewählte Fahrzeug. Bei der Anmeldung entfällt die KOM-Eingabe.";
    }

    private object? BuildSetup(string role)
    {
        if (role != "tablet" || PairBus.SelectedIndex == 1) return null;
        if (PairBus.SelectedIndex < 0) throw new InvalidOperationException("Bitte KOM-Modus wählen.");
        string? kom = null;
        if (PairBus.SelectedIndex==2)
        {
            kom=(FixedBus.SelectedItem as ComboBoxItem)?.Tag as string;
            if (string.IsNullOrWhiteSpace(kom))
                throw new InvalidOperationException(FixedBus.Items.Count==0 ? FixedBusInfo.Text : "Bitte ein festes Fahrzeug auswählen.");
        }
        AppServices.FlushAllPendingEdits();
        var rows = AppServices.Routes.Editor?.RegisteredVehicles
            .Where(v=>!string.IsNullOrWhiteSpace(v.KomNumber))
            .Select(v=>new {v.Name,v.PhoneNumber,KomNumber=v.KomNumber.Trim(),v.OutsideProtocol,v.InsideProtocol,
                v.OutsideTransport,v.InsideTransport,v.ZblPhone,v.MainPhones,v.KomSettings}).ToArray();
        if (rows == null || rows.Length == 0)
            throw new InvalidOperationException("Bitte zuerst Fahrzeuge mit KOM-Nummern in der Fahrzeugverwaltung speichern.");
        var duplicate = rows.GroupBy(v=>v.KomNumber).FirstOrDefault(g=>g.Count()>1);
        if (duplicate != null) throw new InvalidOperationException("KOM mehrfach vergeben: " + duplicate.Key);
        var selected = rows.Where(v=>kom == null || v.KomNumber == kom).ToList();
        if (selected.Count == 0) throw new InvalidOperationException("Fahrzeug bitte neu auswählen.");
        foreach (var v in selected)
        {
            if (!v.KomNumber.All(char.IsAsciiDigit) || string.IsNullOrWhiteSpace(v.Name) ||
                string.IsNullOrWhiteSpace(v.PhoneNumber) || !v.PhoneNumber.Any(char.IsAsciiDigit) ||
                (v.Name+v.PhoneNumber).IndexOfAny([',','|']) >= 0 ||
                v.OutsideTransport is not ("usb" or "wlan") || v.InsideTransport is not ("usb" or "wlan") ||
                v.InsideProtocol is not ("DS009" or "DS003C" or "TFT_SWS" or "BUSTEC" or "ANNAX" or "GORBA" or "ALT" or "LAWO") ||
                v.OutsideProtocol is not ("DS021T" or "DS021 Testversion" or "DS021 Test 2" or "DS021 Test 3" or "DS021" or "DS021neu" or "FMA-S1" or "DS003a_Krefeld" or "DS003a_UESTRA" or "DS003" or "Zielnummer" or "IBIS-IP" or "Mobitec"))
                throw new InvalidOperationException($"KOM {v.KomNumber}: Name, Telefonnummer und beide Anzeigen in der Fahrzeugverwaltung prüfen.");
            if (!string.IsNullOrWhiteSpace(v.KomSettings))
            {
                using var settings = JsonDocument.Parse(v.KomSettings);
                if (settings.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException($"KOM {v.KomNumber}: Ungültige Einstellungen.");
            }
        }
        return new {variable=kom == null,kom,registeredVehicles=rows};
    }

    private async void PairDevice(object sender, RoutedEventArgs e)
    {
        var store = AppServices.DropboxSettingsStore;
        var s = store.Load();
        var url = ServiceAddress.Text.Trim().TrimEnd('/');
        ProviderResult.Text = "";
        IsEnabled = false;
        try
        {
            if (AppServices.IsPlannerApp)
            {
                if (!s.UseServer || url != s.ServerUrl || ServiceKey.Password.Length != 0)
                    throw new InvalidOperationException("Bitte zuerst die Serververbindung speichern.");
                var name = PairName.Text.Trim();
                if (name.Length == 0) throw new InvalidOperationException("Bitte einen Namen eingeben.");
                var role = PairRole.SelectedIndex switch {0=>"tablet",1=>"leitstelle",2=>"checkin",_=>throw new InvalidOperationException()};
                var terminal = role == "checkin" ? new {company=TerminalCompany.Text.Trim(),phone=TerminalPhone.Text.Trim()} : null;
                if (terminal != null && (terminal.company.Length == 0 || terminal.phone.Length < 4 || !terminal.phone.All(char.IsAsciiDigit)))
                    throw new InvalidOperationException("Bitte Unternehmer und Terminalnummer mit mindestens vier Ziffern angeben.");
                var setup = BuildSetup(role);
                var folder = DropboxConstants.NormalizeFolderPath(s.FolderPath).TrimEnd('/');
                var result = await SyncTransport.PairAsync(url,s.ServerKey,new {name,role,setup,folder,terminal});
                if (!result.TryGetProperty("setupVersion",out var version) || version.GetInt32()!=1)
                    throw new InvalidOperationException("Bitte zuerst den Server aktualisieren.");
                if (IsLoaded && store == AppServices.DropboxSettingsStore)
                    ShowInvitation(url,name + " / " + folder + (setup == null ? "" : " / " + (PairBus.SelectedItem as ComboBoxItem)?.Content)
                        + (setup != null && PairBus.SelectedIndex==2 ? " / " + (FixedBus.SelectedItem as ComboBoxItem)?.Content : ""),role,result);
            }
            else
            {
                var folder = DropboxConstants.NormalizeFolderPath(s.FolderPath).TrimEnd('/');
                var code = PairCode.Text.Trim();
                if (code.Length == 0) throw new InvalidOperationException("Bitte Einmalcode eingeben.");
                var result = await SyncTransport.PairAsync(url,null,new {code,role="leitstelle",folder,adoptFolder=true});
                var key = result.GetProperty("key").GetString();
                if (key == null || key.Length < 32 || result.GetProperty("role").GetString() != "leitstelle" ||
                    result.GetProperty("folder").GetString() is not string target || !target.StartsWith('/') || target.Length < 2 ||
                    target.Split('/').Any(part => part is "." or ".."))
                    throw new InvalidOperationException("Serverantwort passt nicht zur Leitstelle.");
                s = store.Load();
                if (!s.UseServer || s.PreviousDropboxFolder == null) s.PreviousDropboxFolder = s.FolderPath;
                s.PairedServerFolder = target;
                s.FolderPath = target;
                s.UseServer = true;
                s.ServerUrl = url;
                s.ServerKey = key;
                store.Save(s);
                PairCode.Clear();
                ServiceKey.Clear();
                ShowProvider(s);
                if (DataContext is SettingsViewModel vm) vm.ReloadFromStore();
                ProviderResult.Text = "Leitstelle verbunden. Anwendung neu starten.";
            }
        }
        catch (Exception ex) { ProviderResult.Text = "Kopplung fehlgeschlagen: " + ex.Message; }
        finally { IsEnabled = true; }
    }

    private void ShowInvitation(string url,string name,string role,JsonElement result)
    {
        var code = result.GetProperty("code").GetString()!;
        var until = result.GetProperty("expires").GetDateTimeOffset().ToLocalTime();
        var payload = JsonSerializer.Serialize(new {service="smart-oepnv",url,role,code});
        using var generator = new QRCoder.QRCodeGenerator();
        using var data = generator.CreateQrCode(payload,QRCoder.QRCodeGenerator.ECCLevel.M);
        using var qr = new QRCoder.PngByteQRCode(data);
        using var stream = new System.IO.MemoryStream(qr.GetGraphic(8));
        var bitmap = new System.Windows.Media.Imaging.BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        var panel = new StackPanel {Margin = new Thickness(22)};
        panel.Children.Add(new TextBlock {Text = (role == "tablet" ? "Tablet" : role == "checkin" ? "Zeitwirtschaft" : "Leitstelle") + " / " + name,
            FontSize = 18, TextWrapping = TextWrapping.Wrap});
        panel.Children.Add(new TextBox {Text=url,IsReadOnly=true});
        panel.Children.Add(new Image {Source=bitmap,Width=280,Height=280,Margin=new Thickness(0,12,0,0)});
        panel.Children.Add(new TextBox {Text=code.Insert(8,"-").Insert(4,"-"),IsReadOnly=true,
            FontSize=26,TextAlignment=TextAlignment.Center,FontFamily=new System.Windows.Media.FontFamily("Consolas")});
        panel.Children.Add(new TextBlock {Text=$"Einmal g\u00fcltig bis {until:HH:mm:ss} Uhr",Margin=new Thickness(0,10,0,0)});
        new Window {Owner=Window.GetWindow(this),Title="Kopplung",Content=panel,Width=420,
            SizeToContent=SizeToContent.Height,WindowStartupLocation=WindowStartupLocation.CenterOwner}.ShowDialog();
    }

    private async void CheckServer(object sender, RoutedEventArgs e) => await ApplyProvider(false);
    private async void SaveProvider(object sender, RoutedEventArgs e) => await ApplyProvider(true);

    private async Task ApplyProvider(bool save)
    {
        var store = AppServices.DropboxSettingsStore;
        var s = store.Load();
        var use = UseServer.IsChecked == true;
        if (save && !use && !s.UseServer) { ProviderResult.Text = "Dropbox ist bereits ausgewählt."; return; }
        var url = ServiceAddress.Text.Trim().TrimEnd('/');
        var key = ServiceKey.Password.Trim();
        if (key.Length == 0 && url == s.ServerUrl) key = s.ServerKey;
        try
        {
            if (use)
            {
                ProviderResult.Text = "Verbindung wird geprüft …";
                var status = await SyncTransport.QueryAsync(url, key, false);
                if (status.GetProperty("service").GetString() != "smart-oepnv" ||
                    status.GetProperty("version").GetInt32() != 1 ||
                    status.GetProperty("role").GetString() != (AppServices.IsPlannerApp ? "planer" : "leitstelle"))
                    throw new InvalidOperationException("Serverversion oder Geräterolle passt nicht.");
                if (!string.Equals(status.GetProperty("folder").GetString(), DropboxConstants.NormalizeFolderPath(url == s.ServerUrl ? s.PairedServerFolder ?? s.FolderPath : s.FolderPath).TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Betriebsordner stimmt nicht mit dem Server überein.");
                if (!IsLoaded || store != AppServices.DropboxSettingsStore || url != ServiceAddress.Text.Trim().TrimEnd('/') || UseServer.IsChecked != true) return;
                ProviderResult.Text = "Server, Betriebsordner und Rolle geprüft.";
                s = store.Load();
                if (url != s.ServerUrl) s.PairedServerFolder = null;
                if (s.PairedServerFolder != null) {
                    if (!s.UseServer) s.PreviousDropboxFolder = s.FolderPath;
                    s.FolderPath = s.PairedServerFolder;
                }
                s.ServerUrl = url;
                s.ServerKey = key;
            }
            if (!save) return;
            if (!use && s.PreviousDropboxFolder != null) s.FolderPath = s.PreviousDropboxFolder;
            s.UseServer = use;
            store.Save(s);
            ServiceKey.Clear();
            ShowProvider(s);
            if (DataContext is SettingsViewModel vm) vm.ReloadFromStore();
            ProviderResult.Text = "Gespeichert. Anwendung für alle laufenden Verbindungen neu starten.";
            if (Monitor.IsExpanded) await RefreshUsage();
        }
        catch (Exception ex) { ProviderResult.Text = "Verbindungsprüfung fehlgeschlagen: " + ex.Message; }
    }

    private async void StartMonitor(object sender, RoutedEventArgs e)
    {
        timer.Start();
        await RefreshUsage();
    }
    private void StopMonitor(object sender, RoutedEventArgs e) => timer.Stop();

    private static string Time(JsonElement value) => value.ValueKind == JsonValueKind.Null
        ? "–" : value.GetDateTime().ToLocalTime().ToString("dd.MM. HH:mm:ss");

    private async Task RefreshUsage()
    {
        if (updating || !AppServices.IsPlannerApp || !IsLoaded) return;
        var s = AppServices.Dropbox.Settings;
        if (!s.UseServer) return;
        updating = true;
        try
        {
            var report = await SyncTransport.QueryAsync(s.ServerUrl,s.ServerKey,true);
            if(!IsLoaded || !Monitor.IsExpanded)return;
            var active = AppServices.Dropbox.Settings;
            if (!active.UseServer || active.ServerUrl != s.ServerUrl || active.ServerKey != s.ServerKey) return;
            double N(string name) => report.GetProperty(name).GetDouble();
            var clients = report.GetProperty("clients").EnumerateArray().Select(x => new {
                Gerät = x.GetProperty("name").GetString(), Rolle = x.GetProperty("role").GetString(),
                Status = x.GetProperty("online").GetBoolean() ? "Online" : "Offline",
                Version = x.GetProperty("version").GetString(), Kontakt = Time(x.GetProperty("last")),
                GPS = Time(x.GetProperty("gps")), Anfragen = x.GetProperty("requests").GetInt64(),
                MB = Math.Round(x.GetProperty("bytes").GetDouble()/1e6,2)
            }).ToArray();
            var blocked=report.TryGetProperty("maintenance",out var maintenance)
                ? maintenance.GetProperty("blocked").EnumerateArray().Select(x=>x.GetString()).ToHashSet()
                : new HashSet<string?>();
            Clients.ItemsSource = clients.Select(x=>new {
                x.Ger\u00e4t,x.Rolle,Status=blocked.Contains(x.Ger\u00e4t)?"Gesperrt":x.Status,
                x.Version,x.Kontakt,x.GPS,x.Anfragen,x.MB
            }).ToArray();
            ResourceWarning.Text="";
            DrawHealth(report);
            UsageSummary.Text = $"Stand {Time(report.GetProperty("serverTime"))}   |   {report.GetProperty("period")}   |   {N("bytes")/1e9:F3} GB   |   Hochrechnung {N("estimate")/1e9:F3} GB";
        }
        catch (Exception ex) {
            if (!IsLoaded || AppServices.Dropbox.Settings.ServerUrl!=s.ServerUrl) return;
            ClearHealth();
            AddHealth("Server","Abruf fehlgeschlagen",2);
            ResourceWarning.Text=ex.Message;
            UsageSummary.Text="Keine aktuellen Messwerte";
            Clients.ItemsSource=null;
        }
        finally { updating = false; }
    }
}
