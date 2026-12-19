/*
 * Wunschliste – Web-Teil
 * 1. Fügt unter "My Media" eine Kachel "Wunschliste" hinzu
 * 2. Klick öffnet ein Fenster: Titel tippen → Vorschläge → anklicken → Wunsch abgeschickt
 * Läuft im Browser innerhalb von jellyfin-web, nutzt dessen globales ApiClient-Objekt.
 */
(function () {
    'use strict';
    if (window.__wunschliste) return;
    window.__wunschliste = true;

    /* ---------- API ---------- */

    function client() {
        return window.ApiClient && window.ApiClient.accessToken && window.ApiClient.accessToken() ? window.ApiClient : null;
    }

    async function api(path, method, body) {
        const ac = client();
        const res = await fetch(ac.getUrl('Wishlist/' + path), {
            method: method || 'GET',
            headers: {
                'Content-Type': 'application/json',
                Authorization: 'MediaBrowser Token="' + ac.accessToken() + '"',
            },
            body: body ? JSON.stringify(body) : undefined,
        });
        if (!res.ok) throw new Error('HTTP ' + res.status);
        return res.status === 204 ? null : res.json();
    }

    /* ---------- Mini-Helfer: Element bauen ---------- */

    function el(tag, attrs, ...children) {
        const e = document.createElement(tag);
        for (const [k, v] of Object.entries(attrs || {})) {
            if (v == null) continue;
            if (k === 'class') e.className = v;
            else if (k.startsWith('on')) e.addEventListener(k.slice(2), v);
            else e.setAttribute(k, v);
        }
        for (const c of children.flat()) if (c != null) e.append(c instanceof Node ? c : String(c));
        return e;
    }

    function toast(text, ok) {
        const t = el('div', { class: 'wl-toast' + (ok ? ' ok' : '') }, text);
        document.body.append(t);
        setTimeout(() => t.remove(), 3500);
    }

    /* ---------- Fenster ---------- */

    async function openDialog() {
        if (document.querySelector('.wl-overlay')) return;

        let isAdmin = false;
        try { isAdmin = !!(await client().getCurrentUser()).Policy.IsAdministrator; } catch (e) { /* egal */ }

        const storage = el('div', { class: 'wl-storage' });
        const input = el('input', { class: 'wl-input', type: 'search', placeholder: 'Film oder Serie eingeben…', autocomplete: 'off' });
        const status = el('div', { class: 'wl-status' });
        const results = el('div', { class: 'wl-list' });
        const wishes = el('div', { class: 'wl-list' });
        let view = 'open';   // 'open' = offene Wünsche, 'fulfilled' = Verlauf
        const tabs = el('div', { class: 'wl-sub wl-tabs' });
        const renderTabs = () => tabs.replaceChildren(
            ...[['open', isAdmin ? 'Alle Wünsche' : 'Deine Wünsche'], ['fulfilled', 'Verlauf']].map(([v, label]) =>
                el('button', { class: 'wl-tab' + (view === v ? ' active' : ''), type: 'button',
                    onclick: () => { view = v; renderTabs(); loadWishes(); } }, label)));

        const close = () => { overlay.remove(); document.removeEventListener('keydown', onKey, true); };
        const onKey = (e) => { if (e.key === 'Escape' || e.key === 'Backspace' && e.target !== input) { e.preventDefault(); close(); } };

        const overlay = el('div', { class: 'wl-overlay', onclick: (e) => { if (e.target === overlay) close(); } },
            el('div', { class: 'wl-dialog' },
                el('div', { class: 'wl-head' }, 'Wunschliste',
                    el('button', { class: 'wl-close', type: 'button', onclick: close }, '✕')),
                storage, input, status, results,
                tabs,
                wishes));
        document.body.append(overlay);
        document.addEventListener('keydown', onKey, true);
        setTimeout(() => input.focus(), 50);

        const poster = (url) => url
            ? el('img', { class: 'wl-poster', src: url, loading: 'lazy', alt: '' })
            : el('div', { class: 'wl-poster' });

        async function loadWishes() {
            const history = view === 'fulfilled';
            const list = await api('Wishes?status=' + view);
            const date = (d) => new Date(d).toLocaleDateString('de-CH');
            wishes.replaceChildren(...(list.length ? list.map((w) => el('div', { class: 'wl-row' + (history ? ' done' : '') },
                poster(w.ImageUrl),
                el('div', { class: 'wl-main' },
                    el('div', { class: 'wl-title' }, w.Title, w.Year ? ` (${w.Year})` : ''),
                    el('div', { class: 'wl-meta' }, history
                        ? `${w.Type} · ✓ erfüllt am ${date(w.FulfilledAt)}`
                        : `${w.Type} · ${date(w.Created)}`),
                    el('div', { class: 'wl-meta' }, whoText(w.RequestedBy || []),
                        (w.RequestedBy || []).length > 1 ? el('span', { class: 'wl-count' }, `${w.RequestedBy.length}×`) : null)),
                el('div', { class: 'wl-actions' },
                    history && w.FulfilledItemId
                        ? el('button', { class: 'wl-btn exists', type: 'button', onclick: () => openItem(w.FulfilledItemId) }, '▶ Ansehen') : null,
                    isAdmin && !history ? el('button', {
                        class: 'wl-btn', type: 'button', title: 'Als erfüllt markieren – kommt in den Verlauf, die Wünschenden werden benachrichtigt',
                        onclick: async () => { await api('Wishes/' + w.Id + '/Fulfill', 'POST'); toast(`„${w.Title}“ ist erfüllt.`, true); loadWishes(); },
                    }, '✓ Erfüllt') : null,
                    isAdmin ? el('button', {
                        class: 'wl-btn danger', type: 'button', title: 'Ganz löschen – auch aus dem Verlauf',
                        onclick: async () => { if (confirm(`„${w.Title}“ löschen? Der Wunsch verschwindet für alle, auch aus dem Verlauf.`)) { await api('Wishes/' + w.Id, 'DELETE'); loadWishes(); } },
                    }, '🗑 Löschen') : null)))
                : [el('div', { class: 'wl-meta' }, history ? 'Noch keine erfüllten Wünsche.' : 'Noch keine Wünsche.')]));
        }
        renderTabs();

        // Speicherbalken: "50 % · 10.0 TB / 20.0 TB belegt", grün / orange / rot
        async function loadStorage() {
            const s = await api('Storage');
            if (!s.available) return;
            // unter 1 TB in GB anzeigen, sonst TB
            const size = (b) => b >= 1e12 ? (b / 1e12).toFixed(1) + ' TB' : Math.round(b / 1e9) + ' GB';
            const pct = s.usedBytes / s.totalBytes * 100;
            const pctText = pct > 0 && pct < 1 ? '< 1' : String(s.percent);
            const msg = s.level === 'full'
                ? '⚠ Speicher fast voll – wir brauchen mehr Speicherplatz!'
                : s.level === 'warn' ? 'Der Speicher wird langsam knapp.' : null;
            storage.className = 'wl-storage ' + s.level;
            const parts = [
                el('div', { class: 'wl-storage-text' }, `Speicher: ${pctText} % · ${size(s.usedBytes)} / ${size(s.totalBytes)} belegt`),
                el('div', { class: 'wl-bar' }, el('div', { class: 'wl-bar-fill', style: `width:${Math.min(Math.max(pct, 0.5), 100)}%` })),
            ];
            if (msg) parts.push(el('div', { class: 'wl-storage-msg' }, msg));
            storage.replaceChildren(...parts);
        }

        // Admin: Namen. Normale User sehen nur ihre eigenen Wünsche → "Du" / "Du und 2 andere"
        function whoText(names) {
            if (isAdmin) return 'gewünscht von ' + names.join(', ');
            const others = names.length - 1;
            if (others <= 0) return 'Du wünschst das';
            if (others === 1) return 'Du und eine weitere Person wünschen das';
            return `Du und ${others} andere wünschen das`;
        }

        // Detailseite eines vorhandenen Titels öffnen
        function openItem(id) {
            close();
            location.hash = '#/details?id=' + id + '&serverId=' + client().serverId();
        }

        function markExisting(btn, id) {
            btn.disabled = false;
            btn.className = 'wl-btn exists';
            btn.textContent = '✓ Schon vorhanden';
            btn.onclick = (e) => { e.stopPropagation(); openItem(id); };
        }

        async function send(s, btn) {
            btn.disabled = true;
            try {
                const r = await api('Wishes', 'POST', s);
                toast(r.message, r.ok);
                if (r.exists) { markExisting(btn, r.itemId); return; }
                btn.textContent = r.ok ? '✓ Gewünscht' : 'Schon gewünscht';
                loadWishes();
            } catch (e) {
                btn.disabled = false;
                toast('Fehler beim Senden: ' + e.message, false);
            }
        }

        let timer = null, seq = 0;
        async function search() {
            const q = input.value.trim();
            const my = ++seq;
            if (q.length < 3) { results.replaceChildren(); status.textContent = ''; return; }
            status.textContent = 'Suche…';
            try {
                const list = await api('Search?q=' + encodeURIComponent(q));
                if (my !== seq) return;   // veraltete Antwort ignorieren
                status.textContent = list.length ? '' : 'Nichts gefunden.';
                results.replaceChildren(...list.map((s) => {
                    const btn = el('button', { class: 'wl-btn primary', type: 'button' }, 'Wünschen');
                    if (s.Type === 'Filmreihe') { btn.textContent = 'Filme ansehen'; btn.className = 'wl-btn series'; btn.onclick = () => openCollection(s); }
                    else if (s.InLibrary) markExisting(btn, s.LibraryItemId);
                    else btn.onclick = () => send(s, btn);
                    return el('div', { class: 'wl-row' },
                        poster(s.ImageUrl),
                        el('div', { class: 'wl-main' },
                            el('div', { class: 'wl-title' }, s.Title, s.Year ? ` (${s.Year})` : ''),
                            el('div', { class: 'wl-meta' }, s.Type),
                            s.Overview ? el('div', { class: 'wl-desc' }, s.Overview) : null),
                        btn);
                }));
            } catch (e) {
                if (my === seq) status.textContent = 'Fehler: ' + e.message;
            }
        }
        // ---- Filmreihe: Teile anzeigen, fehlende auf einmal wünschen ----
        async function openCollection(s) {
            seq++;   // laufende Suche verwerfen
            status.textContent = 'Lade Filmreihe…';
            let c;
            try { c = await api('Collection/' + encodeURIComponent(s.TmdbId)); } catch (e) {
                status.textContent = 'Filmreihe konnte nicht geladen werden.';
                return;
            }
            status.textContent = '';
            const missing = c.Parts.filter((p) => !p.InLibrary && !p.WishedByMe);
            const back = el('button', { class: 'wl-btn', type: 'button', onclick: () => search() }, '← Zurück');
            const wishAll = el('button', { class: 'wl-btn primary', type: 'button' },
                missing.length ? (missing.length === 1 ? '1 fehlenden Film wünschen' : `${missing.length} fehlende Filme wünschen`) : 'Nichts mehr zu wünschen');
            wishAll.disabled = !missing.length;
            wishAll.onclick = async () => {
                wishAll.disabled = true;
                try {
                    const r = await api('Collection/' + encodeURIComponent(s.TmdbId) + '/Wish', 'POST');
                    toast(r.message, r.ok);
                    loadWishes();
                    openCollection(s);   // Status neu anzeigen
                } catch (e) { wishAll.disabled = false; toast('Fehler beim Senden: ' + e.message, false); }
            };

            results.replaceChildren(
                el('div', { class: 'wl-coll-head' },
                    el('div', {},
                        el('div', { class: 'wl-title' }, c.Name),
                        el('div', { class: 'wl-meta' }, `${c.Parts.length} Filme · ${c.Parts.filter((p) => p.InLibrary).length} vorhanden`)),
                    el('div', { class: 'wl-actions' }, back, wishAll)),
                ...c.Parts.map((p) => el('div', { class: 'wl-row' },
                    poster(p.ImageUrl),
                    el('div', { class: 'wl-main' },
                        el('div', { class: 'wl-title' }, p.Title, p.Year ? ` (${p.Year})` : ''),
                        el('div', { class: 'wl-meta' }, 'Film')),
                    p.InLibrary
                        ? el('button', { class: 'wl-btn exists', type: 'button', onclick: () => openItem(p.LibraryItemId) }, '✓ Schon vorhanden')
                        : el('span', { class: 'wl-badge' + (p.WishedByMe ? ' mine' : '') }, p.WishedByMe ? '✓ Von dir gewünscht' : p.Wished ? 'Gewünscht' : 'Fehlt'))));
            setTimeout(() => (missing.length ? wishAll : back).focus(), 50);
        }

        input.addEventListener('input', () => { clearTimeout(timer); timer = setTimeout(search, 400); });
        loadWishes().catch(() => {});
        loadStorage().catch(() => {});
    }

    /* ---------- Kachel unter "My Media" ---------- */

    function addTile() {
        const page = document.querySelector('.homePage:not(.hide)') || document.querySelector('#indexPage:not(.hide)');
        if (!page) return;
        // Erste Bibliotheks-Kachel finden und kopieren → sieht automatisch gleich aus
        const first = page.querySelector('.itemsContainer .card[data-type="CollectionFolder"], .itemsContainer .card[data-type="UserView"]');
        if (!first || first.parentElement.querySelector('.wl-tile')) return;

        const tile = first.cloneNode(true);
        for (const n of [tile, ...tile.querySelectorAll('*')]) {
            for (const a of [...n.attributes]) {
                if (a.name.startsWith('data-') || a.name === 'href') n.removeAttribute(a.name);
            }
        }
        tile.classList.add('wl-tile');
        tile.querySelectorAll('.cardOverlayContainer, .cardIndicators').forEach((n) => n.remove());

        const img = tile.querySelector('.cardImageContainer');
        if (img) {
            img.classList.remove('lazy');
            img.removeAttribute('style');
            img.classList.add('wl-tile-img');
            img.style.backgroundImage = `url("${client().getUrl('Wishlist/tile.png')}")`;
            img.replaceChildren();
        }
        const text = tile.querySelector('.cardText bdi') || tile.querySelector('.cardText');
        if (text) text.textContent = 'Wunschliste';

        // capture=true: vor Jellyfins eigenem Klick-Handler abfangen
        tile.addEventListener('click', (e) => { e.preventDefault(); e.stopPropagation(); openDialog(); }, true);
        tile.addEventListener('keydown', (e) => { if (e.key === 'Enter') { e.preventDefault(); e.stopPropagation(); openDialog(); } }, true);
        first.parentElement.append(tile);
    }

    /* ---------- Link „Wunschliste“ in der oberen Navigationsleiste ---------- */

    // Linien-Icon wie das Plugin-Logo (Klemmbrett + Herz), Farbe = Textfarbe der Leiste
    const NAV_ICON = '<svg viewBox="0 0 24 24" width="24" height="24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">'
        + '<path d="M9 4H7a2 2 0 0 0-2 2v13a2 2 0 0 0 2 2h4"/><path d="M15 4h2a2 2 0 0 1 2 2v4"/>'
        + '<rect x="9" y="2.5" width="6" height="3" rx="1"/><path d="M8.5 10h6M8.5 14h3"/>'
        + '<path d="M17 21c-2.6-1.7-3.6-3.1-3.6-4.4 0-1.1.8-1.9 1.8-1.9.8 0 1.4.5 1.8 1.1.4-.6 1-1.1 1.8-1.1 1 0 1.8.8 1.8 1.9 0 1.3-1 2.7-3.6 4.4z"/></svg>';

    // WICHTIG: Leiste und Seitenmenü gehören in Jellyfin 12 zu React. Dort darf das Script nichts einfügen,
    // sonst stürzt React beim Neuaufbau ab. Darum:
    //  - Seitenmenü: offizieller Jellyfin-Menülink (der Server ergänzt ihn in config.json), Klick wird hier abgefangen
    //  - Leiste oben: eigenes Element ausserhalb von React (document.body), genau neben den letzten Link positioniert
    const MENU_MARK = 'wunschliste=1';
    const HEADER_LINKS = 'a[href*="#/favorites"], a[href*="#/movies"], a[href*="#/tv"], a[href*="#/list"], a[href*="#/music"]';
    let navBtn = null;

    function headerLastLink() {
        const links = [...document.querySelectorAll(HEADER_LINKS)].filter((a) => {
            if (!a.closest('header, .skinHeader, .headerTop, [class*="AppBar"]')) return false;
            if (a.closest('[class*="Drawer"], .mainDrawer, [role="presentation"]')) return false;
            const r = a.getBoundingClientRect();
            return r.width > 0 && r.height > 0 && r.top < 120;   // sichtbar und oben in der Leiste
        });
        return links[links.length - 1] || null;
    }

    function addNavLink() {
        const last = headerLastLink();
        if (!navBtn) {
            navBtn = el('a', { href: '#', class: 'wl-nav-fixed', title: 'Wunschliste',
                onclick: (e) => { e.preventDefault(); e.stopPropagation(); openDialog(); } });
            navBtn.innerHTML = NAV_ICON;
            navBtn.append(el('span', {}, 'Wunschliste'));
            document.body.append(navBtn);
        }
        // Keine Leisten-Links sichtbar (Handy, Player, Dialog) → ausblenden
        if (!last || document.querySelector('.videoPlayerContainer:not(.hide), .wl-overlay')) {
            navBtn.style.display = 'none';
            return;
        }
        const r = last.getBoundingClientRect();
        const cs = getComputedStyle(last);
        Object.assign(navBtn.style, {
            display: 'flex',
            left: Math.round(r.right + 8) + 'px',
            top: Math.round(r.top) + 'px',
            height: Math.round(r.height) + 'px',
            color: cs.color,
            fontSize: cs.fontSize,
            fontFamily: cs.fontFamily,
            fontWeight: cs.fontWeight,
        });
        // Würde der Link in die Icons rechts (Suche, Profil) hineinragen → ausblenden
        const right = navBtn.getBoundingClientRect().right;
        if (right > window.innerWidth - 220) navBtn.style.display = 'none';
    }

    // ---- Seitenmenü: Jellyfin 12 zeigt die offiziellen Menülinks nicht an. Darum ein eigener Eintrag,
    //      ausserhalb von React (document.body), der sich unter den letzten Menüpunkt legt, solange das Menü offen ist ----
    let drawerBtn = null;

    function openDrawerInfo() {
        // Sichtbares Seitenmenü mit Bibliotheks-Links finden
        for (const paper of document.querySelectorAll('[class*="Drawer-paper"], .mainDrawer')) {
            const r = paper.getBoundingClientRect();
            if (r.width < 50 || r.right <= 5 || r.left < -5 || getComputedStyle(paper).visibility === 'hidden') continue;
            const links = [...paper.querySelectorAll(HEADER_LINKS)].filter((a) => a.getBoundingClientRect().height > 0);
            if (!links.length) continue;
            return { paper, r, last: links[links.length - 1] };
        }
        return null;
    }

    function updateDrawerBtn() {
        const info = client() ? openDrawerInfo() : null;
        // Zeigt Jellyfin den offiziellen Menülink doch an, keinen zweiten Eintrag machen
        if (!info || info.paper.querySelector('a[href*="' + MENU_MARK + '"]')) {
            if (drawerBtn) drawerBtn.style.display = 'none';
            return;
        }
        if (!drawerBtn) {
            drawerBtn = el('a', { href: '#', class: 'wl-drawer-btn', title: 'Wunschliste',
                onclick: (e) => { e.preventDefault(); e.stopPropagation(); closeDrawer(); setTimeout(openDialog, 150); } });
            drawerBtn.innerHTML = NAV_ICON;
            drawerBtn.append(el('span', {}, 'Wunschliste'));
            document.body.append(drawerBtn);
        }
        // Zeile des letzten Menüpunkts (z.B. „Serien“) als Vorlage für Höhe, Einzug und Schrift
        let row = info.last;
        while (row.parentElement && row.parentElement !== info.paper && row.parentElement.children.length === 1) row = row.parentElement;
        const rr = row.getBoundingClientRect();
        const icon = info.last.querySelector('svg, .material-icons');
        const ir = icon ? icon.getBoundingClientRect() : null;
        const cs = getComputedStyle(info.last);
        const label = [...info.last.querySelectorAll('*')].find((n) => n.children.length === 0 && n.textContent.trim() && !n.closest('svg, .material-icons'));
        const ls = label ? getComputedStyle(label) : cs;

        // Direkt unter dem letzten Menüpunkt, falls dort Platz ist – sonst ganz unten im Menü
        let top = rr.bottom;
        drawerBtn.style.pointerEvents = 'none';   // beim Nachschauen den eigenen Button ignorieren
        const probe = document.elementFromPoint(info.r.left + info.r.width / 2, Math.min(rr.bottom + rr.height / 2, window.innerHeight - 1));
        drawerBtn.style.pointerEvents = '';
        // Frei = dort liegt nur leere Menüfläche (kein Text, kein weiterer Menüpunkt)
        const free = !probe || probe === info.paper || (info.paper.contains(probe) && !probe.textContent.trim() && !probe.querySelector('a, button'));
        if (!free || top + rr.height > info.r.bottom) top = info.r.bottom - rr.height;

        Object.assign(drawerBtn.style, {
            display: 'flex',
            left: Math.round(info.r.left) + 'px',
            width: Math.round(info.r.width) + 'px',
            top: Math.round(top) + 'px',
            height: Math.round(rr.height) + 'px',
            paddingLeft: Math.round((ir ? ir.left : rr.left + 16) - info.r.left) + 'px',
            gap: ir && label ? Math.max(8, Math.round(label.getBoundingClientRect().left - ir.right)) + 'px' : '1.5em',
            color: ls.color || cs.color,
            fontSize: ls.fontSize,
            fontFamily: ls.fontFamily,
            background: getComputedStyle(info.paper).backgroundColor,
        });
        if (ir) { const svg = drawerBtn.querySelector('svg'); svg.style.width = ir.width + 'px'; svg.style.height = ir.height + 'px'; }
    }
    // Menü fährt animiert auf/zu – Position laufend nachführen (billig: nur Messungen)
    setInterval(updateDrawerBtn, 200);

    function closeDrawer() {
        const backdrop = document.querySelector('[class*="Backdrop-root"], .drawer-backdrop, .mainDrawerHandle');
        if (backdrop) backdrop.click();
    }

    // Klick auf den Menülink „Wunschliste“ im Seitenmenü abfangen (er hätte sonst einen neuen Tab geöffnet)
    document.addEventListener('click', (e) => {
        const a = e.target && e.target.closest ? e.target.closest('a[href*="' + MENU_MARK + '"]') : null;
        if (!a || !client()) return;
        e.preventDefault();
        e.stopPropagation();
        closeDrawer();
        setTimeout(openDialog, 150);
    }, true);

    // Falls die Seite doch mit ?wunschliste=1 geöffnet wurde (z.B. neuer Tab): Dialog öffnen, Adresse aufräumen
    function handleMenuHash() {
        if (!location.hash.includes(MENU_MARK) || !client()) return;
        history.replaceState(null, '', location.pathname + location.search + '#/home');
        setTimeout(openDialog, 300);
    }
    window.addEventListener('hashchange', handleMenuHash);
    // Leiste kann sich beim Scrollen ein-/ausblenden → Position nachführen (max. 1× pro Frame)
    let navRaf = 0;
    const followNav = () => { if (navRaf) return; navRaf = requestAnimationFrame(() => { navRaf = 0; if (client()) addNavLink(); }); };
    window.addEventListener('resize', followNav);
    window.addEventListener('scroll', followNav, { passive: true, capture: true });

    /* ---------- Meldung „Dein Wunsch ist da“ beim Öffnen von Jellyfin ---------- */

    let notifiedFor = null;   // pro eingeloggtem User nur einmal pro Seitenaufruf prüfen

    async function checkNotifications() {
        const uid = client().getCurrentUserId();
        if (notifiedFor === uid || document.querySelector('.wl-overlay')) return;
        notifiedFor = uid;
        let list;
        try { list = await api('Notifications'); } catch (e) { return; }
        if (!list || !list.length) return;

        const seen = () => api('Notifications/Seen', 'POST', { ids: list.map((w) => w.Id) }).catch(() => {});
        const close = () => { overlay.remove(); document.removeEventListener('keydown', onKey, true); seen(); };
        const onKey = (e) => { if (e.key === 'Escape') { e.preventDefault(); close(); } };
        const go = (id) => { close(); location.hash = '#/details?id=' + id + '&serverId=' + client().serverId(); };

        const overlay = el('div', { class: 'wl-overlay', onclick: (e) => { if (e.target === overlay) close(); } },
            el('div', { class: 'wl-dialog wl-notify' },
                el('div', { class: 'wl-head' }, list.length === 1 ? '🎬 Dein Wunsch ist da!' : `🎬 ${list.length} deiner Wünsche sind da!`),
                ...list.map((w) => el('div', { class: 'wl-row' },
                    w.ImageUrl ? el('img', { class: 'wl-poster', src: w.ImageUrl, alt: '' }) : el('div', { class: 'wl-poster' }),
                    el('div', { class: 'wl-main' },
                        el('div', { class: 'wl-title' }, w.Title, w.Year ? ` (${w.Year})` : ''),
                        el('div', { class: 'wl-meta' }, w.Type + ' · jetzt verfügbar')),
                    w.ItemId ? el('button', { class: 'wl-btn exists', type: 'button', onclick: () => go(w.ItemId) }, '▶ Ansehen') : null)),
                el('div', { style: 'text-align:right;margin-top:1em' },
                    el('button', { class: 'wl-btn primary', type: 'button', onclick: close }, 'OK'))));
        document.body.append(overlay);
        document.addEventListener('keydown', onKey, true);
        setTimeout(() => { const b = overlay.querySelector('.wl-btn'); if (b) b.focus(); }, 50);
    }

    /* ---------- Styles ---------- */

    document.head.append(el('style', {}, `
.wl-tile-img{background-color:#fff!important;background-size:cover!important;background-position:center!important;background-repeat:no-repeat!important}
.wl-tile-text{color:#fff;font-size:2.4em;font-weight:700;text-shadow:0 2px 8px rgba(0,0,0,.5)}
.wl-overlay{position:fixed;inset:0;z-index:99999;background:rgba(0,0,0,.75);display:flex;justify-content:center;align-items:flex-start;padding:6vh 1em;overflow:auto}
.wl-dialog{background:#1c1c1e;color:#eee;border-radius:10px;width:min(720px,100%);padding:1.2em 1.4em;box-shadow:0 10px 40px rgba(0,0,0,.6)}
.wl-head{display:flex;justify-content:space-between;align-items:center;font-size:1.4em;font-weight:600;margin-bottom:.8em}
.wl-close{background:none;border:0;color:#aaa;font-size:1.2em;cursor:pointer}
.wl-input{width:100%;box-sizing:border-box;padding:.8em 1em;font-size:1.1em;border-radius:6px;border:1px solid #444;background:#2a2a2d;color:#fff}
.wl-status{opacity:.7;margin:.5em 0;min-height:1.2em}
.wl-sub{margin:1.2em 0 .4em;padding-top:1em;border-top:1px solid #333;font-weight:600;opacity:.85}
.wl-row{display:flex;gap:.8em;align-items:center;padding:.5em 0;border-bottom:1px solid #2c2c2e}
.wl-poster{width:46px;height:69px;object-fit:cover;border-radius:4px;background:#333;flex:none}
.wl-main{flex:1;min-width:0}
.wl-title{font-weight:600}
.wl-meta{opacity:.65;font-size:.85em}
.wl-desc{opacity:.75;font-size:.82em;margin-top:.2em;display:-webkit-box;-webkit-line-clamp:2;-webkit-box-orient:vertical;overflow:hidden}
.wl-btn{background:#333;color:#eee;border:0;border-radius:5px;padding:.5em .9em;cursor:pointer;flex:none}
.wl-btn.primary{background:#00a4dc;color:#fff}
.wl-storage{margin-bottom:1em;font-size:.9em}
.wl-storage-text{opacity:.8;margin-bottom:.3em}
.wl-bar{height:8px;background:#333;border-radius:4px;overflow:hidden}
.wl-bar-fill{height:100%;background:#2e7d32;transition:width .4s}
.wl-storage.warn .wl-bar-fill{background:#f9a825}
.wl-storage.full .wl-bar-fill{background:#c62828}
.wl-storage-msg{margin-top:.5em;padding:.5em .8em;border-radius:5px;font-weight:600}
.wl-storage.warn .wl-storage-msg{background:rgba(249,168,37,.15);color:#f9a825}
.wl-storage.full .wl-storage-msg{background:rgba(198,40,40,.2);color:#ff6b6b}
.wl-tabs{display:flex;gap:.4em}
.wl-tab{background:#2a2a2d;color:#ccc;border:0;border-radius:5px;padding:.45em .9em;cursor:pointer;font-weight:600}
.wl-tab.active{background:#00a4dc;color:#fff}
.wl-actions{display:flex;gap:.4em;flex:none;flex-wrap:wrap;justify-content:flex-end}
.wl-btn.danger:hover{background:#c62828;color:#fff}
.wl-row.done .wl-title{opacity:.85}
.wl-notify .wl-row{cursor:default}
.wl-drawer-btn{position:fixed;z-index:1400;align-items:center;box-sizing:border-box;text-decoration:none;cursor:pointer}
.wl-drawer-btn:hover,.wl-drawer-btn:focus{background-image:linear-gradient(rgba(255,255,255,.08),rgba(255,255,255,.08))}
.wl-nav-fixed{position:fixed;z-index:1100;align-items:center;gap:.45em;padding:0 .5em;text-decoration:none;border-radius:4px;opacity:.9;white-space:nowrap}
.wl-nav-fixed:hover{opacity:1;background:rgba(255,255,255,.08)}
.wl-nav-fixed svg{width:1.4em;height:1.4em}
.wl-btn.series{background:#aa5cc3;color:#fff}
.wl-coll-head{display:flex;justify-content:space-between;align-items:center;gap:1em;padding:.4em 0 .8em;border-bottom:1px solid #333;flex-wrap:wrap}
.wl-badge{font-size:.85em;padding:.35em .7em;border-radius:5px;background:#2f2f33;opacity:.85;flex:none}
.wl-badge.mine{background:#1f3b4d;color:#7fd0f5}
.wl-btn.exists{background:#2e7d32;color:#fff}
.wl-count{margin-left:.5em;background:#aa5cc3;color:#fff;border-radius:10px;padding:0 .5em;font-size:.9em}
.wl-btn:disabled{opacity:.6;cursor:default}
.wl-btn:focus,.wl-input:focus{outline:2px solid #00a4dc}
.wl-toast{position:fixed;bottom:2em;left:50%;transform:translateX(-50%);z-index:100000;background:#444;color:#fff;padding:.8em 1.4em;border-radius:6px;font-size:1.05em;box-shadow:0 4px 20px rgba(0,0,0,.5)}
.wl-toast.ok{background:#2e7d32}
`));

    /* ---------- Bei jeder Änderung im DOM prüfen, ob die Kachel fehlt ---------- */

    let t = null;
    new MutationObserver(() => {
        clearTimeout(t);
        t = setTimeout(() => { if (client()) { addTile(); addNavLink(); handleMenuHash(); checkNotifications(); } }, 300);
    }).observe(document.body, { childList: true, subtree: true });
})();
