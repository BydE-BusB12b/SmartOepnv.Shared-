using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SmartOepnv.AppShared.Helpers;
using SmartOepnv.AppShared.Views;
using SmartOepnv.Core;
using SmartOepnv.Core.Dropbox;
using SmartOepnv.Core.RoutePackage;

namespace SmartOepnv.AppShared.ViewModels;

public enum VehicleManagementButtonState
{
    Idle,
    Success
}

public sealed record DispoRowColorOption(string Hex, string Label);

public partial class VehicleManagementViewModel : ObservableObject, IEditorAreaViewModel
{
    private const int SuccessFeedbackMs = 5000;

    private readonly EditorAreaSyncState _sync = new();
    private string? _loadedFingerprint;
    private CancellationTokenSource? _saveFeedbackCts;
    private CancellationTokenSource? _deleteFeedbackCts;

    public static IReadOnlyList<DispoRowColorOption> DispoRowColorOptions { get; } =
    [
        new(string.Empty, "Standard"),
        new("#FFF9C4", "Gelb (Test)"),
        new("#FFCDD2", "Rosa (Test)"),
        new("#ECEFF1", "Grau"),
        new("#C8E6C9", "Hellgrün"),
        new("#BBDEFB", "Hellblau")
    ];

    [ObservableProperty] private string statusMessage = "Bitte zuerst ein Route-Paket importieren.";
    [ObservableProperty] private RegisteredVehicleItem? selectedVehicle;
    [ObservableProperty] private VehicleManagementButtonState saveButtonState = VehicleManagementButtonState.Idle;
    [ObservableProperty] private VehicleManagementButtonState deleteButtonState = VehicleManagementButtonState.Idle;

    public IReadOnlyList<DispoRowColorOption> RowColorOptions => DispoRowColorOptions;

    public List<string> KomTemplates => new RemoteDeviceSettingsTemplateStore().Load().Templates.Select(t => t.Name).ToList();

    [RelayCommand]
    private void ApplyKomTemplate(string? name)
    {
        if (SelectedVehicle is null || string.IsNullOrEmpty(name)) return;
        var template = new RemoteDeviceSettingsTemplateStore().Load().Templates.FirstOrDefault(t => t.Name == name);
        if (template is null) return;
        template.Settings.SevTftApiToken = null;
        using var doc = JsonDocument.Parse(RemoteDeviceSettingsService.BuildPayloadJson(0, template.Settings));
        SelectedVehicle.KomSettings = doc.RootElement.GetProperty("settings").GetRawText();
        StatusMessage = $"Vorlage {name} übernommen (ohne API-Token). Anzeigeauswahl am Fahrzeug hat Vorrang.";
    }

    public bool ShowRemoteSettingsSend => AppServices.IsPlannerApp;

    public ObservableCollection<RegisteredVehicleItem> Vehicles { get; } = [];

    public MaengelkartePlannerViewModel Maengelkarte { get; } = new();

    public VehicleManagementViewModel()
    {
        if (AppServices.IsInitialized)
        {
            AppServices.RegisterFlushBeforeExport(CommitChangesIfDirty);
        }
    }

    public bool HasPendingChanges => _sync.HasPendingChanges;

    public void RefreshFromEditorIfNeeded()
    {
        if (!_sync.ShouldRefresh(Vehicles.Count > 0))
        {
            return;
        }

        RefreshFromEditorCore();
    }

    public void RefreshFromEditor() => RefreshFromEditorCore();

    private void RefreshFromEditorCore()
    {
        Vehicles.Clear();
        SelectedVehicle = null;

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            StatusMessage = "Kein Route-Paket geladen – bitte unter Übersicht importieren.";
            return;
        }

        foreach (var vehicle in editor.RegisteredVehicles)
        {
            Vehicles.Add(Clone(vehicle));
        }

        SelectedVehicle = Vehicles.FirstOrDefault();
        Maengelkarte.RefreshVehicleFilterOptions();
        var redirectCount = editor.RegisteredVehiclePhoneRedirects.Count;
        StatusMessage =
            $"{Vehicles.Count} Fahrzeuge – lokal bearbeiten; Dropbox-Upload erst beim Abmelden oder „Planer-Arbeitsstand speichern“.";
        _sync.AfterRefresh();
        _loadedFingerprint = ComputeFingerprint();
    }

    public void CommitChangesIfDirty()
    {
        var fingerprint = ComputeFingerprint();
        if (!_sync.ShouldCommit(fingerprint, _loadedFingerprint))
        {
            return;
        }

        CommitChanges(showSuccessFeedback: false);
    }

    /// <summary>Wählt das Fahrzeug mit passender Telefonnummer (nur Ziffern). Keine Aktion, wenn keine Übereinstimmung.</summary>
    public void TrySelectVehicleByNormalizedPhone(string? phoneNormalizedDigitsOnly)
    {
        var key = RegisteredVehiclesEditor.NormalizePhoneKey(phoneNormalizedDigitsOnly);
        if (key.Length == 0)
        {
            return;
        }

        var match = Vehicles.FirstOrDefault(
            v => RegisteredVehiclesEditor.NormalizePhoneKey(v.PhoneNumber) == key);
        if (match is not null)
        {
            SelectedVehicle = match;
        }
    }

    public void CommitChanges(bool showSuccessFeedback = true)
    {
        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            return;
        }

        var profiles = Vehicles.Where(v => !string.IsNullOrWhiteSpace(v.KomNumber)).ToList();
        if (profiles.Any(v => !System.Text.RegularExpressions.Regex.IsMatch(v.KomNumber, "^[0-9]+$") ||
            string.IsNullOrWhiteSpace(v.Name) || string.IsNullOrWhiteSpace(v.PhoneNumber) ||
            string.IsNullOrEmpty(v.InsideProtocol) || string.IsNullOrEmpty(v.OutsideProtocol) ||
            string.IsNullOrEmpty(v.InsideTransport) || string.IsNullOrEmpty(v.OutsideTransport) ||
            v.Name.Contains('|') || v.Name.Contains(',')) ||
            profiles.GroupBy(v => v.KomNumber).Any(g => g.Count() > 1))
        {
            StatusMessage = "Bitte eindeutige numerische KOM-Nummer, Name ohne Komma oder |, Telefon und beide Anzeigen samt Verbindung prüfen.";
            return;
        }

        var savedSelectionKey = BuildVehicleSelectionKey(SelectedVehicle);

        var redirects = editor.RegisteredVehiclePhoneRedirects.ToList();
        foreach (var vehicle in Vehicles)
        {
            var baseline = string.IsNullOrWhiteSpace(vehicle.LoadedPhoneNumber)
                ? vehicle.PhoneNumber
                : vehicle.LoadedPhoneNumber;
            RegisteredVehiclesEditor.TryAppendPhoneRedirect(
                redirects,
                baseline,
                vehicle.PhoneNumber);
            vehicle.LoadedPhoneNumber = vehicle.PhoneNumber;
            vehicle.NotifyDisplayLabelChanged();
        }

        editor.ReplaceRegisteredVehicles(Vehicles.Select(CloneForSave).ToList());
        editor.ReplaceRegisteredVehiclePhoneRedirects(redirects);
        AppServices.Routes.ApplyEditorChanges("fahrzeugverwaltung", rebuildEmbeddedMedia: false);
        AppServices.PlannerLocal?.PersistFromEditor(editor);
        Maengelkarte.RefreshVehicleFilterOptions();

        SelectedVehicle = FindVehicleBySelectionKey(savedSelectionKey) ?? Vehicles.FirstOrDefault();

        StatusMessage =
            $"{Vehicles.Count} Fahrzeuge lokal gespeichert – Dropbox-Upload erst beim Abmelden oder „Planer-Arbeitsstand speichern“.";
        _sync.AfterCommit();
        _loadedFingerprint = ComputeFingerprint();

        if (showSuccessFeedback)
        {
            _ = ShowSaveSuccessFeedbackAsync();
        }
    }

    [RelayCommand]
    private async Task ConfigureTabletAsync()
    {
        if (!ShowRemoteSettingsSend || !AppServices.Dropbox.Settings.IsConnected)
        {
            StatusMessage = "Bitte Dropbox im Planer verbinden.";
            return;
        }
        var id = new System.Windows.Controls.TextBox { MaxLength = 12 };
        var mode = new System.Windows.Controls.ComboBox
        {
            ItemsSource = new[] { "Variabler KOM aktiv", "Variabler KOM aus" },
            SelectedIndex = 0
        };
        var buses = Vehicles.Where(v => !string.IsNullOrWhiteSpace(v.KomNumber)).ToList();
        var bus = new System.Windows.Controls.ComboBox
        {
            ItemsSource = new[] { "Keine Zuweisung" }.Concat(buses.Select(v => $"{v.KomNumber} – {v.Name}")).ToList(),
            SelectedIndex = 0
        };
        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(18) };
        var window = new Window { Title = "Tablet steuern", Owner = Application.Current.MainWindow,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Width = 480,
            SizeToContent = SizeToContent.Height, Content = panel };
        void Hint(string text) => panel.Children.Add(new System.Windows.Controls.TextBlock {
            Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 4) });
        Hint("Tablet-ID aus Administration (12 Zeichen)");
        panel.Children.Add(id);
        Hint("KOM-Abfrage bei jeder neuen Anmeldung");
        panel.Children.Add(mode);
        Hint("Fahrzeug jetzt zuweisen");
        panel.Children.Add(bus);
        Hint("Aktiv – nach Abmeldung erneut eingeben. Pausen behalten den KOM. Aus – feste Zuweisung, ohne Auswahl gelten wieder die ursprünglichen Tablet-Einstellungen.");
        var send = new System.Windows.Controls.Button { Content = "An Tablet senden", Margin = new Thickness(0, 14, 0, 0) };
        panel.Children.Add(send);
        send.Click += (_, _) => window.DialogResult = true;
        if (window.ShowDialog() != true) return;
        var tablet = id.Text.Trim().ToLowerInvariant();
        if (!System.Text.RegularExpressions.Regex.IsMatch(tablet, "^[a-f0-9]{12}$"))
        {
            StatusMessage = "Ungültige Tablet-ID. Bitte 12 Zeichen aus der Administration übernehmen.";
            return;
        }
        var v = bus.SelectedIndex > 0 ? buses[bus.SelectedIndex - 1] : null;
        if (v != null && (!System.Text.RegularExpressions.Regex.IsMatch(v.KomNumber, "^[0-9]+$") ||
            buses.Count(x => x.KomNumber == v.KomNumber) != 1 || string.IsNullOrWhiteSpace(v.Name) ||
            v.Name.IndexOfAny(new[] { ',', '|' }) >= 0 || !v.PhoneNumber.Any(char.IsDigit) ||
            string.IsNullOrWhiteSpace(v.OutsideProtocol) || string.IsNullOrWhiteSpace(v.InsideProtocol) ||
            string.IsNullOrWhiteSpace(v.OutsideTransport) || string.IsNullOrWhiteSpace(v.InsideTransport)))
        {
            StatusMessage = "Fahrzeugprofil unvollständig oder KOM nicht eindeutig.";
            return;
        }
        var payload = JsonSerializer.Serialize(new {
            tablet, command = Guid.NewGuid().ToString("N"), variable = mode.SelectedIndex == 0,
            vehicle = v == null ? null : new { v.Name, v.PhoneNumber, v.KomNumber, v.OutsideProtocol,
                v.InsideProtocol, v.OutsideTransport, v.InsideTransport, v.ZblPhone, v.MainPhones, v.KomSettings }
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        try
        {
            await AppServices.Dropbox.UploadNamedFileAsync($"tablet_kom_{tablet}.json", payload, default);
            StatusMessage = $"Auftrag für Tablet {tablet} in Dropbox bereitgestellt. Übernahme beim nächsten Abruf.";
        }
        catch (Exception ex) { StatusMessage = $"Tablet-Auftrag fehlgeschlagen: {ex.Message}"; }
    }

    [RelayCommand]
    private async Task SendRemoteSettingsAsync()
    {
        if (!ShowRemoteSettingsSend)
        {
            return;
        }

        if (!AppServices.Dropbox.Settings.IsConnected)
        {
            StatusMessage = "Dropbox nicht verbunden – bitte Einstellungen öffnen.";
            return;
        }

        var vehicles = Vehicles
            .Where(v => !string.IsNullOrWhiteSpace(v.PhoneNumber))
            .Select(v => new RegisteredVehicleInfo
            {
                Name = string.IsNullOrWhiteSpace(v.Name) ? v.PhoneNumber.Trim() : v.Name.Trim(),
                PhoneNumber = v.PhoneNumber.Trim()
            })
            .ToList();

        var picker = new RemoteSettingsSendDialog(vehicles, SelectedVehicle?.PhoneNumber)
        {
            Owner = Application.Current?.MainWindow
        };
        if (picker.ShowDialog() != true ||
            string.IsNullOrWhiteSpace(picker.SelectedPhoneNumber) ||
            picker.Settings is null)
        {
            return;
        }

        var vehicleName = picker.SelectedVehicleName ?? picker.SelectedPhoneNumber;
        var vehiclePhone = picker.SelectedPhoneNumber;
        var settings = picker.Settings;
        StatusMessage = $"Einstellungen werden an {vehicleName} gesendet…";
        try
        {
            await RemoteDeviceSettingsService
                .UploadAsync(AppServices.Dropbox, vehiclePhone, settings)
                .ConfigureAwait(true);
            var fileName = RemoteDeviceSettingsService.BuildFileName(vehiclePhone);
            StatusMessage = $"Einstellungen an {vehicleName} gesendet ({fileName}).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Einstellungen senden fehlgeschlagen: {ex.Message}";
        }
    }

    [RelayCommand]
    private void AddVehicle()
    {
        if (AppServices.Routes.Editor is null)
        {
            StatusMessage = "Kein Route-Paket geladen.";
            return;
        }

        var item = new RegisteredVehicleItem
        {
            Name = "Neues Fahrzeug",
            PhoneNumber = string.Empty,
            LoadedPhoneNumber = string.Empty
        };
        Vehicles.Add(item);
        SelectedVehicle = item;
        _sync.MarkDirty();
        StatusMessage = "Neues Fahrzeug – Name und Telefonnummer ergänzen, dann speichern.";
    }

    [RelayCommand]
    private void RemoveVehicle()
    {
        if (SelectedVehicle is null)
        {
            StatusMessage = "Bitte zuerst ein Fahrzeug auswählen.";
            return;
        }

        if (AppServices.PlannerLocal is not null)
        {
            AppServices.PlannerLocal.RecordVehicleDeleted(SelectedVehicle);
        }

        var idx = Vehicles.IndexOf(SelectedVehicle);
        Vehicles.Remove(SelectedVehicle);
        SelectedVehicle = Vehicles.Count == 0
            ? null
            : Vehicles[Math.Clamp(idx, 0, Vehicles.Count - 1)];
        _sync.MarkDirty();
        StatusMessage = "Fahrzeug entfernt – „Speichern“ nicht vergessen.";

        _ = ShowDeleteSuccessFeedbackAsync();
    }

    [RelayCommand]
    private void SaveChanges()
    {
        StatusMessage = "Speichern…";
        UiDispatch.RunAfterPaint(() => CommitChanges());
    }

    private static string? BuildVehicleSelectionKey(RegisteredVehicleItem? vehicle)
    {
        if (vehicle is null)
        {
            return null;
        }

        var phone = RegisteredVehiclesEditor.NormalizePhoneKey(vehicle.PhoneNumber);
        if (phone.Length > 0)
        {
            return $"phone:{phone}";
        }

        var name = vehicle.Name?.Trim() ?? string.Empty;
        return name.Length > 0 ? $"name:{name}" : null;
    }

    private RegisteredVehicleItem? FindVehicleBySelectionKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        if (key.StartsWith("phone:", StringComparison.Ordinal))
        {
            var phone = key["phone:".Length..];
            return Vehicles.FirstOrDefault(
                v => RegisteredVehiclesEditor.NormalizePhoneKey(v.PhoneNumber) == phone);
        }

        if (key.StartsWith("name:", StringComparison.Ordinal))
        {
            var name = key["name:".Length..];
            return Vehicles.FirstOrDefault(
                v => string.Equals(v.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }

    private async Task ShowSaveSuccessFeedbackAsync()
    {
        _saveFeedbackCts?.Cancel();
        _saveFeedbackCts?.Dispose();
        _saveFeedbackCts = new CancellationTokenSource();
        var token = _saveFeedbackCts.Token;

        SaveButtonState = VehicleManagementButtonState.Success;
        try
        {
            await Task.Delay(SuccessFeedbackMs, token).ConfigureAwait(true);
            SaveButtonState = VehicleManagementButtonState.Idle;
        }
        catch (TaskCanceledException)
        {
            // neuer Klick hat Feedback zurückgesetzt
        }
    }

    private async Task ShowDeleteSuccessFeedbackAsync()
    {
        _deleteFeedbackCts?.Cancel();
        _deleteFeedbackCts?.Dispose();
        _deleteFeedbackCts = new CancellationTokenSource();
        var token = _deleteFeedbackCts.Token;

        DeleteButtonState = VehicleManagementButtonState.Success;
        try
        {
            await Task.Delay(SuccessFeedbackMs, token).ConfigureAwait(true);
            DeleteButtonState = VehicleManagementButtonState.Idle;
        }
        catch (TaskCanceledException)
        {
            // neuer Klick hat Feedback zurückgesetzt
        }
    }

    private string ComputeFingerprint() =>
        JsonSerializer.Serialize(Vehicles.Select(v => new
        {
            v.Name,
            v.PhoneNumber,
            v.PersonnelNumber,
            v.Password,
            v.LicenseExpiry,
            v.FqnExpiry,
            v.DriverCardExpiry,
            v.LoginAsMainDevice,
            v.KomNumber,
            
v.OutsideProtocol,
            
v.InsideProtocol,
            
v.OutsideTransport,
            
v.InsideTransport,
            v.ZblPhone,
            
v.MainPhones,
            
v.KomSettings,
            v.PlannerDetails
        }));

    private static RegisteredVehicleItem Clone(RegisteredVehicleItem v)
    {
        var item = CloneCore(v);
        item.LoadedPhoneNumber = string.IsNullOrWhiteSpace(v.LoadedPhoneNumber)
            ? v.PhoneNumber
            : v.LoadedPhoneNumber;
        return item;
    }

    private static RegisteredVehicleItem CloneForSave(RegisteredVehicleItem v)
    {
        var item = CloneCore(v);
        item.LoadedPhoneNumber = v.PhoneNumber;
        return item;
    }

    private static RegisteredVehicleItem CloneCore(RegisteredVehicleItem v) => new()
    {
        Name = v.Name,
        PhoneNumber = v.PhoneNumber,
        PersonnelNumber = v.PersonnelNumber,
        Password = v.Password,
        LicenseExpiry = v.LicenseExpiry,
        FqnExpiry = v.FqnExpiry,
        DriverCardExpiry = v.DriverCardExpiry,
        LoginAsMainDevice = v.LoginAsMainDevice,
        KomNumber = v.KomNumber,
        
OutsideProtocol = v.OutsideProtocol,
        
InsideProtocol = v.InsideProtocol,
        
OutsideTransport = v.OutsideTransport,
        
InsideTransport = v.InsideTransport,
        ZblPhone = v.ZblPhone,
        
MainPhones = v.MainPhones,
        
KomSettings = v.KomSettings,
        PlannerDetails = v.PlannerDetails?.Clone() ?? new RegisteredVehiclePlannerDetails()
    };
}
