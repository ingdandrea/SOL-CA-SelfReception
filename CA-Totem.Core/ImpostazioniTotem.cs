namespace CA_Totem.Core;

/// <summary>
/// Chiavi di configurazione comuni al programma del totem (CA-Totem.App) e al totem da browser
/// (CA-Totem.Web). Ogni applicazione aggiunge le proprie sezioni (Relay e Reader il programma,
/// Accesso e Lettore il web).
/// </summary>
public class ImpostazioniTotem
{
    public string? StartUrl { get; set; }
    public string? CameraDeviceLabel { get; set; }
    public string? Risorse { get; set; }
    public int SuccessRedirectSeconds { get; set; } = 5;
    public int BookingInactivitySeconds { get; set; } = 60;
    public string[]? RequiredFields { get; set; }
    public LocalizationSettings? Localization { get; set; }
    public SlideshowSettings? Slideshow { get; set; }
    public ApiSettings? Api { get; set; }
    public FunzioniSettings? Funzioni { get; set; }
}

public class LocalizationSettings
{
    public string DefaultLanguage { get; set; } = "IT";
    public string[]? AvailableLanguages { get; set; }
}

public class SlideshowSettings
{
    public string? Folder { get; set; }
    public int IntervalSeconds { get; set; } = 5;
}

public class ApiSettings
{
    public string? BaseUrl { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    public int TimeoutSeconds { get; set; } = 30;
    public int IdImpianto { get; set; }
    public bool AutocompleteEnabled_LastName { get; set; } = false;
    public bool AutocompleteEnabled_Referent { get; set; } = true;
}

/// <summary>
/// Passi facoltativi della registrazione del visitatore.
/// Foto: fotografia del documento con la fotocamera; Tessera: lettura della tessera visitatore.
/// Spenti, la pagina nasconde il passo e la registrazione si invia senza.
/// FotoDaDispositivo (solo totem da browser): con la foto accesa ma senza fotocamera nella pagina
/// (getUserMedia assente, pagina in HTTP), la foto si prende con la fotocamera del dispositivo
/// (input file con capture). Spenta, senza fotocamera la pagina si comporta come con la foto spenta.
/// Il programma la ignora.
/// </summary>
public class FunzioniSettings
{
    public bool Foto { get; set; } = true;
    public bool Tessera { get; set; } = true;
    public bool FotoDaDispositivo { get; set; } = false;
}
