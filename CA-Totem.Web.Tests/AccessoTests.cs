using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace CA_Totem.Web.Tests;

/// <summary>
/// Accesso senza login: abilitazione dalla pagina /auth, cookie, limite dei tentativi, filtro IP,
/// limite dei suggerimenti, file del cliente.
/// </summary>
public sealed class AccessoTests : IAsyncLifetime
{
    private const string NomeCookie = "CA-Totem-Postazione";

    private FintaCaApi _api = null!;
    private FintoWebRelay _relay = null!;

    public async Task InitializeAsync()
    {
        _api = await FintaCaApi.AvviaAsync();
        _relay = await FintoWebRelay.AvviaAsync();
    }

    public async Task DisposeAsync()
    {
        await _api.DisposeAsync();
        await _relay.DisposeAsync();
    }

    private static HttpClient Client() =>
        new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });

    private static async Task<string> CookieAsync(WebTotem w)
    {
        using var c = Client();
        var (r, cookie) = await Abilitazione.AbilitaAsync(c, w, WebTotem.Codice);
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.NotNull(cookie);
        return cookie!.Split(';')[0];
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient c, string url, string? cookie = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (cookie != null) req.Headers.Add("Cookie", cookie);
        return await c.SendAsync(req);
    }

    [Fact]
    public async Task Senza_cookie_pagine_a_auth_e_resto_403()
    {
        using var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta);
        using var c = Client();

        var pagine = new Dictionary<string, string>
        {
            [""] = "/totem/auth?ritorno=%2F",
            ["index.html"] = "/totem/auth?ritorno=%2Findex.html",
            ["booking.html?x=1&y=a%20b"] = "/totem/auth?ritorno=" + Uri.EscapeDataString("/booking.html?x=1&y=a%20b"),
        };
        foreach (var (p, atteso) in pagine)
        {
            var r = await c.GetAsync(w.Radice + p);
            Assert.True(r.StatusCode == HttpStatusCode.Redirect, $"{p}: {r.StatusCode}");
            Assert.Equal(atteso, r.Headers.Location!.ToString());
            Assert.Null(Abilitazione.CookiePostazione(r));
        }

        // Endpoint, script, file e risorse: 403 senza redirect
        foreach (var p in new[] { "totem-bridge.js", "common.css", "locale/locale.js", "risorse/logo.png", "api/suggerimenti/cognome?q=Ros" })
        {
            var r = await c.GetAsync(w.Radice + p);
            Assert.True(r.StatusCode == HttpStatusCode.Forbidden, $"{p}: {r.StatusCode}");
            Assert.Null(r.Headers.Location);
            Assert.Contains("Accesso non consentito", await r.Content.ReadAsStringAsync());
        }
        var post = await c.PostAsync(w.Radice + "api/registrazione", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
        Assert.Null(post.Headers.Location);

        // Cookie inventato: come nessun cookie
        Assert.Equal(HttpStatusCode.Redirect, (await GetAsync(c, w.Radice + "index.html", NomeCookie + "=inventato")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(c, w.Radice + "api/suggerimenti/cognome?q=Ros", NomeCookie + "=inventato")).StatusCode);
        Assert.Empty(_api.Richieste);
    }

    [Fact]
    public async Task Parametro_k_non_abilita_piu()
    {
        using var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta);
        using var c = Client();

        var r = await c.GetAsync(w.Radice + "?k=" + Uri.EscapeDataString(WebTotem.Codice));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.StartsWith("/totem/auth?ritorno=", r.Headers.Location!.ToString());
        Assert.Null(Abilitazione.CookiePostazione(r));

        var api = await c.GetAsync(w.Radice + "api/suggerimenti/cognome?q=Ros&k=" + Uri.EscapeDataString(WebTotem.Codice));
        Assert.Equal(HttpStatusCode.Forbidden, api.StatusCode);
        Assert.Null(Abilitazione.CookiePostazione(api));

        var js = await c.GetAsync(w.Radice + "totem-bridge.js?k=" + Uri.EscapeDataString(WebTotem.Codice));
        Assert.Equal(HttpStatusCode.Forbidden, js.StatusCode);
    }

    [Fact]
    public async Task Abilitazione_scrive_cookie_e_torna_alla_pagina()
    {
        using var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta);
        using var c = Client();

        // /totem senza barra => /totem/ conservando la query
        var senzaBarra = await c.GetAsync(w.Radice.TrimEnd('/') + "?x=1");
        Assert.Equal(HttpStatusCode.Redirect, senzaBarra.StatusCode);
        Assert.EndsWith("/totem/?x=1", senzaBarra.Headers.Location!.ToString());

        var pagina = await c.GetAsync(w.Radice + "booking.html?x=1");
        var verso = pagina.Headers.Location!.ToString();
        Assert.Equal("/totem/auth?ritorno=%2Fbooking.html%3Fx%3D1", verso);

        var m = await Abilitazione.ApriModuloAsync(c, new Uri(new Uri(w.Radice), verso).ToString());
        Assert.Equal(HttpStatusCode.OK, m.Risposta.StatusCode);
        Assert.Contains("Abilitazione postazione", m.Html);
        Assert.Contains("Codice postazione", m.Html);
        Assert.Contains("type=\"password\"", m.Html);
        Assert.Contains("autocomplete=\"off\"", m.Html);
        Assert.Contains(">Abilita</button>", m.Html);
        Assert.DoesNotContain("<script", m.Html);
        Assert.Equal("DENY", string.Join(",", m.Risposta.Headers.GetValues("X-Frame-Options")));
        Assert.True(m.Risposta.Headers.Contains("Content-Security-Policy"));
        Assert.Equal("/booking.html?x=1", m.Ritorno);
        Assert.NotNull(m.Token);
        Assert.NotNull(m.CookieToken);

        var r = await Abilitazione.InviaAsync(c, w, m, WebTotem.Codice);
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal("/totem/booking.html?x=1", r.Headers.Location!.ToString());
        var sc = Abilitazione.CookiePostazione(r)!.ToLowerInvariant();
        Assert.Contains("httponly", sc);
        Assert.Contains("samesite=strict", sc);
        Assert.Contains("path=/totem/", sc);
        Assert.Contains("expires=", sc);
        Assert.DoesNotContain("secure", sc);   // in HTTP il cookie non e' Secure
        Assert.DoesNotContain(WebTotem.Codice.ToLowerInvariant(), sc);
        var cookie = Abilitazione.CookiePostazione(r)!.Split(';')[0];

        foreach (var p in new[] { "", "index.html", "booking.html", "associa_referente.html", "common.css", "locale/locale.js" })
        {
            var risp = await GetAsync(c, w.Radice + p, cookie);
            Assert.True(risp.StatusCode == HttpStatusCode.OK, $"{p}: {risp.StatusCode}");
        }

        // Con cookie valido /auth torna alla pagina iniziale
        var auth = await GetAsync(c, w.Radice + "auth?ritorno=%2Fbooking.html", cookie);
        Assert.Equal(HttpStatusCode.Redirect, auth.StatusCode);
        Assert.Equal("/totem/", auth.Headers.Location!.ToString());

        // totem-bridge.js: variabili delle pagine, mai le credenziali della CA-Api
        var testo = await (await GetAsync(c, w.Radice + "totem-bridge.js", cookie)).Content.ReadAsStringAsync();
        Assert.Contains("window._requiredFields", testo);
        Assert.Contains("window._totemWeb", testo);
        Assert.Contains("risorse/Privacy/sicurezza%201.png", testo);
        Assert.Contains("window._logoUrl = \"risorse/logo.png\"", testo);
        Assert.Contains("risorse/Slideshow/01.png", testo);
        Assert.DoesNotContain("segreta", testo);
        Assert.DoesNotContain("api-totem", testo);
        Assert.DoesNotContain(_api.BaseUrl, testo);
    }

    [Fact]
    public async Task Codice_sbagliato_e_token_mancante()
    {
        using var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta);
        using var c = Client();

        var m = await Abilitazione.ApriModuloAsync(c, w.Radice + "auth?ritorno=%2Fbooking.html");
        var r = await Abilitazione.InviaAsync(c, w, m, "codice-sbagliato-xyz");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var html = await r.Content.ReadAsStringAsync();
        Assert.Contains("Codice non valido", html);
        Assert.Contains("name=\"codice\"", html);
        Assert.DoesNotContain("codice-sbagliato-xyz", html);
        Assert.Contains("name=\"ritorno\" value=\"/booking.html\"", html);
        Assert.Null(Abilitazione.CookiePostazione(r));

        // Codice giusto senza token antiforgery: rifiutato, nessun cookie
        var senzaToken = await Abilitazione.InviaAsync(c, w, m with { Token = null, CookieToken = null }, WebTotem.Codice);
        Assert.Equal(HttpStatusCode.BadRequest, senzaToken.StatusCode);
        Assert.Null(Abilitazione.CookiePostazione(senzaToken));

        // Codice vuoto
        var vuoto = await Abilitazione.InviaAsync(c, w, m, "");
        Assert.Contains("Codice non valido", await vuoto.Content.ReadAsStringAsync());
        Assert.Null(Abilitazione.CookiePostazione(vuoto));
    }

    [Fact]
    public async Task Blocco_dopo_troppi_tentativi()
    {
        using var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta);
        using var c = Client();
        var m = await Abilitazione.ApriModuloAsync(c, w.Radice + "auth");

        for (var i = 0; i < 5; i++)
        {
            var r = await Abilitazione.InviaAsync(c, w, m, "sbagliato-" + i);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Contains("Codice non valido", await r.Content.ReadAsStringAsync());
        }
        var sesto = await Abilitazione.InviaAsync(c, w, m, "sbagliato-5");
        Assert.Equal(HttpStatusCode.TooManyRequests, sesto.StatusCode);
        Assert.Contains("Troppi tentativi, riprovare fra qualche minuto", await sesto.Content.ReadAsStringAsync());

        // Durante il blocco il codice giusto non si verifica
        var giusto = await Abilitazione.InviaAsync(c, w, m, WebTotem.Codice);
        Assert.Equal(HttpStatusCode.TooManyRequests, giusto.StatusCode);
        Assert.Null(Abilitazione.CookiePostazione(giusto));
        var get = await c.GetAsync(w.Radice + "auth");
        Assert.Equal(HttpStatusCode.TooManyRequests, get.StatusCode);
        var html = await get.Content.ReadAsStringAsync();
        Assert.Contains("Troppi tentativi", html);
        Assert.DoesNotContain("name=\"codice\"", html);
        Assert.Contains("troppi tentativi di abilitazione", w.UscitaELog());
    }

    [Fact]
    public async Task Blocco_con_valori_da_configurazione()
    {
        using var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta,
            new Dictionary<string, string> { ["Accesso:TentativiMax"] = "2" });
        using var c = Client();
        var m = await Abilitazione.ApriModuloAsync(c, w.Radice + "auth");
        Assert.Equal(HttpStatusCode.OK, (await Abilitazione.InviaAsync(c, w, m, "a")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Abilitazione.InviaAsync(c, w, m, "b")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Abilitazione.InviaAsync(c, w, m, "c")).StatusCode);
    }

    [Fact]
    public async Task Ritorno_non_locale_ignorato()
    {
        using var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta);
        using var c = Client();
        foreach (var ritorno in new[] { "https://esempio.invalid/x", "//esempio.invalid/x", "/\\esempio.invalid", "\\\\esempio.invalid",
                                        "javascript:alert(1)", "http:/x", "booking.html", "/auth", " /index.html", "/a\r\nX: y" })
        {
            var m = await Abilitazione.ApriModuloAsync(c, w.Radice + "auth?ritorno=" + Uri.EscapeDataString(ritorno));
            Assert.True(m.Ritorno == "/", $"modulo {ritorno}: {m.Ritorno}");

            var r = await Abilitazione.InviaAsync(c, w, m, WebTotem.Codice, ritorno);
            Assert.True(r.StatusCode == HttpStatusCode.Redirect, $"{ritorno}: {r.StatusCode}");
            Assert.True(r.Headers.Location!.ToString() == "/totem/", $"{ritorno}: {r.Headers.Location}");
        }
    }

    [Fact]
    public async Task Senza_PathBase_in_radice()
    {
        using var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta, pathBase: "");
        using var c = Client();
        var r = await c.GetAsync(w.Radice + "booking.html");
        Assert.Equal("/auth?ritorno=%2Fbooking.html", r.Headers.Location!.ToString());

        var m = await Abilitazione.ApriModuloAsync(c, w.Radice + "auth?ritorno=%2Fbooking.html");
        var post = await Abilitazione.InviaAsync(c, w, m, WebTotem.Codice);
        Assert.Equal("/booking.html", post.Headers.Location!.ToString());
        var sc = Abilitazione.CookiePostazione(post)!;
        Assert.Contains("path=/;", sc.ToLowerInvariant() + ";");
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(c, w.Radice + "booking.html", sc.Split(';')[0])).StatusCode);
    }

    [Fact]
    public async Task File_del_cliente_solo_logo_slideshow_privacy()
    {
        using var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta);
        var cookie = await CookieAsync(w);
        using var c = Client();
        async Task<HttpStatusCode> Get(string p) => (await GetAsync(c, w.Radice + p, cookie)).StatusCode;
        Assert.Equal(HttpStatusCode.OK, await Get("risorse/logo.png"));
        Assert.Equal(HttpStatusCode.OK, await Get("risorse/Slideshow/01.png"));
        Assert.Equal(HttpStatusCode.OK, await Get("risorse/Privacy/sicurezza%201.png"));
        Assert.Equal(HttpStatusCode.NotFound, await Get("risorse/WebView2/segreto.txt"));
        Assert.Equal(HttpStatusCode.NotFound, await Get("risorse/Slideshow/..%2F..%2Fappsettings.json"));
        Assert.Equal(HttpStatusCode.NotFound, await Get("risorse/appsettings.json"));
    }

    [Fact]
    public async Task Filtro_ip()
    {
        using (var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta,
                   new Dictionary<string, string> { ["Accesso:IpAmmessi:0"] = "10.1.2.3", ["Accesso:IpAmmessi:1"] = "192.168.0.0/16" }))
        using (var c = Client())
        {
            // Fuori elenco: 403 anche per le pagine e per /auth, nessun redirect
            foreach (var p in new[] { "", "index.html", "auth" })
            {
                var r = await c.GetAsync(w.Radice + p);
                Assert.True(r.StatusCode == HttpStatusCode.Forbidden, $"{p}: {r.StatusCode}");
                Assert.Null(r.Headers.Location);
            }
            var post = await c.PostAsync(w.Radice + "auth", new FormUrlEncodedContent(new Dictionary<string, string> { ["codice"] = WebTotem.Codice }));
            Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
            Assert.Null(Abilitazione.CookiePostazione(post));

            // X-Forwarded-For non si considera senza proxy attendibili
            var req = new HttpRequestMessage(HttpMethod.Get, w.Radice + "auth");
            req.Headers.Add("X-Forwarded-For", "10.1.2.3");
            Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(req)).StatusCode);
        }

        using (var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta,
                   new Dictionary<string, string> { ["Accesso:IpAmmessi:0"] = "127.0.0.0/8", ["Accesso:IpAmmessi:1"] = "::1" }))
        using (var c = Client())
        {
            var (r, cookie) = await Abilitazione.AbilitaAsync(c, w, WebTotem.Codice);
            Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
            Assert.NotNull(cookie);
        }

        // Proxy attendibile: vale l'indirizzo in X-Forwarded-For
        using (var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta,
                   new Dictionary<string, string> { ["Accesso:IpAmmessi:0"] = "10.1.2.3", ["Accesso:ProxyAttendibili:0"] = "127.0.0.1" }))
        using (var c = Client())
        {
            var (r, cookie) = await Abilitazione.AbilitaAsync(c, w, WebTotem.Codice,
                prepara: q => q.Headers.Add("X-Forwarded-For", "10.1.2.3"));
            Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
            Assert.NotNull(cookie);
            var senza = await c.GetAsync(w.Radice + "auth");
            Assert.Equal(HttpStatusCode.Forbidden, senza.StatusCode);
        }
    }

    [Fact]
    public async Task Piu_postazioni_e_codice_tolto()
    {
        var due = new Dictionary<string, string>
        {
            ["Accesso:Postazioni:1:Nome"] = "Ingresso nord",
            ["Accesso:Postazioni:1:Codice"] = "secondo-codice-di-prova-abcdef"
        };
        string cookieNord;
        using (var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta, due))
        using (var c = Client())
        {
            var (r, cookie) = await Abilitazione.AbilitaAsync(c, w, "secondo-codice-di-prova-abcdef");
            Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
            cookieNord = cookie!.Split(';')[0];
            Assert.NotEqual(await CookieAsync(w), cookieNord);
            Assert.Contains("Ingresso nord abilitata", w.UscitaELog());
        }

        // Stesso cookie con il secondo codice tolto dalla configurazione: non vale piu'
        using (var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta))
        using (var c = Client())
        {
            Assert.Equal(HttpStatusCode.Redirect, (await GetAsync(c, w.Radice + "index.html", cookieNord)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(c, w.Radice + "totem-bridge.js", cookieNord)).StatusCode);
        }
    }

    [Fact]
    public async Task Suggerimenti_limitati_per_postazione()
    {
        using var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta);
        var cookie = await CookieAsync(w);
        using var c = Client();
        var stati = new List<HttpStatusCode>();
        for (var i = 0; i < 8; i++)
        {
            var r = await GetAsync(c, w.Radice + "api/suggerimenti/referente?q=Bia", cookie);
            stati.Add(r.StatusCode);
            if (i == 0)
            {
                var j = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
                Assert.Equal("showReferenteSuggestions", j["chiamate"]![0]!["funzione"]!.GetValue<string>());
                Assert.Equal(7, j["chiamate"]![0]!["argomenti"]![0]![0]!["id"]!.GetValue<int>());
            }
        }
        Assert.Equal(5, stati.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(3, stati.Count(s => s == HttpStatusCode.TooManyRequests));
        Assert.All(_api.Richieste.Where(r => r.Percorso.EndsWith("/referents")),
            r => Assert.StartsWith("Basic ", r.Autorizzazione));
    }

    [Fact]
    public async Task Codici_tessera_non_validi_respinti()
    {
        using var w = await WebTotem.AvviaAsync(_api.BaseUrl, _relay.Porta);
        var cookie = await CookieAsync(w);
        using var c = Client();
        foreach (var corpo in new[] { "{\"codice\":\"../x\"}", "{\"codice\":\"\"}", "{}" })
        {
            var req = new HttpRequestMessage(HttpMethod.Post, w.Radice + "api/tessera")
            { Content = new StringContent(corpo, Encoding.UTF8, "application/json") };
            req.Headers.Add("Cookie", cookie);
            Assert.Equal(HttpStatusCode.BadRequest, (await c.SendAsync(req)).StatusCode);
        }
        Assert.DoesNotContain(_api.Richieste, r => r.Percorso.Contains("validate"));
    }
}
