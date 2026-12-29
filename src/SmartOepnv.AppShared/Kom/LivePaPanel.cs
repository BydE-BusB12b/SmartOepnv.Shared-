using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NAudio.Wave;
using SmartOepnv.Core;
using SmartOepnv.Core.Dropbox;
using SmartOepnv.AppShared.Views;

namespace SmartOepnv.AppShared.Kom;

internal sealed class LivePaPanel : StackPanel
{
    readonly Button connect = new() { Content="Live-Durchsage vorbereiten", Height=42 };
    readonly Button talk = new() { Content="Zum Sprechen gedrückt halten", Height=58, IsEnabled=false, Margin=new Thickness(0,6,0,0) };
    readonly TextBlock status = new() { TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,6,0,6) };
    CancellationTokenSource? active;
    TaskCompletionSource? down;
    TaskCompletionSource? up;

    public LivePaPanel(Window owner,string phone)
    {
        Children.Add(connect); Children.Add(talk); Children.Add(status);
        connect.Click += async (_,_) => await Prepare(phone);
        owner.Closed += (_,_)=>active?.Cancel();
        owner.Deactivated += (_,_)=>Release();
        Unloaded += (_,_)=>active?.Cancel();
        talk.PreviewMouseLeftButtonDown += (_,e)=>{
            e.Handled=true;
            if(talk.CaptureMouse())down?.TrySetResult();
        };
        talk.PreviewMouseLeftButtonUp += (_,e)=>{e.Handled=true;Release();};
        talk.LostMouseCapture += (_,_)=>Release();
        talk.PreviewKeyDown += (_,e)=>{if(e.Key==Key.Space){e.Handled=true;down?.TrySetResult();}};
        talk.PreviewKeyUp += (_,e)=>{if(e.Key==Key.Space){e.Handled=true;Release();}};
        talk.LostKeyboardFocus += (_,_)=>Release();
    }
    void Release(){
        if(down?.Task.IsCompleted==true)up?.TrySetResult();
        if(talk.IsMouseCaptured)talk.ReleaseMouseCapture();
    }
    static async Task<string> Read(ClientWebSocket socket,CancellationToken ct){
        var b=new byte[128];
        var r=await socket.ReceiveAsync(b.AsMemory(),ct);
        if(!r.EndOfMessage || r.MessageType!=WebSocketMessageType.Text)throw new IOException();
        return Encoding.ASCII.GetString(b,0,r.Count);
    }
    async Task Prepare(string phone){
        if(active!=null)return;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(70));
        active=cancel;
        var ct=cancel.Token;
        connect.IsEnabled=false;
        using var ws=new ClientWebSocket();
        try {
            var path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"Smart-OEPNV","Leitstelle","pa.dat");
            if(!File.Exists(path)){status.Text="Dieser PC ist für Live-Durchsagen noch nicht eingerichtet.";return;}
            var key=ProtectedData.Unprotect(File.ReadAllBytes(path),null,DataProtectionScope.CurrentUser);
            ws.Options.SetRequestHeader("Authorization","Bearer "+Encoding.ASCII.GetString(key));
            CryptographicOperations.ZeroMemory(key);
            status.Text="Funkverbindung wird aufgebaut …";
            await ws.ConnectAsync(new Uri("wss://funk.smart-oepnv.de/pa/send"),ct);
            string ticket=await Read(ws,ct);
            if(ticket.Length!=64)throw new IOException();
            long id=KomCommandId.New();
            var json=JsonSerializer.Serialize(new {type=KomLeitstelleDurchsageService.CommandType,commandId=id,sentAt=id,liveTicket=ticket});
            await AppServices.Dropbox.UploadNamedFileAsync(KomLeitstelleDurchsageService.BuildJsonFileName(phone),json,ct);
            status.Text="🔵 Einladung übertragen. Warte auf Fahrzeug …";
            if(await Read(ws,ct)!="ready")throw new IOException();
            status.Text="🟢 Fahrzeug bereit. Sprechtaste innerhalb von 30 Sekunden drücken.";
            down=new(TaskCreationOptions.RunContinuationsAsynchronously);
            up=new(TaskCreationOptions.RunContinuationsAsynchronously);
            talk.IsEnabled=true;
            cancel.CancelAfter(TimeSpan.FromSeconds(30));
            var response=Read(ws,ct);
            if(await Task.WhenAny(down.Task,response)!=down.Task || up.Task.IsCompleted)throw new IOException();
            cancel.CancelAfter(TimeSpan.FromSeconds(90));
            var frames=Channel.CreateBounded<byte[]>(20);
            using var mic=new WaveInEvent { WaveFormat=new WaveFormat(16000,16,1), BufferMilliseconds=40 };
            var released=up.Task;
            mic.DataAvailable+=(_,e)=>{
                if(!released.IsCompleted && e.BytesRecorded>0 && !frames.Writer.TryWrite(e.Buffer[..e.BytesRecorded]))cancel.Cancel();
            };
            mic.RecordingStopped+=(_,e)=>{if(e.Exception!=null)frames.Writer.TryComplete(e.Exception);};
            await ws.SendAsync("S"u8.ToArray(),WebSocketMessageType.Text,true,ct);
            if(up.Task.IsCompleted)throw new IOException();
            mic.StartRecording();
            status.Text="Mikrofon aktiv · Zum Beenden loslassen";
            async Task SendFrames(){
                await foreach(var frame in frames.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                    await ws.SendAsync(frame,WebSocketMessageType.Binary,true,ct).ConfigureAwait(false);
            }
            var sending=SendFrames();
            try {
                while(!up.Task.IsCompleted){
                    var next=await Task.WhenAny(up.Task,sending,response);
                    if(next==sending)throw new IOException();
                    if(next==response){
                        if(await response!="playing")throw new IOException();
                        status.Text="🔊 Live-Durchsage wird abgespielt";
                        response=Read(ws,ct);
                    }
                }
            } finally {mic.StopRecording();frames.Writer.TryComplete();talk.IsEnabled=false;}
            await sending;
            await ws.SendAsync("end"u8.ToArray(),WebSocketMessageType.Text,true,ct);
            cancel.CancelAfter(TimeSpan.FromSeconds(8));
            var last=await response;
            if(last=="playing")last=await Read(ws,ct);
            if(last!="done")throw new IOException();
            status.Text="✅ Live-Durchsage vollständig abgespielt";
        }catch(OperationCanceledException){status.Text="🔴 Zeitlimit oder Abbruch. Keine Abschlussbestätigung.";}
        catch(Exception){status.Text="🔴 Live-Durchsage fehlgeschlagen. Verbindung und Mikrofon prüfen.";}
        finally {Release();down=up=null;talk.IsEnabled=false;connect.IsEnabled=true;active=null;cancel.Cancel();}
    }
}
