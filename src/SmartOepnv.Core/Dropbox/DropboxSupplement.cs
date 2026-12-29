using System.Security.Cryptography;
using System.Text.Json;

namespace SmartOepnv.Core.Dropbox;

public sealed class DropboxSupplement
{
    public sealed class Row(string name,string note)
    {
        public string Name { get; }=name;
        public string Note { get; internal set; }=note;
        public bool Selected { get; set; }
        public bool CanApply => Data!=null;
        internal string Path=name;
        internal byte[]? Data, Source, Target;
    }

    private readonly DropboxSettingsStore store;
    private readonly DropboxSettings active;
    private readonly DropboxApiClient source,server;
    private readonly Dictionary<string,string> hashes=new(StringComparer.OrdinalIgnoreCase);
    private string? baseline;
    public string Folder {get;}
    public string? Backup {get;private set;}
    public string? Baseline => baseline;
    private readonly List<Row> rows=new();
    public IReadOnlyList<Row> Rows=>rows;

    public DropboxSupplement(DropboxSettingsStore settings)
    {
        store=settings;
        active=store.Load();
        Folder=DropboxConstants.NormalizeFolderPath(active.FolderPath).TrimEnd('/');
        var origin=store.Load();
        if(!active.UseServer || !active.IsConnected || Folder.Length<2 ||
           !string.Equals(Folder,DropboxConstants.NormalizeFolderPath(active.PreviousDropboxFolder??active.FolderPath).TrimEnd('/'),StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Bitte den passenden Serverbetrieb mit gleichem Dropbox-Ordner auswählen.");
        origin.UseServer=false;
        origin.ServerKey=origin.ServerUrl="";
        if(!origin.IsConnected) throw new InvalidOperationException("Keine Dropbox-Verbindung für diesen Betrieb gespeichert.");
        source=new DropboxApiClient(new DropboxSettingsStore(origin));
        server=new DropboxApiClient(new DropboxSettingsStore(active));
    }

    private void Check()
    {
        var current=store.Load();
        if(!current.UseServer || current.ServerUrl!=active.ServerUrl || current.ServerKey!=active.ServerKey ||
           current.FolderPath!=active.FolderPath || current.RefreshToken!=active.RefreshToken)
            throw new InvalidOperationException("Verbindung geändert. Bitte neu vergleichen.");
    }

    private void FindBaseline()
    {
        var root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"Smart-OEPNV","Planer","backups");
        if(!OperatingSystem.IsWindows() || !Directory.Exists(root)) return;
        foreach(var dir in Directory.GetDirectories(root,"Vor-Serverumzug-*").OrderByDescending(Directory.GetLastWriteTimeUtc))
        {
            try
            {
                var old=JsonSerializer.Deserialize<DropboxSettings>(ProtectedData.Unprotect(
                    File.ReadAllBytes(Path.Combine(dir,"planer.dat")),null,DataProtectionScope.CurrentUser));
                if(old==null || old.UseServer || old.RefreshToken!=active.RefreshToken ||
                    !string.Equals(DropboxConstants.NormalizeFolderPath(old.FolderPath).TrimEnd('/'),Folder,StringComparison.OrdinalIgnoreCase)) continue;
                using var doc=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir,"manifest.sha256.json")));
                var manifest=doc.RootElement.EnumerateArray().ToDictionary(x=>x.GetProperty("name").GetString()!,
                    x=>x.GetProperty("hash").GetString()!,StringComparer.OrdinalIgnoreCase);
                foreach(var entry in manifest) hashes[entry.Key]=entry.Value;
                baseline=dir;
                return;
            }
            catch(Exception e) when(e is IOException or CryptographicException or JsonException or ArgumentException or KeyNotFoundException) {}
        }
    }

    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    private async Task<byte[]?> ReadTarget(string path,CancellationToken ct)
    {
        try {return await server.DownloadNamedBinaryFileAsync(path,ct);}
        catch(InvalidOperationException e) when(e.Message.Contains("path/not_found",StringComparison.OrdinalIgnoreCase)){return null;}
    }

    public async Task Scan(IProgress<string> progress,CancellationToken ct)
    {
        Check();
        var status=await SyncTransport.QueryAsync(active.ServerUrl,active.ServerKey,false);
        if(status.GetProperty("role").GetString()!="planer" ||
           !string.Equals(status.GetProperty("folder").GetString(),Folder,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Serverbetrieb oder Planerberechtigung stimmt nicht.");
        FindBaseline();
        rows.Clear();
        var names=await source.ListAllFileNamesAsync(ct);
        foreach(var name in names.OrderBy(n=>n))
        {
            ct.ThrowIfCancellationRequested();
            var kind=DropboxSupplementMerge.Kind(name);
            if(kind=="")
            {
                rows.Add(new(name,"Geschützt · kein Import"));
                continue;
            }
            progress.Report($"Vergleich {rows.Count+1}/{names.Count} · {name}");
            var bytes=await source.DownloadNamedBinaryFileAsync(name,ct);
            byte[]? old=null;
            if(hashes.TryGetValue(name,out var expected))
            {
                old=await File.ReadAllBytesAsync(Path.Combine(baseline!,"files",name),ct);
                if(!string.Equals(Hash(old),expected,StringComparison.OrdinalIgnoreCase))
                {
                    rows.Add(new(name,"Konflikt · Sicherung nicht verifizierbar"));
                    continue;
                }
            }
            var path=kind=="archive" ? $"nachtraege/{Hash(bytes)}/{name}" : name;
            if(old!=null && bytes.SequenceEqual(old))
            {
                rows.Add(new(name,"Kein Nachtrag"));
                continue;
            }
            var target=await ReadTarget(path,ct);
            if(kind=="archive" && target==null && old==null) old=await ReadTarget(name,ct);
            try
            {
                var (data,note)=DropboxSupplementMerge.Merge(name,bytes,target,old);
                rows.Add(new(name,note){Path=path,Source=data==null?null:bytes,Target=data==null?null:target,Data=data,Selected=data!=null});
            }
            catch(Exception ex) when(ex is JsonException or InvalidOperationException or InvalidDataException or ArgumentException or NullReferenceException or FormatException)
            {
                rows.Add(new(name,ex.Message.StartsWith("Konflikt ·")?ex.Message:"Konflikt · Format oder doppelte Kennung prüfen"));
            }
        }
        Check();
    }

    public async Task Apply(IProgress<string> progress,CancellationToken ct)
    {
        Check();
        var selected=rows.Where(r=>r.CanApply && r.Selected).ToArray();
        if(selected.Length==0) return;
        Backup=Path.Combine(AppPaths.GetRoamingDataDirectory("Planer"),"backups","Nachtrag-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N")[..6]);
        var src=Directory.CreateDirectory(Path.Combine(Backup,"Dropbox")).FullName;
        var dst=Directory.CreateDirectory(Path.Combine(Backup,"Server")).FullName;
        foreach(var r in selected)
        {
            await File.WriteAllBytesAsync(Path.Combine(src,r.Name),r.Source!,ct);
            if(r.Target!=null) await File.WriteAllBytesAsync(Path.Combine(dst,r.Name),r.Target,ct);
        }
        await File.WriteAllTextAsync(Path.Combine(Backup,"manifest.json"),JsonSerializer.Serialize(new{Folder,Files=selected.Select(r=>new{r.Name,r.Path,Before=r.Target==null?null:Hash(r.Target),After=Hash(r.Data!)})}),ct);
        foreach(var r in selected)
        {
            progress.Report("Prüfe und übernehme "+r.Name);
            Check();
            var latest=await source.DownloadNamedBinaryFileAsync(r.Name,ct);
            var current=await ReadTarget(r.Path,ct);
            if(!latest.SequenceEqual(r.Source!) || (current==null ? r.Target!=null : r.Target==null || !current.SequenceEqual(r.Target)))
            {
                r.Note="Konflikt · seit Vorschau geändert";
                r.Data=null;
                continue;
            }
            Check();
            ct.ThrowIfCancellationRequested();
            r.Note="Übertragung ungeprüft · erneut vergleichen";
            await server.WriteSupplementOnce(r.Path,r.Data!,ct);
            if(!(await server.DownloadNamedBinaryFileAsync(r.Path,ct)).SequenceEqual(r.Data!))
                throw new InvalidOperationException("Zielprüfung fehlgeschlagen: "+r.Name);
            r.Note="Übernommen und geprüft";
            r.Data=null;
        }
    }
}

public sealed partial class DropboxApiClient
{
    internal Task WriteSupplementOnce(string path,byte[] content,CancellationToken ct) =>
        UploadBytesOnceAsync(path,content,SyncTransport.Marker(Settings),ct);
}
