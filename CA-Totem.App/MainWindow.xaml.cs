using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Serilog;
using System.Threading;
using CA_Totem.App.Reader;
using CA_Totem.Core;
using Microsoft.Web.WebView2.Core;

namespace CA_Totem.App;

public partial class MainWindow : Window
{
    private readonly ILogger<MainWindow> _logger;
    private readonly IConfiguration _configuration;
    private AppSettings? _settings;
    private string _slideshowScript = string.Empty;
    private string _htmlRoot = string.Empty;
    // Cartella con i file specifici del cliente (logo, Slideshow, Privacy); null se non configurata o inesistente
    private string? _cartellaRisorse;
    private RelayManager? _relayMng;
    private int _lightChannel = 1;
    private ServizioVisite? _servizioVisite;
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
                    RiavvioApplicazione.UscitaRichiesta = true;
                    Log.Information("Uscita con la sequenza segreta");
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

            // 1) percorso cartella HTML locale
            _htmlRoot = Path.Combine(AppContext.BaseDirectory, "HTML");

            // 1b) cartella dei file specifici del cliente (Risorse): serve prima di WebView2
            //     perche' contiene la cartella dati del browser
            _cartellaRisorse = RisorseTotem.RisolviCartellaRisorse(_settings?.Risorse, AppContext.BaseDirectory, _logger);

            // 2) inizializza WebView2 con la cartella dati fuori dalla cartella del programma
            var cartellaDatiWebView2 = RisolviCartellaDatiWebView2();
            Browser.CreationProperties = new Microsoft.Web.WebView2.Wpf.CoreWebView2CreationProperties { UserDataFolder = cartellaDatiWebView2 };
            await Browser.EnsureCoreWebView2Async();

            // 3) settaggi totem
#if DEBUG
            Browser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
            Browser.CoreWebView2.Settings.AreDevToolsEnabled = true;
            Browser.CoreWebView2.Settings.IsStatusBarEnabled = true;
#else
            Browser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            Browser.CoreWebView2.Settings.AreDevToolsEnabled = false;
            Browser.CoreWebView2.Settings.IsStatusBarEnabled = false;
            // Niente zoom (pizzico e Ctrl+rotella), gesti di navigazione e tasti del browser (F5, Ctrl+P, ...)
            Browser.CoreWebView2.Settings.IsPinchZoomEnabled = false;
            Browser.CoreWebView2.Settings.IsSwipeNavigationEnabled = false;
            Browser.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
            Browser.CoreWebView2.Settings.IsZoomControlEnabled = false;
#endif

            // 3a) navigazione limitata alle pagine in HTML\ e nessuna finestra nuova
            Browser.CoreWebView2.NavigationStarting += (_, nav) =>
            {
                if (!FiltroNavigazione.Consentita(nav.Uri, _htmlRoot))
                {
                    nav.Cancel = true;
                    _logger.LogWarning("Navigazione bloccata: {Uri}", nav.Uri);
                }
            };
            Browser.CoreWebView2.NewWindowRequested += (_, nw) =>
            {
                nw.Handled = true;
                _logger.LogWarning("Apertura di una nuova finestra bloccata: {Uri}", nw.Uri);
            };

            // 3b) recupero dai guasti dei processi del browser
            Browser.CoreWebView2.ProcessFailed += (_, pf) => GestisciProcessoTerminato(pf);

            // 3c) auto-consenti permesso webcam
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
            var availableLanguages = _settings?.Localization?.AvailableLanguages ?? RisorseTotem.LinguePredefinite;
            var localeMap = RisorseTotem.LoadLocalizations(
                Path.Combine(AppContext.BaseDirectory, "HTML", "locale"), availableLanguages, _logger);

            // Privacy multi-lingua: Risorse\Privacy se configurata, altrimenti HTML\Privacy;
            // i riferimenti relativi diventano URI file:/// assoluti
            var cartellaPrivacy = _cartellaRisorse != null
                ? Path.Combine(_cartellaRisorse, "Privacy")
                : Path.Combine(AppContext.BaseDirectory, "HTML", "Privacy");
            var (privacyByLang, privacyError) = RisorseTotem.LoadPrivacyTermsByLang(
                cartellaPrivacy, availableLanguages, abs => new Uri(abs).AbsoluteUri, _logger);

            if (!string.IsNullOrEmpty(privacyError))
                _logger.LogError("Privacy: {Error}", privacyError);

            // Logo del cliente: URI file:/// assoluto oppure null (le pagine nascondono l'immagine)
            var logoPath = RisorseTotem.TrovaLogoCliente(_cartellaRisorse, _logger);
            var logoUrl = logoPath != null ? new Uri(logoPath).AbsoluteUri : null;

            await Browser.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                RisorseTotem.ScriptVariabiliPagina(_settings, localeMap, privacyByLang, privacyError, logoUrl));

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
            _logger.LogWarning(ex, "Relay non disponibile, la gestione luce sara' disabilitata");
            _relayMng = null;
        }
    }

    private void InitApi()
    {
        _servizioVisite = new ServizioVisite(_settings?.Api, _logger);
    }

    /// <summary>Esegue nella pagina la chiamata JavaScript restituita dal servizio.</summary>
    private async Task EseguiAsync(ChiamataJs? chiamata)
    {
        if (chiamata != null)
            await Browser.CoreWebView2.ExecuteScriptAsync(chiamata.ToScript());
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
    /// <paramref name="processCardAsync"/> (servizio delle visite): conferma la lettura al
    /// lettore (beep), esegue nella pagina la funzione restituita e, se l'esito lo chiede,
    /// ferma il loop; altrimenti continua a leggere.
    /// </summary>
    private void StartCardScanLoop(
        Func<string, CancellationToken, Task<EsitoTessera>> processCardAsync,
        ChiamataJs readerUnavailableJsCall)
    {
        if (_readerConnector == null || !_readerConnector.IsConnected)
        {
            Dispatcher.InvokeAsync(async () =>
                await Browser.CoreWebView2.ExecuteScriptAsync(readerUnavailableJsCall.ToScript()));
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

                        var esito = await processCardAsync(cardId, ct);
                        if (esito.Conferma.HasValue)
                            _readerConnector?.ConfirmRead(esito.Conferma.Value);
                        if (esito.Chiamata != null)
                            await Dispatcher.InvokeAsync(async () => await EseguiAsync(esito.Chiamata));
                        if (esito.Fermati)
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
        StartCardScanLoop((cardId, ct) => _servizioVisite!.ValidaTesseraVisitatoreAsync(cardId, ct),
            ServizioVisite.LettoreNonDisponibileTessera);
    }

    private void StartAssocVisitorScan()
    {
        StartCardScanLoop((cardId, ct) => _servizioVisite!.CercaVisitaDaTesseraAsync(cardId, ct),
            ServizioVisite.LettoreNonDisponibileVisitatore);
    }

    private void StartAssocReferentScan(int visitRequestId)
    {
        StartCardScanLoop((cardId, ct) => _servizioVisite!.AssegnaReferenteAsync(visitRequestId, cardId, ct),
            ServizioVisite.LettoreNonDisponibileReferente);
    }

    private async Task HandleAssocEndVisitAsync(int visitRequestId)
    {
        await EseguiAsync(await _servizioVisite!.FineVisitaAsync(visitRequestId));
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
        await EseguiAsync(await _servizioVisite!.SuggerimentiCognomeAsync(query));
    }

    private async Task HandleAutocompleteReferenteAsync(string query)
    {
        await EseguiAsync(await _servizioVisite!.SuggerimentiReferenteAsync(query));
    }

    private async Task HandleRegistrazioneAsync(RegistrazioneData? data)
    {
        await EseguiAsync(await _servizioVisite!.RegistraAsync(data));
    }

    private void Cleanup()
    {
        StopBadgeScan();
        try { _readerConnector?.Disconnect(); } catch { }
        _readerConnector = null;
        try { _relayMng?.Dispose(); } catch { }
        _relayMng = null;
        _servizioVisite?.Dispose();
        _servizioVisite = null;
    }

    private string BuildSlideshowScript()
    {
        var interval = _settings?.Slideshow?.IntervalSeconds ?? 5;

        // Risorse\Slideshow se configurata, altrimenti Slideshow.Folder (relativa al programma)
        var folderRel = _settings?.Slideshow?.Folder ?? "html/slideshow";
        var folderAbs = _cartellaRisorse != null
            ? Path.Combine(_cartellaRisorse, "Slideshow")
            : Path.Combine(AppContext.BaseDirectory, folderRel);

        var images = RisorseTotem.ElencaImmaginiSlideshow(folderAbs, _logger)
            .Select(f => new Uri(f).AbsoluteUri);
        return RisorseTotem.ScriptSlideshow(images, interval);
    }

    /// <summary>
    /// Cartella dati di WebView2 (profilo del browser, cache, permessi). Per default WebView2 la
    /// crea accanto all'eseguibile, che in un'installazione protetta non e' scrivibile.
    /// Si usa Risorse\WebView2; se Risorse non e' valida, o la sottocartella non si puo' creare,
    /// %LocalAppData%\CA-Totem\WebView2.
    /// </summary>
    private string RisolviCartellaDatiWebView2()
    {
        if (_cartellaRisorse != null)
        {
            var cartella = Path.Combine(_cartellaRisorse, "WebView2");
            try
            {
                Directory.CreateDirectory(cartella);
                _logger.LogInformation("Cartella dati WebView2:{Percorso}", cartella);
                return cartella;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Cartella dati WebView2 non creabile:{Percorso}", cartella);
            }
        }

        var ripiego = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CA-Totem", "WebView2");
        Directory.CreateDirectory(ripiego);
        _logger.LogInformation("Cartella dati WebView2 (ripiego):{Percorso}", ripiego);
        return ripiego;
    }

    /// <summary>
    /// Guasto di un processo di WebView2.
    ///   - processo di rendering della pagina (o di un suo frame) terminato o bloccato:
    ///     si spengono lettore e luce e si ricarica index.html;
    ///   - processi di servizio (GPU, utility, sandbox, plugin) terminati: WebView2 li riavvia
    ///     da solo, si scrive solo un Warning;
    ///   - processo principale del browser terminato, o tipo sconosciuto: il controllo non e'
    ///     piu' utilizzabile, si riavvia l'applicazione.
    /// </summary>
    private void GestisciProcessoTerminato(CoreWebView2ProcessFailedEventArgs pf)
    {
        switch (pf.ProcessFailedKind)
        {
            case CoreWebView2ProcessFailedKind.RenderProcessExited:
            case CoreWebView2ProcessFailedKind.RenderProcessUnresponsive:
            case CoreWebView2ProcessFailedKind.FrameRenderProcessExited:
                _logger.LogError("WebView2: {Tipo} (motivo {Motivo}, codice {Codice}): ricarico index.html",
                                 pf.ProcessFailedKind, pf.Reason, pf.ExitCode);
                StopBadgeScan();
                try { _relayMng?.Toggle(_lightChannel, on: false); } catch { }
                try
                {
                    Browser.CoreWebView2.Navigate(new Uri(Path.Combine(_htmlRoot, "index.html")).AbsoluteUri);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "WebView2: ricaricamento di index.html non riuscito");
                    RiavvioApplicazione.Riavvia("ricaricamento della pagina non riuscito");
                }
                break;

            case CoreWebView2ProcessFailedKind.GpuProcessExited:
            case CoreWebView2ProcessFailedKind.UtilityProcessExited:
            case CoreWebView2ProcessFailedKind.SandboxHelperProcessExited:
            case CoreWebView2ProcessFailedKind.PpapiPluginProcessExited:
            case CoreWebView2ProcessFailedKind.PpapiBrokerProcessExited:
                _logger.LogWarning("WebView2: {Tipo} (motivo {Motivo}, codice {Codice}, {Processo}): ripristino automatico",
                                   pf.ProcessFailedKind, pf.Reason, pf.ExitCode, pf.ProcessDescription);
                break;

            default:
                _logger.LogError("WebView2: {Tipo} (motivo {Motivo}, codice {Codice}): riavvio dell'applicazione",
                                 pf.ProcessFailedKind, pf.Reason, pf.ExitCode);
                RiavvioApplicazione.Riavvia($"WebView2 {pf.ProcessFailedKind}");
                break;
        }
    }

    private sealed class JsMessage
    {
        public string? Action { get; set; }
        public string? Page { get; set; }
        public string? Query { get; set; }
        public RegistrazioneData? Data { get; set; }
        public int? VisitRequestId { get; set; }
    }

    /// <summary>Configurazione del programma: chiavi comuni col totem da browser piu' luce e lettore seriale.</summary>
    private sealed class AppSettings : ImpostazioniTotem
    {
        public RelaySettings? Relay { get; set; }
        public ReaderSettings? Reader { get; set; }
    }

    private sealed class RelaySettings
    {
        public int LightChannel { get; set; } = 1;
    }

    private sealed class ReaderSettings
    {
        public string? PortName { get; set; }
        public int BaudRate { get; set; } = 115200;
        public int DeviceAddress { get; set; } = 254;
        public int PollIntervalMs { get; set; } = 500;
    }
}
