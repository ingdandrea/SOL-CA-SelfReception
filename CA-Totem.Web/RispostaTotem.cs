using System.Text.Json;
using CA_Totem.Core;

namespace CA_Totem.Web;

/// <summary>
/// Risposta degli endpoint api/...: { "fermati": bool, "chiamate": [ { "funzione": "...", "argomenti": [ ... ] } ] }.
/// totem-bridge.js chiama nella pagina ogni funzione con i suoi argomenti, come fa il programma
/// con ExecuteScriptAsync.
/// </summary>
public static class RispostaTotem
{
    public static async Task ScriviAsync(HttpContext ctx, bool fermati, params ChiamataJs?[] chiamate)
    {
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-store";

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteBoolean("fermati", fermati);
            w.WriteStartArray("chiamate");
            foreach (var c in chiamate)
                if (c != null) ScriviChiamata(w, c);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        await ctx.Response.Body.WriteAsync(ms.ToArray());
    }

    /// <summary>{ "funzione": "...", "argomenti": [ ... ] }; gli argomenti sono gia' testo JSON.</summary>
    public static void ScriviChiamata(Utf8JsonWriter w, ChiamataJs c)
    {
        w.WriteStartObject();
        w.WriteString("funzione", c.Funzione);
        w.WriteStartArray("argomenti");
        foreach (var a in c.ArgomentiJson)
            w.WriteRawValue(a);
        w.WriteEndArray();
        w.WriteEndObject();
    }
}
