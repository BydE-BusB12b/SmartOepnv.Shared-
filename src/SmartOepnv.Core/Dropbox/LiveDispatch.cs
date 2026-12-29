using System.Net.WebSockets;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace SmartOepnv.Core.Dropbox;

public static class LiveDispatch
{
    static readonly HttpClient Http=new(new HttpClientHandler {AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(8)};
    static async Task Connect(ClientWebSocket socket,DropboxSettings s,string path,CancellationToken ct)
    {
        if(!s.UseServer || !s.IsConnected)throw new InvalidOperationException();
        var uri=new UriBuilder(SyncTransport.Endpoint(s.ServerUrl,"/v1/zbl/"+path)){Scheme="wss"}.Uri;
        socket.Options.SetRequestHeader("Authorization","Bearer "+s.ServerKey);
        await socket.ConnectAsync(uri,ct);
    }
    static async Task<string> Read(ClientWebSocket ws,CancellationToken ct)
    {
        var buffer=new byte[131072];
        int offset=0;
        while(offset<buffer.Length)
        {
            var r=await ws.ReceiveAsync(buffer.AsMemory(offset),ct);
            if(r.MessageType!=WebSocketMessageType.Text)throw new WebSocketException();
            offset+=r.Count;
            if(r.EndOfMessage)return Encoding.UTF8.GetString(buffer,0,offset);
        }
        throw new InvalidDataException();
    }
    public static async Task<bool> Send(DropboxSettings s,string json,CancellationToken ct)
    {
        using var ws=new ClientWebSocket();
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            await Connect(ws,s,"send",timeout.Token);
            await ws.SendAsync(Encoding.UTF8.GetBytes(json),WebSocketMessageType.Text,true,timeout.Token);
            return await Read(ws,timeout.Token)=="accepted";
        }
        catch(Exception ex) when(ex is WebSocketException or HttpRequestException or OperationCanceledException)
        {ct.ThrowIfCancellationRequested();return false;}
    }
    public static async Task Watch(DropboxApiClient api,Func<string[],string?,Task> change,CancellationToken ct)
    {
        var s=api.Settings;
        if(!s.UseServer || !s.IsConnected)return;
        var marker=SyncTransport.Marker(s);
        string? cursor=null;
        while(!ct.IsCancellationRequested)
        {
            try
            {
                using var ws=new ClientWebSocket();
                if(cursor!=null)ws.Options.SetRequestHeader("X-Sync-Cursor",cursor);
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await Connect(ws,s,"events",timeout.Token);
                while(!ct.IsCancellationRequested)
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    using var json=JsonDocument.Parse(await Read(ws,timeout.Token));
                    var current=api.Settings;
                    if(!current.UseServer || SyncTransport.Marker(current)!=marker)return;
                    var files=json.RootElement.GetProperty("files").EnumerateArray().Select(x=>x.GetString()!)
                        .Where(x=>x!=null && !x.Contains('/') && !x.Contains('\\') && x.EndsWith(".json") &&
                            (x.StartsWith("mailchat(")||x.StartsWith("mailchat_")||x.StartsWith("soschat("))).ToArray();
                    var content=files.Length==1 && json.RootElement.TryGetProperty("content",out var body)?body.GetString():null;
                    if(files.Length>0)await change(files.OrderByDescending(f=>f.StartsWith("soschat(")).ToArray(),content);
                    cursor=json.RootElement.GetProperty("cursor").GetString();
                }
            }
            catch(Exception) when(!ct.IsCancellationRequested){await Task.Delay(5000,ct);}
        }
    }
    public record Status(string Phone,long Id,long Accepted,long Received,long Confirmed,string State);
    public static async Task<Status[]> StatusAsync(DropboxSettings s,CancellationToken ct)
    {
        if(!s.UseServer||!s.IsConnected)throw new InvalidOperationException();
        using var req=new HttpRequestMessage(HttpMethod.Get,SyncTransport.Endpoint(s.ServerUrl,"/v1/zbl/status"));
        req.Headers.Authorization=new("Bearer",s.ServerKey);
        using var res=await Http.SendAsync(req,ct);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<Status[]>(ct)??[];
    }
}
