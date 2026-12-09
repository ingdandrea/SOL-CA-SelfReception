namespace CA_Totem.Core;

/// <summary>
/// Chiamata a una funzione JavaScript delle pagine del totem (showBadgeResult, showSuccess, ...).
/// Gli argomenti sono testo JSON gia' pronto (oggetti, stringhe fra virgolette, numeri).
/// Il programma la esegue con ExecuteScriptAsync(ToScript()); il web la restituisce al browser,
/// dove totem-bridge.js chiama la stessa funzione con gli stessi argomenti.
/// </summary>
public sealed record ChiamataJs(string Funzione, IReadOnlyList<string> ArgomentiJson)
{
    public ChiamataJs(string funzione) : this(funzione, Array.Empty<string>()) { }

    public static ChiamataJs Con(string funzione, params string[] argomentiJson) => new(funzione, argomentiJson);

    public string ToScript() => $"{Funzione}({string.Join(", ", ArgomentiJson)});";
}

/// <summary>
/// Esito dell'elaborazione di una tessera letta durante una scansione.
/// Fermati: la scansione e' conclusa (si smette di leggere).
/// Conferma: byte da inviare al lettore come conferma della lettura (0x00 beep OK, 0x01 beep errore),
/// null se non si conferma.
/// Chiamata: funzione da chiamare nella pagina, null se nessuna.
/// </summary>
public sealed record EsitoTessera(bool Fermati, byte? Conferma, ChiamataJs? Chiamata)
{
    public static readonly EsitoTessera Nessuno = new(false, null, null);
}
