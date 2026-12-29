using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.Input;
using SmartOepnv.Core;
using SmartOepnv.Core.RoutePackage;
using SmartOepnv.Core.RoutePath;

namespace SmartOepnv.AppShared.ViewModels;

public partial class RoutePathEditorViewModel
{
    [RelayCommand]
    private async Task ImportLineRecordingAsync()
    {
        var route = SelectedRoute;
        var source = _draft;
        if (IsBusy || source == null || string.IsNullOrWhiteSpace(route))
        {
            StatusMessage = "Bitte zuerst eine Route öffnen.";
            return;
        }

        var client = AppServices.Dropbox;
        var settings = client.Settings;
        bool StillCurrent() => route == SelectedRoute && source == _draft &&
            settings.FolderPath == client.Settings.FolderPath && settings.UseServer == client.Settings.UseServer &&
            settings.ServerUrl == client.Settings.ServerUrl && settings.PairedServerFolder == client.Settings.PairedServerFolder;
        try
        {
            IsBusy = true;
            StatusMessage = "Suche Linienweg-Aufnahmen …";
            var files = (await client.ListAllFileNamesAsync())
                .Where(f => System.Text.RegularExpressions.Regex.IsMatch(f, @"^linienweg_[0-9]{13}_[a-zA-Z0-9_-]+\.json$"))
                .OrderByDescending(f => f).ToArray();
            if (!StillCurrent()) return;
            if (files.Length == 0) { StatusMessage = "Keine Linienweg-Aufnahmen im Betrieb."; return; }
            var list = new ListBox { Margin = new Thickness(14) };
            foreach (var file in files)
            {
                var parts = file.Split('_', 3);
                var time = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(parts[1])).LocalDateTime;
                var label = System.Text.RegularExpressions.Regex.Replace(parts[2], @"^r[0-9a-f]{20}_|_[0-9a-f]{8}\.json$", "");
                list.Items.Add($"Angelegt {time:dd.MM.yyyy HH:mm:ss}   {label.Replace('_', ' ')}");
            }
            list.SelectedIndex = 0;
            var button = new Button { Content = "Aufnahme prüfen", Margin = new Thickness(14), IsDefault = true };
            var box = new DockPanel();
            DockPanel.SetDock(button, Dock.Bottom);
            box.Children.Add(button);
            box.Children.Add(list);
            var dialog = new Window {
                Owner = Application.Current.MainWindow, Title = "Linienwege · " + route,
                Width = 680, Height = 410, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = box
            };
            button.Click += (_, _) => dialog.DialogResult = true;
            if (dialog.ShowDialog() != true || list.SelectedIndex < 0 || !StillCurrent())
            { StatusMessage = "Import abgebrochen."; return; }
            var json = await client.DownloadNamedFileAsync(files[list.SelectedIndex]);
            if (!StillCurrent()) return;
            using var doc = JsonDocument.Parse(json);
            var recording = doc.RootElement;
            var name = recording.GetProperty("route").GetString();
            if (recording.GetProperty("type").GetString() != "linienweg_v1" ||
                string.IsNullOrWhiteSpace(name) || !RouteDisplayHelper.RouteKeysMatchSameSchedule(route, name))
            {
                StatusMessage = $"Andere Fahrt – bitte zuerst diese Route öffnen: {name}";
                return;
            }
            var prepared = RecordedLinePath.Prepare(source, recording.GetProperty("points"));
            var stops = prepared.Nodes.Count(n => n.Type == RoutePathNodeType.STOP);
            var linked = prepared.Segments.SelectMany(s => new[] { s.FromNodeId, s.ToNodeId }).ToHashSet();
            var matches = prepared.Nodes.Count(n => n.Type == RoutePathNodeType.STOP && linked.Contains(n.Id));
            var received = recording.TryGetProperty("recordedAt", out var stamp) && stamp.TryGetInt64(out var ms)
                ? $"Aufgenommen am {DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime:dd.MM.yyyy HH:mm:ss}\n" : "";
            if (MessageBox.Show($"Route: {name}\n{received}{matches} von {stops} Haltestellen zugeordnet · {prepared.Segments.Count} Abschnitte\n\nBisherigen Fahrweg einschließlich Wegpunkten und Navi-Hinweisen im Entwurf ersetzen? Erst Speichern übernimmt die Änderung.",
                "Linienweg übernehmen", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes || !StillCurrent())
            { StatusMessage = "Fahrweg unverändert."; return; }
            PushUndoSnapshot();
            _draft = prepared;
            _selectedSegmentFrom = _selectedSegmentTo = null;
            _activeEditSegmentOrder = PickDefaultEditSegmentOrder();
            SelectedManeuverText = null;
            MarkDraftDirty();
            PushDraftToMap();
            StatusMessage = $"GPS-Spur geladen · {matches}/{stops} Haltestellen. Bitte prüfen und speichern.";
        }
        catch (Exception ex) { StatusMessage = "Aufnahme konnte nicht geladen werden – " + ex.Message; }
        finally { IsBusy = false; }
    }
}
