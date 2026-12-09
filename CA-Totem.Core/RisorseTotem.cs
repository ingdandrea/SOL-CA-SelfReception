using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace CA_Totem.Core;

/// <summary>Testo dell'informativa privacy in una lingua, con la versione (data nel nome del file).</summary>
public sealed class PrivacyEntry
{
    public string Text    { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
}

/// <summary>
/// Lettura dei file del totem: dizionari di lingua (HTML\locale), cartella del cliente (Risorse)
/// con logo, slideshow e informativa privacy, e variabili globali iniettate nelle pagine.
/// Il modo in cui un file diventa un indirizzo per la pagina (file:/// nel programma, percorso
/// relativo nel web) lo decide il chiamante.
/// </summary>
public static class RisorseTotem
{
    /// <summary>Lingue predefinite quando la configurazione non le indica.</summary>
    public static readonly string[] LinguePredefinite = { "IT", "EN", "DE" };

    /// <summary>Campi obbligatori predefiniti quando la configurazione non li indica.</summary>
    public static readonly string[] CampiObbligatoriPredefiniti = { "nome", "cognome", "immagine" };

    // Nomi cercati per il logo nella cartella del cliente, in ordine di preferenza
    public static readonly string[] NomiLogoCliente =
        { "logo.png", "logo.jpg", "logo.jpeg", "logo.svg", "logo.webp" };

    /// <summary>
    /// Risolve la chiave Risorse: percorso assoluto, oppure relativo a cartellaBase.
    /// Restituisce null (con Warning nel log) se la chiave e' vuota o la cartella non esiste.
    /// </summary>
    public static string? RisolviCartellaRisorse(string? valore, string cartellaBase, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(valore))
        {
            logger.LogWarning("Chiave Risorse non configurata:niente logo, slideshow e privacy del cliente");
            return null;
        }

        string percorso;
        try
        {
            percorso = Path.GetFullPath(Path.Combine(cartellaBase, valore.Trim()));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Cartella Risorse non valida:{Valore}", valore);
            return null;
        }

        if (!Directory.Exists(percorso))
        {
            logger.LogWarning("Cartella Risorse non trovata:{Percorso}", percorso);
            return null;
        }

        logger.LogInformation("Cartella Risorse:{Percorso}", percorso);
        return percorso;
    }

    /// <summary>Percorso del logo nella cartella del cliente (primo esistente fra NomiLogoCliente), o null.</summary>
    public static string? TrovaLogoCliente(string? cartellaRisorse, ILogger logger)
    {
        if (cartellaRisorse == null) return null;
        foreach (var nome in NomiLogoCliente)
        {
            var path = Path.Combine(cartellaRisorse, nome);
            if (File.Exists(path)) return path;
        }
        logger.LogWarning("Logo: nessun file {Nomi} in {Cartella}", string.Join("/", NomiLogoCliente), cartellaRisorse);
        return null;
    }

    /// <summary>Immagini dello slideshow (.png, .jpg, .jpeg, .webp) in ordine di nome; vuoto se la cartella manca.</summary>
    public static string[] ElencaImmaginiSlideshow(string cartella, ILogger logger)
    {
        if (!Directory.Exists(cartella))
        {
            logger.LogWarning("Slideshow: cartella non trovata: {Folder}", cartella);
            return Array.Empty<string>();
        }

        return Directory.GetFiles(cartella)
            .Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f)
            .ToArray();
    }

    /// <summary>Script che avvia lo slideshow di index.html.</summary>
    public static string ScriptSlideshow(IEnumerable<string> indirizziImmagini, int intervalloSecondi)
        => $"window.setSlideshow({JsonSerializer.Serialize(indirizziImmagini.ToArray())}, {intervalloSecondi});";

    /// <summary>
    /// Carica i dizionari di traduzione da {cartellaLocale}/{lang}.json (es. it.json, en.json, de.json).
    /// Le chiavi sono codice lingua maiuscolo (IT/EN/DE).
    /// </summary>
    public static Dictionary<string, Dictionary<string, string>> LoadLocalizations(
        string cartellaLocale, string[] availableLanguages, ILogger logger)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(cartellaLocale))
        {
            logger.LogWarning("Locale: cartella non trovata: {Folder}", cartellaLocale);
            return result;
        }

        foreach (var lang in availableLanguages)
        {
            var path = Path.Combine(cartellaLocale, lang.ToLowerInvariant() + ".json");
            if (!File.Exists(path))
            {
                logger.LogWarning("Locale: file mancante per lingua {Lang}: {Path}", lang, path);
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
                logger.LogError(ex, "Locale: errore parsing {Path}", path);
            }
        }
        return result;
    }

    /// <summary>
    /// Carica i file privacy multi-lingua secondo il pattern:
    ///   {nome}__ver_{yyyy}_{MM}_{dd}_{XX}.html  (XX = IT, EN, DE)
    /// Tutte le lingue disponibili devono essere presenti e devono avere la stessa versione (data).
    /// I riferimenti relativi nel testo sono risolti contro la cartella e trasformati in indirizzi
    /// con indirizzoDaPercorso (percorso assoluto => indirizzo per la pagina; null = invariato).
    /// </summary>
    public static (Dictionary<string, PrivacyEntry> ByLang, string Error) LoadPrivacyTermsByLang(
        string folder, string[] availableLanguages, Func<string, string?> indirizzoDaPercorso, ILogger logger)
    {
        var result = new Dictionary<string, PrivacyEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!Directory.Exists(folder))
            {
                logger.LogWarning("Privacy: cartella non trovata: {Folder}", folder);
                return (result, string.Empty);
            }

            var files = Directory.GetFiles(folder, "*.html");
            if (files.Length == 0) return (result, string.Empty);

            // Il regex confronta il nome SENZA estensione
            var rx = new Regex(@"__ver_(?<v>\d{4}_\d{2}_\d{2})_(?<lang>[A-Za-z]{2})$",
                               RegexOptions.IgnoreCase);

            foreach (var f in files)
            {
                var name = Path.GetFileNameWithoutExtension(f);
                var m = rx.Match(name);
                if (!m.Success)
                {
                    logger.LogWarning("Privacy: file con formato non valido ignorato: {File}", Path.GetFileName(f));
                    continue;
                }

                var lang = m.Groups["lang"].Value.ToUpperInvariant();
                if (Array.IndexOf(availableLanguages, lang) < 0)
                {
                    logger.LogWarning("Privacy: lingua {Lang} non in AvailableLanguages, file ignorato: {File}",
                                      lang, Path.GetFileName(f));
                    continue;
                }

                var version = m.Groups["v"].Value;
                var text = RisolviRiferimentiRelativi(File.ReadAllText(f, Encoding.UTF8), folder, indirizzoDaPercorso);
                result[lang] = new PrivacyEntry { Text = text, Version = version };
            }

            var missing = availableLanguages.Where(l => !result.ContainsKey(l)).ToArray();
            if (missing.Length > 0)
            {
                return (result,
                    $"Privacy: file mancanti per le lingue: {string.Join(", ", missing)}. " +
                    $"Atteso il pattern *__ver_YYYY_MM_DD_XX.html per ogni lingua.");
            }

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

    // Attributo src o href con valore fra virgolette doppie o semplici
    private static readonly Regex RxRiferimento = new(
        @"(?<attr>\b(?:src|href)\s*=\s*)(?:""(?<url>[^""]*)""|'(?<url>[^']*)')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Valore con schema (http:, file:, data:, mailto:, C: ...) => gia' assoluto
    private static readonly Regex RxSchema = new(@"^[a-zA-Z][a-zA-Z0-9+.\-]*:", RegexOptions.Compiled);

    /// <summary>
    /// Il testo privacy viene inserito con innerHTML in una pagina che non sta nella cartella dei file
    /// privacy, quindi ogni src="..." / href="..." relativo si riscrive. Regole:
    ///   - restano invariati i valori vuoti, quelli con schema (http:, file:, data:, mailto:, ...),
    ///     quelli che iniziano con "/", "\" o "#";
    ///   - si toglie un eventuale prefisso "./" e poi "Privacy/", quindi "Privacy/x.jpg" e "x.jpg"
    ///     puntano entrambi a cartellaPrivacy\x.jpg;
    ///   - il valore e' decodificato (%20 => spazio) prima di comporre il percorso, che diventa
    ///     indirizzo con indirizzoDaPercorso (null = valore invariato).
    /// </summary>
    public static string RisolviRiferimentiRelativi(string html, string cartellaPrivacy, Func<string, string?> indirizzoDaPercorso)
    {
        return RxRiferimento.Replace(html, m =>
        {
            var url = m.Groups["url"].Value.Trim();
            if (url.Length == 0 || url[0] == '#' || url[0] == '/' || url[0] == '\\' || RxSchema.IsMatch(url))
                return m.Value;

            var rel = url;
            if (rel.StartsWith("./", StringComparison.Ordinal)) rel = rel[2..];
            if (rel.StartsWith("Privacy/", StringComparison.OrdinalIgnoreCase)) rel = rel["Privacy/".Length..];

            try
            {
                rel = Uri.UnescapeDataString(rel).Replace('/', Path.DirectorySeparatorChar);
                var abs = Path.GetFullPath(Path.Combine(cartellaPrivacy, rel));
                var indirizzo = indirizzoDaPercorso(abs);
                return indirizzo == null ? m.Value : $"{m.Groups["attr"].Value}\"{indirizzo}\"";
            }
            catch
            {
                return m.Value;
            }
        });
    }

    /// <summary>
    /// Variabili globali delle pagine (window._xxx), da eseguire prima di ogni altro script.
    /// logoUrl: indirizzo del logo per la pagina, null se manca.
    /// consentiFotoDaDispositivo: true solo nel web, dove vale Funzioni.FotoDaDispositivo.
    /// </summary>
    public static string ScriptVariabiliPagina(
        ImpostazioniTotem? settings,
        Dictionary<string, Dictionary<string, string>> localeMap,
        Dictionary<string, PrivacyEntry> privacyByLang,
        string privacyError,
        string? logoUrl,
        bool consentiFotoDaDispositivo = false)
    {
        var camLabelJs = JsonSerializer.Serialize(settings?.CameraDeviceLabel ?? "");
        var successSecs = settings?.SuccessRedirectSeconds ?? 5;
        var inactivitySecs = settings?.BookingInactivitySeconds ?? 60;
        var autocompleteLastName = (settings?.Api?.AutocompleteEnabled_LastName ?? false) ? "true" : "false";
        var autocompleteReferent = (settings?.Api?.AutocompleteEnabled_Referent ?? true) ? "true" : "false";

        var availableLanguages = settings?.Localization?.AvailableLanguages ?? LinguePredefinite;
        var defaultLanguage = (settings?.Localization?.DefaultLanguage ?? "IT").ToUpperInvariant();

        var privacyByLangJs = JsonSerializer.Serialize(privacyByLang,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        var requiredFields = settings?.RequiredFields ?? CampiObbligatoriPredefiniti;
        var funzioneFoto = (settings?.Funzioni?.Foto ?? true) ? "true" : "false";
        var funzioneTessera = (settings?.Funzioni?.Tessera ?? true) ? "true" : "false";
        var fotoDaDispositivo = consentiFotoDaDispositivo && (settings?.Funzioni?.FotoDaDispositivo ?? false) ? "true" : "false";

        return
            $"window._cameraDeviceLabel = {camLabelJs}; " +
            $"window._successRedirectSeconds = {successSecs}; " +
            $"window._bookingInactivitySeconds = {inactivitySecs}; " +
            $"window._autocompleteEnabled_LastName = {autocompleteLastName}; " +
            $"window._autocompleteEnabled_Referent = {autocompleteReferent}; " +
            $"window._locale = {JsonSerializer.Serialize(localeMap)}; " +
            $"window._availableLanguages = {JsonSerializer.Serialize(availableLanguages)}; " +
            $"window._defaultLang = {JsonSerializer.Serialize(defaultLanguage)}; " +
            $"window._privacyByLang = {privacyByLangJs}; " +
            $"window._privacyLoadError = {JsonSerializer.Serialize(privacyError)}; " +
            $"window._logoUrl = {JsonSerializer.Serialize(logoUrl)}; " +
            $"window._requiredFields = {JsonSerializer.Serialize(requiredFields)}; " +
            $"window._funzioneFoto = {funzioneFoto}; " +
            $"window._funzioneTessera = {funzioneTessera}; " +
            $"window._funzioneFotoDaDispositivo = {fotoDaDispositivo};";
    }
}
