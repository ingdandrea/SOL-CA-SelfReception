using System.Text;
using System.Text.Json;
using CA_Totem.Core;
using Microsoft.Extensions.Options;

namespace CA_Totem.Web;

/// <summary>
/// File delle pagine: cartella HTML (le pagine del programma, copiate accanto all'applicazione)
/// e cartella del cliente (Risorse). Prepara totem-bridge.js preceduto dalle variabili globali che
/// il programma inietta in ogni pagina, piu' window._totemWeb per il ponte (lettore, slideshow).
/// Lo script si prepara una volta all'avvio, come nel programma: dopo aver cambiato i file in
/// Risorse si ricicla il pool dell'applicazione.
/// </summary>
public sealed class PagineTotem
{
    /// <summary>Prefisso degli indirizzi dei file del cliente, relativo alle pagine.</summary>
    public const string PrefissoRisorse = "risorse/";

    private readonly ILogger<PagineTotem> _logger;
    private readonly ImpostazioniWeb _impostazioni;
    private readonly Lazy<string> _script;

    public string CartellaHtml { get; }
    public string? CartellaRisorse { get; }

    public PagineTotem(IOptions<ImpostazioniWeb> opzioni, ILogger<PagineTotem> logger)
    {
        _logger = logger;
        _impostazioni = opzioni.Value;
        CartellaHtml = Path.Combine(AppContext.BaseDirectory, "HTML");
        CartellaRisorse = RisorseTotem.RisolviCartellaRisorse(_impostazioni.Risorse, AppContext.BaseDirectory, logger);
        _script = new Lazy<string>(PreparaScript);
    }

    /// <summary>Contenuto di totem-bridge.js per il browser.</summary>
    public string ScriptPonte => _script.Value;

    private string PreparaScript()
    {
        var s = _impostazioni;
        var lingue = s.Localization?.AvailableLanguages ?? RisorseTotem.LinguePredefinite;
        var localeMap = RisorseTotem.LoadLocalizations(Path.Combine(CartellaHtml, "locale"), lingue, _logger);

        Dictionary<string, PrivacyEntry> privacy;
        string erroreprivacy;
        if (CartellaRisorse != null)
        {
            (privacy, erroreprivacy) = RisorseTotem.LoadPrivacyTermsByLang(
                Path.Combine(CartellaRisorse, "Privacy"), lingue, IndirizzoRisorsa, _logger);
        }
        else
        {
            _logger.LogWarning("Privacy: cartella Risorse non disponibile, nessuna informativa");
            (privacy, erroreprivacy) = (new Dictionary<string, PrivacyEntry>(), string.Empty);
        }
        if (!string.IsNullOrEmpty(erroreprivacy))
            _logger.LogError("Privacy: {Error}", erroreprivacy);

        var logo = RisorseTotem.TrovaLogoCliente(CartellaRisorse, _logger);
        var logoUrl = logo != null ? IndirizzoRisorsa(logo) : null;

        string[] immagini;
        if (CartellaRisorse != null)
            immagini = RisorseTotem.ElencaImmaginiSlideshow(Path.Combine(CartellaRisorse, "Slideshow"), _logger)
                .Select(f => IndirizzoRisorsa(f)!)
                .Where(u => u != null)
                .ToArray();
        else
        {
            _logger.LogWarning("Slideshow: cartella Risorse non disponibile, slideshow vuoto");
            immagini = Array.Empty<string>();
        }

        var sb = new StringBuilder();
        sb.AppendLine(RisorseTotem.ScriptVariabiliPagina(s, localeMap, privacy, erroreprivacy, logoUrl,
            consentiFotoDaDispositivo: true));
        sb.Append("window._totemWeb = ").Append(ConfigurazionePonte(immagini)).AppendLine(";");

        var ponte = Path.Combine(CartellaHtml, "totem-bridge.js");
        if (File.Exists(ponte))
            sb.Append(File.ReadAllText(ponte, Encoding.UTF8));
        else
            _logger.LogError("totem-bridge.js mancante in {Cartella}", CartellaHtml);

        return sb.ToString();
    }

    private string ConfigurazionePonte(string[] immagini)
    {
        var l = _impostazioni.WebRelay;
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();

            w.WriteStartObject("webRelay");
            w.WriteNumber("port", l.Port);
            w.WriteNumber("pollIntervalMs", l.PollIntervalMs);
            w.WriteNumber("timeoutMs", l.TimeoutMs);
            w.WriteString("serialPort", l.SerialPort ?? "");
            w.WriteString("codeFormat", l.CodeFormat);
            w.WriteEndObject();

            w.WriteStartObject("slideshow");
            w.WriteStartArray("immagini");
            foreach (var i in immagini) w.WriteStringValue(i);
            w.WriteEndArray();
            w.WriteNumber("intervallo", _impostazioni.Slideshow?.IntervalSeconds ?? 5);
            w.WriteEndObject();

            w.WriteStartObject("lettoreNonDisponibile");
            w.WritePropertyName("tessera");
            RispostaTotem.ScriviChiamata(w, ServizioVisite.LettoreNonDisponibileTessera);
            w.WritePropertyName("visitatore");
            RispostaTotem.ScriviChiamata(w, ServizioVisite.LettoreNonDisponibileVisitatore);
            w.WritePropertyName("referente");
            RispostaTotem.ScriviChiamata(w, ServizioVisite.LettoreNonDisponibileReferente);
            w.WriteEndObject();

            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>
    /// Indirizzo relativo alle pagine di un file dentro la cartella del cliente ("risorse/Privacy/x.jpg"),
    /// null se il file sta fuori.
    /// </summary>
    public string? IndirizzoRisorsa(string percorsoAssoluto)
    {
        if (CartellaRisorse == null) return null;
        var radice = CartellaRisorse.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!percorsoAssoluto.StartsWith(radice, StringComparison.OrdinalIgnoreCase)) return null;
        var parti = percorsoAssoluto[radice.Length..].Split(Path.DirectorySeparatorChar);
        return PrefissoRisorse + string.Join("/", parti.Select(Uri.EscapeDataString));
    }

    /// <summary>
    /// Percorso fisico di un file del cliente richiesto come risorse/{relativo}. Si servono solo
    /// il logo e i file di Slideshow e Privacy (non WebView2 ne' altro); null se non ammesso o assente.
    /// </summary>
    public string? FileRisorsa(string? relativo)
    {
        if (CartellaRisorse == null || string.IsNullOrWhiteSpace(relativo)) return null;

        var parti = relativo.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parti.Length == 0 || parti.Any(p => p == "." || p == "..")) return null;

        var ammesso = parti.Length == 1
            ? RisorseTotem.NomiLogoCliente.Contains(parti[0], StringComparer.OrdinalIgnoreCase)
            : parti[0].Equals("Slideshow", StringComparison.OrdinalIgnoreCase)
              || parti[0].Equals("Privacy", StringComparison.OrdinalIgnoreCase);
        if (!ammesso) return null;

        var radice = CartellaRisorse.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var percorso = Path.GetFullPath(Path.Combine(radice, Path.Combine(parti)));
        if (!percorso.StartsWith(radice, StringComparison.OrdinalIgnoreCase)) return null;
        return File.Exists(percorso) ? percorso : null;
    }
}
