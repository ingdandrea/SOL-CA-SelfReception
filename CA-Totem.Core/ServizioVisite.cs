using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace CA_Totem.Core;

/// <summary>
/// Client della CA-Api /api/v1/visit-requests in Basic auth, con le credenziali della configurazione.
/// Ogni operazione restituisce la funzione JavaScript da chiamare nella pagina del totem, la stessa
/// per il programma (ExecuteScriptAsync) e per il web (totem-bridge.js).
/// </summary>
public sealed class ServizioVisite : IDisposable
{
    // Funzioni chiamate quando il lettore non e' disponibile all'avvio della scansione
    public static readonly ChiamataJs LettoreNonDisponibileTessera =
        ChiamataJs.Con("showBadgeErrorKey", Js("booking.badge.error.readerUnavailable"));
    public static readonly ChiamataJs LettoreNonDisponibileVisitatore =
        ChiamataJs.Con("showAssocVisitorErrorKey", Js("assoc.error.readerUnavailable"));
    public static readonly ChiamataJs LettoreNonDisponibileReferente =
        ChiamataJs.Con("showAssocReferentErrorKey", Js("assoc.error.readerUnavailable"));

    private static readonly JsonSerializerOptions OpzioniLettura = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions OpzioniCamel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly JsonSerializerOptions OpzioniSenzaNull = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly ILogger _logger;
    private readonly ApiSettings? _api;
    private readonly HttpClient? _httpClient;
    private readonly string? _apiUrl;

    /// <param name="gestore">Gestore HTTP facoltativo (prove); null = predefinito.</param>
    public ServizioVisite(ApiSettings? api, ILogger logger, HttpMessageHandler? gestore = null)
    {
        _logger = logger;
        _api = api;

        if (api == null || string.IsNullOrWhiteSpace(api.BaseUrl))
            return;

        _apiUrl = $"{api.BaseUrl.TrimEnd('/')}/api/v1/visit-requests";
        _httpClient = gestore != null ? new HttpClient(gestore) : new HttpClient();
        _httpClient.Timeout = TimeSpan.FromSeconds(api.TimeoutSeconds);

        if (!string.IsNullOrEmpty(api.Username))
        {
            var credentials = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{api.Username}:{api.Password ?? ""}"));
            _httpClient.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Basic", credentials);
        }
    }

    /// <summary>True se la CA-Api e' configurata (BaseUrl presente).</summary>
    public bool Configurato => _httpClient != null && !string.IsNullOrWhiteSpace(_api?.BaseUrl);

    private string BaseUrl => _api!.BaseUrl!.TrimEnd('/');
    private int IdImpianto => _api!.IdImpianto;

    /// <summary>Testo JSON di una stringa, da usare come argomento di ChiamataJs.</summary>
    public static string Js(string? valore) => JsonSerializer.Serialize(valore);

    // ===== Tessera visitatore (booking.html) =====

    public async Task<EsitoTessera> ValidaTesseraVisitatoreAsync(string cardId, CancellationToken ct)
    {
        if (!Configurato)
            return EsitoTessera.Nessuno;

        var url = $"{BaseUrl}/api/v1/visit-requests/visitor-badges/validate" +
                  $"?plantId={IdImpianto}&code={Uri.EscapeDataString(cardId)}";

        _logger.LogInformation("Badge scan: validate API call: {Url}", url);

        try
        {
            var response = await _httpClient!.GetAsync(url, ct);
            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                var badge = JsonSerializer.Deserialize<BadgeValidationResponse>(body, OpzioniLettura);
                var safeJson = JsonSerializer.Serialize(badge, OpzioniCamel);
                return new EsitoTessera(true, 0x00, ChiamataJs.Con("showBadgeResult", safeJson));
            }
            else
            {
                var responseBody = await response.Content.ReadAsStringAsync(ct);
                _logger.LogWarning("Badge scan: validate API {StatusCode}: {Body}", (int)response.StatusCode, responseBody);
                return new EsitoTessera(false, 0x01,
                    ChiamataJs.Con("showBadgeErrorKey", Js("booking.badge.error.notRecognized")));
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Badge scan: servizio non raggiungibile");
            return new EsitoTessera(false, null,
                ChiamataJs.Con("showBadgeErrorKey", Js("booking.badge.error.serviceUnavailable")));
        }
    }

    // ===== Associa referente (associa_referente.html) =====

    public async Task<EsitoTessera> CercaVisitaDaTesseraAsync(string cardId, CancellationToken ct)
    {
        if (!Configurato)
            return EsitoTessera.Nessuno;

        var url = $"{BaseUrl}/api/v1/visit-requests/by-badge" +
                  $"?plantId={IdImpianto}&code={Uri.EscapeDataString(cardId)}";

        _logger.LogInformation("Assoc visitor scan: GET {Url}", url);

        try
        {
            var response = await _httpClient!.GetAsync(url, ct);
            if (response.IsSuccessStatusCode)
            {
                // Il corpo e' gia' un VisitRequestByBadgeResponse JSON (camelCase lato server)
                var body = await response.Content.ReadAsStringAsync(ct);
                return new EsitoTessera(true, 0x00, ChiamataJs.Con("showAssocVisitor", body));
            }
            else
            {
                _logger.LogWarning("Assoc visitor: by-badge HTTP {Status}", (int)response.StatusCode);
                return new EsitoTessera(false, 0x01,
                    ChiamataJs.Con("showAssocVisitorErrorKey", Js("assoc.error.visitorInvalid.message")));
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Assoc visitor: servizio non raggiungibile");
            return new EsitoTessera(false, null,
                ChiamataJs.Con("showAssocVisitorErrorKey", Js("assoc.error.serviceUnavailable")));
        }
    }

    public async Task<EsitoTessera> AssegnaReferenteAsync(int visitRequestId, string cardId, CancellationToken ct)
    {
        if (!Configurato)
            return EsitoTessera.Nessuno;

        var plantId = IdImpianto;
        var url = $"{BaseUrl}/api/v1/visit-requests/{visitRequestId}/assign-referent";
        var payload = JsonSerializer.Serialize(new { plantId, referentBadgeCode = cardId });
        var content = new StringContent(payload, Encoding.UTF8, "application/json");

        _logger.LogInformation("Assoc referent scan: POST {Url}", url);

        try
        {
            var response = await _httpClient!.PostAsync(url, content, ct);
            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);

                // Si passa alla pagina il campo "data" dell'ApiResponse
                string dataJson = "{}";
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("data", out var dataElem))
                        dataJson = dataElem.GetRawText();
                }
                catch (Exception parseEx)
                {
                    _logger.LogWarning(parseEx, "Assoc referent: impossibile parsare risposta JSON");
                }

                return new EsitoTessera(true, 0x00, ChiamataJs.Con("showAssocReferentOk", dataJson));
            }
            else
            {
                _logger.LogWarning("Assoc referent: assign-referent HTTP {Status}", (int)response.StatusCode);
                return new EsitoTessera(false, 0x01,
                    ChiamataJs.Con("showAssocReferentErrorKey", Js("assoc.error.referentInvalid.notAuthorized")));
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Assoc referent: servizio non raggiungibile");
            return new EsitoTessera(false, null,
                ChiamataJs.Con("showAssocReferentErrorKey", Js("assoc.error.serviceUnavailable")));
        }
    }

    public async Task<ChiamataJs> FineVisitaAsync(int visitRequestId)
    {
        if (!Configurato)
            return ChiamataJs.Con("showAssocEndErrorKey", Js("assoc.error.endVisit.serviceNotConfigured"));

        var url = $"{BaseUrl}/api/v1/visit-requests/{visitRequestId}/end";
        try
        {
            var response = await _httpClient!.PostAsync(url, new StringContent("", Encoding.UTF8, "application/json"));
            if (response.IsSuccessStatusCode)
                return new ChiamataJs("showAssocEndOk");

            _logger.LogWarning("Assoc end visit: HTTP {Status}", (int)response.StatusCode);
            return ChiamataJs.Con("showAssocEndErrorKey", Js("assoc.error.endVisit.httpFailed"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Errore fine visita VisitRequestId={Id}", visitRequestId);
            return ChiamataJs.Con("showAssocEndErrorKey", Js("assoc.error.endVisit.network"));
        }
    }

    // ===== Suggerimenti =====

    /// <summary>Suggerimenti sul cognome; null se nessuna chiamata (best-effort, nessun errore mostrato).</summary>
    public async Task<ChiamataJs?> SuggerimentiCognomeAsync(string query)
    {
        if (!Configurato)
            return null;

        try
        {
            var url = $"{BaseUrl}/api/v1/visit-requests/suggestions" +
                      $"?plantId={IdImpianto}&lastName={Uri.EscapeDataString(query)}";

            var response = await _httpClient!.GetAsync(url);
            if (!response.IsSuccessStatusCode) return null;

            var body = await response.Content.ReadAsStringAsync();
            var items = JsonSerializer.Deserialize<AutocompleteSuggestion[]>(body, OpzioniLettura);
            var safeJson = JsonSerializer.Serialize(items, OpzioniCamel);
            return ChiamataJs.Con("showAutocompleteSuggestions", safeJson);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Autocomplete fallito per query: {Query}", query);
            return null;
        }
    }

    /// <summary>Suggerimenti sul referente; null se nessuna chiamata.</summary>
    public async Task<ChiamataJs?> SuggerimentiReferenteAsync(string query)
    {
        if (!Configurato)
        {
            _logger.LogWarning("Autocomplete referente: API non configurata (httpClient={HasClient}, baseUrl={BaseUrl})",
                _httpClient != null, _api?.BaseUrl);
            return null;
        }

        try
        {
            var url = $"{BaseUrl}/api/v1/visit-requests/referents" +
                      $"?plantId={IdImpianto}&search={Uri.EscapeDataString(query)}";

            _logger.LogDebug("Autocomplete referente: GET {Url}", url);

            var response = await _httpClient!.GetAsync(url);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Autocomplete referente: HTTP {StatusCode} da {Url}", (int)response.StatusCode, url);
                return null;
            }

            var body = await response.Content.ReadAsStringAsync();
            var items = JsonSerializer.Deserialize<ReferentSuggestion[]>(body, OpzioniLettura);
            var safeJson = JsonSerializer.Serialize(items, OpzioniCamel);
            return ChiamataJs.Con("showReferenteSuggestions", safeJson);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Autocomplete referente fallito per query: {Query}", query);
            return null;
        }
    }

    // ===== Registrazione visitatore =====

    /// <summary>Invia la richiesta di visita; null se non ci sono dati.</summary>
    public async Task<ChiamataJs?> RegistraAsync(RegistrazioneData? data)
    {
        if (data == null) return null;

        if (!string.IsNullOrWhiteSpace(data.Email) && !ValidateEmail(data.Email))
        {
            _logger.LogWarning("Email non valida: {Email}", data.Email);
            return ChiamataJs.Con("showErrorKey", Js("booking.error.invalidEmail"));
        }

        if (_httpClient == null || string.IsNullOrWhiteSpace(_apiUrl))
        {
            _logger.LogWarning("API non configurata, registrazione ignorata.");
            return ChiamataJs.Con("showErrorKey", Js("booking.error.serviceNotConfigured"));
        }

        try
        {
            // Immagine come base64 senza il prefisso data:...
            var payload = new
            {
                plantId                = _api?.IdImpianto,
                firstName              = data.Nome,
                lastName               = data.Cognome,
                email                  = data.Email,
                company                = data.Azienda,
                referentId             = data.IdReferente,
                idPoolTitoloVisitatore = data.IdPoolTitoloVisitatore,
                notes                  = data.Note,
                photo                  = EstraiBase64(data.Immagine),
                termsVersion           = data.PrivacyVersion
            };

            var json = JsonSerializer.Serialize(payload, OpzioniSenzaNull);
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            var response = await _httpClient.PostAsync(_apiUrl, content);
            var responseBody = await response.Content.ReadAsStringAsync();

            if (response.IsSuccessStatusCode)
            {
                var apiResponse = JsonSerializer.Deserialize<ApiResponse>(responseBody, OpzioniLettura);

                if (apiResponse?.Success == true)
                    return new ChiamataJs("showSuccess");

                var errMsg = apiResponse?.Error ?? "Errore sconosciuto.";
                _logger.LogError("API risposta negativa: {Error} ({ErrorCode})", apiResponse?.Error, apiResponse?.ErrorCode);
                return ChiamataJs.Con("showError", Js(errMsg));
            }

            _logger.LogError("API errore {StatusCode}: {Body}", response.StatusCode, responseBody);
            return ChiamataJs.Con("showErrorKey", Js("booking.error.httpError"),
                JsonSerializer.Serialize(new { code = (int)response.StatusCode }));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Eccezione durante la chiamata API");
            return ChiamataJs.Con("showErrorKey", Js("booking.error.serverUnreachable"));
        }
    }

    public static bool ValidateEmail(string inputEmail)
    {
        if (string.IsNullOrEmpty(inputEmail)) inputEmail = "";
        string strRegex = @"^([a-zA-Z0-9_\-\.\+\']+)@((\[[0-9]{1,3}" +
                          @"\.[0-9]{1,3}\.[0-9]{1,3}\.)|(([a-zA-Z0-9\-]+\" +
                          @".)+))([a-zA-Z]{2,4}|[0-9]{1,3})(\]?)$";
        return new Regex(strRegex).IsMatch(inputEmail);
    }

    public static string? EstraiBase64(string? dataUrl)
    {
        if (string.IsNullOrEmpty(dataUrl)) return null;
        var commaIdx = dataUrl.IndexOf(',');
        return commaIdx >= 0 ? dataUrl[(commaIdx + 1)..] : dataUrl;
    }

    public void Dispose() => _httpClient?.Dispose();
}
