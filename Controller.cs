// FilmBadge - Lampac module: video quality badges and ratings
// Copyright (C) 2026 Viacheslav-Sh1
// SPDX-License-Identifier: AGPL-3.0-or-later
// This program is free software: you can redistribute it and/or modify it under the terms of
// the GNU Affero General Public License as published by the Free Software Foundation, either
// version 3 of the License, or (at your option) any later version. It is distributed WITHOUT ANY
// WARRANTY. See the LICENSE file or <https://www.gnu.org/licenses/>.

using Microsoft.AspNetCore.Mvc;
using Shared;
using Shared.Attributes;
using Shared.Models.Base;
using Shared.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace FilmBadge;

public class FilmBadgeController : BaseOnlineController
{
    static readonly Regex RxId = new(@"^(movie|tv):\d{1,9}$", RegexOptions.Compiled);
    static readonly Regex RxLang = new(@"^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})?$", RegexOptions.Compiled);
    static readonly Dictionary<string, int> Rank = new()
    {
        ["CAM"] = 1, ["TS"] = 2, ["480P"] = 3, ["720P"] = 4, ["1080P"] = 5, ["4K"] = 6
    };
    static int RankOf(string q) => q != null && Rank.TryGetValue(q, out int r) ? r : 0;

    static readonly object writeLock = new();
    static readonly ConcurrentDictionary<string, (long minute, int count)> cubWrites = new();
    static readonly ConcurrentDictionary<string, long> lastReport = new();   // ip|id -> unix
    static readonly ConcurrentDictionary<string, (long minute, int count)> perIp = new();
    static readonly ConcurrentDictionary<string, (long minute, int count)> ratingsHits = new();

    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    // финальный 4K старше final_ttl_d дней (0 - никогда не истекает)
    static bool FinalExpired(QRecord r, FilmBadgeSettings c) =>
        c.final_ttl_d > 0 && Now - r.t >= (long)c.final_ttl_d * 86400;

    static bool IsStale(string id, QRecord r, FilmBadgeSettings c)
    {
        if (r == null) return true;
        if (r.v <= 0) return true;       // запись сброшена вручную (v = 0), в том числе подтверждённый 4K
        if (r.final) return FinalExpired(r, c);

        int ttl = Math.Max(1, c.ttl_h);

        return Now - r.t >= (long)ttl * 3600;
    }

    // в debug-лог идёт обезличенный ключ: e-mail и token целиком не выводим
    static string MaskKey(string k)
    {
        if (string.IsNullOrEmpty(k)) return "";
        int p = k.IndexOf(':');
        string head = p >= 0 ? k.Substring(0, p + 1) : "";
        string rest = p >= 0 ? k.Substring(p + 1) : k;
        return head + (rest.Length <= 4 ? "***" : rest.Substring(0, 2) + "***" + rest.Substring(rest.Length - 2));
    }

    string UserKey()
    {
        // Ключ для лимитов. Идентификацию делает ядро Lampac (RequestInfo), своего разбора заголовков и адресов в модуле нет.
        // Пользователь accsdb найден (user != null): ключ - его id. Иначе uid/token в запросе задаёт сам клиент и может быть любым,
        // поэтому лимиты считаются по IP (с учётом KnownProxies ядра).
        string uid = requestInfo?.user_uid;
        if (requestInfo?.user != null && !string.IsNullOrEmpty(uid)) return "u:" + uid;
        return "ip:" + (requestInfo?.IP ?? "");
    }

    [HttpPost]
    [Route("filmbadge/get")]
    [RequestSizeLimit(65536)]
    public ActionResult Get([FromBody] GetRequest req)
    {
        var c = ModInit.conf;
        var res = new Dictionary<string, object>();
        if (c == null || req?.items == null)
            return Json(res);
        if (!c.quality_enable) return StatusCode(404);      // качество отключено в настройках
        if (!HasFeatureAccess("quality", c.quality_group)) return StatusCode(403);

        string cubMode = CubMode(c);
        foreach (var it in req.items.Take(Math.Max(1, c.get_max_items)))
        {
            if (it?.id == null || !RxId.IsMatch(it.id)) continue;
            // база недоступна - это не «записи нет»: отвечаем ошибкой, клиент не считает карточку неизвестной
            if (!Store.TryGet(it.id, out var r)) return StatusCode(503);
            if (cubMode != "off" && it.cub != null && Rank.ContainsKey(it.cub))
                r = ApplyCub(it.id, r, it.cub, cubMode, c);
            res[it.id] = new { q = r?.q, final = r?.final ?? false, known = r != null, stale = IsStale(it.id, r, c) };
        }
        return Json(res);
    }

    // Допуск к функции по порогу группы (quality_group / ratings_group). Пользователя определяет ядро Lampac (RequestInfo -> accsdb.findUser:
    // token, account_email, uid, box_mac; id и ids) - одна запись, её группа и никаких объединений.
    // Порог 0 - всем. Иначе нужен включённый accsdb (без него uid в запросе ничем не подтверждён) и найденный пользователь
    // без бана и с неистёкшим сроком; локальные запросы ничего не обходят.
    // При любой ошибке доступ закрыт.
    bool HasFeatureAccess(string feature, int threshold)
    {
        if (threshold <= 0) return true;
        try
        {
            var acc = CoreInit.conf.accsdb;
            var user = acc.enable ? requestInfo?.user : null;
            bool ok = AccessRule.Decide(threshold, acc.enable, user != null, user?.ban ?? false, user?.expires ?? default, user?.group ?? 0, DateTime.Now, out string why);
            if (ModInit.conf?.debug == true)
                Console.WriteLine($"FILMBADGE access {feature}: порог={threshold} пользователь={(user != null ? MaskKey("u:" + user.id) : "нет")} группа={(user != null ? user.group.ToString() : "-")} -> {(ok ? "разрешено" : "запрещено")} ({why})");
            return ok;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"FILMBADGE access {feature}: ошибка проверки, доступ закрыт: {ex.Message}");
            return false;
        }
    }

    static string CubMode(FilmBadgeSettings c) => c.quality_enable && (c.quality_cub == "fill" || c.quality_cub == "only") ? c.quality_cub : "off";

    // Качество из данных CUB. Метка CUB быстрая, но не проверенная: в режиме fill качество, найденное раздачами, она не трогает.
    // fill: CUB заполняет пустую запись, запись без качества (парсер ничего не нашёл, q = null, не сброшена) или свою (s = cub) с более низким качеством;
    //       качество, найденное парсером или сервером, он не меняет; запись остаётся непроверенной (t = 0,
    //       в том числе 4K), и поиск раздач при открытии карточки её проверит; всё, что найдёт парсер или сервер, заменяет метку CUB (см. Report).
    // only: поиска раздач нет, обновить запись может только CUB: он заменяет и сброшенную вручную запись, и подтверждённый 4K с истёкшим
    //       сроком (даже на качество ниже); 4K из CUB финален, запись считается проверенной.
    // Возвращает актуальную запись (при отказе или ошибке базы - ту, что была).
    QRecord ApplyCub(string id, QRecord cur, string cub, string mode, FilmBadgeSettings c)
    {
        bool only = mode == "only";
        bool Better(QRecord r) => r == null
            || (only && (r.v <= 0 || (r.final && FinalExpired(r, c)) || (!r.final && (RankOf(cub) > RankOf(r.q) || cub == "4K"))))
            || (!only && r.v > 0 && !r.final && (r.q == null || (r.s == "cub" && RankOf(cub) > RankOf(r.q))));
        if (!Better(cur)) return cur;
        string user = UserKey();
        // блокировка с ограничением ожидания: зависшая база не должна выстраивать очередь запросов
        if (!Monitor.TryEnter(writeLock, 2000)) return cur;
        try
        {
            long now = Now;
            if (!Store.TryGet(id, out var rec)) return cur;
            if (!Better(rec)) return rec;

            cubWrites.TryGetValue(user, out var w);
            int used = w.minute == now / 60 ? w.count : 0;
            if (used >= c.cub_writes_per_min) return rec;

            bool fin = only && cub == "4K";
            var n = new QRecord { q = cub, final = fin, t = only ? now : 0, y = rec?.y ?? 0, o = rec?.o ?? false, v = Store.Valid, s = "cub" };
            if (!Store.Set(id, n)) return rec;
            cubWrites[user] = (now / 60, used + 1);
            if (cubWrites.Count > c.limits_cache_max)
                foreach (var kv in cubWrites) if (kv.Value.minute != now / 60) cubWrites.TryRemove(kv.Key, out _);
            if (c.debug) Console.WriteLine($"FILMBADGE cub {id}: {cub} mode={mode} final={fin}");
            return n;
        }
        finally { Monitor.Exit(writeLock); }
    }

    [HttpPost]
    [Route("filmbadge/report")]
    [RequestSizeLimit(65536)]
    public ActionResult Report([FromBody] ReportRequest req)
    {
        var c = ModInit.conf;
        if (c == null || req == null || req.id == null || !RxId.IsMatch(req.id))
            return Json(new { ok = false, reason = "bad" });
        if (!c.quality_enable) return StatusCode(404);
        if (!HasFeatureAccess("quality", c.quality_group)) return StatusCode(403);

        string q = string.IsNullOrWhiteSpace(req.q) ? null : req.q;
        if (q != null && !Rank.ContainsKey(q))
        {
            if (c.debug) Console.WriteLine($"FILMBADGE report rejected: bad_q {req.q}");
            return Json(new { ok = false, reason = "bad_q" });
        }
        if (req.src != "parser" && req.src != "server")
        {
            if (c.debug) Console.WriteLine($"FILMBADGE report rejected: bad_src {req.src}");
            return Json(new { ok = false, reason = "bad_src" });
        }

        string ip = UserKey();
        string rk = ip + "|" + req.id;
        int year = req.year is > 1800 and < 2200 ? req.year : 0;

        // Лимиты проверяются, а фиксируются только после успешной обработки: сбой SQLite не должен тратить
        // лимит пользователя и блокировать повторный отчёт. Всё в одной блокировке, чтобы параллельные
        // запросы не обошли лимит.
        // блокировка с ограничением ожидания: зависшая база не должна выстраивать очередь запросов
        if (!Monitor.TryEnter(writeLock, 2000)) return Json(new { ok = false, reason = "db" });
        try
        {
            long now = Now;

            perIp.TryGetValue(ip, out var cur);
            int used = cur.minute == now / 60 ? cur.count : 0;
            if (used >= c.reports_per_min)
            {
                if (c.debug) Console.WriteLine($"FILMBADGE report rejected: rate {MaskKey(ip)}");
                return Json(new { ok = false, reason = "rate" });
            }

            if (lastReport.TryGetValue(rk, out long last) && now - last < c.report_gap_s)
            {
                if (c.debug) Console.WriteLine($"FILMBADGE report rejected: gap {req.id}");
                return Json(new { ok = false, reason = "gap" });
            }

            void Commit()
            {
                perIp[ip] = (now / 60, used + 1);
                lastReport[rk] = now;
                // при переполнении удаляем только устаревшие записи, а не обнуляем лимиты всем сразу
                if (lastReport.Count > c.limits_cache_max)
                    foreach (var kv in lastReport) if (now - kv.Value >= c.report_gap_s) lastReport.TryRemove(kv.Key, out _);
                if (perIp.Count > c.limits_cache_max)
                    foreach (var kv in perIp) if (kv.Value.minute != now / 60) perIp.TryRemove(kv.Key, out _);
            }

            if (!Store.TryGet(req.id, out var rec))
            {
                if (c.debug) Console.WriteLine($"FILMBADGE report {req.id}: база недоступна, отчёт не сохранён");
                return Json(new { ok = false, reason = "db" });
            }

            // подтверждённый 4K финален, пока не истёк final_ttl_d или его не сбросил администратор (v = 0)
            bool finalRecheck = rec != null && rec.final && (rec.v <= 0 || FinalExpired(rec, c));
            if (rec != null && rec.final && !finalRecheck)
            {
                Commit();
                return Json(new { ok = true, q = rec.q, final = true });
            }

            bool fin = req.final && q == "4K";

            if (rec == null)
            {
                rec = new QRecord { q = q, final = fin, t = now, y = year, o = req.ongoing, v = Store.Valid, s = req.src };
            }
            else if (finalRecheck)
            {
                // перепроверка финального 4K: пусто или снова 4K - остаётся 4K (срок начинается заново);
                // найдено качество ниже - 4K больше нет, заменяем найденным (нефинальным)
                if (q == null || q == rec.q)
                    rec = new QRecord { q = rec.q, final = true, t = now, y = year > 0 ? year : rec.y, o = req.ongoing, v = Store.Valid, s = rec.s };
                else
                {
                    if (c.debug) Console.WriteLine($"FILMBADGE report {req.id}: 4K не подтверждён, понижаем {rec.q} -> {q}");
                    rec = new QRecord { q = q, final = false, t = now, y = year > 0 ? year : rec.y, o = req.ongoing, v = Store.Valid, s = req.src };
                }
            }
            else if (rec.s == "cub" && q != null && CubMode(c) != "only")
            {
                // метка CUB не проверена: любой результат парсера или сервера заменяет её, даже на качество ниже (в том числе 4K из CUB)
                if (c.debug && RankOf(q) < RankOf(rec.q)) Console.WriteLine($"FILMBADGE report {req.id}: метка CUB {rec.q} заменена найденным {q}");
                rec = new QRecord { q = q, final = fin, t = now, y = year > 0 ? year : rec.y, o = req.ongoing, v = Store.Valid, s = req.src };
            }
            else if (RankOf(q) > RankOf(rec.q) || (fin && q == rec.q))
            {
                // улучшение принимаем сразу
                rec = new QRecord { q = q, final = fin, t = now, y = year > 0 ? year : rec.y, o = req.ongoing, v = Store.Valid, s = req.src };
            }
            else
            {
                // то же самое, ухудшение или «не найдено»: качество не трогаем, отмечаем только проверку
                rec = new QRecord { q = rec.q, final = false, t = now, y = year > 0 ? year : rec.y, o = req.ongoing, v = Store.Valid, s = rec.s };
            }

            if (!Store.Set(req.id, rec))
                return Json(new { ok = false, reason = "db" });      // ok=true только после записи; лимиты не тронуты
            Commit();
            if (c.debug) Console.WriteLine($"FILMBADGE report {req.id}: reported={q ?? "none"} src={req.src} -> stored={rec.q ?? "none"} final={rec.final}");
            return Json(new { ok = true, q = rec.q, final = rec.final });
        }
        finally { Monitor.Exit(writeLock); }
    }

    [HttpPost]
    [Route("filmbadge/search")]
    [RequestSizeLimit(65536)]
    public ActionResult SearchJob([FromBody] SearchRequest req)
    {
        var c = ModInit.conf;
        if (c == null || req == null || req.id == null || !RxId.IsMatch(req.id))
            return Json(new { state = "error", retry = 0 });
        if (!c.quality_enable) return StatusCode(404);
        if (!HasFeatureAccess("quality", c.quality_group)) return StatusCode(403);

        // без базы результат некуда сохранить: общий поиск не запускаем (парсер пользователя это не касается)
        if (!Store.Ready)
            return Json(new { state = "unavailable", retry = 0 });

        int max = Math.Max(1, c.max_title_len);
        if (string.IsNullOrWhiteSpace(req.title) && string.IsNullOrWhiteSpace(req.orig))
            return Json(new { state = "error", retry = 0 });
        if ((req.title?.Length ?? 0) > max || (req.orig?.Length ?? 0) > max)
            return Json(new { state = "error", retry = 0 });
        if (!string.IsNullOrEmpty(req.lang) && !RxLang.IsMatch(req.lang))
            return Json(new { state = "error", retry = 0 });

        string ua = HttpContext.Request.Headers["User-Agent"].FirstOrDefault();
        var r = Search.Request(req, UserKey(), ua);
        if (c.debug && r.state != "pending")
            Console.WriteLine($"FILMBADGE search {req.id}: {r.state} retry={r.retry}");
        return Json(new { state = r.state, retry = r.retry, results = r.results });
    }

    public class ResetRequest
    {
        public string id { get; set; }
    }

    // Админ-маршруты закрыты так же, как в модуле AdminPanel: атрибут [Authorization] требует cookie accspasswd
    // (root-пароль из файла passwd; вход на /adminpanel/auth). От настройки accsdb это не зависит.
    [HttpGet]
    [Authorization(redirectUri: "/adminpanel/auth")]
    [Route("filmbadge/admin/stats")]
    public ActionResult Stats()
        => Json(new { records = Store.Count, search = Search.State() });

    // POST (а не GET): cookie SameSite=Lax не отправляется с чужого сайта, так что подделать запрос нельзя
    [HttpPost]
    [Authorization(redirectUri: "/adminpanel/auth")]
    [Route("filmbadge/admin/reset")]
    public ActionResult Reset([FromBody] ResetRequest req)
    {
        if (req?.id == null || !RxId.IsMatch(req.id)) return StatusCode(400);
        return Json(new { removed = Store.Remove(req.id) });
    }

    // Пометить записи устаревшими (v = 0): при следующем открытии карточки они будут перепроверены, качество остаётся.
    // Тело обязательно и должно прямо указывать, что сбрасывать:
    //   {"id":"movie:123"}                         - одна карточка (в том числе подтверждённый 4K);
    //   {"all":true}                               - все нефинальные записи;
    //   {"all":true,"include_final":true}          - все записи, включая подтверждённый 4K.
    // Пустое тело, неизвестные поля и противоречивые сочетания отклоняются (400), чтобы кривой запрос не сбросил базу.
    [HttpPost]
    [Authorization(redirectUri: "/adminpanel/auth")]
    [Route("filmbadge/admin/stale")]
    public async System.Threading.Tasks.Task<ActionResult> Stale()
    {
        // как у [FromBody]: только application/json (кросс-сайтовая форма с другим типом отклоняется)
        if (Request.ContentType == null || !Request.ContentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
            return StatusCode(415);

        // тело разбираем сами: десериализатор молча пропустил бы опечатку в имени поля и сбросил не то
        string raw;
        using (var sr = new System.IO.StreamReader(Request.Body, System.Text.Encoding.UTF8))
            raw = await sr.ReadToEndAsync();

        string usage = "нужно тело: {\"id\":\"movie:123\"} или {\"all\":true} (допустимые поля: id, all, include_final)";
        var req = new StaleRequest();
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(raw) ? "null" : raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return BadRequest(new { error = usage });
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                switch (p.Name)
                {
                    case "id":
                        if (p.Value.ValueKind != JsonValueKind.String) return BadRequest(new { error = "id должен быть строкой" });
                        req.id = p.Value.GetString();
                        break;
                    case "all":
                    case "include_final":
                        if (p.Value.ValueKind != JsonValueKind.True && p.Value.ValueKind != JsonValueKind.False)
                            return BadRequest(new { error = p.Name + " должно быть true или false" });
                        if (p.Name == "all") req.all = p.Value.GetBoolean(); else req.include_final = p.Value.GetBoolean();
                        break;
                    default:
                        return BadRequest(new { error = "неизвестное поле: " + p.Name + ". " + usage });
                }
            }
        }
        catch (JsonException)
        {
            return BadRequest(new { error = usage });
        }

        if (req.id != null)
        {
            if (req.all || req.include_final || !RxId.IsMatch(req.id))
                return BadRequest(new { error = "id нельзя сочетать с all/include_final; формат id: movie:123 или tv:123" });
            int one = Store.MarkStale(req.id);
            if (one < 0) return StatusCode(503);
            return Json(new { marked = one });
        }

        if (!req.all)
            return BadRequest(new { error = "укажите id карточки или явно all:true для массового сброса" });

        int n = Store.MarkAllStale(req.include_final);
        if (n < 0) return StatusCode(503);
        return Json(new { marked = n });
    }

    // Ответ зависит от группы пользователя, поэтому общий кэш (Staticache) для маршрута не используется:
    // сам скрипт уже лежит в памяти, на каждый запрос подставляется только блок настроек.
    // Что доступно этому пользователю: {"q":bool,"r":bool}. Только флаги: пороги и группы пользователю не раскрываются.
    // Функция, выключенная администратором (quality_enable, ratings_enable), считается недоступной.
    [HttpGet]
    [Route("filmbadge/access")]
    public ActionResult Access()
    {
        var c = ModInit.conf;
        Response.Headers["Cache-Control"] = "no-store";
        if (c == null) return StatusCode(503);
        bool q = c.quality_enable && HasFeatureAccess("quality", c.quality_group);
        bool r = c.ratings_enable && HasFeatureAccess("ratings", c.ratings_group);
        return Json(new { q, r });
    }

    [HttpGet]
    [Route("filmbadge.js")]
    public ActionResult Plugin()
    {
        var c = ModInit.conf;
        if (c == null) return StatusCode(503);

        // Файл плагина одинаков для всех: пользователя по нему определить нечем (Lampa не добавляет идентификатор к загрузке скрипта).
        // Доступ к функциям клиент узнаёт запросом /filmbadge/access; сами API проверяют права повторно.
        Response.Headers["Cache-Control"] = "no-store";
        string cfg = JsonSerializer.Serialize(new
        {
            parser = c.parser_default,
            debug = c.debug,
            server = !string.IsNullOrWhiteSpace(c.jacred_url),
            localTtlS = c.client_local_ttl_s,
            listDelayMs = c.client_list_delay_ms,
            postTimeoutMs = c.client_post_timeout_ms,
            getMax = Math.Max(1, c.get_max_items),
            parserGapMs = c.client_parser_gap_ms,
            parserTimeoutS = c.client_parser_timeout_s,
            pollMs = c.client_poll_ms,
            pollFastS = c.client_poll_fast_s,
            pollSlowMs = c.client_poll_slow_ms,
            serverMaxS = c.client_server_max_s,
            retryMinS = c.client_retry_min_s,
            retryMaxS = c.client_retry_max_s,
            minSeeders = c.min_seeders,
            need1080 = c.need_1080,
            need720 = c.need_720,
            need480 = c.need_480,
            sizeDiffPct = c.size_diff_pct,
            quality = new
            {
                on = c.quality_enable,
                defFull = c.quality_def_full,
                defList = c.quality_def_list,
                nativeHide = c.quality_native_hide == "never" || c.quality_native_hide == "always" ? c.quality_native_hide : "ours",
                cub = CubMode(c),
                src = c.quality_source == "cub" ? "cub" : "fb",
                cubFetch = c.quality_cub_fetch,
                cubUhd = c.quality_cub_uhd,
                cubMap = CubMap(c)
            },
            ratings = RatingsCfg(c),
            badge = new
            {
                listBg = c.list_bg,
                listColor = c.list_color,
                listRadius = c.list_radius,
                listFont = c.list_font_size,
                fullBg = c.full_bg,
                fullColor = c.full_color,
                fullBorder = c.full_border,
                fullRadius = c.full_radius,
                fullFont = c.full_font_size
            }
        });
        return Content(PluginScript.Source.Replace("__FB_CFG__", cfg), "application/javascript; charset=utf-8");
    }

    // Серверный режим kinoapi: рейтинги для списка карточек из общего кэша, недостающие модуль запрашивает в kinoapi сам.
    // Ответ: {"r":{"movie:1":{"i":[оценка,голоса],"k":[..],"t":[..]} | {"e":1}},"retry":сек}; карточки без записи в r не получены (повторить позже).
    [HttpPost]
    [Route("filmbadge/ratings")]
    [RequestSizeLimit(65536)]
    public async System.Threading.Tasks.Task<ActionResult> Ratings([FromBody] GetRequest req)
    {
        var c = ModInit.conf;
        if (c == null || !c.ratings_enable || string.IsNullOrWhiteSpace(c.kinoapi_key) || string.IsNullOrWhiteSpace(c.kinoapi_url))
            return StatusCode(404);
        if (!HasFeatureAccess("ratings", c.ratings_group)) return StatusCode(403);

        // лимит запросов с одного пользователя (или адреса) в минуту: общий кэш и очередь не должны страдать от одного клиента
        {
            string rk = UserKey();
            long min = Now / 60;
            var cnt = ratingsHits.AddOrUpdate(rk, (min, 1), (_, o) => o.minute == min ? (o.minute, o.count + 1) : (min, 1));
            if (cnt.count > Math.Max(1, c.ratings_per_min))
            {
                Response.Headers["Retry-After"] = "30";
                return StatusCode(429);
            }
            if (ratingsHits.Count > c.limits_cache_max)
                foreach (var kv in ratingsHits) if (kv.Value.minute != min) ratingsHits.TryRemove(kv.Key, out _);
        }

        var ids = new List<string>();
        foreach (var it in (req?.items ?? new List<GetItem>()).Take(50))
            if (it?.id != null && RxId.IsMatch(it.id)) ids.Add(it.id);
        if (ids.Count == 0) return Content("{\"r\":{}}", "application/json");

        var res = await RatingsServer.Get(ids, c);
        if (res.retry > 0) Response.Headers["Retry-After"] = res.retry.ToString();
        if (res.status != 200 && res.recs.Count == 0) return StatusCode(res.status);

        var r = new Dictionary<string, object>();
        foreach (var kv in res.recs)
        {
            var d = new Dictionary<string, object>();
            if (kv.Value.e) d["e"] = 1;
            if (kv.Value.i != null) d["i"] = kv.Value.i;
            if (kv.Value.k != null) d["k"] = kv.Value.k;
            if (kv.Value.t != null) d["t"] = kv.Value.t;
            r[kv.Key] = d;
        }
        var body = new Dictionary<string, object> { ["r"] = r };
        if (res.retry > 0) body["retry"] = res.retry;
        return Content(System.Text.Json.JsonSerializer.Serialize(body), "application/json");
    }

    // значения CUB (нижний регистр) -> качество модуля; неверные значения отбрасываются
    static Dictionary<string, string> CubMap(FilmBadgeSettings c)
    {
        var m = new Dictionary<string, string>();
        foreach (var kv in ParseMap(c.quality_cub_map))
        {
            string v = kv.Value.ToUpperInvariant();
            if (Rank.ContainsKey(v)) m[kv.Key.ToLowerInvariant()] = v;
        }
        return m;
    }

    static Dictionary<string, string> ParseMap(string s)
    {
        var m = new Dictionary<string, string>();
        foreach (var part in (s ?? "").Split(','))
        {
            int i = part.IndexOf('=');
            if (i > 0 && i < part.Length - 1) m[part.Substring(0, i).Trim()] = part.Substring(i + 1).Trim();
        }
        return m;
    }

    // Умолчания меню по источникам; недостающий источник или неверное значение заменяются безопасными
    static Dictionary<string, object> RatingsDefaults(FilmBadgeSettings c)
    {
        var res = new Dictionary<string, object>();
        foreach (var k in new[] { "imdb", "kp", "tmdb" })
        {
            RatingDef d = null;
            c.ratings_def?.TryGetValue(k, out d);
            d ??= new RatingDef();
            string style = d.style == "plain" ? "plain" : "color";
            string label = d.label == "short" || d.label == "none" ? d.label : "name";
            string llabel = d.llabel == "name" || d.llabel == "none" ? d.llabel : "short";
            string prov = d.prov == "filmbadge" ? "kinoapi" : (d.prov == "lampa" || d.prov == "cub" || d.prov == "kinoapi" ? d.prov : "auto");
            res[k] = new { full = d.full, list = d.list, style, label, llabel, prov };
        }
        return res;
    }

    static object RatingsCfg(FilmBadgeSettings c, bool allowed = true)
    {
        string[] valid = { "imdb", "kp", "tmdb" };
        var order = new List<string>();
        foreach (var k in (c.ratings_order ?? "").Split(','))
        {
            var t = k.Trim();
            if (Array.IndexOf(valid, t) > -1 && !order.Contains(t)) order.Add(t);
        }

        // ключ и адрес сервиса в скрипт не попадают: запросы к kinoapi идёт только с сервера (api - ключ на сервере задан)
        return new
        {
            on = allowed && c.ratings_enable && order.Count > 0,
            api = !string.IsNullOrWhiteSpace(c.kinoapi_key) && !string.IsNullOrWhiteSpace(c.kinoapi_url),
            listLabelFont = c.ratings_list_label_font,
            fullOn = c.ratings_full_enable,
            listOn = c.ratings_list_enable,
            own = c.ratings_own_enable,
            lang = c.ratings_lang,
            batch = Math.Clamp(c.ratings_batch, 1, 50),
            gapMs = Math.Max(0, c.ratings_gap_ms),
            timeoutS = Math.Max(1, c.ratings_timeout_s),
            cacheS = Math.Max(1, c.ratings_cache_h) * 3600L,
            emptyS = Math.Max(1, c.ratings_empty_h) * 3600L,
            cacheMax = Math.Max(10, c.ratings_cache_max),
            retryS = Math.Max(1, c.ratings_retry_s),
            order,
            names = ParseMap(c.ratings_names),
            shortNames = ParseMap(c.ratings_short),
            minVotes = Math.Max(0, c.ratings_min_votes),
            thr = new { green = c.ratings_t_green, lime = c.ratings_t_lime, orange = c.ratings_t_orange },
            colors = new { green = c.ratings_c_green, lime = c.ratings_c_lime, orange = c.ratings_c_orange, red = c.ratings_c_red },
            hideNative = c.ratings_hide_lampa,
            def = RatingsDefaults(c)
        };
    }
}
