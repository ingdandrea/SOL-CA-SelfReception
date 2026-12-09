using System.Diagnostics;
using System.Globalization;
using System.IO;
using Serilog;

namespace CA_Totem.App;

/// <summary>
/// Riavvio dell'applicazione dopo un guasto non recuperabile (eccezione non gestita,
/// processo browser di WebView2 terminato).
///
/// Funzionamento (solo in Release; in Debug si scrive nel log e basta):
///   1. si controlla lo storico dei riavvii (file di testo con un istante UTC per riga,
///      in %LocalAppData%\CA-Totem\riavvii.txt): se negli ultimi 10 minuti ci sono gia'
///      stati 3 riavvii non si rilancia, si scrive un Fatal e si esce con codice 1, lasciando
///      la decisione al meccanismo esterno (Shell Launcher, attivita' pianificata);
///   2. altrimenti si registra l'istante, si avvia un nuovo processo dello stesso eseguibile
///      (cartella di lavoro = cartella del programma) passando "--riavvio &lt;pid&gt;", si svuota
///      il log e si esce con codice 1;
///   3. il nuovo processo, vedendo "--riavvio &lt;pid&gt;", aspetta (al massimo 10 s) che il
///      processo vecchio sia terminato prima di aprire porta seriale, relay e WebView2.
///
/// Un'uscita voluta (sequenza segreta, chiusura normale) imposta UscitaRichiesta: da quel
/// momento ogni richiesta di riavvio e' ignorata.
/// </summary>
public static class RiavvioApplicazione
{
    public const string ArgomentoRiavvio = "--riavvio";
    public const int MaxRiavvii = 3;
    public static readonly TimeSpan Finestra = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan AttesaProcessoPrecedente = TimeSpan.FromSeconds(10);

    // Impostato prima di un'uscita voluta: niente riavvii da quel momento
    public static volatile bool UscitaRichiesta;

#if !DEBUG
    // 1 quando un riavvio e' gia' partito: le richieste successive sono ignorate
    private static int _inCorso;
#endif

    public static string FileStorico =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                     "CA-Totem", "riavvii.txt");

    /// <summary>
    /// Riavvia l'applicazione (Release) o scrive solo nel log (Debug). In Release non ritorna.
    /// </summary>
    public static void Riavvia(string motivo)
    {
        if (UscitaRichiesta)
        {
            Log.Information("Riavvio richiesto ({Motivo}) durante un'uscita voluta: ignorato", motivo);
            return;
        }

#if DEBUG
        Log.Warning("Riavvio richiesto ({Motivo}): in Debug non si riavvia", motivo);
#else
        if (Interlocked.Exchange(ref _inCorso, 1) == 1)
            return;

        bool consentito;
        try
        {
            consentito = RegistraRiavvio(FileStorico, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            // Storico illeggibile o non scrivibile: si riavvia comunque
            Log.Warning(ex, "Storico dei riavvii non accessibile: {File}", FileStorico);
            consentito = true;
        }

        if (!consentito)
        {
            Log.Fatal("Riavvio richiesto ({Motivo}) ma gia' {Max} riavvii negli ultimi {Minuti} minuti: uscita senza rilancio",
                      motivo, MaxRiavvii, (int)Finestra.TotalMinutes);
            Log.CloseAndFlush();
            Environment.Exit(1);
        }

        try
        {
            Log.Error("Riavvio dell'applicazione: {Motivo}", motivo);
            var psi = new ProcessStartInfo(Environment.ProcessPath!)
            {
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false
            };
            psi.ArgumentList.Add(ArgomentoRiavvio);
            psi.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Avvio del nuovo processo non riuscito");
        }

        Log.CloseAndFlush();
        Environment.Exit(1);
#endif
    }

    /// <summary>
    /// Legge lo storico, scarta gli istanti fuori dalla finestra e, se ci sono meno di
    /// MaxRiavvii riavvii nella finestra, aggiunge adessoUtc e restituisce true.
    /// Altrimenti restituisce false (lo storico resta con i soli istanti nella finestra).
    /// </summary>
    public static bool RegistraRiavvio(string fileStorico, DateTime adessoUtc)
    {
        var recenti = new List<DateTime>();
        if (File.Exists(fileStorico))
        {
            foreach (var riga in File.ReadAllLines(fileStorico))
            {
                if (DateTime.TryParse(riga.Trim(), CultureInfo.InvariantCulture,
                                      DateTimeStyles.RoundtripKind, out var t))
                {
                    t = t.ToUniversalTime();
                    if (t > adessoUtc - Finestra && t <= adessoUtc)
                        recenti.Add(t);
                }
            }
        }

        var consentito = recenti.Count < MaxRiavvii;
        if (consentito)
            recenti.Add(adessoUtc);

        Directory.CreateDirectory(Path.GetDirectoryName(fileStorico)!);
        File.WriteAllLines(fileStorico, recenti.Select(t => t.ToString("o", CultureInfo.InvariantCulture)));
        return consentito;
    }

    /// <summary>
    /// Se il processo e' stato lanciato da un riavvio ("--riavvio &lt;pid&gt;"), aspetta che il
    /// processo precedente sia terminato, cosi' porta seriale e relay sono di nuovo liberi.
    /// </summary>
    public static void AttendiProcessoPrecedente(string[] args)
    {
        if (args.Length < 2 || args[0] != ArgomentoRiavvio
            || !int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
            return;

        try
        {
            using var precedente = Process.GetProcessById(pid);
            if (!precedente.WaitForExit(AttesaProcessoPrecedente))
                Log.Warning("Riavvio: il processo precedente {Pid} non e' ancora terminato", pid);
        }
        catch (ArgumentException)
        {
            // Processo gia' terminato
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Riavvio: attesa del processo precedente {Pid} non riuscita", pid);
        }

        Log.Information("Avvio dopo un riavvio automatico (processo precedente {Pid})", pid);
    }
}
