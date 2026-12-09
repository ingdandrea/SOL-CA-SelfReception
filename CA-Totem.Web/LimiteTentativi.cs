using System.Collections.Concurrent;

namespace CA_Totem.Web;

/// <summary>
/// Tentativi sbagliati di abilitazione per indirizzo IP, in memoria del processo.
/// Piu' di TentativiMax codici sbagliati nella finestra di secondi => blocco per BloccoMinuti:
/// in quel tempo i codici non si verificano. Le voci scadute si tolgono al piu' una volta al minuto.
/// </summary>
public sealed class LimiteTentativi
{
    private sealed class Stato
    {
        public readonly Queue<DateTime> Sbagliati = new();
        public DateTime BloccoFino = DateTime.MinValue;
    }

    private readonly ConcurrentDictionary<string, Stato> _stati = new();
    private readonly int _max;
    private readonly TimeSpan _finestra;
    private readonly TimeSpan _blocco;
    private readonly TimeProvider _orologio;
    private DateTime _ultimaPulizia = DateTime.MinValue;

    public LimiteTentativi(AccessoSettings accesso, TimeProvider? orologio = null)
    {
        _max = Math.Max(1, accesso.TentativiMax);
        _finestra = TimeSpan.FromSeconds(Math.Max(1, accesso.FinestraTentativiSecondi));
        _blocco = TimeSpan.FromMinutes(Math.Max(1, accesso.BloccoMinuti));
        _orologio = orologio ?? TimeProvider.System;
    }

    private DateTime Adesso => _orologio.GetUtcNow().UtcDateTime;

    public bool Bloccato(string ip)
    {
        Pulisci();
        if (!_stati.TryGetValue(ip, out var s)) return false;
        lock (s) return s.BloccoFino > Adesso;
    }

    /// <summary>Registra un codice sbagliato; true se con questo l'indirizzo resta bloccato.</summary>
    public bool RegistraSbagliato(string ip)
    {
        var adesso = Adesso;
        var s = _stati.GetOrAdd(ip, _ => new Stato());
        lock (s)
        {
            while (s.Sbagliati.Count > 0 && adesso - s.Sbagliati.Peek() > _finestra) s.Sbagliati.Dequeue();
            s.Sbagliati.Enqueue(adesso);
            if (s.Sbagliati.Count > _max)
            {
                s.BloccoFino = adesso + _blocco;
                s.Sbagliati.Clear();
                return true;
            }
            return false;
        }
    }

    private void Pulisci()
    {
        var adesso = Adesso;
        lock (_stati)
        {
            if (adesso - _ultimaPulizia < TimeSpan.FromMinutes(1)) return;
            _ultimaPulizia = adesso;
        }
        foreach (var (ip, s) in _stati)
        {
            bool vuota;
            lock (s)
            {
                while (s.Sbagliati.Count > 0 && adesso - s.Sbagliati.Peek() > _finestra) s.Sbagliati.Dequeue();
                vuota = s.Sbagliati.Count == 0 && s.BloccoFino <= adesso;
            }
            if (vuota) _stati.TryRemove(new KeyValuePair<string, Stato>(ip, s));
        }
    }
}
