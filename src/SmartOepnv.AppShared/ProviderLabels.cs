using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace SmartOepnv.AppShared;

// Only the saved connection changes the provider shown by the transfer controls.
public sealed class ProviderLabels : IValueConverter
{
    static bool server;
    public static void Apply(bool useServer)
    {
        server=useServer;
        if(Application.Current is not { } app) return;
        var resources=app.Resources;
        void Set(string key,string dropbox,string own) => resources["Sync."+key]=useServer?own:dropbox;
        Set("Title","Dropbox","Eigener Server");
        Set("Load","Von Dropbox laden","Vom Server laden");
        Set("Read","Aus Dropbox laden","Vom Server laden");
        Set("Save","Nach Dropbox speichern","Auf Server speichern");
        Set("Send","Nach Dropbox senden","An Server senden");
        Set("Voip","VoIP-Config nach Dropbox","VoIP-Config an Server");
        Set("LoadTip","Arbeitsstand von Dropbox laden","Arbeitsstand vom Server laden");
        Set("SaveTip","Vollständigen Arbeitsstand in Dropbox speichern","Vollständigen Arbeitsstand auf dem Server speichern");
        const string local="\n\nOhne Speichern bleiben lokale Änderungen nur auf diesem PC.";
        Set("Close","Soll der Arbeitsstand vor dem Schließen in Dropbox gespeichert werden?"+local,
            "Soll der Arbeitsstand vor dem Schließen auf dem Server gespeichert werden?"+local);
        Set("Saving","Der Planer speichert den Arbeitsstand lokal und in Dropbox.",
            "Der Planer speichert den Arbeitsstand lokal und auf dem Server.");
        Set("Syncing","Arbeitsstand wird mit Dropbox abgeglichen…","Arbeitsstand wird mit dem Server abgeglichen…");
    }

    // Keep technical identifiers, paths and sync result flags unchanged.
    public static string Display(string text) => !server ? text : text
        .Replace("kein Dropbox-Download","kein Server-Download")
        .Replace("Dropbox nicht verbunden","Server nicht verbunden")
        .Replace("Dropbox-Metadaten","Server-Metadaten")
        .Replace("Dropbox-Laden","Laden vom Server")
        .Replace("Dropbox-Upload","Server-Upload")
        .Replace("Dropbox-Export","Server-Export")
        .Replace("Dropbox enthält","Der Server enthält")
        .Replace("neuer als Dropbox","neuer als der Stand auf dem Server")
        .Replace("Dropbox-Sperre","Serversperre")
        .Replace("Anmeldung bei Dropbox","Anmeldung am Server")
        .Replace("mit Dropbox abgeglichen","mit dem Server abgeglichen")
        .Replace("Nach Dropbox hochgeladen","Auf den Server hochgeladen")
        .Replace("nach Dropbox hochgeladen","auf den Server hochgeladen")
        .Replace("nach Dropbox gespeichert","auf dem Server gespeichert")
        .Replace("in Dropbox","auf dem Server")
        .Replace("aus Dropbox","vom Server")
        .Replace("von Dropbox","vom Server")
        .Replace("Von Dropbox","Vom Server");

    public object Convert(object value,Type type,object parameter,CultureInfo culture) =>
        value is string text ? Display(text) : value;
    public object ConvertBack(object value,Type type,object parameter,CultureInfo culture) => Binding.DoNothing;
}
