using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CA_Totem.Web.Tests;

public static class Porte
{
    public static int Libera()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }
}

/// <summary>
/// CA-Api finta: risponde agli endpoint /api/v1/visit-requests con dati di esempio e registra le
/// richieste ricevute. Nessun database.
/// </summary>
public sealed class FintaCaApi : IAsyncDisposable
{
    public const string TesseraVisitatore = "0000123456";   // 0x01E240
    public const string TesseraReferente  = "0000654321";   // 0x09FBF1
    public const int IdRichiesta = 900;

    private readonly WebApplication _app;
    public string BaseUrl { get; }
    public ConcurrentQueue<(string Metodo, string Percorso, string Corpo, string? Autorizzazione)> Richieste { get; } = new();

    public IEnumerable<JsonNode> Registrazioni =>
        Richieste.Where(r => r.Metodo == "POST" && r.Percorso == "/api/v1/visit-requests")
                 .Select(r => JsonNode.Parse(r.Corpo)!);

    private FintaCaApi(WebApplication app, string baseUrl) { _app = app; BaseUrl = baseUrl; }

    public static async Task<FintaCaApi> AvviaAsync()
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        var app = b.Build();
        FintaCaApi? self = null;

        app.Use(async (ctx, next) =>
        {
            ctx.Request.EnableBuffering();
            var corpo = await new StreamReader(ctx.Request.Body).ReadToEndAsync();
            ctx.Request.Body.Position = 0;
            self!.Richieste.Enqueue((ctx.Request.Method, ctx.Request.Path.Value ?? "", corpo, ctx.Request.Headers.Authorization.ToString()));
            await next();
        });

        const string R = "/api/v1/visit-requests";
        app.MapGet(R + "/suggestions", (string? lastName) => Results.Json(new[]
        {
            new { firstName = "Mario", lastName = "Rossi", email = "mario.rossi@example.com", company = "ACME", contactPerson = (string?)null, requestDate = (DateTime?)null }
        }));
        app.MapGet(R + "/referents", (string? search) => Results.Json(new[]
        {
            new { id = 7, firstName = "Anna", lastName = "Bianchi" },
            new { id = 8, firstName = "Bruno", lastName = "Bianco" }
        }));
        app.MapGet(R + "/visitor-badges/validate", (string code) =>
            code == TesseraVisitatore
                ? Results.Json(new { id = 55, numero = "V-01", codice = code })
                : Results.Json(new { success = false, error = "Tessera non trovata" }, statusCode: 404));
        app.MapGet(R + "/by-badge", (string code) =>
            code == TesseraVisitatore
                ? Results.Json(new
                {
                    visitRequestId = IdRichiesta, firstName = "Mario", lastName = "Rossi", company = "ACME",
                    badgeNumero = "V-01", referenteRichiestoNome = "Bianchi Anna",
                    idReferenteAssegnato = (int?)null, referenteAssegnatoNome = (string?)null
                })
                : Results.Json(new { success = false }, statusCode: 404));
        app.MapPost(R + "/{id:int}/assign-referent", async (int id, HttpContext ctx) =>
        {
            var j = await JsonNode.ParseAsync(ctx.Request.Body);
            return j?["referentBadgeCode"]?.GetValue<string>() == TesseraReferente && id == IdRichiesta
                ? Results.Json(new { success = true, data = new { referentId = 7, referentName = "Bianchi Anna" } })
                : Results.Json(new { success = false }, statusCode: 404);
        });
        app.MapPost(R + "/{id:int}/end", (int id) => Results.Json(new { success = true }));
        app.MapPost(R, () => Results.Json(new { success = true }));

        await app.StartAsync();
        var indirizzo = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        self = new FintaCaApi(app, indirizzo);
        return self;
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}

/// <summary>
/// SL-WebRelay finto: WebSocket su ws://localhost:porta, comandi GetDevices e READ con le stesse
/// strutture del programma vero (risposte in frame binari). Carta = esadecimale della tessera
/// appoggiata sul lettore, vuoto se nessuna.
/// </summary>
public sealed class FintoWebRelay : IAsyncDisposable
{
    private readonly WebApplication _app;
    public int Porta { get; }
    public volatile string Carta = "";
    public int Letture;

    private FintoWebRelay(WebApplication app, int porta) { _app = app; Porta = porta; }

    public static async Task<FintoWebRelay> AvviaAsync()
    {
        var porta = Porte.Libera();
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls($"http://localhost:{porta}");
        b.Logging.ClearProviders();
        var app = b.Build();
        var self = new FintoWebRelay(app, porta);
        var id = Guid.NewGuid();

        app.UseWebSockets();
        app.Run(async ctx =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            var buf = new byte[4096];
            while (ws.State == WebSocketState.Open)
            {
                WebSocketReceiveResult r;
                try { r = await ws.ReceiveAsync(buf, CancellationToken.None); }
                catch { break; }
                if (r.MessageType == WebSocketMessageType.Close) break;
                var req = JsonNode.Parse(Encoding.UTF8.GetString(buf, 0, r.Count))!;
                var cmd = req["CommandCode"]?.GetValue<string>();
                object risposta = cmd switch
                {
                    "GetDevices" => new { DeviceTypeCode = (string?)null, CommandCode = cmd, Success = true, Messsage = (string?)null,
                        Data = new[] { new { Id = id, DeviceAddress = 255, SerialPort = "COM9", Name = "", DeviceType = "SL-01" } } },
                    "READ" => Lettura(self, cmd),
                    _ => new { DeviceTypeCode = (string?)null, CommandCode = cmd, Success = false, Messsage = "Comando sconosciuto", Data = (object?)null }
                };
                var testo = JsonSerializer.SerializeToUtf8Bytes(risposta);
                await ws.SendAsync(testo, WebSocketMessageType.Binary, true, CancellationToken.None);
            }
        });

        await app.StartAsync();
        return self;
    }

    private static object Lettura(FintoWebRelay self, string cmd)
    {
        Interlocked.Increment(ref self.Letture);
        var carta = self.Carta;
        return new { DeviceTypeCode = (string?)null, CommandCode = cmd, Success = true, Messsage = (string?)null,
            Data = new { Type = string.IsNullOrEmpty(carta) ? 0 : 1, Code = carta } };
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}

/// <summary>CA-Totem.Web avviato come processo (dotnet CA-Totem.Web.dll) con la configurazione data.</summary>
public sealed class WebTotem : IDisposable
{
    public const string Codice = "codice-postazione-di-prova-0123456789";
    private readonly Process _p;
    private readonly StringBuilder _uscita = new();
    public string Radice { get; }          // es. http://127.0.0.1:5123/totem/
    public string CartellaRisorse { get; }

    private WebTotem(Process p, string radice, string risorse) { _p = p; Radice = radice; CartellaRisorse = risorse; }

    public string Uscita { get { lock (_uscita) return _uscita.ToString(); } }

    /// <summary>Uscita del processo piu' il contenuto dei file di log (letti senza bloccarli).</summary>
    public string UscitaELog()
    {
        var sb = new StringBuilder(Uscita);
        var cartella = Path.GetFullPath(Path.Combine(CartellaRisorse, "..", "log"));
        if (Directory.Exists(cartella))
            foreach (var f in Directory.GetFiles(cartella))
            {
                using var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                sb.Append(new StreamReader(s).ReadToEnd());
            }
        return sb.ToString();
    }

    public static async Task<WebTotem> AvviaAsync(string apiBaseUrl, int portaRelay, IDictionary<string, string>? extra = null, string pathBase = "/totem")
    {
        var dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
            "CA-Totem.Web", "bin", "Debug", "net10.0", "CA-Totem.Web.dll"));
        if (!File.Exists(dll)) throw new FileNotFoundException("Compilare CA-Totem.Web (Debug)", dll);

        var risorse = CreaRisorse();
        var porta = Porte.Libera();
        var cfg = new Dictionary<string, string>
        {
            ["urls"] = $"http://127.0.0.1:{porta}",
            ["PathBase"] = pathBase,
            ["Risorse"] = risorse,
            ["Api:BaseUrl"] = apiBaseUrl,
            ["Api:Username"] = "api-totem",
            ["Api:Password"] = "segreta",
            ["Api:IdImpianto"] = "14",
            ["Api:AutocompleteEnabled_LastName"] = "true",
            ["Api:AutocompleteEnabled_Referent"] = "true",
            ["Accesso:Postazioni:0:Nome"] = "Reception",
            ["Accesso:Postazioni:0:Codice"] = Codice,
            ["Accesso:Suggerimenti:MaxRichieste"] = "5",
            ["Accesso:Suggerimenti:FinestraSecondi"] = "30",
            ["WebRelay:Port"] = portaRelay.ToString(),
            ["WebRelay:PollIntervalMs"] = "150",
            ["Serilog:WriteTo:0:Args:path"] = Path.Combine(risorse, "..", "log", "web-.txt"),
        };
        if (extra != null) foreach (var kv in extra) cfg[kv.Key] = kv.Value;

        var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(dll);
        foreach (var kv in cfg) psi.ArgumentList.Add($"--{kv.Key}={kv.Value}");

        var p = Process.Start(psi)!;
        var w = new WebTotem(p, $"http://127.0.0.1:{porta}{pathBase}/", risorse);
        p.OutputDataReceived += (_, e) => { lock (w._uscita) w._uscita.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { lock (w._uscita) w._uscita.AppendLine(e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        using var http = new HttpClient();
        for (var i = 0; i < 100; i++)
        {
            if (p.HasExited) throw new InvalidOperationException("CA-Totem.Web terminato: " + w.Uscita);
            try { await http.GetAsync($"http://127.0.0.1:{porta}/"); return w; }
            catch (HttpRequestException) { await Task.Delay(100); }
        }
        throw new TimeoutException("CA-Totem.Web non risponde: " + w.Uscita);
    }

    /// <summary>Cartella del cliente di prova: logo, slideshow, privacy nelle tre lingue, WebView2 da non servire.</summary>
    private static string CreaRisorse()
    {
        var radice = Path.Combine(Path.GetTempPath(), "CA-Totem.Web.Tests", Guid.NewGuid().ToString("N"), "Risorse");
        Directory.CreateDirectory(Path.Combine(radice, "Slideshow"));
        Directory.CreateDirectory(Path.Combine(radice, "Privacy"));
        Directory.CreateDirectory(Path.Combine(radice, "WebView2"));
        File.WriteAllBytes(Path.Combine(radice, "logo.png"), Immagini.Png(40, 20));
        File.WriteAllBytes(Path.Combine(radice, "Slideshow", "01.png"), Immagini.Png(64, 36));
        File.WriteAllBytes(Path.Combine(radice, "Privacy", "sicurezza 1.png"), Immagini.Png(10, 10));
        foreach (var l in new[] { "IT", "EN", "DE" })
            File.WriteAllText(Path.Combine(radice, "Privacy", $"privacy_policy__ver_2026_12_07_{l}.html"),
                $"<p>Informativa {l}</p><img src=\"Privacy/sicurezza%201.png\">");
        File.WriteAllText(Path.Combine(radice, "WebView2", "segreto.txt"), "non deve uscire");
        return radice;
    }

    public void Dispose()
    {
        try { if (!_p.HasExited) _p.Kill(true); } catch { }
        _p.Dispose();
    }
}

/// <summary>Abilitazione della postazione dalla pagina /auth con un client HTTP senza cookie automatici.</summary>
public static class Abilitazione
{
    public const string CookieAntiforgery = "CA-Totem-Antiforgery";

    public sealed record Modulo(HttpResponseMessage Risposta, string Html, string? CookieToken, string? Token, string? Ritorno);

    /// <summary>GET dell'indirizzo dato (di solito .../auth?ritorno=...): token e campo ritorno del modulo.</summary>
    public static async Task<Modulo> ApriModuloAsync(HttpClient c, string url, Action<HttpRequestMessage>? prepara = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        prepara?.Invoke(req);
        var r = await c.SendAsync(req);
        var html = await r.Content.ReadAsStringAsync();
        var cookie = r.Headers.TryGetValues("Set-Cookie", out var sc)
            ? sc.Select(v => v.Split(';')[0]).FirstOrDefault(v => v.StartsWith(CookieAntiforgery + "="))
            : null;
        var token = System.Text.RegularExpressions.Regex.Match(html, "name=\"__token\" value=\"([^\"]*)\"");
        var ritorno = System.Text.RegularExpressions.Regex.Match(html, "name=\"ritorno\" value=\"([^\"]*)\"");
        return new Modulo(r, html, cookie,
            token.Success ? WebUtility.HtmlDecode(token.Groups[1].Value) : null,
            ritorno.Success ? WebUtility.HtmlDecode(ritorno.Groups[1].Value) : null);
    }

    /// <summary>POST del modulo col codice dato; ritorno null = quello del modulo.</summary>
    public static async Task<HttpResponseMessage> InviaAsync(HttpClient c, WebTotem w, Modulo m, string codice,
        string? ritorno = null, Action<HttpRequestMessage>? prepara = null)
    {
        var campi = new Dictionary<string, string> { ["codice"] = codice, ["ritorno"] = ritorno ?? m.Ritorno ?? "" };
        if (m.Token != null) campi["__token"] = m.Token;
        var req = new HttpRequestMessage(HttpMethod.Post, w.Radice + "auth") { Content = new FormUrlEncodedContent(campi) };
        if (m.CookieToken != null) req.Headers.Add("Cookie", m.CookieToken);
        prepara?.Invoke(req);
        return await c.SendAsync(req);
    }

    /// <summary>Modulo + invio: risposta del POST e cookie di postazione scritto (null se nessuno).</summary>
    public static async Task<(HttpResponseMessage Risposta, string? Cookie)> AbilitaAsync(HttpClient c, WebTotem w, string codice,
        string? ritorno = null, Action<HttpRequestMessage>? prepara = null)
    {
        var m = await ApriModuloAsync(c, w.Radice + "auth", prepara);
        var r = await InviaAsync(c, w, m, codice, ritorno, prepara);
        return (r, CookiePostazione(r));
    }

    public static string? CookiePostazione(HttpResponseMessage r) =>
        r.Headers.TryGetValues("Set-Cookie", out var sc)
            ? sc.FirstOrDefault(v => v.StartsWith("CA-Totem-Postazione="))
            : null;
}

public static class Immagini
{
    /// <summary>PNG RGB a tinta unita (per logo, slideshow e foto caricata dal dispositivo).</summary>
    public static byte[] Png(int l, int a)
    {
        static byte[] Blocco(string tipo, byte[] dati)
        {
            var b = new List<byte>();
            b.AddRange(BitConverter.GetBytes(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(dati.Length)));
            var td = Encoding.ASCII.GetBytes(tipo).Concat(dati).ToArray();
            b.AddRange(td);
            b.AddRange(BitConverter.GetBytes(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(Crc32(td))));
            return b.ToArray();
        }

        var ihdr = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0), l);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), a);
        ihdr[8] = 8; ihdr[9] = 2;
        var righe = new MemoryStream();
        for (var y = 0; y < a; y++)
        {
            righe.WriteByte(0);
            for (var x = 0; x < l; x++) { righe.WriteByte(0x20); righe.WriteByte(0x60); righe.WriteByte(0xA0); }
        }
        var compressi = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(compressi, System.IO.Compression.CompressionLevel.Optimal, true))
            z.Write(righe.ToArray());

        var png = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        png.AddRange(Blocco("IHDR", ihdr));
        png.AddRange(Blocco("IDAT", compressi.ToArray()));
        png.AddRange(Blocco("IEND", Array.Empty<byte>()));
        return png.ToArray();
    }

    private static int Crc32(byte[] d)
    {
        uint c = 0xFFFFFFFF;
        foreach (var b in d)
        {
            c ^= b;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        }
        return unchecked((int)~c);
    }

    /// <summary>Larghezza e altezza di un JPEG (marcatore SOF0/SOF2).</summary>
    public static (int L, int A) DimensioniJpeg(byte[] j)
    {
        var i = 2;
        while (i + 9 < j.Length)
        {
            if (j[i] != 0xFF) { i++; continue; }
            var m = j[i + 1];
            var len = (j[i + 2] << 8) | j[i + 3];
            if (m is 0xC0 or 0xC1 or 0xC2)
                return ((j[i + 7] << 8) | j[i + 8], (j[i + 5] << 8) | j[i + 6]);
            i += 2 + len;
        }
        return (0, 0);
    }
}
