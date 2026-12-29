using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SmartOepnv.Core.RoutePackage;
using SmartOepnv.Core.Session;

namespace SmartOepnv.Core.Dropbox;

public sealed partial class DropboxApiClient
{
    public record PreparedServer(string Url,string Key,int Files,int Directories,bool Existing);
    private record SourceEntry(string Path,string Hash,string Revision,string Modified);
    private static readonly HttpClient Provisioning = new(new HttpClientHandler { AllowAutoRedirect=false })
        {Timeout=TimeSpan.FromMinutes(45)};

    private readonly HttpClient _provisioning=Provisioning;

    internal DropboxApiClient(DropboxSettingsStore store,HttpMessageHandler source,HttpMessageHandler target)
    {
        _store=store;
        _uploadHttp=_http=new HttpClient(source);
        _provisioning=new HttpClient(target);
    }

    private async Task<HttpResponseMessage> SourceRequest(Func<string,HttpRequestMessage> build,CancellationToken ct)
    {
        for (int attempt=0;;attempt++)
        {
            if (Settings.UseServer) throw new InvalidOperationException("Dropbox ist nicht mehr aktiv.");
            using var request=build(await GetValidAccessTokenAsync(ct));
            var response=await _http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
            if (response.IsSuccessStatusCode) return response;
            response.Dispose();
            if (response.StatusCode!=HttpStatusCode.Unauthorized || attempt>0 || !await RefreshAccessTokenAsync(ct))
                throw new InvalidOperationException($"Dropbox konnte nicht vollständig gelesen werden (HTTP {(int)response.StatusCode}).");
        }
    }

    private async Task<List<SourceEntry>> Snapshot(string folder,CancellationToken ct)
    {
        var entries=new Dictionary<string,SourceEntry>(StringComparer.OrdinalIgnoreCase);
        string? cursor=null;
        do
        {
            using var response=await SourceRequest(t=>cursor==null
                ? CreateJsonPost(DropboxConstants.ListFolderUrl,JsonSerializer.Serialize(new {path=folder,recursive=true,include_non_downloadable_files=true}),t)
                : CreateJsonPost(DropboxConstants.ListFolderContinueUrl,JsonSerializer.Serialize(new {cursor}),t),ct);
            var page=await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            foreach (var e in page.GetProperty("entries").EnumerateArray())
            {
                var full=e.GetProperty("path_display").GetString()!;
                // Recursive listings may include the selected directory itself.
                if (e.GetProperty(".tag").GetString()=="folder" && full.Equals(folder,StringComparison.OrdinalIgnoreCase)) continue;
                if (!full.StartsWith(folder+"/",StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Unpassender Dropbox-Pfad.");
                var path=full[(folder.Length+1)..];
                var type=e.GetProperty(".tag").GetString();
                if (type=="deleted") { entries.Remove(path); continue; }
                if (type=="folder") entries[path]=new(path,"directory","","");
                else if (type=="file" && e.TryGetProperty("content_hash",out var hash) && hash.GetString()?.Length==64 &&
                    (!e.TryGetProperty("is_downloadable",out var downloadable) || downloadable.GetBoolean()))
                    entries[path]=new(path,hash.GetString()!,e.GetProperty("rev").GetString()!,e.GetProperty("server_modified").GetString()!);
                else throw new InvalidDataException($"Keine vollständige Dateikopie möglich für {path}.");
            }
            cursor=page.GetProperty("has_more").GetBoolean()?page.GetProperty("cursor").GetString():null;
        } while (cursor!=null);
        return entries.Values.OrderBy(x=>x.Path,StringComparer.Ordinal).ToList();
    }

    public async Task<PreparedServer> PrepareServerAsync(string url,string admin,string folder,bool migrate,
        IProgress<string> progress,CancellationToken ct)
    {
        url=url.TrimEnd('/');
        if (SyncTransport.Endpoint(url,"").AbsolutePath!="/" || admin.Length<32)
            throw new InvalidOperationException("Server-Basisadresse und Verwaltungsschlüssel eingeben.");
        if (folder!=ActiveFolderPath || Settings.UseServer) throw new InvalidOperationException("Profil oder Datenverbindung geändert.");
        if (admin.StartsWith("betrieb:",StringComparison.Ordinal))
        {
            if(migrate) throw new InvalidOperationException("Der Betriebsschlüssel verbindet nur vorhandene Betriebe. Eine Vollkopie ist damit nicht möglich.");
            var parts=admin.Split(':');
            var origin=SyncTransport.Endpoint(url,"");
            if(parts.Length!=4 || (parts[1]!="main" && !Guid.TryParseExact(parts[1],"N",out _)) ||
               !origin.IsDefaultPort || !origin.IdnHost.Equals(parts[2],StringComparison.OrdinalIgnoreCase) ||
               parts[3].Length<32 || parts[3].Any(char.IsWhiteSpace))
                throw new InvalidOperationException("Betriebsschlüssel und Serveradresse passen nicht zusammen.");
            var selected=url+(parts[1]=="main"?"":"/betrieb/"+parts[1]);
            progress.Report("Betrieb und Planerrechte werden geprüft …");
            var status=await SyncTransport.QueryAsync(selected,parts[3],false);
            if(status.GetProperty("service").GetString()!="smart-oepnv" || status.GetProperty("version").GetInt32()!=1 ||
               status.GetProperty("role").GetString()!="planer" ||
               !folder.Normalize().Equals(status.GetProperty("folder").GetString()?.Normalize(),StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Der Schlüssel gehört nicht zum gewählten Betrieb oder hat keine Planerrechte.");
            return new(selected,parts[3],0,0,true);
        }
        async Task<JsonElement> Send(string op,HttpContent body,CancellationToken token,SourceEntry? entry=null)
        {
            using var req=new HttpRequestMessage(HttpMethod.Post,SyncTransport.Endpoint(url,"/v1/betriebe/"+op)){Content=body};
            req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",admin);
            if (entry!=null)
            {
                req.Headers.Add("X-Relative-Path",Uri.EscapeDataString(entry.Path));
                req.Headers.Add("X-Content-Hash",entry.Hash);
                if (entry.Modified!="") req.Headers.Add("X-Modified",entry.Modified);
            }
            using var res=await _provisioning.SendAsync(req,token);
            if (!res.IsSuccessStatusCode)
                throw new InvalidOperationException($"Server meldet HTTP {(int)res.StatusCode}. " + ((int)res.StatusCode switch {
                    403=>"Verwaltungsschlüssel prüfen.",409=>"Betrieb bereits vorhanden.",422=>"Dateiprüfung fehlgeschlagen.",
                    413=>"Datei überschreitet das Uploadlimit.",_=>"Serverversion und Adresse prüfen."
                }) + " " + entry?.Path);
            return op.StartsWith("cancel/") ? default : await res.Content.ReadFromJsonAsync<JsonElement>(token);
        }

        progress.Report("Betriebsordner auf dem Server prüfen …");
        var start=await Send("start",JsonContent.Create(new {folder}),ct);
        var id=Guid.ParseExact(start.GetProperty("id").GetString()!,"N").ToString("N");
        var address=url+"/betrieb/"+id;
        if (start.GetProperty("existing").GetBoolean())
        {
            if (migrate) throw new InvalidOperationException("Zielbetrieb existiert bereits. Es wurde nichts überschrieben.");
            return new(address,start.GetProperty("key").GetString()!,0,0,true);
        }
        int files=0,dirs=0;
        try
        {
            async Task Put(SourceEntry entry,HttpContent content)
            {
                var ack=await Send("item/"+id,content,ct,entry);
                if (ack.GetProperty("hash").GetString()!=entry.Hash) throw new InvalidDataException(entry.Path);
                if (entry.Hash=="directory") dirs++; else files++;
            }

            if (migrate)
            {
                progress.Report("Dropbox mit allen Unterordnern einlesen …");
                var before=await Snapshot(folder,ct);
                if (!before.Any(x=>x.Hash!="directory")) throw new InvalidDataException("Der Dropbox-Ordner enth\u00e4lt keine Dateien.");
                foreach (var entry in before)
                {
                    ct.ThrowIfCancellationRequested();
                    progress.Report($"{files+dirs+1} / {before.Count}   {entry.Path}");
                    if (entry.Hash=="directory") { await Put(entry,new ByteArrayContent([])); continue; }
                    using var response=await SourceRequest(t=>{
                        var request=new HttpRequestMessage(HttpMethod.Post,DropboxConstants.DownloadUrl);
                        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",t);
                        request.Headers.Add("Dropbox-API-Arg",JsonSerializer.Serialize(new {path=folder+"/"+entry.Path}));
                        return request;
                    },ct);
                    using var body=new StreamContent(await response.Content.ReadAsStreamAsync(ct));
                    await Put(entry,body);
                }
                progress.Report("Alle Dropbox-Dateien nochmals auf Änderungen prüfen …");
                if (!before.SequenceEqual(await Snapshot(folder,ct)))
                    throw new InvalidOperationException("Dropbox wurde während der Kopie geändert. Schreibzugriffe pausieren und erneut starten.");
            }
            else
            {
                async Task Marker(string path,string json)
                {
                    var bytes=Encoding.UTF8.GetBytes(json);
                    var hash=Convert.ToHexString(SHA256.HashData(SHA256.HashData(bytes)));
                    await Put(new(path,hash,"",""),new ByteArrayContent(bytes));
                }
                await Marker(DropboxConstants.PlanerWorkspaceFileName,PlanerWorkspaceService.Serialize(
                    new PlanerWorkspaceDocument {SavedAtUtcMs=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}));
                await Marker(DropboxConstants.PlanerSessionFileName,JsonSerializer.Serialize(
                    PlanerSessionDropboxService.CreateAvailableDocument(),new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            }
            if (folder!=ActiveFolderPath || Settings.UseServer) throw new InvalidOperationException("Datenverbindung geändert.");
            var finish=await Send("finish/"+id,JsonContent.Create(new {files,directories=dirs}),ct);
            return new(address,finish.GetProperty("key").GetString()!,files,dirs,false);
        }
        catch
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await Send("cancel/"+id,JsonContent.Create(new {}),timeout.Token); } catch { }
            throw;
        }
    }
}
