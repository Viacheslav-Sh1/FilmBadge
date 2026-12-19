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
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FilmBadge;

/// <summary>
/// Серверный режим kinoapi (единственный способ получить рейтинги с сервера): один общий кэш, очередь с лимитом частоты и прокси Lampac.
/// Клиент получает уже готовые оценки, ключ сервиса остаётся на сервере. В базу качества рейтинги не пишутся.
/// </summary>
public static class RatingsServer
{
    public class Rec
    {
        public long ts { get; set; }          // когда получено (unix, секунды)
        public bool e { get; set; }           // у карточки нет рейтингов
        public double[] i { get; set; }       // IMDb: [оценка, голоса]
        public double[] k { get; set; }       // Кинопоиск
        public double[] t { get; set; }       // TMDB
    }

    public class Result
    {
        public Dictionary<string, Rec> recs = new();
        public int unresolved;                // сколько карточек не получено
        public int retry;                     // через сколько секунд клиенту повторить (0 - не нужно)
        public int status = 200;              // 200 | 429 | 503
    }

    static readonly ConcurrentDictionary<string, Rec> cache = new();
    static int waiting;
    static long nextAt;                       // не раньше этого момента (мс, Environment.TickCount64) можно идти в kinoapi
    static long blockedUntil;                 // сервис попросил подождать / отклонил ключ (unix, секунды)
    static volatile bool dirty;
    static bool flushErrLogged;                // ошибку записи кэша пишем в лог один раз, пока запись не заработает
    static bool loaded;
    static readonly object ioLock = new();
    static Timer saver;

    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    static void Log(FilmBadgeSettings c, string msg) { if (c.debug) Console.WriteLine("FILMBADGE ratings: " + msg); }

    static bool Fresh(Rec r, FilmBadgeSettings c)
    {
        long ttl = (r.e ? Math.Max(1, c.ratings_empty_h) : Math.Max(1, c.ratings_cache_h)) * 3600L;
        return Now - r.ts < ttl;
    }

    // ---- файл кэша ----
    static string CacheFile()
    {
        var dir = ModInit.dataDir;
        return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, "ratings_cache.json");
    }

    static void EnsureLoaded(FilmBadgeSettings c)
    {
        if (loaded) return;
        lock (ioLock)
        {
            if (loaded) return;
            loaded = true;
            // таймер нужен всегда: он чистит старые записи и держит лимит кэша, а при ratings_server_persist ещё и пишет файл
            int every = Math.Max(10, c.ratings_server_flush_s);
            saver = new Timer(_ => Flush(), null, TimeSpan.FromSeconds(every), TimeSpan.FromSeconds(every));
            if (!c.ratings_server_persist) return;
            try
            {
                string f = CacheFile();
                if (f != null && File.Exists(f))
                {
                    var d = JsonSerializer.Deserialize<Dictionary<string, Rec>>(File.ReadAllText(f, Encoding.UTF8));
                    if (d != null) foreach (var kv in d) cache[kv.Key] = kv.Value;
                    Console.WriteLine($"FILMBADGE ratings: кэш загружен из {f}, карточек {cache.Count}");
                }
            }
            catch (Exception ex) { Console.WriteLine("FILMBADGE ratings: кэш не прочитан: " + ex.Message); }
        }
    }

    // убираем просроченные записи и всё сверх ratings_server_cache_max (самые старые); работает независимо от записи в файл
    static void Trim(FilmBadgeSettings c)
    {
        foreach (var kv in cache.ToArray()) if (!Fresh(kv.Value, c)) cache.TryRemove(kv.Key, out _);
        int max = Math.Max(100, c.ratings_server_cache_max);
        int over = cache.Count - max;
        if (over > 0)
            foreach (var kv in cache.OrderBy(x => x.Value.ts).Take(over).ToArray()) cache.TryRemove(kv.Key, out _);
    }

    /// <summary>Остановка при выгрузке модуля: таймер снимается, кэш сохраняется в последний раз.</summary>
    public static void Stop()
    {
        try { saver?.Dispose(); } catch { }
        saver = null;
        Flush();
        loaded = false;
    }

    public static void Flush()
    {
        var c = ModInit.conf;
        if (c == null) return;
        lock (ioLock)
        {
            Trim(c);
            if (!c.ratings_server_persist || !dirty) return;
            try
            {
                string f = CacheFile();
                if (f == null) return;

                Directory.CreateDirectory(Path.GetDirectoryName(f));
                string tmp = f + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(cache.ToDictionary(x => x.Key, x => x.Value)), new UTF8Encoding(false));
                File.Move(tmp, f, true);
                dirty = false;
                flushErrLogged = false;
            }
            catch (Exception ex)
            {
                if (!flushErrLogged) Console.WriteLine("FILMBADGE ratings: кэш не записан (повторы не выводятся, пока не заработает): " + ex.Message);
                flushErrLogged = true;
            }
        }
    }

    // ---- запрос к kinoapi ----
    static double[] One(JsonElement o)
    {
        if (o.ValueKind != JsonValueKind.Object) return null;
        if (!o.TryGetProperty("value", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out double val) || val <= 0) return null;
        double n = 0;
        if (o.TryGetProperty("votes", out var vs) && vs.ValueKind == JsonValueKind.Number) vs.TryGetDouble(out n);
        return new[] { val, n };
    }

    static string TmdbId(JsonElement id)
    {
        if (id.ValueKind != JsonValueKind.Object || !id.TryGetProperty("tmdb", out var t)) return null;
        return t.ValueKind == JsonValueKind.Number ? t.GetRawText() : t.ValueKind == JsonValueKind.String ? t.GetString() : null;
    }

    // Бан по IP (или иной отказ с причиной) в теле ответа: {"error":{"code":"IP_BANNED","message":"...","details":{"retryAfter":1033,"reason":"..."}}}
    // true - сервис сообщил, что адрес сервера заблокирован; retryAfter - сколько секунд он просит подождать (0 - не указано)
    static bool TryParseBan(string content, HttpResponseMessage response, out int retryAfter, out string reason)
    {
        retryAfter = 0; reason = null;
        if (string.IsNullOrWhiteSpace(content)) return false;
        try
        {
            using var doc = JsonDocument.Parse(content);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("error", out var e) || e.ValueKind != JsonValueKind.Object)
                return false;
            string code = e.TryGetProperty("code", out var cd) && cd.ValueKind == JsonValueKind.String ? cd.GetString() : null;
            if (code == null || code.IndexOf("BANNED", StringComparison.OrdinalIgnoreCase) < 0) return false;

            if (e.TryGetProperty("details", out var d) && d.ValueKind == JsonValueKind.Object)
            {
                if (d.TryGetProperty("retryAfter", out var ra))
                {
                    if (ra.ValueKind == JsonValueKind.Number) ra.TryGetInt32(out retryAfter);
                    else if (ra.ValueKind == JsonValueKind.String) int.TryParse(ra.GetString(), out retryAfter);
                }
                if (d.TryGetProperty("reason", out var rs) && rs.ValueKind == JsonValueKind.String) reason = rs.GetString();
            }
            if (retryAfter <= 0 && response != null && response.Headers.TryGetValues("Retry-After", out var vals))
                int.TryParse(vals.FirstOrDefault(), out retryAfter);
            return true;
        }
        catch { return false; }
    }

    // 200 - ответ получен (recs содержит карточки, которые вернул сервис); иначе код для клиента и пауза
    static async Task<(int status, int retry, Dictionary<string, Rec> recs)> FetchBatch(List<string> ids, FilmBadgeSettings c)
    {
        string url = c.kinoapi_url.Trim().TrimEnd('/') + "/api/v1/titles/batch?lang=" + Uri.EscapeDataString(c.ratings_lang ?? "ru");
        var items = ids.Select(id => { var p = id.Split(':'); return new { source = "tmdb", id = p[1], type = p[0] == "tv" ? "tv" : "movie" }; }).ToArray();
        string body = JsonSerializer.Serialize(new { items });
        var headers = new List<HeadersModel> { new HeadersModel("X-API-Key", c.kinoapi_key.Trim()) };

        var pm = new ProxyManager("filmbadge_ratings", c.ratings_proxy);
        var (content, response) = await Http.BasePost(url, new StringContent(body, Encoding.UTF8, "application/json"),
            timeoutSeconds: Math.Max(1, c.ratings_timeout_s), headers: headers, proxy: pm.Get(), statusCodeOK: false, disposeData: true).ConfigureAwait(false);

        int code = (int)response.StatusCode;
        Log(c, $"kinoapi HTTP {code}, карточек в запросе {ids.Count}");

        // сервис сообщает остаток лимита (X-RateLimit-Remaining): если он почти исчерпан, следующий запрос откладываем, не дожидаясь 429
        int guardMs = Math.Max(0, c.ratings_rate_guard_ms);
        if (guardMs > 0 && response.Headers.TryGetValues("X-RateLimit-Remaining", out var remVals)
            && int.TryParse(remVals.FirstOrDefault(), out int remaining) && remaining <= 1)
        {
            nextAt = Math.Max(nextAt, Environment.TickCount64 + guardMs);
            Log(c, $"остаток лимита {remaining}, следующий запрос через {guardMs} мс");
        }

        // адрес сервера заблокирован сервисом (IP_BANNED): ждём ровно сколько он просит (+ запас), а не бьём в него каждые ratings_retry_s
        if ((code == 429 || code == 403 || code == 401 || code == 503) && TryParseBan(content, response, out int banS, out string banReason))
        {
            int pause = banS > 0 ? banS + Math.Max(0, c.ratings_ban_margin_s) : Math.Max(1, c.ratings_retry_s);
            pause = Math.Min(pause, Math.Max(60, c.ratings_ban_max_s));
            Console.WriteLine($"FILMBADGE ratings: kinoapi заблокировал IP сервера (HTTP {code}{(string.IsNullOrEmpty(banReason) ? "" : ", " + banReason)}), запросы приостановлены на {pause} с");
            return (503, pause, null);
        }
        if (code == 429)
        {
            int ra = 0;
            if (response.Headers.TryGetValues("Retry-After", out var vals)) int.TryParse(vals.FirstOrDefault(), out ra);
            return (429, ra > 0 ? ra : Math.Max(1, c.ratings_retry_s), null);
        }
        if (code == 401 || code == 403)
        {
            Console.WriteLine($"FILMBADGE ratings: kinoapi отклонил ключ (HTTP {code}), пауза {c.ratings_retry_s} с");
            return (503, Math.Max(1, c.ratings_retry_s), null);
        }
        // разовая ошибка сервиса или прокси: короткая пауза (длинная нужна только при отклонённом ключе и 429)
        int failPause = Math.Max(1, c.ratings_server_fail_pause_s);
        if (code != 200 || string.IsNullOrEmpty(content))
        {
            pm.Refresh();                                   // сбой, возможно из-за прокси: ProxyManager сам сменит его после серии ошибок
            return (503, failPause, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(content);
            JsonElement arr = doc.RootElement;
            if (arr.ValueKind == JsonValueKind.Object && arr.TryGetProperty("data", out var d)) arr = d;
            if (arr.ValueKind != JsonValueKind.Array)
            {
                Console.WriteLine("FILMBADGE ratings: неожиданный ответ kinoapi (нет data[])");
                return (503, failPause, null);
            }
            if (arr.GetArrayLength() == 0 && ids.Count == 1)
            {
                // для одной карточки пустой data[] может быть честным ответом "тайтл неизвестен": кэшируем ненадолго (10 минут),
                // чтобы сбой сервиса не закрепился на весь ratings_empty_h, а карточка не уходила в запросы при каждом открытии
                long ttl = Math.Max(1, c.ratings_empty_h) * 3600L;
                return (200, 0, new Dictionary<string, Rec> { [ids[0]] = new Rec { ts = Now - ttl + Math.Min(600, ttl), e = true } });
            }
            if (arr.GetArrayLength() == 0)
            {
                // пустой data[] на пакет из нескольких карточек - сбой сервиса, а не «рейтингов нет»: в кэш не кладём
                Console.WriteLine($"FILMBADGE ratings: kinoapi вернул пустой data[] на {ids.Count} карточек, в кэш не записано");
                return (503, failPause, null);
            }

            pm.Success();
            var recs = new Dictionary<string, Rec>();
            long now = Now;
            foreach (var it in arr.EnumerateArray())
            {
                if (it.ValueKind != JsonValueKind.Object) continue;
                string tid = it.TryGetProperty("id", out var idEl) ? TmdbId(idEl) : null;
                if (string.IsNullOrEmpty(tid)) continue;
                string type = it.TryGetProperty("type", out var tp) && tp.ValueKind == JsonValueKind.String ? tp.GetString() : "movie";
                string key = (type == "tv" ? "tv:" : "movie:") + tid;
                var rec = new Rec { ts = now };
                if (it.TryGetProperty("ratings", out var R) && R.ValueKind == JsonValueKind.Object)
                {
                    if (R.TryGetProperty("imdb", out var a)) rec.i = One(a);
                    if (R.TryGetProperty("kinopoisk", out var b)) rec.k = One(b);
                    if (R.TryGetProperty("tmdb", out var t)) rec.t = One(t);
                }
                if (rec.i == null && rec.k == null && rec.t == null) rec = new Rec { ts = now, e = true };
                recs[key] = rec;
            }
            return (200, 0, recs);
        }
        catch (Exception ex)
        {
            Console.WriteLine("FILMBADGE ratings: ответ kinoapi не разобран: " + ex.Message);
            return (503, failPause, null);
        }
    }

    // ---- накопитель: запросы разных клиентов складываются в общую очередь и уходят в kinoapi пачками ----
    class Outcome
    {
        public Rec rec;                       // null - карточка не получена
        public int status = 503;              // код для клиента, если rec == null
        public int retry;                     // через сколько секунд повторить
    }

    static readonly object qLock = new();
    static readonly Dictionary<string, TaskCompletionSource<Outcome>> inflight = new();   // id -> ожидающие этого результата
    static readonly List<string> queued = new();                                           // id, ещё не отправленные в kinoapi
    static bool workerRunning;
    static long firstQueuedAt;                // когда в пустую очередь попала первая карточка (мс, TickCount64)

    static async Task Worker(FilmBadgeSettings c)
    {
        try
        {
            while (true)
            {
                int size = Math.Clamp(c.ratings_server_batch, 1, 50);
                int window = Math.Max(0, c.ratings_server_window_ms);

                // ждём окно накопления, но пачка уходит сразу, как только набралась целиком
                while (true)
                {
                    int n; long started;
                    lock (qLock) { n = queued.Count; started = firstQueuedAt; }
                    if (n == 0) break;
                    if (n >= size || Environment.TickCount64 - started >= window) break;
                    await Task.Delay(20).ConfigureAwait(false);
                }

                List<string> part;
                lock (qLock)
                {
                    if (queued.Count == 0) { workerRunning = false; return; }
                    part = queued.Take(size).ToList();
                    queued.RemoveRange(0, part.Count);
                    if (queued.Count > 0) firstQueuedAt = Environment.TickCount64;
                }

                Outcome fail = null;
                Dictionary<string, Rec> recs = null;
                try
                {
                    long wait = blockedUntil - Now;
                    if (wait > 0) fail = new Outcome { status = 503, retry = (int)wait };
                    else
                    {
                        long gap = nextAt - Environment.TickCount64;
                        if (gap > 0) await Task.Delay((int)gap).ConfigureAwait(false);
                        nextAt = Environment.TickCount64 + Math.Max(0, c.ratings_server_gap_ms);

                        var (status, retry, got) = await FetchBatch(part, c).ConfigureAwait(false);
                        if (status == 200) recs = got;
                        else
                        {
                            if (retry > 0) blockedUntil = Now + retry;
                            fail = new Outcome { status = status, retry = retry };
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("FILMBADGE ratings: ошибка серверного режима: " + ex.Message);
                    fail = new Outcome { status = 503, retry = Math.Max(1, c.ratings_server_fail_pause_s) };
                }

                long now = Now;
                var done = new List<(TaskCompletionSource<Outcome> tcs, Outcome o)>();
                lock (qLock)
                {
                    foreach (var id in part)
                    {
                        Outcome o;
                        if (fail != null) o = fail;
                        else
                        {
                            // сервис не вернул карточку: рейтингов нет (как и в прямом режиме)
                            var rec = recs != null && recs.TryGetValue(id, out var got) ? got : new Rec { ts = now, e = true };
                            cache[id] = rec;
                            dirty = true;
                            o = new Outcome { rec = rec };
                        }
                        if (inflight.Remove(id, out var tcs)) done.Add((tcs, o));
                    }
                }
                foreach (var (tcs, o) in done) tcs.TrySetResult(o);
            }
        }
        catch (Exception ex)
        {
            // защита: никого не оставляем ждать вечно
            Console.WriteLine("FILMBADGE ratings: сбой накопителя: " + ex.Message);
            var all = new List<TaskCompletionSource<Outcome>>();
            lock (qLock)
            {
                all.AddRange(inflight.Values);
                inflight.Clear(); queued.Clear(); workerRunning = false;
            }
            foreach (var t in all) t.TrySetResult(new Outcome { status = 503, retry = Math.Max(1, c.ratings_server_fail_pause_s) });
        }
    }

    /// <summary>Рейтинги для списка id (movie:123 / tv:45): из кэша, недостающие собираются в общую пачку и запрашиваются в kinoapi.</summary>
    public static async Task<Result> Get(List<string> ids, FilmBadgeSettings c)
    {
        EnsureLoaded(c);
        var res = new Result();

        var misses = new List<string>();
        foreach (var id in ids.Distinct())
        {
            if (cache.TryGetValue(id, out var r) && Fresh(r, c)) res.recs[id] = r;
            else misses.Add(id);
        }
        if (misses.Count == 0) return res;

        long wait = blockedUntil - Now;
        if (wait > 0) { res.status = 503; res.retry = (int)wait; res.unresolved = misses.Count; return res; }

        if (Interlocked.Increment(ref waiting) > Math.Max(1, c.ratings_server_queue))
        {
            Interlocked.Decrement(ref waiting);
            res.status = 429; res.retry = Math.Max(1, c.busy_retry_s); res.unresolved = misses.Count;
            return res;
        }

        try
        {
            var waits = new List<(string id, TaskCompletionSource<Outcome> tcs)>();
            bool start = false;
            lock (qLock)
            {
                foreach (var id in misses)
                {
                    if (cache.TryGetValue(id, out var r) && Fresh(r, c)) { res.recs[id] = r; continue; }   // успел получить другой запрос
                    if (!inflight.TryGetValue(id, out var tcs))
                    {
                        tcs = new TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                        inflight[id] = tcs;
                        if (queued.Count == 0) firstQueuedAt = Environment.TickCount64;
                        queued.Add(id);
                    }
                    waits.Add((id, tcs));
                }
                if (queued.Count > 0 && !workerRunning) { workerRunning = true; start = true; }
            }
            if (start) _ = Task.Run(() => Worker(c));
            if (waits.Count == 0) return res;

            // ждём: окно накопления + пауза между запросами + сам запрос, с запасом
            int limitS = Math.Max(5, c.ratings_timeout_s * 2) + (Math.Max(0, c.ratings_server_window_ms) / 1000) + 5;
            var all = Task.WhenAll(waits.Select(w => w.tcs.Task));
            bool timedOut = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(limitS))).ConfigureAwait(false) != all;

            int status = 0, retry = 0;
            foreach (var (id, tcs) in waits)
            {
                if (tcs.Task.IsCompletedSuccessfully && tcs.Task.Result.rec != null) { res.recs[id] = tcs.Task.Result.rec; continue; }
                res.unresolved++;
                if (tcs.Task.IsCompletedSuccessfully)
                {
                    var o = tcs.Task.Result;
                    if (status == 0 || o.status == 503) status = o.status;
                    retry = Math.Max(retry, o.retry);
                }
                else { if (status == 0) status = 429; retry = Math.Max(retry, Math.Max(1, c.busy_retry_s)); }   // не дождались: карточки останутся в очереди и попадут в кэш
            }
            if (res.unresolved > 0)
            {
                res.status = res.recs.Count > 0 ? 200 : (status == 0 ? 503 : status);
                res.retry = retry;
            }
            return res;
        }
        catch (Exception ex)
        {
            Console.WriteLine("FILMBADGE ratings: ошибка серверного режима: " + ex.Message);
            res.status = res.recs.Count > 0 ? 200 : 503;
            res.retry = Math.Max(1, c.ratings_server_fail_pause_s);
            res.unresolved = Math.Max(1, ids.Count - res.recs.Count);
            return res;
        }
        finally
        {
            Interlocked.Decrement(ref waiting);
        }
    }
}
