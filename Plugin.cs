// FilmBadge - Lampac module: video quality badges and ratings
// Copyright (C) 2026 Viacheslav-Sh1
// SPDX-License-Identifier: AGPL-3.0-or-later
// This program is free software: you can redistribute it and/or modify it under the terms of
// the GNU Affero General Public License as published by the Free Software Foundation, either
// version 3 of the License, or (at your option) any later version. It is distributed WITHOUT ANY
// WARRANTY. See the LICENSE file or <https://www.gnu.org/licenses/>.

namespace FilmBadge;

/// <summary>
/// Клиентский плагин Lampa (/filmbadge.js). Плейсхолдер __FB_CFG__ подставляется сервером
/// (использовать ли парсер пользователя, есть ли серверный поиск).
/// </summary>
internal static class PluginScript
{
    public const string Source = """
/* FilmBadge - Copyright (C) 2026 Viacheslav-Sh1 - SPDX-License-Identifier: AGPL-3.0-or-later - see LICENSE */
(function () {
    'use strict';
    if (window.__filmbadge_loaded) return;
    window.__filmbadge_loaded = true;

    var CFG = __FB_CFG__;

    function log() {
        var on = !!CFG.debug;
        if (!on) {
            try { var f = Lampa.Storage.get('fb_debug', ''); on = (f === true || f === 'true'); } catch (e) { }
        }
        if (!on) return;
        try { console.log.apply(console, ['[FB]'].concat(Array.prototype.slice.call(arguments))); } catch (e) { }
    }

    var SCRIPT_SRC = (function () {
        var s = document.currentScript && document.currentScript.src;
        if (!s) {
            var list = document.getElementsByTagName('script');
            for (var i = list.length - 1; i >= 0; i--) {
                if ((list[i].src || '').indexOf('filmbadge.js') > -1) { s = list[i].src; break; }
            }
        }
        return s || '';
    })();
    var BASE = SCRIPT_SRC ? SCRIPT_SRC.replace(/\/filmbadge\.js.*$/, '') : '';
    var SRC_QS = SCRIPT_SRC.indexOf('?') > -1 ? SCRIPT_SRC.split('?')[1].split('#')[0] : '';
    if (!BASE) return;

    var RANK = { 'CAM': 1, 'TS': 2, '480P': 3, '720P': 4, '1080P': 5, '4K': 6 };
    var LOCAL_TTL = CFG.localTtlS * 1000;
    var PARSER_GAP = CFG.parserGapMs;
    var PARSER_TIMEOUT = CFG.parserTimeoutS * 1000;
    var SERVER_POLL = CFG.pollMs;
    var SERVER_MAX = CFG.serverMaxS * 1000;
    var MIN_SEEDERS = CFG.minSeeders;
    var NEED = { 1080: CFG.need1080, 720: CFG.need720, 480: CFG.need480 };

    var local = {};
    var checked = {};
    var inflight = {};
    var pending = {}, pendData = {};
    var timer = null;

    function isTv(d) { return !!(d.name || d.original_name || d.first_air_date || d.number_of_seasons); }
    function isPerson(d) { return d.profile_path !== undefined || !!d.known_for_department || !!d.known_for; }
    function keyOf(d) { return d && d.id && !isPerson(d) ? (isTv(d) ? 'tv:' : 'movie:') + d.id : null; }
    function yearOf(d) {
        var s = (d.release_date || d.first_air_date || '') + '';
        return parseInt(s.slice(0, 4), 10) || 0;
    }
    function ongoingOf(d) {
        if (!isTv(d)) return false;
        if (d.in_production === true) return true;
        return ['Returning Series', 'In Production', 'Planned', 'Pilot'].indexOf(d.status) > -1;
    }

    function authQs() {
        var p = {}, names = ['uid', 'token', 'account_email', 'box_mac', 'nws_id'];
        if (SRC_QS) {
            var parts = SRC_QS.split('&');
            for (var i = 0; i < parts.length; i++) {
                var eq = parts[i].indexOf('=');
                if (eq < 1) continue;
                var kn = parts[i].substring(0, eq), kv = parts[i].substring(eq + 1);
                if (names.indexOf(kn) > -1 && kv) p[kn] = kv;
            }
        }
        try {
            if (!p.uid) {
                var u = Lampa.Storage.get('lampac_unic_id', '');
                if (u) p.uid = encodeURIComponent(u);
            }
            if (!p.account_email) {
                var m = Lampa.Storage.get('account_email', '');
                if (m) p.account_email = encodeURIComponent(m);
            }
        } catch (e) { }
        var out = [];
        for (var k in p) out.push(k + '=' + p[k]);
        return out.join('&');
    }

    function post(path, body, cb) {
        var x = new XMLHttpRequest();
        var qs = authQs();
        x.open('POST', BASE + path + (qs ? '?' + qs : ''), true);
        x.setRequestHeader('Content-Type', 'application/json');
        x.timeout = CFG.postTimeoutMs;
        x.onload = function () {
            if (x.status !== 200) return cb(null);
            var j = null;
            try { j = JSON.parse(x.responseText); } catch (e) { }
            cb(j);
        };
        x.onerror = x.ontimeout = function () { cb(null); };
        x.send(JSON.stringify(body));
    }

    var RX_RES = /(?:^|[^\d])(2160|1440|1080|720|576|480)[pi]/ig;
    var RX_4K = /(?:^|[^a-z0-9])(4k|uhd)(?![a-z0-9])/i;
    var RX_TS = /(?:^|[^a-z0-9])(ts|tsrip|hdts|telesync|tc|telecine)(?![a-z0-9])/i;
    var RX_CAM = /(?:^|[^a-z0-9])(cam|camrip|hdcam)(?![a-z0-9])/i;

    function resolutionOf(r) {
        var title = r.Title || '', best = 0, m;
        RX_RES.lastIndex = 0;
        while ((m = RX_RES.exec(title))) { var v = parseInt(m[1], 10); if (v > best) best = v; }
        if (best) return best;
        var iq = parseInt(r.info && r.info.quality, 10);
        if (iq >= 480) return iq;
        if (RX_4K.test(title)) return 2160;
        return 0;
    }

    function confirm4k(list) {
        var level = 0;
        for (var i = 0; i < list.length; i++) {
            for (var j = i + 1; j < list.length; j++) {
                var a = list[i], b = list[j];
                if (!a.tr || !b.tr) continue;
                if (!a.size || !b.size) continue;
                if (Math.abs(a.size - b.size) / Math.max(a.size, b.size) <= CFG.sizeDiffPct / 100) continue;
                if (a.tr !== b.tr) return 2;
                level = 1;
            }
        }
        return level;
    }

    function pick(results) {
        var cnt = { 2160: 0, 1080: 0, 720: 0, 480: 0 }, ts = 0, cam = 0, uhd = [];
        for (var i = 0; i < results.length; i++) {
            var r = results[i];
            if ((r.Seeders || 0) < MIN_SEEDERS) continue;
            var title = r.Title || '';
            if (RX_CAM.test(title)) { cam++; continue; }
            if (RX_TS.test(title)) { ts++; continue; }
            var res = resolutionOf(r);
            if (res >= 2160) { cnt[2160]++; uhd.push({ tr: r.Tracker || '', size: Number(r.Size) || 0 }); }
            else if (res >= 1080) cnt[1080]++;
            else if (res >= 720) cnt[720]++;
            else if (res >= 480) cnt[480]++;
        }

        var c4 = cnt[2160] > 0 ? confirm4k(uhd) : 0;
        if (c4 >= 1) return { q: '4K', final: true };

        var order = [[1080, '1080P'], [720, '720P'], [480, '480P']], k;
        for (k = 0; k < order.length; k++)
            if (cnt[order[k][0]] >= NEED[order[k][0]]) return { q: order[k][1], final: false };
        for (k = 0; k < order.length; k++)
            if (cnt[order[k][0]] > 0) return { q: order[k][1], final: false };
        if (ts) return { q: 'TS', final: false };
        if (cam) return { q: 'CAM', final: false };
        return { q: null, final: false };
    }

    function paintList(view, q) {
        var el = view.querySelector('.card__quality.fb');
        if (!q) { if (el) el.remove(); view.classList.remove('fb-q'); return; }
        view.classList.add('fb-q');
        if (el && el.firstChild && el.firstChild.textContent === q) { el.classList.add('show'); return; }
        if (el) el.remove();
        el = document.createElement('div');
        el.className = 'card__quality fb';
        var inner = document.createElement('div');
        inner.textContent = q;
        el.appendChild(inner);
        view.appendChild(el);
        requestAnimationFrame(function () { el.classList.add('show'); });
        setTimeout(function () { el.classList.add('show'); }, 50);
    }

    function paintCards(id, q) {
        var nodes = document.querySelectorAll('.card');
        for (var i = 0; i < nodes.length; i++) {
            var d = nodes[i].card_data;
            if (d && keyOf(d) === id) {
                var v = nodes[i].querySelector('.card__view');
                if (v) paintList(v, q);
            }
        }
    }

    function isActive(id, render) {
        try {
            var el = render && (render[0] || render);
            if (!el || !document.body.contains(el)) return false;
            var act = Lampa.Activity.active();
            if (act) {
                if (act.component && act.component !== 'full') return false;
                if (act.card && act.card.id !== undefined && id.split(':')[1] !== String(act.card.id)) return false;
            }
        } catch (e) { }
        return true;
    }

    function paintDetails(render, movie, q) {
        if (!movie || !QC.on) return;
        var raw = movie.release_quality || movie.quality;
        if (typeof raw !== 'string' || !raw) return;
        var mode = qualitySettings().nat;
        var spans = $('.full-start-new__details > span, .full-start__details > span', render);
        spans.each(function () {
            var sp = $(this);
            if (sp.hasClass('full-start-new__split')) return;
            var orig = sp.attr('data-fb-orig');
            var txt = orig !== undefined ? orig : sp.text();
            var m = /^(.*?:\s*)(.+)$/.exec(txt);
            if (!m || m[2].replace(/^\s+|\s+$/g, '').toLowerCase() !== raw.toLowerCase()) return;
            if (orig === undefined) sp.attr('data-fb-orig', txt);
            var prev = sp.prev('.full-start-new__split');
            var hide = mode === 'always';
            sp.css('display', hide ? 'none' : '');
            if (prev.length) prev.css('display', hide ? 'none' : '');
            sp.text(mode === 'ours' && q ? m[1] + q : txt);
        });
    }

    function paintFull(render, q, movie) {
        paintDetails(render, movie, q);
        var line = $('.full-start-new__rate-line', render);
        if (!line.length) return;
        var el = $('.full-start__status.fb-quality', line);
        if (!q) { el.remove(); return; }
        if (!el.length) {
            el = $('<div class="full-start__status fb-quality"></div>');
            line.append(el);
        }
        el.text(q);
    }

    function flush() {
        timer = null;
        var items = [];
        var datas = pendData;
        for (var k in pending) items.push(pending[k] === 1 ? { id: k } : { id: k, cub: pending[k] });
        pending = {}; pendData = {};
        if (!items.length) return;
        postGet(items, function (res) {
            if (!res) return;
            applyGet(res);
            if (cubRemoteOn()) for (var id in res) if (!res[id] || !res[id].q) if (datas[id]) cubForList(id, datas[id]);
        });
    }
    function postGet(items, cb) {
        var max = Math.max(1, CFG.getMax || 80);
        for (var i = 0; i < items.length; i += max) post('/filmbadge/get', { items: items.slice(i, i + max) }, cb);
    }
    function applyGet(res) {
        if (!res || typeof res !== 'object' || res.accsdb) return;
        for (var id in res) {
            if (!res[id] || typeof res[id] !== 'object') continue;
            local[id] = { q: res[id].q, final: res[id].final, stale: res[id].stale, t: Date.now() };
            paintCards(id, res[id].q);
        }
    }
    var cubOut = {}, cubOutT = null;
    function cubForList(id, d) {
        cubRemote(d, function (c) {
            if (!c) return;
            cubOut[id] = c;
            if (cubOutT) return;
            cubOutT = setTimeout(function () {
                var items = [];
                for (var k in cubOut) items.push({ id: k, cub: cubOut[k] });
                cubOut = {}; cubOutT = null;
                postGet(items, function (r) { if (r) applyGet(r); });
            }, 300);
        });
    }

    function scan() {
        var RS = RT.on ? ratingsSettings() : null;
        var QS = qualitySettings();
        var nodes = document.querySelectorAll('.card');
        for (var i = 0; i < nodes.length; i++) {
            var n = nodes[i], d = n.card_data;
            if (!d) continue;
            var id = keyOf(d);
            if (id && RS) ratingsCard(n, id, RS);
            if (!id) continue;
            if (!QS.list) {
                if (n.__fbid) { var v0 = n.querySelector('.card__view'); if (v0) { paintList(v0, null); var o0 = v0.querySelector('[data-fb-cub]'); if (o0) o0.remove(); } n.__fbid = null; }
                continue;
            }
            if (QS.src === 'cub') {
                if (n.__fbid === id) continue;
                n.__fbid = id;
                paintCubList(n, d, id);
                continue;
            }
            if (n.__fbid === id) continue;
            var view = n.querySelector('.card__view');
            if (n.__fbid && view) paintList(view, null);
            n.__fbid = id;
            var c = local[id];
            if (c && Date.now() - c.t < LOCAL_TTL) { if (view) paintList(view, c.q); continue; }
            var cv = cubOf(d);
            pending[id] = cv || 1;
            if (!cv) pendData[id] = d;
        }
        if (!timer && Object.keys(pending).length) timer = setTimeout(flush, CFG.listDelayMs);
    }

    function normalizeResults(arr) {
        var out = [];
        arr = arr || [];
        for (var i = 0; i < arr.length; i++) {
            var r = arr[i] || {};
            var info = r.info || r.Info;
            out.push({
                Title: r.Title || r.title || '',
                Tracker: r.Tracker || r.tracker || '',
                Size: Number(r.Size !== undefined ? r.Size : r.size) || 0,
                Seeders: parseInt(r.Seeders !== undefined ? r.Seeders : r.seeders, 10) || 0,
                info: info
            });
        }
        return out;
    }

    function useParser() {
        return !!CFG.parser;
    }

    function parserAvailable() {
        return !!(window.Lampa && Lampa.Parser && typeof Lampa.Parser.get === 'function');
    }

    var parserQueue = [], parserBusy = false;

    function runParserQueue() {
        if (parserBusy) return;
        var task = parserQueue.shift();
        if (!task) return;
        parserBusy = true;

        var finished = false;
        var done = function (fn) {
            if (finished) return;
            finished = true;
            clearTimeout(guard);
            try { fn(); } catch (e) { log(task.id, 'парсер: ошибка обработки', e && e.message); }
            setTimeout(function () { parserBusy = false; runParserQueue(); }, PARSER_GAP);
        };
        var guard = setTimeout(function () {
            log(task.id, 'парсер: тайм-аут', PARSER_TIMEOUT / 1000, 'с');
            done(function () { task.fail(isActive(task.id, task.render) ? 'error' : 'aborted'); });
        }, PARSER_TIMEOUT);

        if (!isActive(task.id, task.render)) {
            log(task.id, 'парсер: карточку уже закрыли, поиск не запускаем');
            return done(function () { task.fail('aborted'); });
        }

        try {
            var m = {};
            for (var k in task.movie) m[k] = task.movie[k];
            if (!m.genres || !m.genres.map) m.genres = [];
            var query = (m.original_title || m.original_name || m.title || m.name || '').trim();

            log(task.id, 'парсер: запрос', query);
            Lampa.Parser.get({ search: query, movie: m, other: false }, function (json) {
                done(function () {
                    if (!json || Object.prototype.toString.call(json.Results) !== '[object Array]') {
                        var actv = isActive(task.id, task.render);
                        log(task.id, 'парсер: некорректный ответ (нет массива Results)', actv ? '-> серверный поиск' : '(карточку закрыли)');
                        return task.fail(actv ? 'error' : 'aborted');
                    }
                    var out = normalizeResults(json.Results);
                    log(task.id, 'парсер: ответ, раздач', out.length, isActive(task.id, task.render) ? '' : '(карточку закрыли, результат всё равно сохраняем)');
                    task.ok(out);
                });
            }, function (err) {
                var act = isActive(task.id, task.render);
                log(task.id, 'парсер: ошибка', err, act ? '-> серверный поиск' : '(карточку закрыли, прекращаем)');
                done(function () { task.fail(act ? 'error' : 'aborted'); });
            });
        } catch (e) {
            log(task.id, 'парсер: исключение', e && e.message);
            done(function () { task.fail('error'); });
        }
    }

    function parserSearch(movie, id, render, ok, fail) {
        parserQueue.push({ movie: movie, id: id, render: render, ok: ok, fail: fail });
        runParserQueue();
    }

    function serverSearch(movie, id, ok, fail) {
        if (!CFG.server) { log(id, 'серверный поиск не настроен (jacred_url пуст на сервере)'); return fail(); }
        var item = {
            id: id,
            title: movie.title || movie.name || '',
            orig: movie.original_title || movie.original_name || '',
            year: yearOf(movie),
            lang: movie.original_language || '',
            serial: isTv(movie)
        };
        var started = Date.now();
        (function poll() {
            post('/filmbadge/search', item, function (r) {
                if (!r) { log(id, 'сервер: нет ответа от /filmbadge/search'); return fail(); }
                log(id, 'сервер: состояние', r.state, r.retry || '');
                if (r.state === 'done') return ok(normalizeResults(r.results));
                if (Date.now() - started >= SERVER_MAX) { log(id, 'сервер: ждали слишком долго'); return fail(); }
                if (r.state === 'pending')
                    return setTimeout(poll, Date.now() - started < CFG.pollFastS * 1000 ? SERVER_POLL : CFG.pollSlowMs);
                if (r.state === 'busy' || r.state === 'limited')
                    return setTimeout(poll, Math.min(Math.max(r.retry || CFG.retryMinS, CFG.retryMinS), CFG.retryMaxS) * 1000);
                fail();
            });
        })();
    }

    function check(movie, id, render, rec, force) {
        if (inflight[id]) { log(id, 'проверка уже идёт'); return; }
        if (!force && checked[id] && Date.now() - checked[id] < LOCAL_TTL) { log(id, 'проверяли недавно, пропуск'); return; }
        inflight[id] = true;

        function end() { delete inflight[id]; }

        function finish(results, src) {
            checked[id] = Date.now();
            var p = pick(results);
            log(id, 'источник', src, ': раздач', results.length, '-> качество', p.q, p.final ? '(финальное)' : '');
            post('/filmbadge/report', {
                id: id, year: yearOf(movie), q: p.q, final: p.final, ongoing: ongoingOf(movie), src: src
            }, function (r) {
                log(id, 'отчёт:', r ? JSON.stringify(r) : 'нет ответа сервера');
                if (!r || r.reason === 'db') delete checked[id];
                var q = (r && r.ok) ? r.q : ((RANK[p.q] || 0) > (RANK[rec.q] || 0) ? p.q : rec.q);
                local[id] = { q: q, final: !!(r && r.final), stale: !(r && r.ok), t: Date.now() };
                if (isActive(id, render)) paintFull(render, q, movie);
                paintCards(id, q);
                end();
            });
        }

        function viaServer() {
            serverSearch(movie, id, function (results) { finish(results, 'server'); }, function () {
                log(id, 'серверный поиск не дал результата, ничего не отправляем');
                end();
            });
        }

        log(id, 'нужна проверка; парсер пользователя включён =', useParser(), ', Lampa.Parser доступен =', parserAvailable(), ', серверный поиск =', !!CFG.server);
        if (useParser() && parserAvailable()) {
            parserSearch(movie, id, render, function (results) { finish(results, 'parser'); }, function (reason) {
                if (reason === 'aborted') { log(id, 'прервано, серверный поиск не запускаем'); return end(); }
                viaServer();
            });
        } else {
            viaServer();
        }
    }

    function onFull(movie, render) {
        var id = keyOf(movie);
        if (!id) return;
        var QS = qualitySettings();
        if (!QS.full) { paintFull(render, null, movie); $('[data-fb-cub]', render).remove(); return; }
        if (QS.src === 'cub') { paintFull(render, null, movie); paintCubFull(render, movie); return; }
        $('[data-fb-cub]', render).remove();
        var lc = local[id];
        paintDetails(render, movie, lc ? lc.q : null);

        var cub = cubOf(movie), it = { id: id };
        if (cub) it.cub = cub;

        function useRec(rec) {
            local[id] = { q: rec.q, final: rec.final, stale: rec.stale, t: Date.now() };
            if (isActive(id, render)) paintFull(render, rec.q, movie);
            if (QS.list) paintCards(id, rec.q);
        }
        function proceed(rec, cubv) {
            log(id, 'база:', JSON.stringify(rec));
            if (QC.cub === 'only' && cubv) { log(id, 'качество из CUB (' + cubv + '), поиск не нужен'); return; }
            if (!rec.stale) { log(id, 'запись свежая, поиск не нужен'); return; }
            check(movie, id, render, rec, rec.known === true);
        }

        post('/filmbadge/get', { items: [it] }, function (res) {
            var rec = res && res[id];
            if (rec) useRec(rec);
            else {
                log(id, 'база недоступна (/filmbadge/get): ищем сами');
                rec = { q: null, final: false, stale: true };
            }
            if (!cub && res && res[id] && !rec.q && cubRemoteOn()) {
                return cubRemote(movie, function (c) {
                    if (!c) return proceed(rec, '');
                    post('/filmbadge/get', { items: [{ id: id, cub: c }] }, function (r2) {
                        var rc2 = r2 && r2[id];
                        if (rc2) { useRec(rc2); rec = rc2; }
                        proceed(rec, c);
                    });
                });
            }
            proceed(rec, cub);
        });
    }

    var QC = CFG.quality || { on: true, defFull: true, defList: true };
    function qualitySettings() {
        return {
            full: !!QC.on && optBool('fb_q_full', QC.defFull),
            list: !!QC.on && optBool('fb_q_list', QC.defList),
            src: QC.on ? optStr('fb_q_src', QC.src || 'fb', ['fb', 'cub']) : 'fb',
            nat: QC.on && optStr('fb_q_src', QC.src || 'fb', ['fb', 'cub']) === 'fb' ? (QC.nativeHide || 'ours') : 'never'
        };
    }

    function cubNative(d) { var v = d && (d.release_quality || d.quality); return typeof v === 'string' && v.replace(/^\s+|\s+$/g, '') ? v.replace(/^\s+|\s+$/g, '') : ''; }
    function paintCubList(n, d, id) {
        var view = n.querySelector('.card__view');
        if (!view) return;
        var old = view.querySelector('[data-fb-cub]');
        if (old) old.remove();
        if (cubNative(d) || isTv(d)) return;
        cubRaw(d, function (rec) {
            if (!rec || !rec.l || n.__fbid !== id || view.querySelector('[data-fb-cub]')) return;
            var el = document.createElement('div');
            el.className = 'card__quality';
            el.setAttribute('data-fb-cub', '1');
            var inner = document.createElement('div');
            inner.textContent = rec.l;
            el.appendChild(inner);
            view.appendChild(el);
            requestAnimationFrame(function () { el.classList.add('show'); });
            setTimeout(function () { el.classList.add('show'); }, 50);
        });
    }
    function paintCubFull(render, movie) {
        $('[data-fb-cub]', render).remove();
        if (cubNative(movie) || isTv(movie)) return;
        var id = keyOf(movie);
        cubRaw(movie, function (rec) {
            if (!rec || !rec.l || !isActive(id, render) || $('[data-fb-cub]', render).length) return;
            var box = $('.full-start-new__details, .full-start__details', render).first();
            if (!box.length) return;
            box.append('<span class="full-start-new__split" data-fb-cub="1">●</span>');
            box.append($('<span data-fb-cub="1"></span>').text(Lampa.Lang.translate('fb_q_word') + ': ' + rec.l));
        });
    }
    var qSrcApplied = null;
    function resetQualityMarks() {
        var nodes = document.querySelectorAll('.card');
        for (var i = 0; i < nodes.length; i++) {
            var v = nodes[i].querySelector('.card__view');
            if (v) { paintList(v, null); var o = v.querySelector('[data-fb-cub]'); if (o) o.remove(); }
            nodes[i].__fbid = null;
        }
        $('[data-fb-cub]').remove();
    }

    function cubOf(d) {
        if (!QC.on || !QC.cub || QC.cub === 'off' || !d) return '';
        return mapCub(d.release_quality || d.quality);
    }
    function mapCub(v) {
        if (typeof v !== 'string') return '';
        v = v.replace(/^\s+|\s+$/g, '').toLowerCase();
        var m = QC.cubMap || {};
        return Object.prototype.hasOwnProperty.call(m, v) ? m[v] : '';
    }

    var CUB_KEY = 'fb_cub_cache', CUB_UHD_KEY = 'fb_cub_uhd', CUB_UHD_TTL = 2 * 24 * 3600 * 1000;
    var cubMem = null, cubQ = [], cubAct = 0, cubWait = {}, cubBackoff = 0, cubFail = 0, cubSaveT = null;
    var cubAsked = {};
    var uhdSet = null, uhdAt = 0, uhdLoading = false, uhdWait = [], uhdRetry = 0;

    function cubSupported() {
        return !!(window.Lampa && Lampa.Reguest && Lampa.TMDB && Lampa.TMDB.key && Lampa.Utils && Lampa.Utils.protocol && Lampa.Manifest && Lampa.Manifest.cub_domain);
    }
    function cubFetchOn() {
        return !!(QC.on && QC.cubFetch && cubSupported());
    }
    function cubRemoteOn() {
        return !!(QC.cub && QC.cub !== 'off' && cubFetchOn());
    }
    function cubLoad() {
        if (cubMem) return;
        cubMem = {};
        try {
            var c = Lampa.Storage.get(CUB_KEY, '') || {}, now = Date.now();
            for (var k in c) if (c[k] && typeof c[k].t === 'number' && now - c[k].t < (c[k].ttl || 0)) cubMem[k] = c[k];
            var u = Lampa.Storage.get(CUB_UHD_KEY, '');
            if (u && u.ids && u.ids.length) { uhdSet = {}; for (var i = 0; i < u.ids.length; i++) uhdSet[u.ids[i]] = true; uhdAt = u.t || 0; }
        } catch (e) { }
    }
    function cubGet(id) {
        var it = cubMem[id];
        if (!it) return undefined;
        if (Date.now() - it.t > it.ttl) { delete cubMem[id]; return undefined; }
        return it;
    }
    function cubPut(id, rec, ttl) {
        cubMem[id] = { l: rec.l || '', i: rec.i || 0, k: rec.k || 0, tv: rec.tv || 0, tn: rec.tn || 0, t: Date.now(), ttl: ttl };
        if (cubSaveT) return;
        cubSaveT = setTimeout(function () {
            cubSaveT = null;
            try {
                var keys = Object.keys(cubMem);
                if (keys.length > 2000) { keys.sort(function (a, b) { return cubMem[a].t - cubMem[b].t; }); while (keys.length > 2000) delete cubMem[keys.shift()]; }
                Lampa.Storage.set(CUB_KEY, cubMem);
            } catch (e) { }
        }, 1500);
    }

    function uhdLoad() {
        uhdLoading = true;
        var ids = {}, n = 0;
        function done() {
            if (n) {
                uhdSet = ids; uhdAt = Date.now();
                try { Lampa.Storage.set(CUB_UHD_KEY, { t: uhdAt, ids: Object.keys(ids) }); } catch (e) { }
            } else uhdRetry = Date.now() + 5 * 60 * 1000;
            uhdLoading = false;
            var w = uhdWait; uhdWait = [];
            for (var i = 0; i < w.length; i++) { try { w[i](uhdSet || {}); } catch (e) { } }
        }
        function next(p) {
            if (p > 5) return done();
            try {
                Lampa.Api.sources.cub.list({ url: '?cat=movie&sort=latest&uhd=true&page=' + p }, function (d) {
                    var r = (d && d.results) || [];
                    for (var i = 0; i < r.length; i++) if (r[i] && r[i].id) { ids[r[i].id] = true; n++; }
                    if (!r.length) return done();
                    setTimeout(function () { next(p + 1); }, 200);
                }, done);
            } catch (e) { done(); }
        }
        next(1);
    }
    function uhdWith(cb) {
        if (!QC.cubUhd || !(window.Lampa && Lampa.Api && Lampa.Api.sources && Lampa.Api.sources.cub && Lampa.Api.sources.cub.list)) return cb({});
        if (uhdSet && Date.now() - uhdAt < CUB_UHD_TTL) return cb(uhdSet);
        if (Date.now() < uhdRetry) return cb(uhdSet || {});
        if (uhdSet) { cb(uhdSet); if (!uhdLoading) uhdLoad(); return; }
        uhdWait.push(cb);
        if (!uhdLoading) uhdLoad();
    }

    function cubRun(id) {
        cubAct++;
        var fin = false;
        function finish(rec, failed) {
            if (fin) return;
            fin = true; cubAct--;
            var w = cubWait[id] || []; delete cubWait[id];
            if (failed) {
                cubPut(id, {}, 10 * 60 * 1000);
                cubFail++;
                if (cubFail >= 3) cubBackoff = Date.now() + 60 * 1000;
                for (var j = 0; j < w.length; j++) { try { w[j](cubMem[id]); } catch (e) { } }
            } else {
                cubFail = 0;
                var has = !!(rec.l || rec.i || rec.k || rec.tv);
                cubPut(id, rec, has ? 24 * 3600 * 1000 : 3600 * 1000);
                for (var i = 0; i < w.length; i++) { try { w[i](cubMem[id]); } catch (e) { } }
            }
            setTimeout(cubPump, 150);
        }
        try {
            var kt = id.split(':');
            var url = Lampa.Utils.protocol() + 'tmdb.' + Lampa.Manifest.cub_domain + '/3/' + (kt[0] === 'tv' ? 'tv' : 'movie') + '/' + encodeURIComponent(kt[1]) + '?api_key=' + Lampa.TMDB.key();
            var net = new Lampa.Reguest();
            if (net.timeout) net.timeout(8000);
            setTimeout(function () { finish({}, true); }, 12000);
            net.silent(url, function (d) {
                d = d || {};
                finish({
                    l: typeof d.release_quality === 'string' ? d.release_quality.replace(/^\s+|\s+$/g, '') : '',
                    i: num(d.imdb_rating), k: num(d.kp_rating), tv: num(d.vote_average), tn: parseInt(d.vote_count, 10) || 0
                }, false);
            }, function () { finish({}, true); });
        } catch (e) { finish({}, true); }
    }
    function cubPump() {
        while (cubAct < 3 && cubQ.length) {
            if (Date.now() < cubBackoff) {
                var drop = cubQ; cubQ = [];
                for (var i = 0; i < drop.length; i++) {
                    var w = cubWait[drop[i]] || []; delete cubWait[drop[i]];
                    for (var j = 0; j < w.length; j++) { try { w[j](null); } catch (e) { } }
                }
                return;
            }
            cubRun(cubQ.shift());
        }
    }

    function num(v) {
        var n = parseFloat(String(v === undefined || v === null ? '' : v).replace(/[^\d.]/g, ''));
        return n > 0 ? n : 0;
    }

    function cubEligible(d) {
        return !!((cubFetchOn() || (RT.on && cubSupported())) && d && d.id && d.source !== 'cub');
    }
    function cubRaw(d, cb) {
        if (!cubEligible(d) || Date.now() < cubBackoff) return cb(null);
        cubLoad();
        var id = keyOf(d), c = cubGet(id);
        if (c !== undefined) return cb(c);
        if (cubWait[id]) { cubWait[id].push(cb); return; }
        if (cubQ.length >= 150) return cb(null);
        cubWait[id] = [cb];
        cubQ.push(id);
        cubPump();
    }

    function cubRemote(d, cb) {
        if (!cubRemoteOn() || !d || !d.id || isTv(d) || d.source === 'cub') return cb('');
        uhdWith(function (u) {
            if (u[String(d.id)]) return cb('4K');
            cubRaw(d, function (rec) { cb(rec ? mapCub(rec.l) : ''); });
        });
    }

    function applyQBody() {
        var m = qualitySettings().nat, b = document.body;
        if (!b || !b.classList) return;
        b.classList.remove('fb-qn-ours'); b.classList.remove('fb-qn-always');
        if (m === 'ours') b.classList.add('fb-qn-ours'); else if (m === 'always') b.classList.add('fb-qn-always');
    }

    var RT = CFG.ratings || { on: false };
    var RCACHE_KEY = 'fb_ratings_cache2';
    var rc = {};
    var rcLoaded = false, rcTimer = null;
    var rq = [], rqSet = {}, rBusy = false, rBlock = 0, rRetryN = 0, rRetryT = null;
    var lastFull = null;

    function rcLoad() {
        if (rcLoaded) return;
        rcLoaded = true;
        try { localStorage.removeItem('fb_ratings_cache'); } catch (e) { }
        try { var s = localStorage.getItem(RCACHE_KEY); if (s) rc = JSON.parse(s) || {}; } catch (e) { rc = {}; }
    }
    function rcFresh(r) { return !!r && (Date.now() - r.t) < (r.e ? RT.emptyS : RT.cacheS) * 1000; }
    function rcGet(id) { return rcFresh(rc[id]) ? rc[id] : null; }
    function rcSave() {
        if (rcTimer) return;
        rcTimer = setTimeout(function () {
            rcTimer = null;
            try {
                var keys = Object.keys(rc), live = [];
                for (var i = 0; i < keys.length; i++) { if (rcFresh(rc[keys[i]])) live.push(keys[i]); else delete rc[keys[i]]; }
                if (live.length > RT.cacheMax) {
                    live.sort(function (a, b) { return rc[b].t - rc[a].t; });
                    for (var j = RT.cacheMax; j < live.length; j++) delete rc[live[j]];
                }
                localStorage.setItem(RCACHE_KEY, JSON.stringify(rc));
            } catch (e) { }
        }, 1000);
    }

    function optRaw(name) {
        try { var v = Lampa.Storage.get(name, ''); return (v === '' || v === undefined || v === null) ? null : v; } catch (e) { return null; }
    }
    function optBool(name, def) { var v = optRaw(name); return v === null ? !!def : (v === true || v === 'true'); }
    function optStr(name, def, allowed) { var v = optRaw(name); v = v === null ? def : String(v); return allowed.indexOf(v) > -1 ? v : def; }
    var NATIVE = ['tmdb', 'imdb', 'kp'];
    function ratingsSettings() {
        var S = { src: {}, anyFull: false, anyList: false };
        var sig = [];
        for (var i = 0; i < RT.order.length; i++) {
            var k = RT.order[i], d = RT.def[k] || {};
            var o = {
                full: RT.fullOn && optBool('fb_r_' + k + '_full', d.full),
                list: RT.listOn && optBool('fb_r_' + k + '_list', d.list),
                style: optStr('fb_r_' + k + '_style', d.style, ['color', 'plain']),
                label: optStr('fb_r_' + k + '_label', d.label, ['name', 'short', 'none']),
                llabel: optStr('fb_r_' + k + '_llabel', d.llabel || 'short', ['name', 'short', 'none']),
                prov: optStr('fb_r_' + k + '_prov', d.prov || 'auto', ['auto', 'lampa', 'cub', 'kinoapi'])
            };
            if (o.prov === 'kinoapi' && !ownKA()) o.prov = 'auto';
            S.src[k] = o;
            if (o.full) S.anyFull = true;
            if (o.list) S.anyList = true;
            sig.push(k, o.full, o.list, o.style, o.label, o.llabel, o.prov);
        }
        S.sig = sig.join('|');
        return S;
    }

    function lampaVal(k, data) {
        if (!data) return null;
        var v, n = null;
        if (k === 'tmdb') { v = parseFloat(data.vote_average); if (data.vote_count !== undefined && data.vote_count !== null) n = +data.vote_count; }
        else if (k === 'imdb') v = num(data.imdb_rating);
        else if (k === 'kp') v = num(data.kp_rating);
        if (!(v > 0)) return null;
        if (v > 10) v = 10;
        if (n !== null && n < RT.minVotes) return null;
        return { v: v, n: n };
    }
    var PROV_ORDER = ['lampa', 'cub', 'kinoapi'];
    var PROV = {
        lampa: { sup: ['tmdb', 'imdb', 'kp'], val: function (k, d) { return lampaVal(k, d); }, ask: function () { return ''; } },
        cub: {
            sup: ['tmdb', 'imdb', 'kp'],
            val: function (k, d) { return cubVal(k, d); },
            ask: function (k, d) {
                if (!cubEligible(d) || Date.now() < cubBackoff) return '';
                cubLoad();
                var id = keyOf(d);
                if (!id || cubGet(id) !== undefined) return '';
                if (!cubAsked[id]) {
                    cubAsked[id] = 1;
                    cubRaw(d, function (rec) { delete cubAsked[id]; if (rec) cubArrived(d); });
                }
                return 'wait';
            }
        },
        kinoapi: { sup: ['tmdb', 'imdb', 'kp'], val: function (k, d, rec) { return rVal(rec, k); }, ask: function () { return kaApi() ? 'need' : ''; } }
    };
    function chainOf(k, prov) {
        var out = [];
        for (var i = 0; i < PROV_ORDER.length; i++) {
            var p = PROV_ORDER[i];
            if (PROV[p].sup.indexOf(k) < 0) continue;
            if (prov === 'auto' || prov === p) out.push(p);
        }
        return out.length ? out : ['lampa'];
    }
    function cubVal(k, data) {
        var id = data && data.id ? keyOf(data) : null;
        var r = id && cubMem ? cubGet(id) : null;
        if (!r) return null;
        var v = k === 'imdb' ? r.i : k === 'kp' ? r.k : r.tv;
        return v > 0 ? { v: Math.min(v, 10), n: k === 'tmdb' ? (r.tn || null) : null } : null;
    }
    function srcVal(k, o, data, rec) {
        var ch = chainOf(k, o.prov);
        for (var i = 0; i < ch.length; i++) {
            var v = PROV[ch[i]].val(k, data, rec);
            if (v) return v;
        }
        return null;
    }
    function needFetch(ctx, S, data) {
        var need = false;
        for (var i = 0; i < RT.order.length; i++) {
            var k = RT.order[i], o = S.src[k];
            if (!o[ctx]) continue;
            var ch = chainOf(k, o.prov);
            for (var j = 0; j < ch.length; j++) {
                if (PROV[ch[j]].val(k, data)) break;
                var a = PROV[ch[j]].ask(k, data);
                if (a === 'need') { need = true; break; }
                if (a === 'wait') break;
            }
        }
        return need;
    }
    function cubArrived(d) {
        var id = keyOf(d);
        var nodes = document.querySelectorAll('.card');
        for (var i = 0; i < nodes.length; i++) if (nodes[i].card_data && keyOf(nodes[i].card_data) === id) nodes[i].__fbs = null;
        scan();
        if (RT.on && lastFull && lastFull.id === id && isActive(id, lastFull.render)) {
            paintRatingsFull(lastFull.render, id, lastFull.movie);
            var S2 = ratingsSettings();
            if (S2.anyFull && needFetch('full', S2, lastFull.movie) && !rcGet(id)) rEnqueue(id, true);
        }
    }

    function srcName(k, short) {
        var o = (short ? RT.shortNames : RT.names)[k];
        return o || Lampa.Lang.translate((short ? 'fb_s_' : 'fb_n_') + k);
    }
    function rColor(v) {
        var T = RT.thr, C = RT.colors;
        return v >= T.green ? C.green : v >= T.lime ? C.lime : v >= T.orange ? C.orange : C.red;
    }
    function rVal(rec, key) {
        var o = rec && rec[key];
        return (o && o.n >= RT.minVotes) ? o : null;
    }

    var KA_URL = 'fb_kinoapi_url', KA_KEY = 'fb_kinoapi_key';
    function kaTrim(v) { return String(v == null ? '' : v).replace(/^\s+|\s+$/g, ''); }
    function kaRaw(name) { try { return kaTrim(Lampa.Storage.value ? Lampa.Storage.value(name, '') : Lampa.Storage.get(name, '')); } catch (e) { return ''; } }
    function kaOwn() { return !!RT.on && RT.own !== false && (kaRaw(KA_URL) !== '' || kaRaw(KA_KEY) !== ''); }
    function ownKA() {
        if (!kaOwn()) return null;
        var u = kaRaw(KA_URL).replace(/\/+$/, ''), k = kaRaw(KA_KEY);
        if (!/^https?:\/\/[^\s\/?#]+(\/[^\s?#]*)?$/i.test(u) || !/^[\x21-\x7e]{1,200}$/.test(k)) return null;
        return { url: u, key: k };
    }
    function kaApi() { return kaOwn() ? !!ownKA() : !!RT.api; }
    function kaChanged() {
        rc = {};
        try { localStorage.removeItem(RCACHE_KEY); } catch (e) { }
        rq = []; rqSet = {}; rBlock = 0; rRetryN = 0;
        setTimeout(fbApply, 0);
    }

    function rEnqueue(id, front) {
        if (!kaApi()) return;
        var p = id.split(':');
        if (rqSet[id]) {
            if (front) {
                for (var i = 0; i < rq.length; i++) if (rq[i].id === id) { rq.unshift(rq.splice(i, 1)[0]); break; }
            }
            return;
        }
        var it = { id: id, type: p[0], tmdb: p[1] };
        rqSet[id] = 1;
        if (front) rq.unshift(it); else rq.push(it);
        if (!rBusy) rRun(0);
    }
    function rRun(delay) { rBusy = true; setTimeout(rStep, delay); }
    function rStep() {
        if (!rq.length) { rBusy = false; return; }
        var wait = rBlock - Date.now();
        if (wait > 0) return rRun(wait);
        if (kaOwn()) {
            var own = ownKA();
            if (!own) { rq = []; rqSet = {}; rBusy = false; return; }
            return rFetch(own, rq.splice(0, RT.batch), function () { rRun(RT.gapMs); });
        }
        rFetch(null, rq.splice(0, RT.batch), function () { rRun(RT.gapMs); });
    }

    function rRetry() {
        if (rRetryT || rRetryN >= 3) return;
        rRetryN++;
        var w = Math.max(rBlock - Date.now(), 0) + 1500;
        if (w < 5000) w = 5000;
        rRetryT = setTimeout(function () { rRetryT = null; fbApply(); }, w);
        log('рейтинги: повторная проверка через', Math.round(w / 1000), 'с, попытка', rRetryN);
    }

    function rFetch(a, batch, done) {
        var srv = !a;
        var items = [], want = {};
        for (var i = 0; i < batch.length; i++) {
            items.push(srv ? { id: batch[i].id } : { source: 'tmdb', id: String(batch[i].tmdb), type: batch[i].type === 'tv' ? 'tv' : 'movie' });
            want[batch[i].id] = 1;
        }
        var finished = false, failed = false;
        function end(requeue) {
            if (finished) return;
            finished = true;
            if (requeue) rq = batch.concat(rq);
            else for (var k in want) delete rqSet[k];
            if (failed) rRetry(); else if (!requeue) rRetryN = 0;
            done();
        }
        var x = new XMLHttpRequest();
        try {
            if (srv) {
                var qs = authQs();
                x.open('POST', BASE + '/filmbadge/ratings' + (qs ? '?' + qs : ''), true);
                x.setRequestHeader('Content-Type', 'application/json');
                x.timeout = (RT.timeoutS * 2 + 10) * 1000;
            } else {
                x.open('POST', a.url + '/api/v1/titles/batch?lang=' + encodeURIComponent(RT.lang), true);
                x.setRequestHeader('Content-Type', 'application/json');
                x.setRequestHeader('X-API-Key', a.key);
                x.timeout = RT.timeoutS * 1000;
            }
        } catch (e) { log('рейтинги: запрос не создан', e && e.message); failed = true; rBlock = Date.now() + RT.retryS * 1000; return end(false); }
        log('рейтинги: запрос ' + (srv ? 'на сервер модуля' : 'в сервис') + ', карточек', items.length);
        x.onload = function () {
            log('рейтинги: ответ ' + (srv ? 'сервера' : 'сервиса') + ' HTTP', x.status);
            if (srv) return onServer();
            if (x.status === 429) {
                var ra = parseInt(x.getResponseHeader('Retry-After'), 10);
                rBlock = Date.now() + (ra > 0 ? ra : RT.retryS) * 1000;
                log('рейтинги: 429, пауза до', new Date(rBlock).toLocaleTimeString());
                return end(true);
            }
            if (x.status === 401 || x.status === 403) {
                rBlock = Date.now() + RT.retryS * 1000;
                log('рейтинги: сервис отклонил ключ (HTTP ' + x.status + ')');
                failed = true;
                return end(false);
            }
            if (x.status !== 200) { log('рейтинги: HTTP', x.status); failed = true; return end(false); }
            var j = null;
            try { j = JSON.parse(x.responseText); } catch (e) { }
            var arr = j && (Array.isArray(j.data) ? j.data : (Array.isArray(j) ? j : null));
            if (!arr) { log('рейтинги: неожиданный ответ'); failed = true; return end(false); }
            var got = {}, now = Date.now();
            for (var i = 0; i < arr.length; i++) {
                var c = arr[i];
                if (!c || !c.id || !c.id.tmdb) continue;
                var id = (c.type === 'tv' ? 'tv:' : 'movie:') + c.id.tmdb;
                if (!want[id]) continue;
                var R = c.ratings || {};
                var one = function (o) { return o && typeof o.value === 'number' && o.value > 0 ? { v: o.value, n: o.votes || 0 } : null; };
                var rec = { t: now, imdb: one(R.imdb), kp: one(R.kinopoisk), tmdb: one(R.tmdb) };
                if (!rec.imdb && !rec.kp && !rec.tmdb) rec = { t: now, e: 1 };
                rc[id] = rec;
                got[id] = 1;
            }
            for (var k in want) if (!got[k]) rc[k] = { t: now, e: 1 };
            log('рейтинги: получено карточек', Object.keys(got).length, 'из', batch.length);
            end(false);
            for (var k2 in want) ratingsReady(k2);
        };
        function onServer() {
            var ra = parseInt(x.getResponseHeader('Retry-After'), 10);
            if (x.status === 429 || x.status === 503) {
                rBlock = Date.now() + (ra > 0 ? ra : RT.retryS) * 1000;
                log('рейтинги: сервер просит подождать до', new Date(rBlock).toLocaleTimeString());
                if (x.status === 503) failed = true;
                return end(x.status === 429);
            }
            if (x.status !== 200) { log('рейтинги: HTTP', x.status); failed = true; return end(false); }
            var j = null;
            try { j = JSON.parse(x.responseText); } catch (e) { }
            if (!j || !j.r) { log('рейтинги: неожиданный ответ сервера'); failed = true; return end(false); }
            if (j.retry > 0) rBlock = Date.now() + j.retry * 1000;
            var now = Date.now(), got = 0;
            var one = function (a) { return a && a[0] > 0 ? { v: a[0], n: a[1] || 0 } : null; };
            for (var id in want) {
                var o = j.r[id];
                if (!o) continue;
                rc[id] = o.e ? { t: now, e: 1 } : { t: now, imdb: one(o.i), kp: one(o.k), tmdb: one(o.t) };
                got++;
            }
            log('рейтинги: получено карточек', got, 'из', batch.length);
            if (got < batch.length) failed = true;
            end(false);
            for (var k2 in want) if (rc[k2] && rc[k2].t === now) ratingsReady(k2);
        }
        x.onerror = x.ontimeout = function () {
            rBlock = Date.now() + RT.retryS * 1000;
            log('рейтинги: нет ответа ' + (srv ? 'сервера' : 'сервиса') + ', пауза', RT.retryS, 'с');
            failed = true;
            end(false);
        };
        x.send(JSON.stringify({ items: items }));
    }

    function ratingsReady(id) {
        rcSave();
        var S = ratingsSettings();
        var nodes = document.querySelectorAll('.card');
        for (var i = 0; i < nodes.length; i++) {
            var d = nodes[i].card_data;
            if (d && keyOf(d) === id) paintVote(nodes[i].querySelector('.card__vote'), rc[id], S, d);
        }
        if (lastFull && lastFull.id === id && isActive(id, lastFull.render)) paintRatingsFull(lastFull.render, id, lastFull.movie);
    }

    function unhideVote(el) {
        if (el.getAttribute('data-fbh') !== null) { el.style.display = ''; el.removeAttribute('data-fbh'); }
    }
    function restoreVote(el) {
        if (!el) return;
        unhideVote(el);
        if (el.getAttribute('data-fbo') === null) return;
        el.textContent = el.getAttribute('data-fbo');
        el.removeAttribute('data-fbo');
        el.classList.remove('fb-multi');
    }
    function paintVote(el, rec, S, data) {
        if (!el) return;
        var rows = [];
        for (var i = 0; i < RT.order.length; i++) {
            var k = RT.order[i], o = S.src[k], v = o.list ? srcVal(k, o, data, rec) : null;
            if (v) rows.push({ k: k, o: o, v: v });
        }
        if (!rows.length) {
            restoreVote(el);
            if (RT.hideNative !== false) { el.style.display = 'none'; el.setAttribute('data-fbh', '1'); }
            return;
        }
        unhideVote(el);
        if (el.getAttribute('data-fbo') === null) el.setAttribute('data-fbo', el.textContent);
        while (el.firstChild) el.removeChild(el.firstChild);
        el.classList.add('fb-multi');
        for (var j = 0; j < rows.length; j++) {
            var row = document.createElement('div');
            row.className = 'fb-vote-row';
            var num = document.createElement('span');
            num.textContent = rows[j].v.v.toFixed(1);
            if (rows[j].o.style === 'color') num.style.color = rColor(rows[j].v.v);
            row.appendChild(num);
            if (rows[j].o.llabel !== 'none') {
                var lbl = document.createElement('span');
                lbl.className = 'fb-vote-lbl';
                lbl.textContent = srcName(rows[j].k, rows[j].o.llabel === 'short');
                row.appendChild(lbl);
            }
            el.appendChild(row);
        }
    }
    function ratingsCard(n, id, S) {
        var sig = id + '|' + S.sig;
        if (n.__fbs === sig) return;
        n.__fbs = sig;
        var el = n.querySelector('.card__vote');
        if (!RT.listOn) { restoreVote(el); return; }
        var rec = rcGet(id), d = n.card_data;
        paintVote(el, rec, S, d);
        if (S.anyList && needFetch('list', S, d) && !rec) rEnqueue(id, false);
    }

    function paintRatingsFull(render, id, movie) {
        var line = $('.full-start-new__rate-line', render);
        if (!line.length) return;
        $('.fb-rate', line).remove();
        var S = ratingsSettings(), rec = rcGet(id), drawn = {};
        var prev = null, anchor = line.find('.full-start__rate').not('.fb-rate').last();
        for (var i = 0; i < RT.order.length && S.anyFull; i++) {
            var k = RT.order[i], o = S.src[k];
            if (!o.full) continue;
            var v = srcVal(k, o, movie, rec);
            if (!v) continue;
            var el = $('<div class="full-start__rate fb-rate fb-rate--' + k + '"></div>');
            var num = $('<div></div>').text(v.v.toFixed(1));
            if (o.style === 'color') num.css('color', rColor(v.v));
            el.append(num);
            if (o.label !== 'none') el.append($('<div class="source--name"></div>').text(srcName(k, o.label === 'short')));
            if (prev) prev.after(el); else if (anchor.length) anchor.after(el); else line.prepend(el);
            prev = el;
            drawn[k] = 1;
            log(id, 'рейтинги: добавлен', k, v.v);
        }
        for (var j = 0; j < NATIVE.length; j++) {
            var nk = NATIVE[j];
            $('.rate--' + nk, line).css('display', RT.hideNative !== false && RT.fullOn ? 'none' : '');
        }
    }
    function ratingsFull(movie, render) {
        var id = keyOf(movie);
        if (!id) return;
        lastFull = { id: id, render: render, movie: movie };
        var S = ratingsSettings();
        log(id, 'рейтинги: полная карточка, включено =', S.anyFull, ', в кэше =', !!rcGet(id), ', источники', JSON.stringify(S.src), ', строка оценок найдена =', $('.full-start-new__rate-line', render).length > 0);
        paintRatingsFull(render, id, movie);
        if (S.anyFull && needFetch('full', S, movie) && !rcGet(id)) rEnqueue(id, true);
    }

    var lastQ = null;
    function fbApply() {
        var qs0 = qualitySettings();
        if (qSrcApplied !== null && qSrcApplied !== qs0.src) resetQualityMarks();
        qSrcApplied = qs0.src;
        applyQBody();
        var nodes = document.querySelectorAll('.card');
        for (var i = 0; i < nodes.length; i++) nodes[i].__fbs = null;
        scan();
        if (lastQ && isActive(keyOf(lastQ.movie), lastQ.render)) {
            if (qualitySettings().full) onFull(lastQ.movie, lastQ.render); else { paintFull(lastQ.render, null, lastQ.movie); $('[data-fb-cub]', lastQ.render).remove(); }
        }
        if (RT.on && lastFull && isActive(lastFull.id, lastFull.render)) {
            paintRatingsFull(lastFull.render, lastFull.id, lastFull.movie);
            var S2 = ratingsSettings();
            if (S2.anyFull && needFetch('full', S2, lastFull.movie) && !rcGet(lastFull.id)) rEnqueue(lastFull.id, true);
        }
    }

    function registerLang() {
        try {
            Lampa.Lang.add({
                fb_menu: { ru: 'Качество и рейтинги', uk: 'Якість та рейтинги', en: 'Quality and ratings' },
                fb_ka_title: { ru: 'Свой Kino API', uk: 'Свій Kino API', en: 'Own Kino API' },
                fb_ka_url: { ru: 'Ссылка', uk: 'Посилання', en: 'Link' },
                fb_ka_url_d: { ru: 'Адрес вашего Kino API', uk: 'Адреса вашого Kino API', en: 'Address of your Kino API' },
                fb_ka_key: { ru: 'Api-ключ', uk: 'Api-ключ', en: 'Api key' },
                fb_ka_key_d: { ru: 'Ключ вашего Kino API', uk: 'Ключ вашого Kino API', en: 'Key of your Kino API' },
                fb_no_access: { ru: 'Доступ к плагину не предоставлен', uk: 'Доступ до плагіна не надано', en: 'Access to the plugin is not granted' },
                fb_g_quality: { ru: 'Качество', uk: 'Якість', en: 'Quality' },
                fb_card: { ru: 'Карточка', uk: 'Картка', en: 'Card' },
                fb_lists: { ru: 'Списки', uk: 'Списки', en: 'Lists' },
                fb_yes: { ru: 'да', uk: 'так', en: 'yes' },
                fb_no: { ru: 'нет', uk: 'ні', en: 'no' },
                fb_q_full: { ru: 'В полной карточке', uk: 'У повній картці', en: 'In full card' },
                fb_q_list: { ru: 'В списках', uk: 'У списках', en: 'In lists' },
                fb_q_src: { ru: 'Источник качества', uk: 'Джерело якості', en: 'Quality source' },
                fb_qs_fb: { ru: 'FilmBadge', uk: 'FilmBadge', en: 'FilmBadge' },
                fb_qs_cub: { ru: 'CUB', uk: 'CUB', en: 'CUB' },
                fb_qsd_fb: { ru: 'FilmBadge: общая база, поиск раздач и метка CUB', uk: 'FilmBadge: спільна база, пошук роздач і мітка CUB', en: 'FilmBadge: shared database, release search and CUB label' },
                fb_qsd_cub: { ru: 'CUB: только метка CUB, без обращений к серверу FilmBadge', uk: 'CUB: лише мітка CUB, без звернень до сервера FilmBadge', en: 'CUB: CUB label only, no requests to the FilmBadge server' },
                fb_q_word: { ru: 'Качество', uk: 'Якість', en: 'Quality' },
                fb_r_full: { ru: 'В полной карточке', uk: 'У повній картці', en: 'In full card' },
                fb_r_list: { ru: 'В списках', uk: 'У списках', en: 'In lists' },
                fb_r_style: { ru: 'Вид оценки', uk: 'Вигляд оцінки', en: 'Rating style' },
                fb_r_style_color: { ru: 'Цветная', uk: 'Кольорова', en: 'Colored' },
                fb_r_style_plain: { ru: 'Обычная', uk: 'Звичайна', en: 'Plain' },
                fb_r_label: { ru: 'Подпись в карточке', uk: 'Підпис у картці', en: 'Label in card' },
                fb_r_llabel: { ru: 'Подпись в списках', uk: 'Підпис у списках', en: 'Label in lists' },
                fb_r_label_name: { ru: 'Название', uk: 'Назва', en: 'Name' },
                fb_r_label_short: { ru: 'Коротко', uk: 'Коротко', en: 'Short' },
                fb_r_label_none: { ru: 'Без подписи', uk: 'Без підпису', en: 'None' },
                fb_r_prov: { ru: 'Откуда брать оценку', uk: 'Звідки брати оцінку', en: 'Rating source' },
                fb_prov_auto: { ru: 'Авто: Lampa, затем CUB, затем Kino API', uk: 'Авто: Lampa, потім CUB, потім Kino API', en: 'Auto: Lampa, then CUB, then Kino API' },
                fb_prov_lampa: { ru: 'Только Lampa (данные карточки)', uk: 'Лише Lampa (дані картки)', en: 'Lampa only (card data)' },
                fb_prov_cub: { ru: 'Только CUB', uk: 'Лише CUB', en: 'CUB only' },
                fb_prov_kinoapi: { ru: 'Только Kino API', uk: 'Лише Kino API', en: 'Kino API only' },
                fb_provs_auto: { ru: 'авто', uk: 'авто', en: 'auto' },
                fb_provs_lampa: { ru: 'Lampa', uk: 'Lampa', en: 'Lampa' },
                fb_provs_cub: { ru: 'CUB', uk: 'CUB', en: 'CUB' },
                fb_provs_kinoapi: { ru: 'Kino API', uk: 'Kino API', en: 'Kino API' },
                fb_reset: { ru: 'Сбросить к настройкам сервера', uk: 'Скинути до налаштувань сервера', en: 'Reset to server defaults' },
                fb_reset_d: { ru: 'Возвращает все пункты этого меню к значениям по умолчанию', uk: 'Повертає всі пункти цього меню до значень за замовчуванням', en: 'Restores every item of this menu to its default' },
                fb_reset_done: { ru: 'Настройки сброшены', uk: 'Налаштування скинуто', en: 'Settings reset' },
                fb_n_imdb: { ru: 'IMDb', uk: 'IMDb', en: 'IMDb' },
                fb_n_kp: { ru: 'Кинопоиск', uk: 'Кінопошук', en: 'Kinopoisk' },
                fb_n_tmdb: { ru: 'TMDB', uk: 'TMDB', en: 'TMDB' },
                fb_s_imdb: { ru: 'IMDb', uk: 'IMDb', en: 'IMDb' },
                fb_s_kp: { ru: 'КП', uk: 'КП', en: 'KP' },
                fb_s_tmdb: { ru: 'TMDB', uk: 'TMDB', en: 'TMDB' }
            });
        } catch (e) { log('языки не зарегистрированы', e && e.message); }
    }

    function resetAll() {
        try {
            Lampa.Storage.set('fb_q_full', ''); Lampa.Storage.set('fb_q_list', ''); Lampa.Storage.set('fb_q_src', '');
            for (var i = 0; i < RT.order.length; i++) {
                var k = RT.order[i], f = ['full', 'list', 'style', 'label', 'llabel', 'prov'];
                for (var j = 0; j < f.length; j++) Lampa.Storage.set('fb_r_' + k + '_' + f[j], '');
            }
        } catch (e) { }
        refreshDescr();
        try { Lampa.Noty.show(Lampa.Lang.translate('fb_reset_done')); } catch (e) { }
        fbApply();
    }

    var descr = {};
    function refreshDescr() {
        for (var n in descr) { try { descr[n].item.find('.settings-param__descr').text(descr[n].fn()); } catch (e) { } }
    }
    function later(fn) { setTimeout(fn, 20); }
    function backTo() {
        var en = null;
        try { en = Lampa.Controller.enabled().name; } catch (e) { }
        return function () {
            try { if (en) Lampa.Controller.toggle(en); } catch (e) { }
            refreshDescr();
        };
    }
    function radioMenu(title, opts, cur, pick, reopen) {
        var items = [];
        for (var i = 0; i < opts.length; i++) items.push({ title: opts[i].title, value: opts[i].value, selected: opts[i].value === cur, picked: opts[i].value === cur });
        Lampa.Select.show({
            title: title,
            items: items,
            onSelect: function (it) { pick(it.value); later(reopen); },
            onBack: function () { later(reopen); }
        });
    }

    function fbMenu() {
        try {
            if (!Lampa.SettingsApi || !Lampa.Select) return;
            var T = function (k) { return Lampa.Lang.translate(k); };
            var apply = function () { setTimeout(fbApply, 0); };
            var rOn = RT.on && (RT.fullOn || RT.listOn);
            log('меню: качество =', !!QC.on, ', рейтинги =', rOn, ', порядок источников', JSON.stringify(RT.order));
            Lampa.SettingsApi.addComponent({
                component: 'fb_ratings',
                name: T('fb_menu'),
                icon: '<svg viewBox="0 0 24 24" fill="none" xmlns="http://www.w3.org/2000/svg"><path d="M12 2.8l2.7 5.7 6.2.8-4.6 4.3 1.2 6.2L12 16.7 6.5 19.8l1.2-6.2L3.1 9.3l6.2-.8z" stroke="currentColor" stroke-width="1.6" stroke-linejoin="round"/></svg>'
            });
            if (!QC.on && !rOn) {
                Lampa.SettingsApi.addParam({
                    component: 'fb_ratings',
                    param: { name: 'fb_no_access', type: 'title' },
                    field: { name: T('fb_no_access') }
                });
                return;
            }
            var yn = function (b) { return T(b ? 'fb_yes' : 'fb_no'); };
            var button = function (name, ttl, describe, action) {
                Lampa.SettingsApi.addParam({
                    component: 'fb_ratings',
                    param: { name: name, type: 'button' },
                    field: { name: ttl, description: describe() },
                    onRender: function (item) {
                        descr[name] = { item: item, fn: describe };
                        try { item.find('.settings-param__descr').text(describe()); } catch (e) { }
                    },
                    onChange: action
                });
            };
            var names = function (pre, vals) { return function (v) { return T(pre + v); }; };

            if (QC.on) {
                var qDescr = function () { var q = qualitySettings(); return T('fb_qs_' + q.src) + ' · ' + T('fb_card') + ': ' + yn(q.full) + ' · ' + T('fb_lists') + ': ' + yn(q.list); };
                var qMenu = function (back) {
                    var q = qualitySettings();
                    Lampa.Select.show({
                        title: T('fb_g_quality'),
                        items: [
                            { title: T('fb_q_full'), checkbox: true, checked: q.full, key: 'fb_q_full' },
                            { title: T('fb_q_list'), checkbox: true, checked: q.list, key: 'fb_q_list' },
                            { title: T('fb_q_src'), subtitle: T('fb_qs_' + q.src), key: 'src' }
                        ],
                        onCheck: function (it) { Lampa.Storage.set(it.key, !!it.checked); apply(); },
                        onSelect: function (it) {
                            if (it.key !== 'src') return;
                            later(function () {
                                radioMenu(T('fb_q_src'), [
                                    { value: 'fb', title: T('fb_qsd_fb') }, { value: 'cub', title: T('fb_qsd_cub') }
                                ], qualitySettings().src, function (v) { Lampa.Storage.set('fb_q_src', v); apply(); }, function () { qMenu(back); });
                            });
                        },
                        onBack: back
                    });
                };
                button('fb_btn_quality', T('fb_g_quality'), qDescr, function () { qMenu(backTo()); });
            }

            if (rOn) {
                var provName = names('fb_prov_'), provShort = names('fb_provs_');
                var srcDescr = function (k) {
                    return function () {
                        var o = ratingsSettings().src[k], p = [];
                        if (RT.fullOn) p.push(T('fb_card') + ': ' + yn(o.full));
                        if (RT.listOn) p.push(T('fb_lists') + ': ' + yn(o.list));
                        p.push(T('fb_r_style_' + o.style));
                        p.push(provShort(o.prov));
                        return p.join(' · ');
                    };
                };
                var srcMenu = function (k, back) {
                    var o = ratingsSettings().src[k], items = [];
                    if (RT.fullOn) items.push({ title: T('fb_r_full'), checkbox: true, checked: o.full, key: 'full' });
                    if (RT.listOn) items.push({ title: T('fb_r_list'), checkbox: true, checked: o.list, key: 'list' });
                    items.push({ title: T('fb_r_style'), subtitle: T('fb_r_style_' + o.style), key: 'style' });
                    if (RT.fullOn) items.push({ title: T('fb_r_label'), subtitle: T('fb_r_label_' + o.label), key: 'label' });
                    if (RT.listOn) items.push({ title: T('fb_r_llabel'), subtitle: T('fb_r_label_' + o.llabel), key: 'llabel' });
                    items.push({ title: T('fb_r_prov'), subtitle: provName(o.prov), key: 'prov' });
                    var again = function () { srcMenu(k, back); };
                    Lampa.Select.show({
                        title: srcName(k, false),
                        items: items,
                        onCheck: function (it) { Lampa.Storage.set('fb_r_' + k + '_' + it.key, !!it.checked); apply(); },
                        onSelect: function (it) {
                            var key = it.key, cur = ratingsSettings().src[k][key], opts;
                            if (key === 'style') opts = [{ value: 'color', title: T('fb_r_style_color') }, { value: 'plain', title: T('fb_r_style_plain') }];
                            else if (key === 'prov') opts = ['auto', 'lampa', 'cub', 'kinoapi'].filter(function (v) { return v !== 'kinoapi' || !!ownKA(); }).map(function (v) { return { value: v, title: T('fb_prov_' + v) }; });
                            else opts = [{ value: 'name', title: T('fb_r_label_name') }, { value: 'short', title: T('fb_r_label_short') }, { value: 'none', title: T('fb_r_label_none') }];
                            var ttl = key === 'style' ? T('fb_r_style') : key === 'prov' ? T('fb_r_prov') : key === 'label' ? T('fb_r_label') : T('fb_r_llabel');
                            later(function () {
                                radioMenu(srcName(k, false) + ': ' + ttl, opts, cur, function (v) { Lampa.Storage.set('fb_r_' + k + '_' + key, v); apply(); }, again);
                            });
                        },
                        onBack: back
                    });
                };
                for (var i = 0; i < RT.order.length; i++) {
                    (function (k) {
                        button('fb_btn_' + k, srcName(k, false), srcDescr(k), function () { srcMenu(k, backTo()); });
                    })(RT.order[i]);
                }

            }
            if (rOn && RT.own !== false) {
                var kaField = function (name, ttl, descrText) {
                    Lampa.SettingsApi.addParam({
                        component: 'fb_ratings',
                        param: { name: name, type: 'input', values: '', default: '', placeholder: '' },
                        field: { name: ttl, description: descrText },
                        onRender: function (item) { try { item.attr('data-string', 'true'); item.data('string', true); } catch (e) { } },
                        onChange: function () { kaChanged(); }
                    });
                };
                Lampa.SettingsApi.addParam({ component: 'fb_ratings', param: { name: 'fb_ka_title', type: 'title' }, field: { name: T('fb_ka_title') } });
                kaField(KA_URL, T('fb_ka_url'), T('fb_ka_url_d'));
                kaField(KA_KEY, T('fb_ka_key'), T('fb_ka_key_d'));
            }
            button('fb_btn_reset', T('fb_reset'), function () { return T('fb_reset_d'); }, resetAll);
        } catch (e) { log('меню настроек не создано', e && e.message); }
    }

    function cssVal(v) { return String(v || '').replace(/[;{}<>\\]/g, '').replace(/^\s+|\s+$/g, ''); }
    function decl(name, v) { v = cssVal(v); return v ? name + ':' + v + ';' : ''; }

    function css() {
        var B = CFG.badge;
        var st = document.createElement('style');
        st.textContent =
            '.card__view{position:relative}' +
            '.card__vote.fb-multi{display:flex;flex-direction:column;align-items:flex-end;gap:.1em}' +
            '.fb-vote-row{white-space:nowrap}' +
            '.fb-vote-lbl{margin-left:.3em;opacity:.75;' + decl('font-size', CFG.ratings && CFG.ratings.listLabelFont) + '}' +
            '.card__quality{position:absolute;bottom:.5em;left:0;margin-left:-.78em;z-index:10;width:fit-content;' +
            'max-width:calc(100% - 1em);overflow:hidden;opacity:0;transition:opacity .22s}' +
            '.card__quality.show{opacity:1}' +
            '.fb-qn-ours .card__view.fb-q .card__quality:not(.fb){display:none!important}' +
            '.fb-qn-always .card__quality:not(.fb){display:none!important}' +
            '.card__quality div{text-transform:uppercase;font-weight:700;padding:.1em;white-space:nowrap}' +
            '.fb-quality{min-width:2.8em;text-align:center;padding:.3em;' +
            'height:1.72em;display:flex;align-items:center;justify-content:center;box-sizing:border-box}' +
            '.card__quality.fb{' + decl('border-radius', B.listRadius) + decl('background', B.listBg) + decl('color', B.listColor) + '}' +
            '.card__quality.fb div{' + decl('font-size', B.listFont) + decl('color', B.listColor) + '}' +
            '.fb-quality{' + decl('border', B.fullBorder) + decl('border-radius', B.fullRadius) + decl('background', B.fullBg) +
            decl('color', B.fullColor) + decl('font-size', B.fullFont) + '}';
        document.head.appendChild(st);
    }

    function accessCheck(cb) {
        var done = false;
        function fin(v) { if (!done) { done = true; cb(v); } }
        var x = new XMLHttpRequest(), qs = authQs();
        x.open('GET', BASE + '/filmbadge/access' + (qs ? '?' + qs : ''), true);
        x.timeout = CFG.postTimeoutMs;
        x.onload = function () {
            if (x.status !== 200) return fin(null);
            try {
                var r = JSON.parse(x.responseText);
                if (r && r.accsdb) return fin({ q: false, r: false });
                fin({ q: !!r && r.q === true, r: !!r && r.r === true });
            } catch (e) { fin(null); }
        };
        x.onerror = x.ontimeout = function () { fin(null); };
        try { x.send(); } catch (e) { fin(null); }
    }

    function begin(tries) {
        accessCheck(function (acc) {
            if (!acc) {
                log('доступ: нет ответа сервера');
                var wait = [5000, 30000, 120000][tries] || 300000;
                setTimeout(function () { begin(tries + 1); }, wait);
                return;
            }
            log('доступ: качество =', acc.q, ', рейтинги =', acc.r);
            if (!acc.q) QC.on = false;
            if (!acc.r) RT = { on: false, order: [], fullOn: false, listOn: false };
            start();
        });
    }

    function start() {
        if (!QC.on && !RT.on) {
            registerLang();
            fbMenu();
            return;
        }
        css();
        applyQBody();
        qSrcApplied = qualitySettings().src;
        cubLoad();
        registerLang();
        if (RT.on) rcLoad();
        fbMenu();
        var scanTimer = null;
        new MutationObserver(function () {
            if (scanTimer) return;
            scanTimer = setTimeout(function () { scanTimer = null; scan(); }, 120);
        }).observe(document.body, { childList: true, subtree: true });
        scan();
        Lampa.Listener.follow('full', function (e) {
            if (e.type !== 'complite') return;
            var render = e.object.activity.render();
            lastQ = { movie: e.data.movie, render: render };
            onFull(e.data.movie, render);
            if (RT.on) ratingsFull(e.data.movie, render);
        });
    }

    if (window.Lampa && Lampa.Listener && document.body) begin(0);
    else {
        var t = setInterval(function () {
            if (window.Lampa && Lampa.Listener && document.body) { clearInterval(t); begin(0); }
        }, 100);
    }
})();
""";
}
