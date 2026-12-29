using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SmartOepnv.Core.Dropbox;

public sealed class SyncTransport : DelegatingHandler
{
    private readonly DropboxSettingsStore store;
    private static readonly HttpClient Probe = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(10) };

    internal SyncTransport(DropboxSettingsStore store) : base(new HttpClientHandler { AllowAutoRedirect = false })
        => this.store = store;

    // A queued request must never cross the provider boundary after a settings change.
    internal static string Marker(DropboxSettings s) => "local-server-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s.ServerUrl + "|" + s.FolderPath)));

    public static Uri Endpoint(string url, string path)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme != "https" ||
            u.UserInfo.Length != 0 || u.Query.Length != 0 || u.Fragment.Length != 0)
            throw new ArgumentException("HTTPS-Basisadresse ohne Anmeldedaten oder Abfrage eingeben.");
        return new Uri(u.AbsoluteUri.TrimEnd('/') + path);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var s = store.Load();
        var uri = request.RequestUri!;
        var marker = request.Headers.Authorization?.Parameter;
        if (s.UseServer)
        {
            if (marker != Marker(s) || !uri.AbsolutePath.StartsWith("/2/", StringComparison.Ordinal))
                throw new InvalidOperationException("Verbindung gewechselt. Vorgang erneut starten.");
            request.RequestUri = Endpoint(s.ServerUrl, uri.AbsolutePath);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", s.ServerKey);
        }
        else if (marker?.StartsWith("local-server-", StringComparison.Ordinal) == true)
            throw new InvalidOperationException("Serververbindung nicht mehr aktiv.");
        return base.SendAsync(request, ct);
    }

    public static async Task<JsonElement> PairAsync(string url, string? plannerKey, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            Endpoint(url, plannerKey == null ? "/v1/pair/redeem" : "/v1/pair/create"));
        if (plannerKey != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", plannerKey);
        request.Content = JsonContent.Create(body);
        using var response = await Probe.SendAsync(request);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException((int)response.StatusCode switch {
                409 => "Name bereits vergeben. Bitte anderen Namen verwenden.",
                429 => "Zu viele Versuche. Bitte sp\u00e4ter erneut versuchen.",
                400 => plannerKey == null ? "Leitstellen-Code, Ablaufzeit und Betriebsordner pr\u00fcfen." : "Bitte einen eindeutigen Namen eingeben.",
                _ => "Serveradresse, Berechtigung und Serverversion pr\u00fcfen."
            });
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    public static async Task<JsonElement> ManageAsync(string url,string key,string action,string? value=null)
    {
        var address=action=="update" ? Endpoint(url,"").GetLeftPart(UriPartial.Authority) : url;
        var path=action=="update" ? "/v1/betriebe/update" : "/v1/maintenance";
        using var request=new HttpRequestMessage(HttpMethod.Post,Endpoint(address,path));
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",key);
        request.Content=JsonContent.Create(new {action,value});
        using var response=await Probe.SendAsync(request);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException((int)response.StatusCode switch {
            403=>"Keine Berechtigung. Zugang pr\u00fcfen.",409=>"Es l\u00e4uft bereits ein Auftrag.",
            503=>"Wartungsdienst oder Sicherungsspeicher nicht verf\u00fcgbar.",
            _=>$"Auftrag abgelehnt (HTTP {(int)response.StatusCode})."
        });
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    public static async Task<JsonElement> QueryAsync(string url, string key, bool metrics)
    {
        if (key.Length < 32 || key.Any(char.IsWhiteSpace)) throw new ArgumentException("Geräteschlüssel ungültig.");
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint(url,metrics?"/v1/metrics":"/v1/status"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",key);
        using var response = await Probe.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
