/* ================================================================
   Ponte fra le pagine del totem e il server CA-Totem.Web
   ----------------------------------------------------------------
   Nel programma CA-Totem.App (WebView2) window.chrome.webview esiste
   gia': questo file non fa nulla e le pagine parlano col programma.

   Nel browser il server CA-Totem.Web serve questo file preceduto
   dalle variabili globali che il programma inietta nelle pagine
   (window._locale, window._requiredFields, ...) e da window._totemWeb
   (lettore, slideshow, funzioni da chiamare se il lettore manca).
   Il ponte fornisce window.chrome.webview.postMessage: ogni azione
   diventa una chiamata agli endpoint api/... del server, che risponde
   con le stesse funzioni JS che chiamerebbe il programma
   ({ fermati, chiamate: [{ funzione, argomenti }] }).

   Lettore di tessere: SL-WebRelay sul PC della postazione
   (WebSocket ws://localhost:<porta>, comandi GetDevices e READ),
   interrogato a intervalli come il programma fa col lettore seriale.
   ================================================================ */
(function () {
    'use strict';

    if (window.chrome && window.chrome.webview) return;   // programma WPF
    var cfg = window._totemWeb;
    if (!cfg) return;                                       // pagina aperta senza il server

    // Funzioni della pagina che il server puo' chiedere di chiamare
    var FUNZIONI_AMMESSE = [
        'showBadgeResult', 'showBadgeErrorKey', 'showAssocVisitor', 'showAssocVisitorErrorKey',
        'showAssocReferentOk', 'showAssocReferentErrorKey', 'showAssocEndOk', 'showAssocEndErrorKey',
        'showAutocompleteSuggestions', 'showReferenteSuggestions', 'showSuccess', 'showError', 'showErrorKey'
    ];

    function applica(chiamata) {
        if (!chiamata || FUNZIONI_AMMESSE.indexOf(chiamata.funzione) < 0) return;
        var f = window[chiamata.funzione];
        if (typeof f !== 'function') return;
        try { f.apply(window, chiamata.argomenti || []); }
        catch (e) { console.error('[totem] errore in ' + chiamata.funzione, e); }
    }

    function applicaTutte(risposta) {
        (risposta && risposta.chiamate || []).forEach(applica);
    }

    function chiamataErrore(funzione, chiave) {
        return { funzione: funzione, argomenti: [chiave] };
    }

    /* ===== Chiamate al server ===== */

    // Errore di trasporto: il server non risponde, o risponde con un codice diverso da 200
    function ErroreServer(stato) { this.stato = stato; }

    function server(metodo, indirizzo, corpo) {
        var opzioni = { method: metodo, headers: { 'Accept': 'application/json' }, cache: 'no-store' };
        if (corpo !== undefined) {
            opzioni.headers['Content-Type'] = 'application/json';
            opzioni.body = JSON.stringify(corpo);
        }
        return fetch(indirizzo, opzioni).then(function (r) {
            if (r.status === 403) {
                // Accesso non piu' valido (codice di postazione tolto o indirizzo non ammesso)
                location.reload();
                throw new ErroreServer(403);
            }
            if (!r.ok) throw new ErroreServer(r.status);
            return r.json();
        }, function () {
            throw new ErroreServer(0);
        });
    }

    /* ===== SL-WebRelay ===== */

    var GUID_VUOTO = '00000000-0000-0000-0000-000000000000';
    var lettore = cfg.webRelay || {};
    var ws = null;            // WebSocket aperto (o in apertura)
    var wsPronto = null;      // Promise dell'apertura
    var inAttesa = [];        // richieste in attesa di risposta, nell'ordine di invio
    var dispositivo = null;   // configurazione del lettore SL-01 scelto

    function chiudiRelay() {
        if (ws) { try { ws.close(); } catch (e) { /* no-op */ } }
        ws = null; wsPronto = null; dispositivo = null;
        inAttesa.splice(0).forEach(function (p) { p.rifiuta(new Error('connessione chiusa')); });
    }

    function apriRelay() {
        if (wsPronto) return wsPronto;
        wsPronto = new Promise(function (risolvi, rifiuta) {
            var s;
            try { s = new WebSocket('ws://localhost:' + (lettore.port || 3000) + '/'); }
            catch (e) { rifiuta(e); return; }
            s.binaryType = 'arraybuffer';
            var timer = setTimeout(function () { rifiuta(new Error('SL-WebRelay non risponde')); try { s.close(); } catch (e) { /* no-op */ } }, lettore.timeoutMs || 3000);
            s.onopen = function () { clearTimeout(timer); risolvi(s); };
            s.onerror = function () { clearTimeout(timer); rifiuta(new Error('SL-WebRelay non raggiungibile')); };
            s.onclose = function () { if (ws === s) chiudiRelay(); };
            s.onmessage = function (ev) {
                var testo = typeof ev.data === 'string' ? ev.data : new TextDecoder('utf-8').decode(ev.data);
                var p = inAttesa.shift();
                if (!p) return;
                clearTimeout(p.timer);
                try { p.risolvi(JSON.parse(testo)); } catch (e) { p.rifiuta(e); }
            };
            ws = s;
        });
        wsPronto.catch(function () { chiudiRelay(); });
        return wsPronto;
    }

    function comando(richiesta) {
        return apriRelay().then(function (s) {
            return new Promise(function (risolvi, rifiuta) {
                var p = { risolvi: risolvi, rifiuta: rifiuta };
                p.timer = setTimeout(function () {
                    // Risposta persa: le risposte non hanno identificativo, si riparte da capo
                    rifiuta(new Error('timeout ' + richiesta.CommandCode));
                    chiudiRelay();
                }, lettore.timeoutMs || 3000);
                inAttesa.push(p);
                s.send(JSON.stringify(richiesta));
            });
        });
    }

    function trovaLettore() {
        if (dispositivo) return Promise.resolve(dispositivo);
        return comando({ DeviceId: GUID_VUOTO, DeviceTypeCode: null, CommandCode: 'GetDevices', Data: null })
            .then(function (r) {
                var elenco = (r && r.Success && Array.isArray(r.Data)) ? r.Data : [];
                var porta = (lettore.serialPort || '').toUpperCase();
                var trovato = elenco.filter(function (d) {
                    return d.DeviceType === 'SL-01' && (!porta || (d.SerialPort || '').toUpperCase() === porta);
                })[0];
                if (!trovato) throw new Error('nessun lettore SL-01 in SL-WebRelay' + (porta ? ' sulla porta ' + porta : ''));
                dispositivo = trovato;
                return trovato;
            });
    }

    // Codice della tessera nello stesso formato del programma: byte dell'identificativo letti
    // come numero intero, in decimale con almeno 10 cifre ("decimal10"), oppure il testo
    // esadecimale di SL-WebRelay cosi' com'e' ("hex").
    function codiceTessera(hex) {
        if ((lettore.codeFormat || 'decimal10') === 'hex') return hex;
        var n = BigInt('0x' + hex).toString();
        while (n.length < 10) n = '0' + n;
        return n;
    }

    function leggi() {
        return trovaLettore().then(function (d) {
            return comando({ DeviceId: d.Id, DeviceTypeCode: d.DeviceType, CommandCode: 'READ', Data: null });
        }).then(function (r) {
            if (!r || !r.Success) throw new Error('READ: ' + (r && r.Messsage || 'esito negativo'));
            var dati = r.Data || {};
            if (!dati.Type || !dati.Code || !/^[0-9A-Fa-f]+$/.test(dati.Code)) return null;   // nessuna tessera
            return codiceTessera(dati.Code);
        });
    }

    /* ===== Scansione (come StartCardScanLoop del programma) ===== */

    var scansione = null;

    function fermaScansione() {
        if (scansione) { scansione.fermata = true; clearTimeout(scansione.timer); }
        scansione = null;
    }

    // elabora(codice) => Promise della risposta del server; nonDisponibile = chiamata se il lettore manca
    function avviaScansione(elabora, nonDisponibile, servizioNonRaggiungibile) {
        fermaScansione();
        var s = { fermata: false, timer: null };
        scansione = s;
        var intervallo = Math.max(100, Number(lettore.pollIntervalMs) || 500);

        function prossimo() {
            if (!s.fermata) s.timer = setTimeout(giro, intervallo);
        }

        function giro() {
            if (s.fermata) return;
            leggi().then(function (codice) {
                if (s.fermata || codice === null) return null;
                console.info('[totem] tessera letta: ' + codice);
                return elabora(codice).then(function (risposta) {
                    if (s.fermata) return;
                    applicaTutte(risposta);
                    if (risposta && risposta.fermati) fermaScansione();
                }, function (e) {
                    if (s.fermata || (e instanceof ErroreServer && e.stato === 403)) return;
                    console.warn('[totem] server non raggiungibile', e);
                    applica(servizioNonRaggiungibile);
                });
            }).catch(function (e) {
                console.warn('[totem] lettura non riuscita', e);
            }).then(prossimo);
        }

        // Lettore non disponibile all'avvio: stessa risposta del programma senza lettore seriale
        trovaLettore().then(function () {
            if (!s.fermata) giro();
        }, function (e) {
            console.warn('[totem] lettore non disponibile', e);
            if (scansione === s) scansione = null;
            if (!s.fermata) applica(nonDisponibile);
        });
    }

    /* ===== Azioni della pagina ===== */

    var nd = cfg.lettoreNonDisponibile || {};

    function postMessage(msg) {
        if (!msg || !msg.action) return;
        switch (msg.action) {
            case 'navigate':
                if (msg.page) location.href = msg.page;
                break;

            case 'light_on':
            case 'light_off':
                break;   // nel browser non c'e' la luce

            case 'autocomplete_cognome':
            case 'autocomplete_referente':
                if (!msg.query || !String(msg.query).trim()) break;
                server('GET', 'api/suggerimenti/' + (msg.action === 'autocomplete_cognome' ? 'cognome' : 'referente')
                    + '?q=' + encodeURIComponent(msg.query))
                    .then(applicaTutte, function () { /* best-effort come nel programma */ });
                break;

            case 'badge_start_scan':
                avviaScansione(function (codice) {
                    return server('POST', 'api/tessera', { codice: codice });
                }, nd.tessera, chiamataErrore('showBadgeErrorKey', 'booking.badge.error.serviceUnavailable'));
                break;

            case 'assoc_start_scan_visitor':
                avviaScansione(function (codice) {
                    return server('POST', 'api/associa/visitatore', { codice: codice });
                }, nd.visitatore, chiamataErrore('showAssocVisitorErrorKey', 'assoc.error.serviceUnavailable'));
                break;

            case 'assoc_start_scan_referent':
                if (!msg.visitRequestId) break;
                avviaScansione(function (codice) {
                    return server('POST', 'api/associa/referente', { visitRequestId: msg.visitRequestId, codice: codice });
                }, nd.referente, chiamataErrore('showAssocReferentErrorKey', 'assoc.error.serviceUnavailable'));
                break;

            case 'badge_stop_scan':
            case 'assoc_stop_scan':
                fermaScansione();
                break;

            case 'assoc_end_visit':
                if (!msg.visitRequestId) break;
                server('POST', 'api/associa/fine', { visitRequestId: msg.visitRequestId })
                    .then(applicaTutte, function (e) {
                        if (e && e.stato === 403) return;
                        applica(chiamataErrore('showAssocEndErrorKey', 'assoc.error.endVisit.network'));
                    });
                break;

            case 'registrazione_visitatore':
                server('POST', 'api/registrazione', msg.data || null)
                    .then(applicaTutte, function (e) {
                        if (e && e.stato === 403) return;
                        applica(chiamataErrore('showErrorKey', e && e.stato ? 'booking.error.internal' : 'booking.error.serverUnreachable'));
                    });
                break;
        }
    }

    window.chrome = window.chrome || {};
    window.chrome.webview = { postMessage: postMessage };

    /* ===== Slideshow della home (il programma lo avvia a pagina caricata) ===== */
    window.addEventListener('load', function () {
        var sl = cfg.slideshow;
        if (sl && typeof window.setSlideshow === 'function')
            window.setSlideshow(sl.immagini || [], sl.intervallo || 5);
    });

    window.addEventListener('pagehide', function () { fermaScansione(); chiudiRelay(); });
})();
