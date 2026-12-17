// FilmBadge - Lampac module: video quality badges and ratings
// Copyright (C) 2026 Viacheslav-Sh1
// SPDX-License-Identifier: AGPL-3.0-or-later
// This program is free software: you can redistribute it and/or modify it under the terms of
// the GNU Affero General Public License as published by the Free Software Foundation, either
// version 3 of the License, or (at your option) any later version. It is distributed WITHOUT ANY
// WARRANTY. See the LICENSE file or <https://www.gnu.org/licenses/>.

using Shared;
using Shared.Models.Base;
using Shared.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FilmBadge;

/// <summary>
/// Серверный поиск раздач (общая очередь для всех пользователей): один запрос за раз, пауза между ними,
/// объединение одинаковых заданий, кэш, пауза после сбоя. Клиент опрашивает результат повторным запросом.
/// </summary>
public static class Search
{
    class Job
    {
        public volatile string state = "pending";     // pending / done / error / busy (записывается последним)
        public object[] results;
        public long expires;                 // unix: когда запись можно удалить
    }

    static readonly ConcurrentDictionary<string, Job> jobs = new();
    static readonly ConcurrentQueue<(string key, SearchRequest req, string ua)> queue = new();
    static readonly ConcurrentDictionary<string, (long minute, int count)> perUser = new();
    static int running;
    static readonly object enqueueLock = new();   // проверка очереди и добавление задания - одно действие
    static long pausedUntil;
    static int failStreak;
    static int busyStreak;                     // подряд ответов 503 от источника (он недоступен, но это не сбой модуля)

    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public static object State()
        => new { queue = queue.Count, jobs = jobs.Count, paused_s = Math.Max(0, Interlocked.Read(ref pausedUntil) - Now) };

    /// <summary>state: pending / done / error / busy / limited / disabled</summary>
    public static (string state, object[] results, int retry) Request(SearchRequest req, string userKey, string ua)
    {
        var c = ModInit.conf;
        if (c == null || string.IsNullOrWhiteSpace(c.jacred_url) || req == null || string.IsNullOrWhiteSpace(req.id))
            return ("disabled", null, 0);

        string key = JobKey(req);
        Purge();

        if (jobs.TryGetValue(key, out var job) && job.state != "pending" && job.expires < Now)
        {
            jobs.TryRemove(key, out _);     // срок кэша/ошибки вышел
            job = null;
        }

        if (job != null)
        {
            if (job.state == "done") return ("done", job.results, 0);
            if (job.state == "error") return ("error", null, c.error_keep_s);
            if (job.state == "busy") return ("busy", null, (int)Math.Max(1, job.expires - Now));
            return ("pending", null, 0);                       // уже в очереди/выполняется
        }

        lock (enqueueLock)
        {
            // другой поток мог добавить такое же задание: объединяем, лимит пользователя не тратим
            if (jobs.TryGetValue(key, out var other) && (other.state == "pending" || other.expires >= Now))
                return ("pending", null, 0);

            long now = Now;
            long paused = Interlocked.Read(ref pausedUntil);
            if (now < paused)
                return ("busy", null, (int)(paused - now));      // пауза после сбоев: клиент повторит позже

            if (queue.Count >= c.max_queue)
                return ("busy", null, c.busy_retry_s);

            var cnt = perUser.AddOrUpdate(userKey, (now / 60, 1),
                (_, old) => old.minute == now / 60 ? (old.minute, old.count + 1) : (now / 60, 1));
            if (cnt.count > c.search_per_user_min)
                return ("limited", null, c.limited_retry_s);
            if (perUser.Count > c.limits_cache_max)      // удаляем только устаревшие минуты, а не лимиты всех пользователей
                foreach (var kv in perUser) if (kv.Value.minute != now / 60) perUser.TryRemove(kv.Key, out _);

            jobs[key] = new Job();
            queue.Enqueue((key, req, ua));
            if (c.debug) Console.WriteLine($"FILMBADGE search {key}: queued, queue={queue.Count}");
        }
        if (Interlocked.CompareExchange(ref running, 1, 0) == 0)
            _ = Task.Run(Loop);

        return ("pending", null, 0);
    }

    // Ключ задания: id плюс нормализованные название, оригинальное название, год, язык и тип. Название приходит от клиента:
    // чужой запрос с левым названием получает своё задание и не подменяет результаты тем, кто ищет с настоящим.
    static string Norm(string v) => string.Join(" ", (v ?? "").Trim().ToLowerInvariant().Split((char[])null, StringSplitOptions.RemoveEmptyEntries));

    // Поиск идёт по оригинальному названию, а title у пользователей с разными языками Lampa разный: в ключ берём orig,
    // а локализованное название только если orig пуст, иначе один фильм давал бы отдельное задание на каждый язык.
    static string JobKey(SearchRequest r)
        => string.Join("|", r.id, !string.IsNullOrWhiteSpace(r.orig) ? Norm(r.orig) : Norm(r.title), r.year, r.lang ?? "", r.serial ? "tv" : "movie");

    static void Purge()
    {
        if (jobs.Count < 500) return;
        long now = Now;
        foreach (var kv in jobs)
            if (kv.Value.state != "pending" && kv.Value.expires < now)
                jobs.TryRemove(kv.Key, out _);
    }

    static async Task Loop()
    {
        try
        {
            while (queue.TryDequeue(out var item))
            {
                var c = ModInit.conf;
                if (c == null)
                {
                    Finish(item.key, "error", null, 1);   // конфигурации нет: задание не оставляем в pending
                    break;
                }

                if (Now < Interlocked.Read(ref pausedUntil))
                {
                    // идёт пауза после серии сбоев: клиенту отвечаем busy с временем ожидания, он повторит позже
                    int left = (int)Math.Max(1, Interlocked.Read(ref pausedUntil) - Now);
                    Finish(item.key, "busy", null, left);
                    continue;
                }

                if (!Store.Ready)
                {
                    // база стала недоступна после постановки в очередь: источник не нагружаем, сбоем источника это не считаем
                    Finish(item.key, "error", null, 1);
                    continue;
                }

                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var (res, busy) = await Fetch(c, item.req, item.ua);
                    if (c.debug)
                        Console.WriteLine($"FILMBADGE search {item.key}: {(busy ? "503 источник недоступен" : res == null ? "FAILED" : res.Length + " results")} in {sw.ElapsedMilliseconds} ms");
                    if (busy)
                    {
                        // не сбой модуля, но источник лежит: после серии 503 подряд делаем мягкую паузу, чтобы не бить в него очередью
                        Finish(item.key, "busy", null, Math.Max(1, c.busy_retry_s));
                        if (Interlocked.Increment(ref busyStreak) >= Math.Max(1, c.fail_threshold))
                        {
                            Interlocked.Exchange(ref busyStreak, 0);
                            Interlocked.Exchange(ref pausedUntil, Now + Math.Max(1, c.search_503_pause_s));
                            Console.WriteLine($"FILMBADGE search: источник отвечает 503 подряд, пауза {c.search_503_pause_s} с");
                        }
                    }
                    else if (res == null)
                    {
                        RegisterFailure(c);
                        Finish(item.key, "error", null, c.error_keep_s);
                    }
                    else
                    {
                        Interlocked.Exchange(ref failStreak, 0);
                        Interlocked.Exchange(ref busyStreak, 0);
                        Finish(item.key, "done", res, Math.Max(1, c.search_cache_min) * 60);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"FILMBADGE search: {ex.Message}");
                    RegisterFailure(c);
                    Finish(item.key, "error", null, c.error_keep_s);
                }

                await Task.Delay(Math.Max(0, c.search_gap_ms));
            }
        }
        finally
        {
            Interlocked.Exchange(ref running, 0);
            if (!queue.IsEmpty && Interlocked.CompareExchange(ref running, 1, 0) == 0)
                _ = Task.Run(Loop);
        }
    }

    // Пауза включается только после fail_threshold сбоев подряд: одиночный тайм-аут не блокирует очередь
    static void RegisterFailure(FilmBadgeSettings c)
    {
        int streak = Interlocked.Increment(ref failStreak);
        if (streak >= Math.Max(1, c.fail_threshold))
        {
            Interlocked.Exchange(ref failStreak, 0);
            Interlocked.Exchange(ref pausedUntil, Now + Math.Max(1, c.backoff_min) * 60L);
            Console.WriteLine($"FILMBADGE search: {streak} сбоев подряд, пауза {c.backoff_min} мин");
        }
    }

    static void Finish(string key, string state, object[] results, int keepSeconds)
    {
        if (jobs.TryGetValue(key, out var job))
        {
            job.results = results;
            job.expires = Now + keepSeconds;
            job.state = state;     // volatile, записывается последним: читатели видят уже готовые результаты
        }
    }

    // res == null && !busy - сбой (в кэш как «пусто» не кладём); busy - источник ответил 503 (например, IndexBridge отключил
    // зависший Jackett): это не сбой модуля, пауза не включается, клиент повторит позже
    static async Task<(object[] res, bool busy)> Fetch(FilmBadgeSettings c, SearchRequest r, string ua)
    {
        string query = !string.IsNullOrWhiteSpace(r.orig) ? r.orig : r.title;
        bool anime = !string.IsNullOrEmpty(c.anime_lang) && r.lang == c.anime_lang;
        string category = (r.serial ? c.category_serial : c.category_movie) + (anime && !string.IsNullOrEmpty(c.category_anime) ? "," + c.category_anime : "");

        string uri = $"{c.jacred_url.Trim().TrimEnd('/')}{(c.search_path.StartsWith("/") ? c.search_path : "/" + c.search_path)}?apikey={Uri.EscapeDataString(c.jacred_apikey ?? "")}" +
                     $"&Query={Uri.EscapeDataString(query ?? "")}" +
                     $"&title={Uri.EscapeDataString(r.title ?? "")}" +
                     $"&title_original={Uri.EscapeDataString(r.orig ?? "")}" +
                     $"&year={(r.year > 0 ? r.year.ToString() : "0000")}" +
                     $"&is_serial={(anime ? c.is_serial_anime : (r.serial ? c.is_serial_serial : c.is_serial_movie))}" +
                     $"&Category[]={category}";

        if (c.debug)
        {
            string shown = string.IsNullOrEmpty(c.jacred_apikey) ? uri : uri.Replace(Uri.EscapeDataString(c.jacred_apikey), "***");
            Console.WriteLine($"FILMBADGE search url: {shown}");
        }

        // User-Agent клиента Lampa, запустившего задание, передаётся как есть (IndexBridge при необходимости подставляет свой)
        var headers = string.IsNullOrWhiteSpace(ua) ? null : new List<HeadersModel> { new HeadersModel("user-agent", ua) };

        // прокси не используется: сервер ходит напрямую на jacred_url (IndexBridge сам решает вопросы доступа)
        var (root, resp) = await Http.BaseGetAsync<RootObject>(uri, timeoutSeconds: Math.Max(1, c.search_timeout),
            headers: headers, textJson: true);

        if (resp != null && (int)resp.StatusCode == 503)
        {
            if (c.debug) Console.WriteLine("FILMBADGE search: источник ответил 503 (недоступен), это не сбой модуля");
            return (null, true);
        }

        if (root == null)
            return (null, false);

        // Results: [] - нормальный пустой ответ; отсутствие поля - ошибка формата (не «не найдено»)
        if (root.Results == null)
        {
            Console.WriteLine("FILMBADGE search: в ответе нет поля Results (ошибка формата)");
            return (null, false);
        }

        // Клиенту отдаём только то, что нужно для определения качества (без MagnetUri, Link, ключей)
        return (root.Results
            .Select(x => (object)new
            {
                Title = x.Title,
                Tracker = x.Tracker,
                Size = x.Size ?? 0,
                Seeders = x.Seeders,
                info = new { quality = x.info?.quality }
            })
            .ToArray(), false);
    }
}
