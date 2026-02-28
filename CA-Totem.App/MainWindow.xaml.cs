using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using Microsoft.Extensions.Logging;
using Serilog;
using Microsoft.Web.WebView2.Core;

namespace CA_Totem.App;

public partial class MainWindow : Window
{
    private readonly ILogger<MainWindow> _logger;
    private AppSettings? _settings;
    private string _slideshowScript = string.Empty;
    private string _htmlRoot = string.Empty;
    private RelayManager? _relayMng;
    private int _lightChannel = 1;
    private HttpClient? _httpClient;
    private string? _apiUrl;

    public MainWindow(ILogger<MainWindow> logger)
    {
        _logger = logger;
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
            // Leggi la configurazione una sola volta
            _settings = LoadSettings();

            // Relay: init all'avvio
            InitRelay();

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

                        case "registrazione_visitatore":
                            await HandleRegistrazioneAsync(msg.Data);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Errore nel processamento del messaggio JS: {Json}", args.WebMessageAsJson);
                    await Browser.CoreWebView2.ExecuteScriptAsync(
                        "showError('Errore interno. Riprovare.');");
                }
            };

            // 5) Prepara lo script slideshow UNA SOLA VOLTA
            _slideshowScript = BuildSlideshowScript();

            // 6a) Inietta variabili globali PRIMA di ogni caricamento pagina
            var camLabel = _settings?.CameraDeviceLabel ?? "";
            var camLabelJs = JsonSerializer.Serialize(camLabel);
            var successSecs = _settings?.SuccessRedirectSeconds ?? 5;
            var inactivitySecs = _settings?.BookingInactivitySeconds ?? 60;
            var autocompleteEnabled = (_settings?.Api?.AutocompleteEnabled ?? false) ? "true" : "false";

            var (privacyText, privacyVersion, privacyError) = LoadPrivacyTerms();
            var privacyTextJs    = JsonSerializer.Serialize(privacyText);
            var privacyVersionJs = JsonSerializer.Serialize(privacyVersion);
            var privacyErrorJs   = JsonSerializer.Serialize(privacyError);

            if (!string.IsNullOrEmpty(privacyError))
                _logger.LogError("Privacy: {Error}", privacyError);

            var requiredFields = _settings?.RequiredFields ?? ["nome", "cognome", "immagine"];
            var requiredFieldsJs = JsonSerializer.Serialize(requiredFields);

            await Browser.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                $"window._cameraDeviceLabel = {camLabelJs}; " +
                $"window._successRedirectSeconds = {successSecs}; " +
                $"window._bookingInactivitySeconds = {inactivitySecs}; " +
                $"window._autocompleteEnabled = {autocompleteEnabled}; " +
                $"window._privacyText = {privacyTextJs}; " +
                $"window._privacyVersion = {privacyVersionJs}; " +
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

    private async Task HandleRegistrazioneAsync(RegistrazioneData? data)
    {
        if (data == null) return;

        if (!string.IsNullOrWhiteSpace(data.Email) && !ValidateEmail(data.Email))
        {
            _logger.LogWarning("Email non valida: {Email}", data.Email);
            await Browser.CoreWebView2.ExecuteScriptAsync(
                "showError('Indirizzo e-mail non valido. Verificare e riprovare.');");
            return;
        }

        if (_httpClient == null || string.IsNullOrWhiteSpace(_apiUrl))
        {
            _logger.LogWarning("API non configurata, registrazione ignorata.");
            await Browser.CoreWebView2.ExecuteScriptAsync(
                "showError('Servizio non configurato. Contattare il supporto tecnico.');");
            return;
        }

        try
        {
            // Prepara il payload JSON (immagine come base64 senza il prefisso data:...)
            var payload = new
            {
                plantId       = _settings?.Api?.IdImpianto,
                firstName     = data.Nome,
                lastName      = data.Cognome,
                email         = data.Email,
                company       = data.Azienda,
                contactPerson = data.Rif,
                notes         = data.Note,
                photo         = EstraiBase64(data.Immagine),
                termsVersion  = data.PrivacyVersion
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
                    $"showError('Errore durante l\\'invio della richiesta (HTTP {(int)response.StatusCode}).');");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Eccezione durante la chiamata API");
            await Browser.CoreWebView2.ExecuteScriptAsync(
                "showError('Impossibile contattare il server. Verificare la connessione.');");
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
        try { _relayMng?.Dispose(); } catch { }
        _relayMng = null;
        _httpClient?.Dispose();
        _httpClient = null;
    }

    private (string Text, string Version, string Error) LoadPrivacyTerms()
    {
        try
        {
            var folder = Path.Combine(AppContext.BaseDirectory, "HTML", "Privacy");
            if (!Directory.Exists(folder)) return (string.Empty, string.Empty, string.Empty);

            var files = Directory.GetFiles(folder, "*.txt");

            if (files.Length > 1)
                return (string.Empty, string.Empty, $"Configurazione non valida.");

            if (files.Length == 0) return (string.Empty, string.Empty, string.Empty);

            var fileName = Path.GetFileNameWithoutExtension(files[0]);
            var vIdx = fileName.IndexOf("__ver_", StringComparison.OrdinalIgnoreCase);
            var version = vIdx >= 0 ? fileName[(vIdx + 6)..] : fileName;

            var text = File.ReadAllText(files[0], Encoding.UTF8);
            return (text, version, string.Empty);
        }
        catch (Exception ex)
        {
            return (string.Empty, string.Empty,
                $"Errore durante il caricamento dell'informativa privacy: {ex.Message}");
        }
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

    private AppSettings? LoadSettings()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            if (!File.Exists(path)) return null;

            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<AppSettings>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch { return null; }
    }

    private sealed class JsMessage
    {
        public string? Action { get; set; }
        public string? Page { get; set; }
        public string? Query { get; set; }
        public RegistrazioneData? Data { get; set; }
    }

    private sealed class RegistrazioneData
    {
        public string Nome { get; set; } = string.Empty;
        public string Cognome { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string? Azienda { get; set; }
        public string? Rif { get; set; }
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
        public string[] RequiredFields { get; set; } = ["nome", "cognome", "immagine"];
        public SlideshowSettings? Slideshow { get; set; }
        public RelaySettings? Relay { get; set; }
        public ApiSettings? Api { get; set; }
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
        public bool AutocompleteEnabled { get; set; } = false;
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
}
