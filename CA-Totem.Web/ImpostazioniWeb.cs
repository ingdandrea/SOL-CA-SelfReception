using CA_Totem.Core;

namespace CA_Totem.Web;

/// <summary>Configurazione del totem da browser: chiavi comuni col programma piu' accesso e lettore.</summary>
public sealed class ImpostazioniWeb : ImpostazioniTotem
{
    public AccessoSettings Accesso { get; set; } = new();
    public WebRelaySettings WebRelay { get; set; } = new();
}

/// <summary>
/// Protezione della pagina senza login: codici di postazione (primo accesso dalla pagina /auth, poi cookie)
/// ed elenco facoltativo di indirizzi IP ammessi.
/// </summary>
public sealed class AccessoSettings
{
    public List<PostazioneSettings> Postazioni { get; set; } = new();

    /// <summary>Indirizzi singoli o reti CIDR (IPv4/IPv6). Vuoto = nessun filtro.</summary>
    public List<string> IpAmmessi { get; set; } = new();

    /// <summary>
    /// Proxy di cui fidarsi per X-Forwarded-For (indirizzi singoli). Vuoto = l'intestazione si ignora
    /// e vale l'indirizzo della connessione.
    /// </summary>
    public List<string> ProxyAttendibili { get; set; } = new();

    public int DurataCookieGiorni { get; set; } = 365;

    /// <summary>Codici sbagliati ammessi dallo stesso IP nella finestra; oltre, blocco.</summary>
    public int TentativiMax { get; set; } = 5;

    public int FinestraTentativiSecondi { get; set; } = 60;

    /// <summary>Durata del blocco: in questo tempo /auth non verifica codici da quell'IP.</summary>
    public int BloccoMinuti { get; set; } = 5;

    public LimiteSuggerimentiSettings Suggerimenti { get; set; } = new();
}

public sealed class PostazioneSettings
{
    public string Nome { get; set; } = string.Empty;
    public string Codice { get; set; } = string.Empty;
}

/// <summary>Limite delle chiamate di suggerimento (cognome, referente) per postazione.</summary>
public sealed class LimiteSuggerimentiSettings
{
    public int MaxRichieste { get; set; } = 20;
    public int FinestraSecondi { get; set; } = 10;
}

/// <summary>Lettore di tessere tramite SL-WebRelay sul PC della postazione.</summary>
public sealed class WebRelaySettings
{
    /// <summary>Porta del WebSocket di SL-WebRelay (ws://localhost:Port).</summary>
    public int Port { get; set; } = 3000;

    /// <summary>Intervallo fra due letture durante una scansione.</summary>
    public int PollIntervalMs { get; set; } = 500;

    /// <summary>Attesa massima di una risposta di SL-WebRelay.</summary>
    public int TimeoutMs { get; set; } = 3000;

    /// <summary>Porta seriale del lettore in SL-WebRelay (es. COM3); vuota = primo lettore SL-01.</summary>
    public string? SerialPort { get; set; }

    /// <summary>"decimal10" (come il programma) oppure "hex".</summary>
    public string CodeFormat { get; set; } = "decimal10";
}
