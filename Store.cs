// FilmBadge - Lampac module: video quality badges and ratings
// Copyright (C) 2026 Viacheslav-Sh1
// SPDX-License-Identifier: AGPL-3.0-or-later
// This program is free software: you can redistribute it and/or modify it under the terms of
// the GNU Affero General Public License as published by the Free Software Foundation, either
// version 3 of the License, or (at your option) any later version. It is distributed WITHOUT ANY
// WARRANTY. See the LICENSE file or <https://www.gnu.org/licenses/>.

using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;

namespace FilmBadge;

/// <summary>Таблица базы качества. Одна строка - одна карточка (movie:ID / tv:ID).</summary>
public class QualityRow
{
    public string Id { get; set; }
    public string q { get; set; }
    public bool final { get; set; }
    public long t { get; set; }
    public int y { get; set; }
    public bool o { get; set; }
    public int v { get; set; }
    public string s { get; set; }
}

/// <summary>synchronous - настройка соединения, а не файла: выставляем её на каждом открытом соединении.</summary>
public class PragmaInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.DbConnectionInterceptor
{
    public static readonly PragmaInterceptor Instance = new();

    public override void ConnectionOpened(System.Data.Common.DbConnection connection, Microsoft.EntityFrameworkCore.Diagnostics.ConnectionEndEventData eventData)
    {
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA synchronous = NORMAL;";
            cmd.ExecuteNonQuery();
        }
        catch { }
    }
}

public class FbDbContext : DbContext
{
    public static string DbPath;

    // имя DbSet = имя таблицы
    public DbSet<QualityRow> quality { get; set; }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        if (!optionsBuilder.IsConfigured)
        {
            // Cache=Shared не используем: он даёт SQLITE_LOCKED, на который не действует busy timeout; с WAL достаточно обычных соединений
            optionsBuilder.UseSqlite($"Data Source={DbPath};Default Timeout=10");
            optionsBuilder.AddInterceptors(PragmaInterceptor.Instance);
            optionsBuilder.UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<QualityRow>().HasKey(x => x.Id);
    }
}

/// <summary>
/// База качества в SQLite (database/FilmBadge/quality.db): запись сразу при каждом изменении (upsert),
/// чтение через небольшой кэш в памяти, чтобы /filmbadge/get не ходил в базу на каждый запрос.
/// </summary>
public static class Store
{
    static int CacheLimit => Math.Max(1, ModInit.conf?.cache_limit ?? 1);
    static readonly ConcurrentDictionary<string, QRecord> cache = new();
    // Счётчик изменений: читатель кладёт в кэш прочитанную из базы запись, только если пока он читал, никто не писал и не сбрасывал.
    // Иначе устаревшая запись «воскресла» бы в кэше после отчёта или сброса администратора.
    static long epoch;
    static void Bump() => Interlocked.Increment(ref epoch);
    static volatile bool ready;
    static string path;
    static long lastTry;
    static readonly object initLock = new();

    /// <summary>База доступна. Если открыть её не удалось, раз в db_retry_s секунд пробуем снова.</summary>
    public static bool Ready
    {
        get
        {
            if (ready) return true;
            if (path == null) return false;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            int gap = Math.Max(1, ModInit.conf?.db_retry_s ?? 30);
            lock (initLock)
            {
                if (ready) return true;
                if (now - lastTry < gap) return false;
                return Open(path);
            }
        }
    }

    public static int Count
    {
        get
        {
            if (!Ready) return 0;
            return Try("count", db => db.quality.Count(), out int n) ? n : 0;
        }
    }

    /// <summary>Временная ошибка SQLite: файл занят или таблица заблокирована другим соединением.</summary>
    static bool IsTransient(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            string m = e.Message ?? "";
            if (m.Contains("database is locked") || m.Contains("database table is locked") || m.Contains("SQLITE_BUSY") || m.Contains("SQLITE_LOCKED"))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Выполняет операцию с базой. Временная ошибка (занята/заблокирована) не отключает базу: пропускается только эта операция.
    /// Повторов нет: Default Timeout=10 уже заставил SQLite ждать до 10 с, а запись идёт под общей блокировкой отчётов.
    /// Остальные ошибки объявляют базу недоступной (Fail).
    /// </summary>
    static bool Try<T>(string op, Func<FbDbContext, T> action, out T result)
    {
        try
        {
            using var db = new FbDbContext();
            result = action(db);
            return true;
        }
        catch (Exception ex)
        {
            result = default;
            if (IsTransient(ex))
            {
                Console.WriteLine($"FILMBADGE db {op}: база занята ({ex.Message}), операция пропущена, база остаётся доступной");
                return false;
            }
            Fail(op, ex);
            return false;
        }
    }

    /// <summary>
    /// Ошибка обращения к SQLite: база считается недоступной (Ready = false), повторное открытие пробуем
    /// не чаще раза в db_retry_s секунд под initLock. Пока база не открыта, поиск и отчёты не принимаются.
    /// </summary>
    static void Fail(string op, Exception ex)
    {
        Console.WriteLine($"FILMBADGE db {op}: {ex.Message}");
        lock (initLock)
        {
            ready = false;
            lastTry = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Bump();
            cache.Clear();      // после повторного открытия кэш наполняется заново
        }
    }

    /// <summary>
    /// Помечает записи устаревшими (t = 0): они будут перепроверены при открытии карточки.
    /// Подтверждённый 4K не трогается, если includeFinal = false. Возвращает число записей, -1 - ошибка базы.
    /// </summary>
    /// <summary>Помечает устаревшей одну карточку (v = 0, в том числе финальную). Возвращает 0 или 1, -1 - ошибка базы.</summary>
    public static int MarkStale(string id)
    {
        if (!Ready) return -1;
        if (!Try("stale", db => db.Database.ExecuteSqlInterpolated($"UPDATE \"quality\" SET \"v\" = 0 WHERE \"Id\" = {id}"), out int n)) return -1;
        Bump();
        cache.TryRemove(id, out _);
        return n;
    }

    public static int MarkAllStale(bool includeFinal)
    {
        if (!Ready) return -1;
        if (!Try("stale", db => includeFinal
                ? db.Database.ExecuteSqlRaw("UPDATE \"quality\" SET \"v\" = 0")
                : db.Database.ExecuteSqlRaw("UPDATE \"quality\" SET \"v\" = 0 WHERE \"final\" = 0"), out int n)) return -1;
        Bump();
        cache.Clear();
        return n;
    }

    /// <summary>Задаёт файл базы и открывает его. Путь запоминается сразу, поэтому после ошибки повтор возможен.</summary>
    public static bool Init(string file)
    {
        lock (initLock)
        {
            path = file;
            Bump();
            cache.Clear();
            return Open(file);
        }
    }

    /// <summary>Значение столбца v у действительной записи (0 - сброшена, нужна перепроверка).</summary>
    public const int Valid = 1;

    static bool Open(string file)
    {
        ready = false;
        lastTry = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        try
        {
            var dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            FbDbContext.DbPath = file;
            using var db = new FbDbContext();
            db.Database.EnsureCreated();
            try
            {
                db.Database.ExecuteSqlRaw("PRAGMA journal_mode = WAL;");
                db.Database.ExecuteSqlRaw("PRAGMA synchronous = NORMAL;");
            }
            catch (Exception ex)
            {
                // например, каталог с хоста Windows: WAL не включился, база работает в обычном режиме
                Console.WriteLine($"FILMBADGE db: режим WAL не включён ({ex.Message}), работаем без него");
            }
            ready = true;
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"FILMBADGE db init: {ex.Message}");
            return false;
        }
    }

    public static void Dispose()
    {
        cache.Clear();
    }

    static QRecord ToRecord(QualityRow r) => new QRecord { q = r.q, final = r.final, t = r.t, y = r.y, o = r.o, v = r.v, s = r.s };

    /// <summary>
    /// true - база ответила (rec == null означает «записи нет»); false - база недоступна или ошибка чтения.
    /// </summary>
    public static bool TryGet(string id, out QRecord rec)
    {
        rec = null;
        // сначала доступность базы, потом кэш: при недоступной SQLite кэш не отвечает (иначе ok:true без базы)
        if (!Ready) return false;
        if (cache.TryGetValue(id, out var cached))
        {
            rec = cached;
            return true;
        }

        long e = Interlocked.Read(ref epoch);
        if (!Try("get", db => db.quality.FirstOrDefault(x => x.Id == id), out var row)) return false;
        if (row == null) return true;

        rec = ToRecord(row);
        if (Interlocked.Read(ref epoch) == e)       // пока читали, записей и сбросов не было: можно кэшировать
        {
            if (cache.Count > CacheLimit) cache.Clear();
            cache.TryAdd(id, rec);
        }
        return true;
    }

    /// <summary>true - запись сохранена в SQLite.</summary>
    public static bool Set(string id, QRecord r)
    {
        if (!Ready) return false;
        bool ok = Try("set", db => db.Database.ExecuteSqlInterpolated($@"
                INSERT INTO ""quality"" (""Id"", ""q"", ""final"", ""t"", ""y"", ""o"", ""v"", ""s"")
                VALUES ({id}, {r.q}, {(r.final ? 1 : 0)}, {r.t}, {r.y}, {(r.o ? 1 : 0)}, {r.v}, {r.s})
                ON CONFLICT(""Id"") DO UPDATE SET
                    ""q"" = excluded.""q"", ""final"" = excluded.""final"", ""t"" = excluded.""t"",
                    ""y"" = excluded.""y"", ""o"" = excluded.""o"", ""v"" = excluded.""v"", ""s"" = excluded.""s"""), out int _);
        Bump();
        if (!ok)
        {
            cache.TryRemove(id, out _);
            return false;
        }
        if (cache.Count > CacheLimit) cache.Clear();
        cache[id] = r;
        return true;
    }

    public static bool Remove(string id)
    {
        Bump();
        cache.TryRemove(id, out _);
        if (!Ready) return false;
        bool ok = Try("remove", db => db.Database.ExecuteSqlInterpolated($@"DELETE FROM ""quality"" WHERE ""Id"" = {id}"), out int n) && n > 0;
        Bump();                                     // читатель, начавший до удаления, не вернёт запись в кэш
        cache.TryRemove(id, out _);
        return ok;
    }
}
