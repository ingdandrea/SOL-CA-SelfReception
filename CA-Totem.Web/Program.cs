using System.Net;
using System.Text.Json;
using System.Threading.RateLimiting;
using CA_Totem.Core;
using CA_Totem.Web;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Serilog;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});

builder.Host.UseSerilog((ctx, lc) => lc.ReadFrom.Configuration(ctx.Configuration));

builder.Services.Configure<ImpostazioniWeb>(builder.Configuration);
var impostazioni = builder.Configuration.Get<ImpostazioniWeb>() ?? new ImpostazioniWeb();

builder.Services.AddSingleton<PagineTotem>();

// Token del modulo di abilitazione della postazione (/auth)
builder.Services.AddAntiforgery(o =>
{
    o.Cookie.Name = "CA-Totem-Antiforgery";
    o.FormFieldName = "__token";
    o.SuppressXFrameOptionsHeader = true;
});
builder.Services.AddSingleton(sp => new ServizioVisite(
    sp.GetRequiredService<IOptions<ImpostazioniWeb>>().Value.Api,
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("CA_Totem.Web.ServizioVisite")));

// Suggerimenti (cognome, referente): limite per postazione
const string PoliticaSuggerimenti = "suggerimenti";
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy(PoliticaSuggerimenti, ctx =>
    {
        var chiave = ctx.Items[AccessoPostazione.ChiavePostazione] as string
                     ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
        var lim = impostazioni.Accesso.Suggerimenti;
        return RateLimitPartition.GetFixedWindowLimiter(chiave, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = Math.Max(1, lim.MaxRichieste),
            Window = TimeSpan.FromSeconds(Math.Max(1, lim.FinestraSecondi)),
            QueueLimit = 0
        });
    });
});

// X-Forwarded-For solo dai proxy indicati in configurazione
var proxy = impostazioni.Accesso.ProxyAttendibili
    .Select(p => IPAddress.TryParse(p?.Trim(), out var ip) ? ip : null)
    .Where(ip => ip != null)
    .ToList();
if (proxy.Count > 0)
{
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        o.KnownProxies.Clear();
        o.KnownIPNetworks.Clear();
        foreach (var ip in proxy) o.KnownProxies.Add(ip!);
    });
}

var app = builder.Build();
var log = app.Logger;
log.LogInformation("Avvio CA-Totem.Web");

if (proxy.Count > 0)
    app.UseForwardedHeaders();

// In IIS il percorso dell'applicazione (/totem) lo imposta il modulo; con Kestrel da solo si puo'
// indicare con la chiave PathBase (es. "/totem") per provare gli stessi indirizzi.
var pathBase = builder.Configuration["PathBase"];
if (!string.IsNullOrWhiteSpace(pathBase))
    app.UsePathBase(pathBase);

// Intestazioni di sicurezza su ogni risposta
var portaRelay = impostazioni.WebRelay.Port;
app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["X-Frame-Options"] = "DENY";
    h["Referrer-Policy"] = "no-referrer";
    h["Permissions-Policy"] = "camera=(self), microphone=(), geolocation=()";
    h["Content-Security-Policy"] =
        "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data: blob:; media-src 'self' blob:; font-src 'self' data:; " +
        $"connect-src 'self' ws://localhost:{portaRelay} ws://127.0.0.1:{portaRelay}; " +
        "frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
    await next();
});

// /totem => /totem/ : le pagine usano indirizzi relativi
app.Use(async (ctx, next) =>
{
    if (!ctx.Request.Path.HasValue || ctx.Request.Path.Value == "")
    {
        ctx.Response.Redirect(ctx.Request.PathBase + "/" + ctx.Request.QueryString);
        return;
    }
    await next();
});

app.UseMiddleware<AccessoPostazione>();
app.UseRateLimiter();

var pagine = app.Services.GetRequiredService<PagineTotem>();

// totem-bridge.js: variabili globali delle pagine + ponte
app.Use(async (ctx, next) =>
{
    if (string.Equals(ctx.Request.Path.Value, "/totem-bridge.js", StringComparison.OrdinalIgnoreCase))
    {
        ctx.Response.ContentType = "text/javascript; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-store";
        await ctx.Response.WriteAsync(pagine.ScriptPonte);
        return;
    }
    await next();
});

// Pagine del totem
var fileHtml = new PhysicalFileProvider(pagine.CartellaHtml);
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileHtml, DefaultFileNames = { "index.html" } });
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = fileHtml,
    OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache"
});

// File del cliente: logo, Slideshow, Privacy
var tipi = new FileExtensionContentTypeProvider();
app.MapGet("/risorse/{**percorso}", (string? percorso) =>
{
    var file = pagine.FileRisorsa(percorso);
    if (file == null) return Results.NotFound();
    if (!tipi.TryGetContentType(file, out var tipo)) tipo = "application/octet-stream";
    return Results.File(file, tipo);
});

var servizio = app.Services.GetRequiredService<ServizioVisite>();
var opzioniJson = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

// ===== Suggerimenti =====
app.MapGet("/api/suggerimenti/cognome", async (HttpContext ctx, string? q) =>
{
    var chiamata = string.IsNullOrWhiteSpace(q) || q.Length > 100 ? null : await servizio.SuggerimentiCognomeAsync(q);
    await RispostaTotem.ScriviAsync(ctx, false, chiamata);
}).RequireRateLimiting(PoliticaSuggerimenti);

app.MapGet("/api/suggerimenti/referente", async (HttpContext ctx, string? q) =>
{
    var chiamata = string.IsNullOrWhiteSpace(q) || q.Length > 100 ? null : await servizio.SuggerimentiReferenteAsync(q);
    await RispostaTotem.ScriviAsync(ctx, false, chiamata);
}).RequireRateLimiting(PoliticaSuggerimenti);

// ===== Tessere lette dal lettore della postazione =====
// Come nel loop di lettura del programma: un errore inatteso si scrive nel log e la scansione continua.
async Task ElaboraTesseraAsync(HttpContext ctx, string? codice, Func<string, CancellationToken, Task<EsitoTessera>> elabora)
{
    if (!CodiceTesseraValido(codice))
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    try
    {
        var esito = await elabora(codice!, ctx.RequestAborted);
        await RispostaTotem.ScriviAsync(ctx, esito.Fermati, esito.Chiamata);
    }
    catch (Exception ex) when (ex is not OperationCanceledException || !ctx.RequestAborted.IsCancellationRequested)
    {
        log.LogWarning(ex, "Reader: errore durante polling");
        await RispostaTotem.ScriviAsync(ctx, false);
    }
}

app.MapPost("/api/tessera", (HttpContext ctx, RichiestaTessera r) =>
    ElaboraTesseraAsync(ctx, r.Codice, servizio.ValidaTesseraVisitatoreAsync));

app.MapPost("/api/associa/visitatore", (HttpContext ctx, RichiestaTessera r) =>
    ElaboraTesseraAsync(ctx, r.Codice, servizio.CercaVisitaDaTesseraAsync));

app.MapPost("/api/associa/referente", async (HttpContext ctx, RichiestaTessera r) =>
{
    if (r.VisitRequestId is not > 0) { ctx.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
    var id = r.VisitRequestId.Value;
    await ElaboraTesseraAsync(ctx, r.Codice, (c, ct) => servizio.AssegnaReferenteAsync(id, c, ct));
});

// ===== Fine visita e registrazione =====
app.MapPost("/api/associa/fine", async (HttpContext ctx, RichiestaTessera r) =>
{
    if (r.VisitRequestId is not > 0) { ctx.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
    await RispostaTotem.ScriviAsync(ctx, false, await servizio.FineVisitaAsync(r.VisitRequestId.Value));
});

app.MapPost("/api/registrazione", async (HttpContext ctx) =>
{
    RegistrazioneData? dati;
    try
    {
        dati = await JsonSerializer.DeserializeAsync<RegistrazioneData>(ctx.Request.Body, opzioniJson, ctx.RequestAborted);
    }
    catch (JsonException)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    await RispostaTotem.ScriviAsync(ctx, false, await servizio.RegistraAsync(dati));
});

app.Run();

static bool CodiceTesseraValido(string? codice) =>
    !string.IsNullOrWhiteSpace(codice) && codice.Length <= 64 && codice.All(char.IsAsciiHexDigit);

/// <summary>Corpo delle richieste con un codice di tessera e/o l'identificativo della richiesta di visita.</summary>
internal sealed record RichiestaTessera(string? Codice, int? VisitRequestId);

/// <summary>Accesso per le prove automatiche (WebApplicationFactory).</summary>
public partial class Program;
