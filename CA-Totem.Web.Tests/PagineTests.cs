using System.Text.Json.Nodes;
using Microsoft.Playwright;
using Xunit;

namespace CA_Totem.Web.Tests;

/// <summary>
/// Pagine del totem in Edge headless (Playwright, canale msedge) contro la CA-Api finta e
/// SL-WebRelay finto. Le finestre restano invisibili.
/// </summary>
public sealed class PagineTests : IAsyncLifetime
{
    private FintaCaApi _api = null!;
    private FintoWebRelay _relay = null!;
    private IPlaywright _pw = null!;
    private IBrowser _browser = null!;

    public async Task InitializeAsync()
    {
        _api = await FintaCaApi.AvviaAsync();
        _relay = await FintoWebRelay.AvviaAsync();
        _pw = await Playwright.CreateAsync();
        _browser = await _pw.Chromium.LaunchAsync(new() { Channel = "msedge", Headless = true });
    }

    public async Task DisposeAsync()
    {
        await _browser.DisposeAsync();
        _pw.Dispose();
        await _api.DisposeAsync();
        await _relay.DisposeAsync();
    }

    private async Task<(IPage Pagina, List<string> Console)> ApriAsync(WebTotem w, string pagina, bool senzaFotocamera = false)
    {
        var ctx = await _browser.NewContextAsync(new() { ViewportSize = new() { Width = 1920, Height = 1080 } });
        ctx.SetDefaultTimeout(15000);
        if (senzaFotocamera)
            // Come Safari/iPad in HTTP: navigator.mediaDevices assente
            await ctx.AddInitScriptAsync("Object.defineProperty(Navigator.prototype, 'mediaDevices', { get: () => undefined, configurable: true });");
        var p = await ctx.NewPageAsync();
        var console = new List<string>();
        p.Console += (_, m) => { lock (console) console.Add($"{m.Type}: {m.Text} [{m.Location}]"); };
        p.PageError += (_, e) => { lock (console) console.Add("pageerror: " + e); };
        // Senza cookie la pagina richiesta porta al modulo di abilitazione, poi si torna a lei
        await p.GotoAsync(w.Radice + pagina);
        if (!p.Url.Contains("/auth?")) throw new InvalidOperationException("atteso il modulo di abilitazione: " + p.Url);
        await p.FillAsync("#codice", WebTotem.Codice);
        await p.ClickAsync("button[type=submit]");
        await p.WaitForURLAsync(u => !u.Contains("/auth"));
        if (!p.Url.EndsWith("/" + pagina)) throw new InvalidOperationException("ritorno non alla pagina richiesta: " + p.Url);
        return (p, console);
    }

    // WaitForFunction valuta stringhe nella pagina, vietato dalla Content-Security-Policy: si interroga da fuori
    private static async Task AttendiAsync(IPage p, string condizione, int ms = 10000)
    {
        for (var t = 0; t < ms; t += 100)
        {
            if (await p.EvaluateAsync<bool>(condizione)) return;
            await Task.Delay(100);
        }
        throw new TimeoutException("condizione non verificata: " + condizione);
    }

    // La tastiera virtuale della pagina copre il pulsante d'invio: si toglie il fuoco e si attende che sparisca
    private static async Task ClicAsync(IPage p, string selettore)
    {
        await p.EvaluateAsync("() => { if (document.activeElement) document.activeElement.blur(); }");
        await AttendiAsync(p, "!document.querySelector('.kb') || document.querySelector('.kb').classList.contains('hidden')");
        await p.ClickAsync(selettore);
    }

    private static Dictionary<string, string> Funzioni(bool foto, bool tessera, bool fotoDaDispositivo = false) => new()
    {
        ["Funzioni:Foto"] = foto ? "true" : "false",
        ["Funzioni:Tessera"] = tessera ? "true" : "false",
        ["Funzioni:FotoDaDispositivo"] = fotoDaDispositivo ? "true" : "false",
        ["RequiredFields:0"] = "nome",
        ["RequiredFields:1"] = "azienda",
    };

    private async Task<JsonNode> AttendiRegistrazioneAsync()
    {
        for (var i = 0; i < 100; i++)
        {
            var r = _api.Registrazioni.FirstOrDefault();
            if (r != null) return r;
            await Task.Delay(100);
        }
        throw new TimeoutException("nessuna registrazione arrivata alla CA-Api finta");
    }

    [Fact]
    public async Task Home_slideshow_logo_e_privacy()
    {
        using var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta);
        var (p, console) = await ApriAsync(w, "index.html");
        await AttendiAsync(p, "document.getElementById('heroImg').src.includes('risorse/Slideshow/01.png')");
        await AttendiAsync(p, "document.getElementById('logoCliente').naturalWidth === 40");
        await p.ClickAsync("#btnNew");
        await p.WaitForSelectorAsync("#privacyText img");
        await AttendiAsync(p, "document.querySelector('#privacyText img').naturalWidth === 10");
        Assert.Contains("Informativa IT", await p.InnerTextAsync("#privacyText"));
        // Nessun errore, comprese le violazioni della Content-Security-Policy
        // favicon.ico si chiede alla radice del sito, fuori dall'applicazione /totem
        var errori = console.Where(m => (m.StartsWith("pageerror") || m.StartsWith("error")) && !m.Contains("/favicon.ico")).ToList();
        Assert.True(errori.Count == 0, string.Join("\n", errori));
    }

    [Fact]
    public async Task Registrazione_senza_foto_e_senza_tessera_con_suggerimenti()
    {
        using var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta, Funzioni(foto: false, tessera: false));
        var (p, console) = await ApriAsync(w, "booking.html");

        Assert.False(await p.IsVisibleAsync("#colonnaFoto"));
        Assert.False(await p.IsVisibleAsync("#campoTessera"));

        // Suggerimenti sul cognome (compila nome, email, azienda)
        await p.FillAsync("#cognome", "Ros");
        await p.WaitForSelectorAsync("#cognomeSuggestions .suggestion-item");
        await p.DispatchEventAsync("#cognomeSuggestions .suggestion-item", "mousedown");
        Assert.Equal("Mario", await p.InputValueAsync("#nome"));
        Assert.Equal("ACME", await p.InputValueAsync("#azienda"));

        // Suggerimenti sul referente
        await p.FillAsync("#referente", "Bia");
        await p.WaitForSelectorAsync("#referenteSuggestions .suggestion-item");
        await p.DispatchEventAsync("#referenteSuggestions .suggestion-item", "mousedown");
        Assert.Equal("7", await p.InputValueAsync("#idReferente"));

        await ClicAsync(p, "#btnSend");
        await p.WaitForSelectorAsync("#successOverlay:not(.hidden)");

        var reg = await AttendiRegistrazioneAsync();
        Assert.Equal(14, reg["plantId"]!.GetValue<int>());
        Assert.Equal("Rossi", reg["lastName"]!.GetValue<string>());
        Assert.Equal(7, reg["referentId"]!.GetValue<int>());
        Assert.Null(reg["photo"]);
        Assert.Null(reg["idPoolTitoloVisitatore"]);
        Assert.Equal("2026_12_07_IT", reg["termsVersion"]!.GetValue<string>());
        Assert.DoesNotContain(console, m => m.StartsWith("pageerror"));
    }

    [Fact]
    public async Task Registrazione_con_tessera_letta_da_webrelay()
    {
        using var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta, Funzioni(foto: false, tessera: true));
        var (p, _) = await ApriAsync(w, "booking.html");
        await p.FillAsync("#nome", "Luca");
        await p.FillAsync("#azienda", "Beta");

        _relay.Carta = "01E240";
        await ClicAsync(p, "#btnReadBadge");
        await AttendiAsync(p, "document.getElementById('badgeNumero').value === 'V-01'");
        Assert.True(await p.IsHiddenAsync("#badgeOverlay"));
        _relay.Carta = "";

        await ClicAsync(p, "#btnSend");
        await p.WaitForSelectorAsync("#successOverlay:not(.hidden)");
        var reg = await AttendiRegistrazioneAsync();
        Assert.Equal(55, reg["idPoolTitoloVisitatore"]!.GetValue<int>());
        Assert.Contains(_api.Richieste, r => r.Percorso.EndsWith("/visitor-badges/validate"));
    }

    [Fact]
    public async Task Tessera_senza_webrelay_lettore_non_disponibile()
    {
        using var w = await WebTotem.AvviaAsync(_api.BaseUrl, Porte.Libera(), Funzioni(foto: false, tessera: true));
        var (p, _) = await ApriAsync(w, "booking.html");
        await ClicAsync(p, "#btnReadBadge");
        await p.WaitForSelectorAsync("#errorOverlay:not(.hidden)");
        var testo = await p.InnerTextAsync("#errorMessage");
        var atteso = await p.EvaluateAsync<string>("t('booking.badge.error.readerUnavailable')");
        Assert.Equal(atteso, testo);
    }

    [Fact]
    public async Task Associa_referente_e_fine_visita_con_badge_simulato()
    {
        using var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta);
        _relay.Carta = "01E240";   // tessera del visitatore
        var (p, console) = await ApriAsync(w, "associa_referente.html");

        await p.WaitForSelectorAsync("#cardVisitorData:not(.hidden)");
        Assert.Equal("Rossi Mario", await p.InnerTextAsync("#vNome"));
        _relay.Carta = "";

        // Associa: scansione del badge del referente
        await p.ClickAsync("#visitorActions .btn-action-primary");
        await p.WaitForSelectorAsync("#cardScanReferent:not(.hidden)");
        _relay.Carta = "09FBF1";
        await p.WaitForSelectorAsync("#feedbackOverlay:not(.hidden)");
        Assert.Contains("Bianchi Anna", await p.InnerTextAsync("#feedbackMessage"));
        _relay.Carta = "";

        var assegna = _api.Richieste.Single(r => r.Percorso.EndsWith("/assign-referent"));
        Assert.Equal($"/api/v1/visit-requests/{FintaCaApi.IdRichiesta}/assign-referent", assegna.Percorso);
        Assert.Equal(FintaCaApi.TesseraReferente, JsonNode.Parse(assegna.Corpo)!["referentBadgeCode"]!.GetValue<string>());

        // Fine visita: si chiama direttamente l'azione come la pagina
        await p.EvaluateAsync($"window.chrome.webview.postMessage({{ action: 'assoc_end_visit', visitRequestId: {FintaCaApi.IdRichiesta} }})");
        await p.WaitForSelectorAsync("#endVisitOverlay:not(.hidden)");
        Assert.Contains(_api.Richieste, r => r.Percorso == $"/api/v1/visit-requests/{FintaCaApi.IdRichiesta}/end");
        Assert.DoesNotContain(console, m => m.StartsWith("pageerror"));
    }

    [Fact]
    public async Task Senza_fotocamera_e_senza_ripiego_niente_foto()
    {
        using var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta, Funzioni(foto: true, tessera: false, fotoDaDispositivo: false));
        var (p, console) = await ApriAsync(w, "booking.html", senzaFotocamera: true);
        Assert.False(await p.IsVisibleAsync("#colonnaFoto"));
        Assert.Contains(console, m => m.Contains("Fotocamera non disponibile") && m.Contains("senza foto"));

        await p.FillAsync("#nome", "Sara");
        await p.FillAsync("#azienda", "Gamma");
        await ClicAsync(p, "#btnSend");
        await p.WaitForSelectorAsync("#successOverlay:not(.hidden)");
        Assert.Null((await AttendiRegistrazioneAsync())["photo"]);
    }

    [Fact]
    public async Task Senza_fotocamera_con_ripiego_foto_dal_dispositivo()
    {
        using var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta,
            new Dictionary<string, string>(Funzioni(foto: true, tessera: false, fotoDaDispositivo: true)) { ["RequiredFields:2"] = "immagine" });
        var (p, console) = await ApriAsync(w, "booking.html", senzaFotocamera: true);
        Assert.True(await p.IsVisibleAsync("#colonnaFoto"));
        Assert.True(await p.IsVisibleAsync("#btnScan"));
        Assert.Contains(console, m => m.Contains("fotocamera del dispositivo"));

        await p.FillAsync("#nome", "Ugo");
        await p.FillAsync("#azienda", "Delta");

        // Foto obbligatoria e assente: errore
        await ClicAsync(p, "#btnSend");
        await p.WaitForSelectorAsync("#errorOverlay:not(.hidden)");
        await p.ClickAsync("#btnErrorClose");

        // Il pulsante apre la scelta del file (capture); si carica un'immagine 800x1000
        var scelta = p.WaitForFileChooserAsync();
        await ClicAsync(p, "#btnScan");
        var fc = await scelta;
        await fc.SetFilesAsync(new FilePayload { Name = "foto.png", MimeType = "image/png", Buffer = Immagini.Png(800, 1000) });
        await p.WaitForSelectorAsync("#previewImg[src^='data:image/jpeg']");
        Assert.True(await p.IsVisibleAsync("#btnDeleteScan"));

        await ClicAsync(p, "#btnSend");
        await p.WaitForSelectorAsync("#successOverlay:not(.hidden)");
        var foto = Convert.FromBase64String((await AttendiRegistrazioneAsync())["photo"]!.GetValue<string>());
        Assert.Equal((1280, 720), Immagini.DimensioniJpeg(foto));
    }

    [Fact]
    public async Task Pagine_nel_browser_senza_azioni_sul_programma()
    {
        // La pagina d'avvio del programma non deve cambiare: nel WebView2 il ponte non fa nulla.
        using var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta);
        var (p, _) = await ApriAsync(w, "index.html");
        var ctx = p.Context;
        var p2 = await ctx.NewPageAsync();
        await p2.AddInitScriptAsync("window.chrome = { webview: { postMessage: function (m) { window.__inviati = (window.__inviati || []).concat([m]); } } };");
        await p2.GotoAsync(w.Radice + "booking.html");
        await p2.ClickAsync("#btnReadBadge");
        var inviati = await p2.EvaluateAsync<int>("(window.__inviati || []).length");
        Assert.Equal(1, inviati);
        Assert.Equal("badge_start_scan", await p2.EvaluateAsync<string>("window.__inviati[0].action"));
        Assert.Equal(0, _relay.Letture);
    }
}
