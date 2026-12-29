using System.Windows;
using SmartOepnv.Core;
using SmartOepnv.Core.Dropbox;

namespace SmartOepnv.AppShared.Views;

public partial class DropboxSupplementWindow : Window
{
    private readonly DropboxSettingsStore store;
    private DropboxSupplement? preview;
    private CancellationTokenSource? running;

    public DropboxSupplementWindow(DropboxSettingsStore store)
    {
        InitializeComponent();
        this.store=store;
        var settings=store.Load();
        SourceInfo.Text=$"Dropbox {settings.FolderPath}  →  {settings.ServerUrl}";
        ContentRendered+=Scan;
        Closing+=(_,e)=>{if(running!=null){e.Cancel=true;running.Cancel();}};
    }

    private void Exit(object sender,RoutedEventArgs e)=>Close();

    private async void Scan(object? sender,EventArgs e)
    {
        if(running!=null) return;
        preview=null;
        Files.ItemsSource=null;
        Summary.Text="Dropbox und Server werden verglichen …";
        await Run(async (progress,ct)=>{
            var candidate=new DropboxSupplement(store);
            await candidate.Scan(progress,ct);
            if(store!=AppServices.DropboxSettingsStore) throw new InvalidOperationException("Betrieb gewechselt.");
            preview=candidate;
            var rows=candidate.Rows.OrderByDescending(r=>r.CanApply).ThenByDescending(r=>r.Note.StartsWith("Konflikt")).ToArray();
            Files.ItemsSource=rows;
            Summary.Text=$"{rows.Count(r=>r.CanApply)} übernehmbar · {rows.Count(r=>r.Note.StartsWith("Konflikt"))} Konflikte · {rows.Length} Dateien geprüft";
            Status.Text=candidate.Baseline==null ? "Keine passende Umzugssicherung. Abweichende Einträge mit gleicher Kennung bleiben geschützt." :
                "Vergleich mit Umzugssicherung "+System.IO.Path.GetFileName(candidate.Baseline);
        });
    }

    private async void Apply(object sender,RoutedEventArgs e)
    {
        var job=preview;
        if(job==null || running!=null) return;
        var count=job.Rows.Count(r=>r.CanApply && r.Selected);
        if(count==0 || Paused.IsChecked!=true)
        {
            Status.Text="Bitte Dateien auswählen und die Schreibpause bestätigen.";
            return;
        }
        if(store!=AppServices.DropboxSettingsStore || AppServices.PlanerSession?.IsLoggedIn==true)
        {
            Status.Text="Bitte abmelden und den Vergleich im Anmeldefenster unter „Dropbox oder Server einrichten“ wiederholen.";
            return;
        }
        if(MessageBox.Show(this,$"{count} Dateien für {job.Folder} auf dem Server ergänzen?\n\nVorher werden beide Dateistände lokal gesichert. Änderungen seit dem Vergleich werden übersprungen. Dropbox bleibt unverändert.",
            Title,MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
        preview=null;
        await Run(async (progress,ct)=>{
            await job.Apply(progress,ct);
            Status.Text="Abgleich abgeschlossen. Für weitere Nachträge neu vergleichen.";
        });
        foreach(var row in job.Rows) row.Selected=false;
        Files.Items.Refresh();
        Summary.Text=$"{job.Rows.Count(r=>r.Note=="Übernommen und geprüft")} von {count} ausgewählten Dateien übernommen und geprüft.";
        if(job.Backup!=null) Status.Text+="\nSicherungsordner: "+job.Backup;
    }

    private async Task Run(Func<IProgress<string>,CancellationToken,Task> action)
    {
        using var cts=new CancellationTokenSource();
        running=cts;
        Paused.IsChecked=false;
        Paused.IsEnabled=Files.IsEnabled=Compare.IsEnabled=ApplyButton.IsEnabled=false;
        ExitButton.Content="Abbrechen";
        Status.Text="Verbindung wird geprüft …";
        try
        {
            await action(new Progress<string>(text=>{if(running==cts) Status.Text=text;}),cts.Token);
        }
        catch(OperationCanceledException){Status.Text="Abgebrochen oder Zeitlimit erreicht. Bitte neu vergleichen.";Summary.Text="";}
        catch(Exception ex){Status.Text="Abgleich gestoppt. "+ex.Message;Summary.Text="";}
        finally
        {
            running=null;
            Paused.IsEnabled=Files.IsEnabled=Compare.IsEnabled=true;
            ApplyButton.IsEnabled=preview?.Rows.Any(r=>r.CanApply)==true;
            ExitButton.Content="Schließen";
        }
    }
}
