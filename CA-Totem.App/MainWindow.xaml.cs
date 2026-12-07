using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Serilog;
using System.Threading;
using CA_Totem.App.Reader;
using Microsoft.Web.WebView2.Core;

namespace CA_Totem.App;

public partial class MainWindow : Window
{
    private readonly ILogger<MainWindow> _logger;
    private readonly IConfiguration _configuration;
    private AppSettings? _settings;
    private string _slideshowScript = string.Empty;
    private string _htmlRoot = string.Empty;
    private RelayManager? _relayMng;
    private int _lightChannel = 1;
    private HttpClient? _httpClient;
    private string? _apiUrl;
    private SL01_SerialConnector? _readerConnector;
    private CancellationTokenSource? _badgeScanCts;

    public MainWindow(ILogger<MainWindow> logger, IConfiguration configuration)
    {
        _logger = logger;
        _configuration = configuration;
        InitializeComponent();
        Closed += (_, _) => Cleanup();

#if !DEBUG
        WindowStyle = WindowStyle.None;
        WindowState = WindowState.Maximized;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        Closing += (_, e) => e.Cancel = true;

        // Sequenza segreta Ctrl+Shift+ESCILO per chiudere il totem
        var secretBuffer = new System.Text.StringBuilder();
        const string secretSequence = "ESCILO";
        PreviewKeyDown += (_, e) =>
        {
            if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift))
                    == (ModifierKeys.Control | ModifierKeys.Shift)
                && e.Key >= Key.A && e.Key <= Key.Z)
            {
                secretBuffer.Append(e.Key.ToString());
                if (secretBuffer.Length > secretSequence.Length)
                    secretBuffer.Remove(0, secretBuffer.Length - secretSequence.Length);
                if (secretBuffer.ToString() == secretSequence)
                {
                    Log.CloseAndFlush();
                    Environment.Exit(0);
                }
            }
            else if (e.Key != Key.LeftCtrl  && e.Key != Key.RightCtrl &&
                     e.Key != Key.LeftShift && e.Key != Key.RightShift)
            {
                secretBuffer.Clear();
            }
        };
#endif
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            // Leggi la configurazione (con merge appsettings.Development.json in Debug)
            _settings = _configuration.Get<AppSettings>();

            // Relay: init all'avvio
            InitRelay();

            // Reader: init seriale SL01
            InitReader();

            // API: init HttpClient con Basic Auth
            InitApi();

            // 1) inizializza WebView2
            await Browser.EnsureCoreWebView2Async();

            // 2) percorso cartella HTML locale
            _htmlRoot = Path.Combine(AppContext.BaseDirectory, "HTML");

            // 3) settaggi totem
#if DEBUG
            Browser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
            Browser.CoreWebView2.Settings.AreDevToolsEnabled = true;
            Browser.CoreWebView2.Settings.IsStatusBarEnabled = true;
#else
            Browser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            Browser.CoreWebView2.Settings.AreDevToolsEnabled = false;
            Browser.CoreWebView2.Settings.IsStatusBarEnabled = false;
#endif

            // 3b) auto-consenti permesso webcam
            Browser.CoreWebView2.PermissionRequested += (_, perm) =>
            {
                if (perm.PermissionKind == CoreWebView2PermissionKind.Camera)
                    perm.State = CoreWebView2PermissionState.Allow;
            };

            // 4) gestisci richieste dalla pagina
            Browser.CoreWebView2.WebMessageReceived += async (_, args) =>
            {
                try
                {
                    var msg = JsonSerializer.Deserialize<JsMessage>(args.WebMessageAsJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                    switch (msg?.Action)
                    {
                        case "navigate" when !string.IsNullOrWhiteSpace(msg.Page):
                            var target = new Uri(Path.Combine(_htmlRoot, msg.Page));
                            Browser.CoreWebView2.Navigate(target.AbsoluteUri);
                            break;

                        case "light_on":
                            _relayMng?.Toggle(_lightChannel, on: true);
                            break;

                        case "light_off":
                            _relayMng?.Toggle(_lightChannel, on: false);
                            break;

                        case "autocomplete_cognome" when !string.IsNullOrWhiteSpace(msg.Query):
                            await HandleAutocompleteAsync(msg.Query);
                            break;

                        case "autocomplete_referente" when !string.IsNullOrWhiteSpace(msg.Query):
                            await HandleAutocompleteReferenteAsync(msg.Query);
                            break;

                        case "badge_start_scan":
                            StartBadgeScan();
                            break;

                        case "badge_stop_scan":
                            StopBadgeScan();
                            break;

                        case "registrazione_visitatore":
                            await HandleRegistrazioneAsync(msg.Data);
                            break;

                        case "assoc_start_scan_visitor":
                            StartAssocVisitorScan();
                            break;

                        case "assoc_start_scan_referent" when msg.VisitRequestId.HasValue:
                            StartAssocReferentScan(msg.VisitRequestId.Value);
                            break;

                        case "assoc_stop_scan":
                            StopBadgeScan();
                            break;

                        case "assoc_end_visit" when msg.VisitRequestId.HasValue:
                            await HandleAssocEndVisitAsync(msg.VisitRequestId.Value);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Errore nel processamento del messaggio JS: {Json}", args.WebMessageAsJson);
                    await Browser.CoreWebView2.ExecuteScriptAsync(
                        "showErrorKey && showErrorKey('booking.error.internal');");
                }
            };

            // 5) Prepara lo script slideshow UNA SOLA VOLTA
            _slideshowScript = BuildSlideshowScript();

            // 6a) Inietta variabili globali PRIMA di ogni caricamento pagina
            var camLabel = _settings?.CameraDeviceLabel ?? "";
            var camLabelJs = JsonSerializer.Serialize(camLabel);
            var successSecs = _settings?.SuccessRedirectSeconds ?? 5;
            var inactivitySecs = _settings?.BookingInactivitySeconds ?? 60;
            var autocompleteLastName = (_settings?.Api?.AutocompleteEnabled_LastName ?? false) ? "true" : "false";
            var autocompleteReferent = (_settings?.Api?.AutocompleteEnabled_Referent ?? true) ? "true" : "false";

            // Localizzazione: carica dizionari + lingua di default
            var availableLanguages = _settings?.Localization?.AvailableLanguages
                                     ?? new[] { "IT", "EN", "DE" };
            var defaultLanguage = (_settings?.Localization?.DefaultLanguage ?? "IT").ToUpperInvariant();
            var localeMap = LoadLocalizations(availableLanguages);
            var localeJs               = JsonSerializer.Serialize(localeMap);
            var availableLanguagesJs   = JsonSerializer.Serialize(availableLanguages);
            var defaultLanguageJs      = JsonSerializer.Serialize(defaultLanguage);

            // Privacy multi-lingua
            var (privacyByLang, privacyError) = LoadPrivacyTermsByLang(availableLanguages);
            var privacyByLangJs  = JsonSerializer.Serialize(privacyByLang,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            var privacyErrorJs   = JsonSerializer.Serialize(privacyError);

            if (!string.IsNullOrEmpty(privacyError))
                _logger.LogError("Privacy: {Error}", privacyError);

            var requiredFields = _settings?.RequiredFields ?? ["nome", "cognome", "immagine"];
            var requiredFieldsJs = JsonSerializer.Serialize(requiredFields);

            await Browser.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                $"window._cameraDeviceLabel = {camLabelJs}; " +
                $"window._successRedirectSeconds = {successSecs}; " +
                $"window._bookingInactivitySeconds = {inactivitySecs}; " +
                $"window._autocompleteEnabled_LastName = {autocompleteLastName}; " +
                $"window._autocompleteEnabled_Referent = {autocompleteReferent}; " +
                $"window._locale = {localeJs}; " +
                $"window._availableLanguages = {availableLanguagesJs}; " +
                $"window._defaultLang = {defaultLanguageJs}; " +
                $"window._privacyByLang = {privacyByLangJs}; " +
                $"window._privacyLoadError = {privacyErrorJs}; " +
                $"window._requiredFields = {requiredFieldsJs};");

            // 6b) Inietta slideshow su index.html dopo navigazione
            Browser.CoreWebView2.NavigationCompleted += async (_, e2) =>
            {
                if (!e2.IsSuccess) return;

                var currentUrl = Browser.CoreWebView2.Source;
                if (currentUrl.EndsWith("index.html", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrEmpty(_slideshowScript))
                        await Browser.CoreWebView2.ExecuteScriptAsync(_slideshowScript);
                }
            };

            // 7) Naviga a index.html (file:// diretto)
            Browser.Source = new Uri(Path.Combine(_htmlRoot, "index.html"));
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Errore di avvio WebView2");
            MessageBox.Show(this, ex.Message, "Errore WebView2", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void InitRelay()
    {
        try
        {
            _lightChannel = _settings?.Relay?.LightChannel ?? 1;

            _relayMng = new RelayManager();
            _relayMng.Start();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Relay non disponibile, la gestione luce sarà disabilitata");
            _relayMng = null;
        }
    }

    private void InitApi()
    {
        var api = _settings?.Api;

        if (api == null || string.IsNullOrWhiteSpace(api.BaseUrl))
            return;

        _apiUrl = $"{api.BaseUrl.TrimEnd('/')}/api/v1/visit-requests";
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(api.TimeoutSeconds)
        };

        if (!string.IsNullOrEmpty(api.Username))
        {
            var credentials = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{api.Username}:{api.Password ?? ""}"));
            _httpClient.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Basic", credentials);
        }
    }

    private void InitReader()
    {
        var reader = _settings?.Reader;
        if (reader == null || string.IsNullOrWhiteSpace(reader.PortName))
        {
            _logger.LogWarning("Reader: configurazione mancante, lettore badge disabilitato");
            return;
        }

        try
        {
            _readerConnector = new SL01_SerialConnector(reader.PortName, reader.BaudRate, (byte)reader.DeviceAddress, _logger);
            var result = _readerConnector.Connect();
            if (result.Success)
                _logger.LogInformation("Reader: connesso su {Port} @ {Baud}", reader.PortName, reader.BaudRate);
            else
            {
                _logger.LogWarning("Reader: connessione fallita su {Port}: {Error}", reader.PortName, result.ErrorMessage);
                _readerConnector = null;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Reader: errore init su {Port}", reader.PortName);
            _readerConnector = null;
        }
    }

    /// <summary>
    /// Avvia un loop di polling sul lettore SL01. Per ogni tessera letta chiama
    /// <paramref name="processCardAsync"/>: se ritorna true il loop si ferma,
    /// altrimenti continua a leggere. Il chiamante e' responsabile del beep
    /// (ConfirmRead) e dell'invio dei risultati al WebView2.
    /// </summary>
    private void StartCardScanLoop(
        Func<string, CancellationToken, Task<bool>> processCardAsync,
        string readerUnavailableJsCall)
    {
        if (_readerConnector == null || !_readerConnector.IsConnected)
        {
            Dispatcher.InvokeAsync(async () =>
                await Browser.CoreWebView2.ExecuteScriptAsync(readerUnavailableJsCall));
            return;
        }

        StopBadgeScan();
        _badgeScanCts = new CancellationTokenSource();
        var ct = _badgeScanCts.Token;
        var pollInterval = _settings?.Reader?.PollIntervalMs ?? 500;

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var result = _readerConnector.ReadCard();

                    _logger.LogInformation("Reader poll: Success={Success}, Error={Error}, PayloadLen={Len}, Payload={Hex}",
                        result.Success,
                        result.ErrorMessage,
                        result.ResponsePayload?.Length ?? 0,
                        result.ResponsePayload != null ? BitConverter.ToString(result.ResponsePayload) : "(null)");

                    if (result.Success && result.ResponsePayload?.Length >= 3)
                    {
                        var idLen = result.ResponsePayload.Length - 3;
                        if (idLen <= 0)
                        {
                            _logger.LogInformation("Reader: payload troppo corto per contenere un ID (idLen={IdLen})", idLen);
                            continue;
                        }

                        long uid = 0;
                        for (int i = 3; i < 3 + idLen; i++)
                            uid = (uid << 8) | result.ResponsePayload[i];
                        var cardId = uid.ToString("D10");

                        _logger.LogInformation("Reader: tessera letta, codice={CardId}, cardType={CardType}", cardId, result.ResponsePayload[2]);

                        var stop = await processCardAsync(cardId, ct);
                        if (stop)
                        {
                            StopBadgeScan();
                            return;
                        }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Reader: errore durante polling");
                }

                try { await Task.Delay(pollInterval, ct); }
                catch (OperationCanceledException) { break; }
            }
        }, ct);
    }

    private void StartBadgeScan()
    {
        StartCardScanLoop(async (cardId, ct) =>
        {
            if (_httpClient == null || string.IsNullOrWhiteSpace(_settings?.Api?.BaseUrl))
                return false;

            var plantId = _settings.Api.IdImpianto;
            var url = $"{_settings.Api.BaseUrl.TrimEnd('/')}/api/v1/visit-requests/visitor-badges/validate" +
                      $"?plantId={plantId}&code={Uri.EscapeDataString(cardId)}";

            _logger.LogInformation("Badge scan: validate API call: {Url}", url);

            try
            {
                var response = await _httpClient.GetAsync(url, ct);
                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(ct);
                    var badge = JsonSerializer.Deserialize<BadgeValidationResponse>(body,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                    _readerConnector?.ConfirmRead(0x00);

                    var safeJson = JsonSerializer.Serialize(badge,
                        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

                    await Dispatcher.InvokeAsync(async () =>
                        await Browser.CoreWebView2.ExecuteScriptAsync($"showBadgeResult({safeJson});"));
                    return true;
                }
                else
                {
                    _readerConnector?.ConfirmRead(0x01);
                    var responseBody = await response.Content.ReadAsStringAsync(ct);
                    _logger.LogWarning("Badge scan: validate API {StatusCode}: {Body}", (int)response.StatusCode, responseBody);

                    await Dispatcher.InvokeAsync(async () =>
                        await Browser.CoreWebView2.ExecuteScriptAsync(
                            "showBadgeErrorKey('booking.badge.error.notRecognized');"));
                    return false;
                }
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(ex, "Badge scan: servizio non raggiungibile");
                await Dispatcher.InvokeAsync(async () =>
                    await Browser.CoreWebView2.ExecuteScriptAsync(
                        "showBadgeErrorKey('booking.badge.error.serviceUnavailable');"));
                return false;
            }
        }, "showBadgeErrorKey('booking.badge.error.readerUnavailable');");
    }

    private void StartAssocVisitorScan()
    {
        StartCardScanLoop(async (cardId, ct) =>
        {
            if (_httpClient == null || string.IsNullOrWhiteSpace(_settings?.Api?.BaseUrl))
                return false;

            var plantId = _settings.Api.IdImpianto;
            var url = $"{_settings.Api.BaseUrl.TrimEnd('/')}/api/v1/visit-requests/by-badge" +
                      $"?plantId={plantId}&code={Uri.EscapeDataString(cardId)}";

            _logger.LogInformation("Assoc visitor scan: GET {Url}", url);

            try
            {
                var response = await _httpClient.GetAsync(url, ct);
                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(ct);
                    _readerConnector?.ConfirmRead(0x00);

                    // Body e' gia un VisitRequestByBadgeResponse JSON (camelCase lato server)
                    await Dispatcher.InvokeAsync(async () =>
                        await Browser.CoreWebView2.ExecuteScriptAsync($"showAssocVisitor({body});"));
                    return true;
                }
                else
                {
                    _readerConnector?.ConfirmRead(0x01);
                    _logger.LogWarning("Assoc visitor: by-badge HTTP {Status}", (int)response.StatusCode);
                    await Dispatcher.InvokeAsync(async () =>
                        await Browser.CoreWebView2.ExecuteScriptAsync(
                            "showAssocVisitorErrorKey('assoc.error.visitorInvalid.message');"));
                    return false;
                }
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(ex, "Assoc visitor: servizio non raggiungibile");
                await Dispatcher.InvokeAsync(async () =>
                    await Browser.CoreWebView2.ExecuteScriptAsync(
                        "showAssocVisitorErrorKey('assoc.error.serviceUnavailable');"));
                return false;
            }
        }, "showAssocVisitorErrorKey('assoc.error.readerUnavailable');");
    }

    private void StartAssocReferentScan(int visitRequestId)
    {
        StartCardScanLoop(async (cardId, ct) =>
        {
            if (_httpClient == null || string.IsNullOrWhiteSpace(_settings?.Api?.BaseUrl))
                return false;

            var plantId = _settings.Api.IdImpianto;
            var url = $"{_settings.Api.BaseUrl.TrimEnd('/')}/api/v1/visit-requests/{visitRequestId}/assign-referent";
            var payload = JsonSerializer.Serialize(new { plantId, referentBadgeCode = cardId });
            var content = new StringContent(payload, Encoding.UTF8, "application/json");

            _logger.LogInformation("Assoc referent scan: POST {Url}", url);

            try
            {
                var response = await _httpClient.PostAsync(url, content, ct);
                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(ct);
                    _readerConnector?.ConfirmRead(0x00);

                    // Estrai il campo "data" dall'ApiResponse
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

                    await Dispatcher.InvokeAsync(async () =>
                        await Browser.CoreWebView2.ExecuteScriptAsync($"showAssocReferentOk({dataJson});"));
                    return true;
                }
                else
                {
                    _readerConnector?.ConfirmRead(0x01);
                    _logger.LogWarning("Assoc referent: assign-referent HTTP {Status}", (int)response.StatusCode);
                    await Dispatcher.InvokeAsync(async () =>
                        await Browser.CoreWebView2.ExecuteScriptAsync(
                            "showAssocReferentErrorKey('assoc.error.referentInvalid.notAuthorized');"));
                    return false;
                }
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(ex, "Assoc referent: servizio non raggiungibile");
                await Dispatcher.InvokeAsync(async () =>
                    await Browser.CoreWebView2.ExecuteScriptAsync(
                        "showAssocReferentErrorKey('assoc.error.serviceUnavailable');"));
                return false;
            }
        }, "showAssocReferentErrorKey('assoc.error.readerUnavailable');");
    }

    private async Task HandleAssocEndVisitAsync(int visitRequestId)
    {
        if (_httpClient == null || string.IsNullOrWhiteSpace(_settings?.Api?.BaseUrl))
        {
            await Browser.CoreWebView2.ExecuteScriptAsync(
                "showAssocEndErrorKey('assoc.error.endVisit.serviceNotConfigured');");
            return;
        }

        var url = $"{_settings.Api.BaseUrl.TrimEnd('/')}/api/v1/visit-requests/{visitRequestId}/end";
        try
        {
            var response = await _httpClient.PostAsync(url, new StringContent("", Encoding.UTF8, "application/json"));
            if (response.IsSuccessStatusCode)
            {
                await Browser.CoreWebView2.ExecuteScriptAsync("showAssocEndOk();");
            }
            else
            {
                _logger.LogWarning("Assoc end visit: HTTP {Status}", (int)response.StatusCode);
                await Browser.CoreWebView2.ExecuteScriptAsync(
                    "showAssocEndErrorKey('assoc.error.endVisit.httpFailed');");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Errore fine visita VisitRequestId={Id}", visitRequestId);
            await Browser.CoreWebView2.ExecuteScriptAsync(
                "showAssocEndErrorKey('assoc.error.endVisit.network');");
        }
    }

    private void StopBadgeScan()
    {
        if (_badgeScanCts != null)
        {
            _badgeScanCts.Cancel();
            _badgeScanCts.Dispose();
            _badgeScanCts = null;
        }
    }

    private async Task HandleAutocompleteAsync(string query)
    {
        if (_httpClient == null || string.IsNullOrWhiteSpace(_settings?.Api?.BaseUrl))
            return; // best-effort, nessun errore mostrato

        try
        {
            var plantId = _settings.Api.IdImpianto;
            var url = $"{_settings.Api.BaseUrl.TrimEnd('/')}/api/v1/visit-requests/suggestions" +
                      $"?plantId={plantId}&lastName={Uri.EscapeDataString(query)}";

            var response = await _httpClient.GetAsync(url);
            if (!response.IsSuccessStatusCode) return;

            var body = await response.Content.ReadAsStringAsync();
            var items = JsonSerializer.Deserialize<AutocompleteSuggestion[]>(body,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            var safeJson = JsonSerializer.Serialize(items,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

            await Browser.CoreWebView2.ExecuteScriptAsync(
                $"showAutocompleteSuggestions({safeJson});");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Autocomplete fallito per query: {Query}", query);
        }
    }

    private async Task HandleAutocompleteReferenteAsync(string query)
    {
        if (_httpClient == null || string.IsNullOrWhiteSpace(_settings?.Api?.BaseUrl))
        {
            _logger.LogWarning("Autocomplete referente: API non configurata (httpClient={HasClient}, baseUrl={BaseUrl})",
                _httpClient != null, _settings?.Api?.BaseUrl);
            return;
        }

        try
        {
            var plantId = _settings.Api.IdImpianto;
            var url = $"{_settings.Api.BaseUrl.TrimEnd('/')}/api/v1/visit-requests/referents" +
                      $"?plantId={plantId}&search={Uri.EscapeDataString(query)}";

            _logger.LogDebug("Autocomplete referente: GET {Url}", url);

            var response = await _httpClient.GetAsync(url);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Autocomplete referente: HTTP {StatusCode} da {Url}", (int)response.StatusCode, url);
                return;
            }

            var body = await response.Content.ReadAsStringAsync();
            var items = JsonSerializer.Deserialize<ReferentSuggestion[]>(body,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            var safeJson = JsonSerializer.Serialize(items,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

            await Browser.CoreWebView2.ExecuteScriptAsync(
                $"showReferenteSuggestions({safeJson});");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Autocomplete referente fallito per query: {Query}", query);
        }
    }

    private async Task HandleRegistrazioneAsync(RegistrazioneData? data)
    {
        if (data == null) return;

        if (!string.IsNullOrWhiteSpace(data.Email) && !ValidateEmail(data.Email))
        {
            _logger.LogWarning("Email non valida: {Email}", data.Email);
            await Browser.CoreWebView2.ExecuteScriptAsync(
                "showErrorKey('booking.error.invalidEmail');");
            return;
        }

        if (_httpClient == null || string.IsNullOrWhiteSpace(_apiUrl))
        {
            _logger.LogWarning("API non configurata, registrazione ignorata.");
            await Browser.CoreWebView2.ExecuteScriptAsync(
                "showErrorKey('booking.error.serviceNotConfigured');");
            return;
        }

        try
        {
            // Prepara il payload JSON (immagine come base64 senza il prefisso data:...)
            var payload = new
            {
                plantId                = _settings?.Api?.IdImpianto,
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

            var json = JsonSerializer.Serialize(payload,
                new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            var response = await _httpClient.PostAsync(_apiUrl, content);
            var responseBody = await response.Content.ReadAsStringAsync();

            if (response.IsSuccessStatusCode)
            {
                var apiResponse = JsonSerializer.Deserialize<ApiResponse>(responseBody,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                if (apiResponse?.Success == true)
                {
                    await Browser.CoreWebView2.ExecuteScriptAsync("showSuccess();");
                }
                else
                {
                    var errMsg = apiResponse?.Error ?? "Errore sconosciuto.";
                    _logger.LogError("API risposta negativa: {Error} ({ErrorCode})", apiResponse?.Error, apiResponse?.ErrorCode);
                    await Browser.CoreWebView2.ExecuteScriptAsync(
                        $"showError({JsonSerializer.Serialize(errMsg)});");
                }
            }
            else
            {
                _logger.LogError("API errore {StatusCode}: {Body}", response.StatusCode, responseBody);
                await Browser.CoreWebView2.ExecuteScriptAsync(
                    $"showErrorKey('booking.error.httpError', {{ code: {(int)response.StatusCode} }});");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Eccezione durante la chiamata API");
            await Browser.CoreWebView2.ExecuteScriptAsync(
                "showErrorKey('booking.error.serverUnreachable');");
        }
    }

    private static bool ValidateEmail(string inputEmail)
    {
        if (string.IsNullOrEmpty(inputEmail)) inputEmail = "";
        string strRegex = @"^([a-zA-Z0-9_\-\.\+\']+)@((\[[0-9]{1,3}" +
                          @"\.[0-9]{1,3}\.[0-9]{1,3}\.)|(([a-zA-Z0-9\-]+\" +
                          @".)+))([a-zA-Z]{2,4}|[0-9]{1,3})(\]?)$";
        return new Regex(strRegex).IsMatch(inputEmail);
    }

    private static string? EstraiBase64(string? dataUrl)
    {
        if (string.IsNullOrEmpty(dataUrl)) return null;
        var commaIdx = dataUrl.IndexOf(',');
        return commaIdx >= 0 ? dataUrl[(commaIdx + 1)..] : dataUrl;
    }

    private void Cleanup()
    {
        StopBadgeScan();
        try { _readerConnector?.Disconnect(); } catch { }
        _readerConnector = null;
        try { _relayMng?.Dispose(); } catch { }
        _relayMng = null;
        _httpClient?.Dispose();
        _httpClient = null;
    }

    /// <summary>
    /// Carica i file privacy multi-lingua secondo il pattern:
    ///   {nome}__ver_{yyyy}_{MM}_{dd}_{XX}.html  (XX = IT, EN, DE)
    /// Tutte le lingue disponibili devono essere presenti e devono avere
    /// la stessa version (data) per garantire coerenza legale.
    /// </summary>
    private (Dictionary<string, PrivacyEntry> ByLang, string Error)
        LoadPrivacyTermsByLang(string[] availableLanguages)
    {
        var result = new Dictionary<string, PrivacyEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var folder = Path.Combine(AppContext.BaseDirectory, "HTML", "Privacy");
            if (!Directory.Exists(folder)) return (result, string.Empty);

            var files = Directory.GetFiles(folder, "*.html");
            if (files.Length == 0) return (result, string.Empty);

            // Pattern: ..__ver_YYYY_MM_DD_XX.txt
            // NB: il regex confronta il nome SENZA estensione (Path.GetFileNameWithoutExtension).
            var rx = new Regex(@"__ver_(?<v>\d{4}_\d{2}_\d{2})_(?<lang>[A-Za-z]{2})$",
                               RegexOptions.IgnoreCase);

            foreach (var f in files)
            {
                var name = Path.GetFileNameWithoutExtension(f);
                var m = rx.Match(name);
                if (!m.Success)
                {
                    _logger.LogWarning("Privacy: file con formato non valido ignorato: {File}", Path.GetFileName(f));
                    continue;
                }

                var lang = m.Groups["lang"].Value.ToUpperInvariant();
                if (Array.IndexOf(availableLanguages, lang) < 0)
                {
                    _logger.LogWarning("Privacy: lingua {Lang} non in AvailableLanguages, file ignorato: {File}",
                                       lang, Path.GetFileName(f));
                    continue;
                }

                var version = m.Groups["v"].Value;
                var text = File.ReadAllText(f, Encoding.UTF8);
                result[lang] = new PrivacyEntry { Text = text, Version = version };
            }

            // Verifica che tutte le lingue siano presenti
            var missing = availableLanguages.Where(l => !result.ContainsKey(l)).ToArray();
            if (missing.Length > 0)
            {
                return (result,
                    $"Privacy: file mancanti per le lingue: {string.Join(", ", missing)}. " +
                    $"Atteso il pattern *__ver_YYYY_MM_DD_XX.html per ogni lingua.");
            }

            // Verifica che tutte abbiano la stessa version (data)
            var versions = result.Values.Select(v => v.Version).Distinct().ToArray();
            if (versions.Length > 1)
            {
                return (result,
                    $"Privacy: versioni divergenti tra le lingue ({string.Join(", ", versions)}). " +
                    $"Tutte le lingue devono avere la stessa data nel nome file.");
            }

            return (result, string.Empty);
        }
        catch (Exception ex)
        {
            return (result,
                $"Errore durante il caricamento dell'informativa privacy: {ex.Message}");
        }
    }

    /// <summary>
    /// Carica i dizionari di traduzione da HTML/locale/{lang}.json (es. it.json, en.json, de.json).
    /// Le chiavi sono codice lingua maiuscolo (IT/EN/DE).
    /// </summary>
    private Dictionary<string, Dictionary<string, string>> LoadLocalizations(string[] availableLanguages)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var folder = Path.Combine(AppContext.BaseDirectory, "HTML", "locale");
        if (!Directory.Exists(folder))
        {
            _logger.LogWarning("Locale: cartella non trovata: {Folder}", folder);
            return result;
        }

        foreach (var lang in availableLanguages)
        {
            var path = Path.Combine(folder, lang.ToLowerInvariant() + ".json");
            if (!File.Exists(path))
            {
                _logger.LogWarning("Locale: file mancante per lingua {Lang}: {Path}", lang, path);
                continue;
            }
            try
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(json,
                    new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip });
                if (dict != null) result[lang.ToUpperInvariant()] = dict;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Locale: errore parsing {Path}", path);
            }
        }
        return result;
    }

    private sealed class PrivacyEntry
    {
        public string Text    { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
    }

    private string BuildSlideshowScript()
    {
        var interval = _settings?.Slideshow?.IntervalSeconds ?? 5;

        var folderRel = _settings?.Slideshow?.Folder ?? "html/slideshow";
        var folderAbs = Path.Combine(AppContext.BaseDirectory, folderRel);

        var images = Directory.Exists(folderAbs)
            ? Directory.GetFiles(folderAbs)
                .Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                         || f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                         || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                         || f.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f)
                .Select(f => new Uri(f).AbsoluteUri)
                .ToArray()
            : Array.Empty<string>();

        var imagesJson = JsonSerializer.Serialize(images);
        return $"window.setSlideshow({imagesJson}, {interval});";
    }


    private sealed class JsMessage
    {
        public string? Action { get; set; }
        public string? Page { get; set; }
        public string? Query { get; set; }
        public RegistrazioneData? Data { get; set; }
        public int? VisitRequestId { get; set; }
    }

    private sealed class RegistrazioneData
    {
        public string Nome { get; set; } = string.Empty;
        public string Cognome { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string? Azienda { get; set; }
        public int? IdReferente { get; set; }
        public int? IdPoolTitoloVisitatore { get; set; }
        public string? Note { get; set; }
        public string? Immagine { get; set; }
        public string? PrivacyVersion { get; set; }
    }

    private sealed class AppSettings
    {
        public string? StartUrl { get; set; }
        public string? CameraDeviceLabel { get; set; }
        public int SuccessRedirectSeconds { get; set; } = 5;
        public int BookingInactivitySeconds { get; set; } = 60;
        public string[]? RequiredFields { get; set; }
        public LocalizationSettings? Localization { get; set; }
        public SlideshowSettings? Slideshow { get; set; }
        public RelaySettings? Relay { get; set; }
        public ReaderSettings? Reader { get; set; }
        public ApiSettings? Api { get; set; }
    }

    private sealed class LocalizationSettings
    {
        public string DefaultLanguage { get; set; } = "IT";
        public string[]? AvailableLanguages { get; set; }
    }

    private sealed class SlideshowSettings
    {
        public string? Folder { get; set; }
        public int IntervalSeconds { get; set; } = 5;
    }

    private sealed class RelaySettings
    {
        public int LightChannel { get; set; } = 1;
    }

    private sealed class ApiSettings
    {
        public string? BaseUrl { get; set; }
        public string? Username { get; set; }
        public string? Password { get; set; }
        public int TimeoutSeconds { get; set; } = 30;
        public int IdImpianto { get; set; }
        public bool AutocompleteEnabled_LastName { get; set; } = false;
        public bool AutocompleteEnabled_Referent { get; set; } = true;
    }

    private sealed class ApiResponse
    {
        public bool Success { get; set; }
        public string? Error { get; set; }
        public string? ErrorCode { get; set; }
    }

    private sealed class AutocompleteSuggestion
    {
        public string? FirstName { get; set; }
        public string? LastName { get; set; }
        public string? Email { get; set; }
        public string? Company { get; set; }
        public string? ContactPerson { get; set; }
        public DateTime? RequestDate { get; set; }
    }

    private sealed class ReferentSuggestion
    {
        public int Id { get; set; }
        public string? FirstName { get; set; }
        public string? LastName { get; set; }
    }

    private sealed class ReaderSettings
    {
        public string? PortName { get; set; }
        public int BaudRate { get; set; } = 115200;
        public int DeviceAddress { get; set; } = 254;
        public int PollIntervalMs { get; set; } = 500;
    }

    private sealed class BadgeValidationResponse
    {
        public int Id { get; set; }
        public string? Numero { get; set; }
        public string? Codice { get; set; }
    }
}
