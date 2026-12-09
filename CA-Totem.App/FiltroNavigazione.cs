using System.IO;

namespace CA_Totem.App;

/// <summary>
/// Decide quali navigazioni del WebView2 sono consentite nel kiosk.
/// Si consentono solo:
///   - URI file:/// il cui percorso locale sta dentro la cartella delle pagine (HTML\);
///   - about:blank (pagina vuota che WebView2 puo' usare durante l'inizializzazione).
/// Tutto il resto (http/https, file fuori da HTML\, data:, javascript:, ...) e' rifiutato.
/// Le risorse caricate dalla pagina (immagini di slideshow, logo, privacy) non sono navigazioni
/// e non passano da qui.
/// </summary>
public static class FiltroNavigazione
{
    public static bool Consentita(string? uri, string cartellaPagine)
    {
        if (string.IsNullOrWhiteSpace(uri) || string.IsNullOrWhiteSpace(cartellaPagine))
            return false;

        if (string.Equals(uri, "about:blank", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u) || !u.IsFile || u.IsUnc)
            return false;

        try
        {
            // LocalPath decodifica %20 ecc.; GetFullPath risolve ".." e normalizza i separatori
            var percorso = Path.GetFullPath(u.LocalPath);
            var radice = Path.GetFullPath(cartellaPagine)
                             .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                         + Path.DirectorySeparatorChar;
            return percorso.StartsWith(radice, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
