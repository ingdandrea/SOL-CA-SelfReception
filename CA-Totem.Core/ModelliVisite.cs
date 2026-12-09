namespace CA_Totem.Core;

/// <summary>Dati del modulo di registrazione inviati dalla pagina booking.html.</summary>
public sealed class RegistrazioneData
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

/// <summary>Risposta standard della CA-Api (ApiResponse).</summary>
public sealed class ApiResponse
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public string? ErrorCode { get; set; }
}

/// <summary>Voce di GET visit-requests/suggestions.</summary>
public sealed class AutocompleteSuggestion
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? Company { get; set; }
    public string? ContactPerson { get; set; }
    public DateTime? RequestDate { get; set; }
}

/// <summary>Voce di GET visit-requests/referents.</summary>
public sealed class ReferentSuggestion
{
    public int Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

/// <summary>Risposta di GET visit-requests/visitor-badges/validate.</summary>
public sealed class BadgeValidationResponse
{
    public int Id { get; set; }
    public string? Numero { get; set; }
    public string? Codice { get; set; }
}
