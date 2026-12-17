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
using Shared.Models.Events;
using Shared.Models.Module;
using Shared.Models.Module.Interfaces;
using System;
using System.IO;

namespace FilmBadge;

public class ModInit : IModuleLoaded
{
    public static string modpath;
    public static string dataDir;   // каталог базы: рядом лежит кэш рейтингов
    public static FilmBadgeSettings conf;

    static string loadedDb;   // путь, с которым база уже открыта успешно
    static string loggedDb;   // путь, для которого уже выведено сообщение о расположении базы

    /// <summary>
    /// Корень установки Lampac: переменные окружения, затем подъём вверх от каталога модуля, затем каталог процесса.
    /// Запасной вариант (текущий каталог) прямо помечается в how.
    /// </summary>
    static string ResolveRoot(string modulePath, out string how)
    {
        foreach (var name in new[] { "LAMPAC_INSTALL_ROOT", "LAMPAC_ROOT" })
        {
            var env = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(env) && Directory.Exists(env))
            {
                how = $"переменная окружения {name}";
                return env;
            }
        }

        if (!string.IsNullOrEmpty(modulePath))
        {
            string candidate = Path.GetFullPath(modulePath);
            while (!string.IsNullOrEmpty(candidate))
            {
                if (IsLampacRoot(candidate))
                {
                    how = "найден подъёмом вверх от каталога модуля";
                    return candidate;
                }

                var parent = Directory.GetParent(candidate)?.FullName;
                if (parent == null || parent == candidate) break;
                candidate = parent;
            }
        }

        if (IsLampacRoot(AppContext.BaseDirectory))
        {
            how = "каталог приложения (AppContext.BaseDirectory)";
            return AppContext.BaseDirectory;
        }

        how = "ЗАПАСНОЙ ВАРИАНТ: корень Lampac не найден, взят текущий каталог процесса; при необходимости укажите абсолютный dbfile";
        return Directory.GetCurrentDirectory();
    }

    // Нужна комбинация признаков: одной папки database недостаточно
    static bool IsLampacRoot(string path)
    {
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
            return false;

        bool hasCore = File.Exists(Path.Combine(path, "Core.dll"));
        bool hasDatabase = Directory.Exists(Path.Combine(path, "database"));
        bool hasWwwroot = Directory.Exists(Path.Combine(path, "wwwroot"));
        bool hasMods = Directory.Exists(Path.Combine(path, "mods")) ||
                       Directory.Exists(Path.Combine(path, "Modules")) ||
                       Directory.Exists(Path.Combine(path, "module"));

        return (hasCore && (hasDatabase || hasWwwroot))
            || (hasDatabase && hasMods)
            || (hasDatabase && hasWwwroot);
    }

    public void Loaded(InitspaceModel baseconf)
    {
        modpath = baseconf.path;
        updateConf();
        EventListener.UpdateInitFile += updateConf;
    }

    public void Dispose()
    {
        EventListener.UpdateInitFile -= updateConf;
        RatingsServer.Stop();
        Store.Dispose();
    }

    static void updateConf()
    {
        conf = ModuleInvoke.Init("FilmBadge", new FilmBadgeSettings());

        string file = conf.dbfile;
        // старое значение от JSON-версии (…lampaquality.json) в SQLite-файл не превращаем
        if (string.IsNullOrWhiteSpace(file) || file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            file = "database/FilmBadge/quality.db";

        string root = null, how = "абсолютный путь из dbfile", oldPath = null;
        if (!Path.IsPathRooted(file))
        {
            // разделители приводим к системным: значение с \ или / работает на любой платформе
            string rel = file.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            root = ResolveRoot(modpath, out how);
            file = Path.Combine(root, rel);
            oldPath = Path.Combine(AppContext.BaseDirectory, rel);   // где база лежала раньше (до определения корня Lampac)
        }

        try { dataDir = Path.GetDirectoryName(file); } catch { dataDir = null; }

        if (loggedDb != file)
        {
            loggedDb = file;
            Console.WriteLine($"FILMBADGE db: корень Lampac = {root ?? "-"} ({how}); файл базы = {file}");

            // базы по новому пути ещё нет, но есть по старому: ничего не переносим и не переключаем, решает администратор
            if (oldPath != null && !File.Exists(file) && !string.Equals(Path.GetFullPath(oldPath), Path.GetFullPath(file), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) && File.Exists(oldPath))
            {
                Console.WriteLine("FILMBADGE !!! ВНИМАНИЕ: найдена существующая база по СТАРОМУ пути, а по новому её нет.");
                Console.WriteLine($"FILMBADGE !!!   старый путь: {oldPath}");
                Console.WriteLine($"FILMBADGE !!!   новый путь:  {file}");
                Console.WriteLine("FILMBADGE !!! Модуль создаст НОВУЮ пустую базу по новому пути. Чтобы продолжить со старой базой, укажите её абсолютный путь в init.conf (dbfile) или перенесите файл (quality.db и quality.db-wal/-shm) на новое место при остановленном Lampac.");
            }
        }

        if (conf.debug)
            Console.WriteLine($"FILMBADGE conf: server_search={(!string.IsNullOrWhiteSpace(conf.jacred_url))}, parser_default={conf.parser_default}, ratings={conf.ratings_enable && !string.IsNullOrWhiteSpace(conf.kinoapi_key)}, db={file}");

        // путь запоминаем только после успешной инициализации; при ошибке Store сам повторит попытку (db_retry_s)
        if (loadedDb != file)
        {
            if (Store.Init(file)) loadedDb = file;
        }
    }
}
