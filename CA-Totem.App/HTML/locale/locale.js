/* ================================================================
   Localizzazione totem (IT/EN/DE)
   ----------------------------------------------------------------
   Inietta da C# (AddScriptToExecuteOnDocumentCreatedAsync):
     window._locale              -> { IT: {key:val,...}, EN: {...}, DE: {...} }
     window._availableLanguages  -> ["IT","EN","DE"]
     window._defaultLang         -> "IT"
     window._privacyByLang       -> { IT: {text,version}, EN: {...}, DE: {...} }

   Markup sui tag HTML:
     data-loc="key"             -> textContent
     data-loc-html="key"        -> innerHTML (per <br>, <b>, <span>, ecc.)
     data-loc-attr="attr:key,attr:key"  -> setAttribute
     data-loc-title="key"       -> title attribute (alias rapido)
     <title data-loc="key">     -> document.title
   ================================================================ */
(function () {
    'use strict';

    function t(key, params) {
        var lang = window._lang || 'IT';
        var loc = window._locale || {};
        var dict = loc[lang] || {};
        var s = dict[key];
        if (s === undefined && loc.IT) s = loc.IT[key];   // fallback IT
        if (s === undefined) s = key;                      // fallback chiave
        if (params) {
            for (var k in params)
                s = s.replace(new RegExp('\\{' + k + '\\}', 'g'), params[k]);
        }
        return s;
    }

    function applyTranslations(root) {
        root = root || document;

        root.querySelectorAll('[data-loc]').forEach(function (el) {
            if (el.tagName === 'TITLE') return; // gestito sotto
            el.textContent = t(el.getAttribute('data-loc'));
        });

        root.querySelectorAll('[data-loc-html]').forEach(function (el) {
            el.innerHTML = t(el.getAttribute('data-loc-html'));
        });

        root.querySelectorAll('[data-loc-attr]').forEach(function (el) {
            var spec = el.getAttribute('data-loc-attr');
            spec.split(',').forEach(function (pair) {
                var parts = pair.split(':');
                var attr = (parts[0] || '').trim();
                var key  = (parts[1] || '').trim();
                if (attr && key) el.setAttribute(attr, t(key));
            });
        });

        root.querySelectorAll('[data-loc-title]').forEach(function (el) {
            el.title = t(el.getAttribute('data-loc-title'));
        });

        var titleEl = document.querySelector('title[data-loc]');
        if (titleEl) document.title = t(titleEl.getAttribute('data-loc'));

        document.documentElement.setAttribute('lang', (window._lang || 'IT').toLowerCase());
    }

    /** Mappa lingua app -> BCP47 per Intl/toLocale*. */
    function bcp47() {
        var map = { IT: 'it-IT', EN: 'en-GB', DE: 'de-DE' };
        return map[(window._lang || 'IT').toUpperCase()] || 'it-IT';
    }

    function setLanguage(lang) {
        var available = window._availableLanguages || ['IT'];
        if (available.indexOf(lang) < 0) return;

        window._lang = lang;
        try { localStorage.setItem('totemLang', lang); } catch (e) { /* no-op */ }

        if (window._privacyByLang) {
            var p = window._privacyByLang[lang];
            if (p) {
                window._privacyText    = p.text || '';
                window._privacyVersion = p.version || '';
                var badge = document.getElementById('privacyVersionBadge');
                if (badge) badge.textContent = window._privacyVersion;
            }
        }

        applyTranslations(document);
        updateLangSelectorVisuals();

        if (typeof window.onLanguageChanged === 'function') {
            try { window.onLanguageChanged(lang); } catch (e) { /* no-op */ }
        }
    }

    function updateLangSelectorVisuals() {
        var current = window._lang || 'IT';
        document.querySelectorAll('.lang-selector button').forEach(function (btn) {
            btn.classList.toggle('active', btn.getAttribute('data-lang') === current);
        });
    }

    function initLang() {
        var stored = null;
        try { stored = localStorage.getItem('totemLang'); } catch (e) { /* no-op */ }
        var available = window._availableLanguages || ['IT'];
        var def = window._defaultLang || 'IT';
        var lang = (stored && available.indexOf(stored) >= 0) ? stored : def;
        window._lang = lang;

        if (window._privacyByLang) {
            var p = window._privacyByLang[lang];
            if (p) {
                window._privacyText    = p.text || '';
                window._privacyVersion = p.version || '';
                // Allineato a setLanguage: aggiorna il badge anche al primo load
                // (initLang viene chiamato da autoSetup su DOMContentLoaded,
                //  quindi il DOM e' gia' pronto).
                var badge = document.getElementById('privacyVersionBadge');
                if (badge) badge.textContent = window._privacyVersion;
            }
        }
    }

    function autoSetup() {
        initLang();
        applyTranslations(document);

        document.querySelectorAll('.lang-selector button').forEach(function (btn) {
            btn.addEventListener('click', function () {
                setLanguage(btn.getAttribute('data-lang'));
            });
        });
        updateLangSelectorVisuals();

        // applyTranslations sovrascrive il textContent delle label, cancellando
        // i decoratori dinamici (es. <span class="required">*</span>). Invochiamo
        // l'hook di pagina anche al primo load per ri-applicarli, allineando il
        // comportamento del bootstrap a quello del cambio lingua.
        if (typeof window.onLanguageChanged === 'function') {
            try { window.onLanguageChanged(window._lang); } catch (e) { /* no-op */ }
        }
    }

    if (document.readyState === 'loading')
        document.addEventListener('DOMContentLoaded', autoSetup);
    else
        autoSetup();

    /* === API globali === */
    window.t                  = t;
    window.applyTranslations  = applyTranslations;
    window.setLanguage        = setLanguage;
    window.localeBcp47        = bcp47;
})();
