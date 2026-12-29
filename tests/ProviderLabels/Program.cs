using System;
using System.Windows;
using System.Windows.Controls;
using SmartOepnv.AppShared;

class Program
{
    [STAThread]
    static void Main()
    {
        var app = new Application();
        var button = new Button();
        var window = new Window { Content=button };
        ProviderLabels.Apply(false);
        button.SetResourceReference(ContentControl.ContentProperty, "Sync.Save");
        foreach(var server in new[]{ false, true, false })
        {
            ProviderLabels.Apply(server);
            string expected=server?"Auf Server speichern":"Nach Dropbox speichern";
            if ((string)button.Content!=expected) throw new Exception($"Expected {expected}, got {button.Content}");
            foreach(string k in new[]{"Title","Load","Read","Save","Send","Voip","LoadTip","SaveTip","Close","Saving","Syncing"})
            {
                string text=(string)app.FindResource("Sync."+k);
                if (!text.Contains(server?"Server":"Dropbox") || server && text.Contains("Dropbox"))
                    throw new Exception(k+": "+text);
            }
            if(ProviderLabels.Display("Lokal aktuell – kein Dropbox-Download").Contains("Dropbox")==server)
                throw new Exception("Status");
            Console.WriteLine(expected+" OK");
        }
    }
}
