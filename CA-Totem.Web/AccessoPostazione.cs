using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;

namespace CA_Totem.Web;

/// <summary>
/// Accesso alla pagina senza login.
///   1. Filtro IP facoltativo (IpAmmessi vuoto = nessun filtro): fuori elenco sempre 403.
///   2. Pagina /auth: modulo col codice della postazione. Codice giusto => cookie HttpOnly
///      (Secure in HTTPS, SameSite Strict) e ritorno alla pagina richiesta. Piu' di TentativiMax
///      codici sbagliati nella finestra dallo stesso IP => blocco per BloccoMinuti.
///   3. Ogni altra richiesta vuole il cookie valido di una postazione: senza, le pagine HTML si
///      ridirigono a /auth?ritorno=..., il resto (endpoint, script, file) risponde 403.
/// Il cookie contiene un'impronta HMAC del codice: cambiando o togliendo il codice in configurazione
/// il cookie smette di valere.
/// </summary>
public sealed class AccessoPostazione
{
    public const string NomeCookie = "CA-Totem-Postazione";
    public const string ChiavePostazione = "CA-Totem.Postazione";
    public const string PercorsoAuth = "/auth";
    private const string CampoCodice = "codice";
    private const string CampoRitorno = "ritorno";

    private readonly RequestDelegate _next;
    private readonly ILogger<AccessoPostazione> _logger;
    private readonly AccessoSettings _accesso;
    private readonly IAntiforgery _antiforgery;
    private readonly LimiteTentativi _tentativi;
    private readonly List<IPNetwork> _retiAmmesse = new();
    private readonly List<(string Nome, byte[] Codice, string Impronta)> _postazioni = new();

    public AccessoPostazione(RequestDelegate next, IOptions<ImpostazioniWeb> opzioni, IAntiforgery antiforgery,
        ILogger<AccessoPostazione> logger)
    {
        _next = next;
        _logger = logger;
        _accesso = opzioni.Value.Accesso;
        _antiforgery = antiforgery;
        _tentativi = new LimiteTentativi(_accesso);

        foreach (var voce in _accesso.IpAmmessi)
        {
            if (TryParseRete(voce, out var rete)) _retiAmmesse.Add(rete);
            else _logger.LogError("Accesso: indirizzo o rete non valida in IpAmmessi: {Voce}", voce);
        }
        if (_accesso.IpAmmessi.Count > 0 && _retiAmmesse.Count == 0)
            _logger.LogError("Accesso: IpAmmessi senza voci valide, ogni richiesta sara' rifiutata");

        foreach (var p in _accesso.Postazioni)
        {
            if (string.IsNullOrWhiteSpace(p.Codice))
            {
                _logger.LogError("Accesso: postazione {Nome} senza codice, ignorata", p.Nome);
                continue;
            }
            if (p.Codice.Length < 16)
                _logger.LogWarning("Accesso: il codice della postazione {Nome} e' corto (meno di 16 caratteri)", p.Nome);
            var nome = string.IsNullOrWhiteSpace(p.Nome) ? $"postazione{_postazioni.Count + 1}" : p.Nome.Trim();
            var codice = Encoding.UTF8.GetBytes(p.Codice);
            _postazioni.Add((nome, codice, Impronta(nome, codice)));
        }
        if (_postazioni.Count == 0)
            _logger.LogError("Accesso: nessuna postazione configurata (Accesso:Postazioni), ogni richiesta sara' rifiutata");
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (ip is { IsIPv4MappedToIPv6: true }) ip = ip.MapToIPv4();

        if (_accesso.IpAmmessi.Count > 0 && (ip == null || !_retiAmmesse.Any(r => r.Contains(ip))))
        {
            _logger.LogWarning("Accesso negato: indirizzo {Ip} non ammesso ({Path})", ip, ctx.Request.Path);
            await NegaAsync(ctx, "Rivolgersi all'amministratore.");
            return;
        }

        var cookie = ctx.Request.Cookies[NomeCookie];
        var daCookie = cookie == null ? null : TrovaPerImpronta(cookie);

        if (string.Equals(ctx.Request.Path.Value, PercorsoAuth, StringComparison.OrdinalIgnoreCase))
        {
            await AbilitazioneAsync(ctx, ip?.ToString() ?? "?", daCookie != null);
            return;
        }

        if (daCookie == null)
        {
            if (PaginaHtml(ctx.Request))
            {
                var ritorno = ctx.Request.Path.ToUriComponent() + ctx.Request.QueryString.ToUriComponent();
                ctx.Response.Headers.CacheControl = "no-store";
                ctx.Response.Redirect(ctx.Request.PathBase.ToUriComponent() + PercorsoAuth + "?" + CampoRitorno + "=" + Uri.EscapeDataString(ritorno));
                return;
            }
            _logger.LogWarning("Accesso negato: nessun cookie di postazione valido da {Ip} ({Path})", ip, ctx.Request.Path);
            await NegaAsync(ctx, "Aprire l'indirizzo del totem per inserire il codice della postazione, o rivolgersi all'amministratore.");
            return;
        }

        ctx.Items[ChiavePostazione] = daCookie;
        await _next(ctx);
    }

    /// <summary>Pagina HTML del totem: GET/HEAD della radice, di una cartella o di un file .html.</summary>
    private static bool PaginaHtml(HttpRequest r)
    {
        if (!HttpMethods.IsGet(r.Method) && !HttpMethods.IsHead(r.Method)) return false;
        var p = r.Path.Value ?? "";
        return p.Length == 0 || p.EndsWith('/') ||
               p.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
               p.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Percorso locale dell'applicazione ("/pagina.html?x=1"); ogni altra forma (URL assoluto, "//host",
    /// barre rovesciate, caratteri non ASCII stampabili: il percorso arriva gia' codificato) vale la pagina iniziale.
    /// </summary>
    public static string RitornoLocale(string? ritorno)
    {
        if (string.IsNullOrEmpty(ritorno) || ritorno.Length > 2000) return "/";
        if (ritorno[0] != '/') return "/";
        if (ritorno.Length > 1 && (ritorno[1] == '/' || ritorno[1] == '\\')) return "/";
        if (ritorno.Any(c => c < '!' || c > '~' || c == '\\')) return "/";
        var percorso = ritorno.Split('?', 2)[0];
        if (percorso.Contains(':')) return "/";
        if (string.Equals(percorso, PercorsoAuth, StringComparison.OrdinalIgnoreCase)) return "/";
        return ritorno;
    }

    private async Task AbilitazioneAsync(HttpContext ctx, string ip, bool giaAbilitata)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        var radice = ctx.Request.PathBase.ToUriComponent() + "/";

        if (giaAbilitata)
        {
            ctx.Response.Redirect(radice);
            return;
        }

        var post = HttpMethods.IsPost(ctx.Request.Method);
        if (!post && !HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method))
        {
            ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        if (_tentativi.Bloccato(ip))
        {
            if (post) _logger.LogWarning("Accesso: tentativo di abilitazione da {Ip} durante il blocco, codice non verificato", ip);
            await PaginaBloccoAsync(ctx);
            return;
        }

        if (!post)
        {
            await PaginaModuloAsync(ctx, RitornoLocale(ctx.Request.Query[CampoRitorno].ToString()), null, StatusCodes.Status200OK);
            return;
        }

        if (!ctx.Request.HasFormContentType)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
        var ritorno = RitornoLocale(form[CampoRitorno].ToString());

        try
        {
            await _antiforgery.ValidateRequestAsync(ctx);
        }
        catch (AntiforgeryValidationException)
        {
            _logger.LogWarning("Accesso: modulo di abilitazione senza token valido da {Ip}", ip);
            await PaginaModuloAsync(ctx, ritorno, "Richiesta scaduta, riprovare.", StatusCodes.Status400BadRequest);
            return;
        }

        var postazione = TrovaPerCodice(form[CampoCodice].ToString());
        if (postazione == null)
        {
            _logger.LogWarning("Accesso: tentativo di abilitazione fallito da {Ip}", ip);
            if (_tentativi.RegistraSbagliato(ip))
            {
                _logger.LogWarning("Accesso: troppi tentativi di abilitazione da {Ip}, blocco di {Minuti} minuti", ip, Math.Max(1, _accesso.BloccoMinuti));
                await PaginaBloccoAsync(ctx);
                return;
            }
            await PaginaModuloAsync(ctx, ritorno, "Codice non valido", StatusCodes.Status200OK);
            return;
        }

        ctx.Response.Cookies.Append(NomeCookie, postazione.Value.Impronta, new CookieOptions
        {
            HttpOnly = true,
            Secure = ctx.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = radice,
            Expires = DateTimeOffset.UtcNow.AddDays(Math.Max(1, _accesso.DurataCookieGiorni)),
            IsEssential = true
        });
        _logger.LogInformation("Accesso: postazione {Nome} abilitata da {Ip}", postazione.Value.Nome, ip);
        ctx.Response.Redirect(ctx.Request.PathBase.ToUriComponent() + ritorno);
    }

    private async Task PaginaModuloAsync(HttpContext ctx, string ritorno, string? errore, int stato)
    {
        var token = _antiforgery.GetAndStoreTokens(ctx);
        var corpo = new StringBuilder();
        corpo.Append("<form method=\"post\" action=\"auth\" autocomplete=\"off\">");
        if (errore != null) corpo.Append("<p class=\"errore\" role=\"alert\">").Append(WebUtility.HtmlEncode(errore)).Append("</p>");
        corpo.Append("<label for=\"codice\">Codice postazione</label>")
             .Append("<input id=\"codice\" name=\"").Append(CampoCodice)
             .Append("\" type=\"password\" autocomplete=\"off\" autofocus required>")
             .Append("<input type=\"hidden\" name=\"").Append(CampoRitorno).Append("\" value=\"")
             .Append(WebUtility.HtmlEncode(ritorno)).Append("\">")
             .Append("<input type=\"hidden\" name=\"").Append(WebUtility.HtmlEncode(token.FormFieldName))
             .Append("\" value=\"").Append(WebUtility.HtmlEncode(token.RequestToken)).Append("\">")
             .Append("<button type=\"submit\">Abilita</button></form>");
        await ScriviPaginaAsync(ctx, stato, corpo.ToString());
    }

    private static Task PaginaBloccoAsync(HttpContext ctx) =>
        ScriviPaginaAsync(ctx, StatusCodes.Status429TooManyRequests,
            "<p class=\"errore\" role=\"alert\">Troppi tentativi, riprovare fra qualche minuto.</p>");

    private static async Task ScriviPaginaAsync(HttpContext ctx, int stato, string corpo)
    {
        ctx.Response.StatusCode = stato;
        ctx.Response.ContentType = "text/html; charset=utf-8";
        if (HttpMethods.IsHead(ctx.Request.Method)) return;
        await ctx.Response.WriteAsync(
            "<!doctype html><html lang=\"it\"><head><meta charset=\"utf-8\">" +
            "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
            "<title>Abilitazione postazione</title><style>" +
            "*{box-sizing:border-box}" +
            "html,body{margin:0;height:100%;font-family:system-ui,Segoe UI,Roboto,Arial,sans-serif;background:#f2f4f8;color:#111827}" +
            "body{display:flex;align-items:center;justify-content:center;padding:20px}" +
            ".scheda{background:#fff;border:1px solid #dcdfe6;border-top:6px solid rgb(0,44,97);border-radius:18px;" +
            "box-shadow:0 6px 14px rgba(0,0,0,.10);padding:32px;width:100%;max-width:440px}" +
            "h1{margin:0 0 24px;font-size:26px;font-weight:900;color:rgb(0,44,97)}" +
            "label{display:block;font-size:18px;font-weight:600;color:#374151;margin-bottom:8px}" +
            "input[type=password]{width:100%;height:50px;font-size:20px;padding:0 14px;border:1px solid #dcdfe6;border-radius:12px}" +
            "input[type=password]:focus{outline:none;border-color:rgb(0,44,97);box-shadow:0 0 0 3px rgba(0,44,97,.15)}" +
            "button{margin-top:20px;width:100%;height:54px;font-size:20px;font-weight:700;color:#fff;background:rgb(0,44,97);" +
            "border:0;border-radius:12px;cursor:pointer}" +
            "button:hover{background:rgb(0,30,70)}" +
            ".errore{margin:0 0 18px;padding:12px 14px;border-radius:12px;background:#fdecec;color:#b42318;font-weight:600}" +
            "</style></head><body><main class=\"scheda\"><h1>Abilitazione postazione</h1>" +
            corpo +
            "</main></body></html>");
    }

    private (string Nome, byte[] Codice, string Impronta)? TrovaPerCodice(string codice)
    {
        if (string.IsNullOrEmpty(codice)) return null;
        var dato = Encoding.UTF8.GetBytes(codice);
        foreach (var p in _postazioni)
            if (CryptographicOperations.FixedTimeEquals(p.Codice, dato)) return p;
        return null;
    }

    private string? TrovaPerImpronta(string impronta)
    {
        var dato = Encoding.ASCII.GetBytes(impronta);
        foreach (var p in _postazioni)
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(p.Impronta), dato)) return p.Nome;
        return null;
    }

    private static string Impronta(string nome, byte[] codice)
    {
        var hmac = HMACSHA256.HashData(codice, Encoding.UTF8.GetBytes("CA-Totem.Web/postazione/" + nome));
        return Convert.ToBase64String(hmac).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Indirizzo singolo (IPv4/IPv6) o rete CIDR.</summary>
    public static bool TryParseRete(string? voce, out IPNetwork rete)
    {
        rete = default;
        if (string.IsNullOrWhiteSpace(voce)) return false;
        voce = voce.Trim();
        if (voce.Contains('/')) return IPNetwork.TryParse(voce, out rete);
        if (!IPAddress.TryParse(voce, out var ip)) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        rete = new IPNetwork(ip, ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128);
        return true;
    }

    private static async Task NegaAsync(HttpContext ctx, string indicazione)
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync(
            "<!doctype html><html lang=\"it\"><head><meta charset=\"utf-8\"><title>Accesso non consentito</title></head>" +
            "<body style=\"font-family:sans-serif;text-align:center;padding-top:15vh;color:#333\">" +
            "<h1>Accesso non consentito</h1>" +
            "<p>Questa postazione non &egrave; abilitata al totem visitatori. " + WebUtility.HtmlEncode(indicazione) + "</p>" +
            "</body></html>");
    }
}
