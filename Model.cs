// FilmBadge - Lampac module: video quality badges and ratings
// Copyright (C) 2026 Viacheslav-Sh1
// SPDX-License-Identifier: AGPL-3.0-or-later
// This program is free software: you can redistribute it and/or modify it under the terms of
// the GNU Affero General Public License as published by the Free Software Foundation, either
// version 3 of the License, or (at your option) any later version. It is distributed WITHOUT ANY
// WARRANTY. See the LICENSE file or <https://www.gnu.org/licenses/>.

using Shared.Models.Base;
using Shared.Models.Proxy;
using System.Collections.Generic;

namespace FilmBadge;

public class FilmBadgeSettings
{
    // Серверный (резервный) поиск: IndexBridge / JacRed / Jackett. В плагин эти значения НЕ попадают.
    // Пусто - серверного поиска нет, плагин ищет только через парсер Lampa пользователя.
    public string jacred_url { get; set; } = "";
    public string jacred_apikey { get; set; } = "";

    public string search_path { get; set; } = "/api/v2.0/indexers/all/results";   // путь API поиска (Jackett-совместимый)
    public int search_timeout { get; set; } = 20;      // секунд (для общего адреса, опрашивающего все индексаторы, может понадобиться больше)
    public int search_gap_ms { get; set; } = 3000;     // пауза между поисками
    public int search_cache_min { get; set; } = 10;    // кэш результатов
    public int backoff_min { get; set; } = 10;         // пауза после серии сбоев
    public int fail_threshold { get; set; } = 3;       // сколько сбоев ПОДРЯД нужно для паузы (один медленный запрос паузу не включает)
    public int error_keep_s { get; set; } = 30;        // сколько секунд помнить ошибку задания и отвечать ею клиентам
    public int search_503_pause_s { get; set; } = 60;  // пауза поиска после серии ответов 503 от источника (fail_threshold подряд)
    public int busy_retry_s { get; set; } = 30;        // через сколько клиенту повторить при перегрузке очереди
    public int limited_retry_s { get; set; } = 60;     // через сколько клиенту повторить при превышении лимита пользователя
    public int max_queue { get; set; } = 200;          // максимум заданий в очереди
    public int search_per_user_min { get; set; } = 20; // новых заданий в минуту на пользователя

    // Параметры запроса к поисковому API: категории и коды is_serial (стандарт Jackett/JacRed)
    public string category_movie { get; set; } = "2000";
    public string category_serial { get; set; } = "5000";
    public string category_anime { get; set; } = "5070";
    public string anime_lang { get; set; } = "ja";     // original_language, при котором добавляется категория аниме
    public int is_serial_movie { get; set; } = 1;
    public int is_serial_serial { get; set; } = 2;
    public int is_serial_anime { get; set; } = 5;

    // Служебные лимиты
    public int get_max_items { get; set; } = 80;       // карточек в одном запросе /get
    public int max_title_len { get; set; } = 200;      // максимальная длина title/orig в запросе поиска
    public int db_retry_s { get; set; } = 30;          // не чаще чем раз в N секунд пытаться заново открыть недоступную базу
    public int cache_limit { get; set; } = 50000;      // записей в кэше чтения
    public int limits_cache_max { get; set; } = 50000; // размер таблиц лимитов (при превышении очищаются)

    // Параметры клиентского плагина (подставляются в скрипт). Правила выбора качества: после изменения
    // порогов вызовите POST /filmbadge/admin/stale, чтобы нефинальные записи были перепроверены.
    public int client_local_ttl_s { get; set; } = 600;      // локальный кэш ответов базы и повторных проверок
    public int client_list_delay_ms { get; set; } = 400;    // задержка пакетирования запросов качества для списков
    public int client_post_timeout_ms { get; set; } = 10000;
    public int client_parser_gap_ms { get; set; } = 1500;   // пауза между поисками через парсер пользователя
    public int client_parser_timeout_s { get; set; } = 45;
    public int client_poll_ms { get; set; } = 4000;         // опрос серверного поиска
    public int client_poll_fast_s { get; set; } = 30;       // сколько секунд опрашивать часто, потом реже
    public int client_poll_slow_ms { get; set; } = 10000;
    public int client_server_max_s { get; set; } = 900;     // сколько ждать серверный поиск (очередь может быть длинной)
    public int client_retry_min_s { get; set; } = 5;        // границы паузы при busy/limited
    public int client_retry_max_s { get; set; } = 120;
    public int min_seeders { get; set; } = 1;               // раздачи с меньшим числом сидов не учитываются
    public int need_1080 { get; set; } = 2;                 // сколько раздач нужно для вывода качества
    public int need_720 { get; set; } = 2;
    public int need_480 { get; set; } = 1;
    public double size_diff_pct { get; set; } = 2;          // на сколько % должны различаться размеры двух раздач 4K

    // Вид бейджа. Значения - CSS. Пустое значение: оставить стиль Lampa (для фона и цвета это её стандартный вид).
    public string list_bg { get; set; } = "";          // фон плашки на постере в списках, например "#2ecc71" или "rgba(0,0,0,.7)"
    public string list_color { get; set; } = "";       // цвет текста плашки на постере
    public string list_radius { get; set; } = ".3em";  // скругление плашки на постере
    public string list_font_size { get; set; } = "1.1em";   // размер шрифта плашки на постере
    public string full_bg { get; set; } = "";          // фон бейджа в строке рейтинга полной карточки
    public string full_color { get; set; } = "";       // цвет текста бейджа в полной карточке
    public string full_border { get; set; } = "1px solid #fff";   // рамка бейджа в полной карточке ("none" - без рамки)
    public string full_radius { get; set; } = ".2em";  // скругление бейджа в полной карточке
    public string full_font_size { get; set; } = "";   // размер шрифта бейджа в полной карточке; пусто - как у соседних элементов

    // Рейтинги и данные из kinoapi. Ключ сервера клиентам не выдаётся: запросы идут через модуль (/filmbadge/ratings).
    // Пользователь может указать в меню Lampa свой адрес и ключ Kino API: тогда его клиент ходит в свой сервис напрямую.
    // Доступ к рейтингам по группе пользователя (как quality_group, настраивается независимо от качества)
    public int ratings_group { get; set; }

    public bool ratings_enable { get; set; } = true;            // блок рейтингов (работает только при заданном kinoapi_key)
    public bool ratings_full_enable { get; set; } = true;       // false - рейтинги в полной карточке отключены для всех
    public bool ratings_list_enable { get; set; } = true;       // false - рейтинги в списках отключены для всех
    public bool ratings_own_enable { get; set; } = true;        // false - в меню Lampa нет полей "Свой Kino API" (адрес и ключ пользователя), уже введённые значения игнорируются
    public string kinoapi_url { get; set; } = "https://kinoapi.lampac.dev";
    public string kinoapi_key { get; set; } = "";               // ключ API из личного кабинета kinoapi
    public string ratings_lang { get; set; } = "ru";            // язык ответа (параметр lang)
    public int ratings_batch { get; set; } = 20;                // карточек в одном пакетном запросе (максимум у сервиса - 50; ответ ~7 КБ на карточку)
    public int ratings_gap_ms { get; set; } = 250;              // пауза между пакетными запросами клиента (лимит сервиса 8 запросов/с на IP)
    public int ratings_timeout_s { get; set; } = 10;
    public int ratings_cache_h { get; set; } = 72;              // срок хранения рейтинга в кэше клиента, часы
    public int ratings_empty_h { get; set; } = 12;              // срок хранения ответа "рейтингов нет", часы
    public int ratings_cache_max { get; set; } = 500;          // сколько карточек хранить в кэше клиента (localStorage)
    public int ratings_retry_s { get; set; } = 120;             // пауза клиента при 429/401/403/сетевой ошибке, если сервис не указал свою
    // Источники и порядок в строке: imdb, kp, tmdb. Источник, которого нет в списке, отключён для всех (и скрыт в меню).
    public string ratings_order { get; set; } = "imdb,kp,tmdb";
    // Подписи источников: пусто - подпись зависит от языка Lampa (ru/uk/en). Заданное значение одно для всех языков,
    // формат "imdb=IMDb,kp=Кинопоиск,tmdb=TMDB" (режим "название") и "imdb=IMDb,kp=КП,tmdb=TMDB" (режим "коротко").
    public string ratings_names { get; set; } = "";
    public string ratings_short { get; set; } = "";
    public int ratings_min_votes { get; set; }                  // оценка с меньшим числом голосов не показывается (0 - показывать все)
    // Цвет оценки (режим "цветная"): >= порога - цвет выше. Шкала 0-10.
    public double ratings_t_green { get; set; } = 7.5;
    public double ratings_t_lime { get; set; } = 6.5;
    public double ratings_t_orange { get; set; } = 5;
    public string ratings_c_green { get; set; } = "#5cc26a";
    public string ratings_c_lime { get; set; } = "#c5d84a";
    public string ratings_c_orange { get; set; } = "#ffa63d";
    public string ratings_c_red { get; set; } = "#ff6b5e";
    // Значения по умолчанию для меню Lampa "Качество и рейтинги" (пользователь может изменить у себя, кнопка сброса
    // возвращает к ним). Один объект на источник: full - в полной карточке, list - в списках, style - color | plain,
    // label - подпись в карточке, llabel - подпись в списках (name | short | none), prov - откуда брать оценку (auto: Lampa, затем CUB, затем FilmBadge; lampa | cub | filmbadge - только он):
    // auto (поле карточки Lampa, при его отсутствии kinoapi) | lampa | kinoapi.
    public Dictionary<string, RatingDef> ratings_def { get; set; } = new Dictionary<string, RatingDef>
    {
        ["imdb"] = new RatingDef(), ["kp"] = new RatingDef(), ["tmdb"] = new RatingDef()
    };
    // Запросы к kinoapi идут с сервера через прокси Lampac (ratings_proxy), результаты общие для всех и хранятся в файле кэша.
    public int ratings_per_min { get; set; } = 120;             // запросов /filmbadge/ratings с одного пользователя (или адреса) в минуту
    public RatingsProxyConf ratings_proxy { get; set; } = new RatingsProxyConf();
    public int ratings_server_gap_ms { get; set; } = 300;       // минимальная пауза между запросами к kinoapi (лимит сервиса 8 запросов в секунду на адрес)
    public int ratings_server_batch { get; set; } = 50;         // сколько карточек сервер собирает в один запрос к kinoapi (1-50, максимум сервиса - 50)
    public int ratings_server_window_ms { get; set; } = 300;    // сколько мс сервер копит карточки от разных клиентов перед отправкой (0 - сразу); пачка уходит раньше, если набралась
    public int ratings_rate_guard_ms { get; set; } = 1000;      // пауза перед следующим запросом, если сервис сообщил, что остаток лимита 0-1 (X-RateLimit-Remaining), мс; 0 - выключено
    public int ratings_server_fail_pause_s { get; set; } = 30;  // пауза сервера после разовой ошибки kinoapi или прокси (при отклонённом ключе и 429 пауза длиннее)
    public int ratings_ban_margin_s { get; set; } = 30;         // запас к паузе, которую назвал сервис при блокировке IP (retryAfter), сек
    public int ratings_ban_max_s { get; set; } = 3600;          // верхняя граница такой паузы, сек (защита от неверного retryAfter)
    public int ratings_server_queue { get; set; } = 30;         // сколько запросов клиентов может ждать очереди; остальные получают "повторите позже"
    public int ratings_server_cache_max { get; set; } = 50000;  // сколько карточек хранить в серверном кэше
    public int ratings_server_flush_s { get; set; } = 300;      // как часто записывать кэш рейтингов в файл (если были изменения), сек; значение читается при запуске
    public bool ratings_server_persist { get; set; } = true;    // хранить кэш в файле рядом с базой (ratings_cache.json), чтобы после перезапуска лимит не расходовался заново
    // Штатные оценки Lampa (блоки TMDB, IMDb, КП): never - не скрывать, always - скрывать всегда, ours - скрывать, если выведена наша.
    // Оценки Lampa (TMDB, IMDb, КП) выводятся самим модулем: Lampa - один из источников (данные карточки), вид задаёт меню источника.
    // true - оригинальные блоки Lampa скрыты всегда; false - не трогать (оригинальные блоки останутся рядом с нашими)
    public bool ratings_hide_lampa { get; set; } = true;
    public string ratings_list_label_font { get; set; } = ".8em";   // размер шрифта подписи источника в списках (CSS)

    // Общие выключатели функций (для всех пользователей). Каждый пользователь дополнительно может отключить
    // функцию у себя в меню Lampa "Качество и рейтинги": выключенная функция не делает запросов и не оставляет элементов.
    // Доступ по группе пользователя accsdb (как group в источниках Lampac): 0 - всем; N > 0 - только пользователям с группой не ниже N
    // Нужен включённый accsdb. Кому качество недоступно, тот не получает ни плашек, ни пунктов меню, ни ответов сервера (доступ клиент узнаёт запросом /filmbadge/access).
    public int quality_group { get; set; }

    public bool quality_enable { get; set; } = true;            // false - качество отключено для всех (плашки, поиск, отчёты)
    public bool quality_def_full { get; set; } = true;          // по умолчанию в меню: качество в полной карточке
    public bool quality_def_list { get; set; } = true;          // по умолчанию в меню: качество в списках

    // Штатная плашка качества Lampa/CUB (жёлтая в списках, "Качество: ..." в строке под названием):
    // never - не скрывать, always - скрывать всегда, ours - скрывать, если выведена наша (в строке под названием - заменять значение нашим)
    public string quality_native_hide { get; set; } = "ours";
    // Источник качества по умолчанию (пользователь меняет в меню): filmbadge - общая база, поиск и метка CUB; cub - только метка CUB, без запросов к модулю
    public string quality_source { get; set; } = "filmbadge";

    // Качество из данных CUB (поля quality / release_quality карточки) как дополнительный источник без запросов к JacRed:
    // off  - в базу ничего не пишется (источник «CUB» в меню клиента от этой настройки не зависит);
    // fill - быстро заполнять базу: CUB пишет в пустую запись, в запись без качества (парсер ничего не нашёл) и в свою метку (только повышает).
    //        Качество, найденное парсером или сервером, он не меняет. Метка остаётся «непроверенной» (в том числе 4K): поиск при следующем
    //        открытии карточки заменяет её найденным, даже на качество ниже; если ничего не найдено, остаётся метка CUB;
    // only - CUB как самостоятельный источник: заполняет пустую и повышает любую нефинальную запись (в том числе найденную парсером),
    //        4K из CUB финален, поиск при наличии метки не нужен. Действующий финальный 4K не меняется; сброшенную администратором запись
    //        и 4K с истёкшим final_ttl_d обновляет CUB (даже на качество ниже).
    public string quality_cub { get; set; } = "fill";
    // Сопоставление значений CUB (без учёта регистра) качеству модуля: "bd=1080P,webdl=720P,..."
    public string quality_cub_map { get; set; } = "4k=4K,2160p=4K,uhd=4K,bd=1080P,bdrip=720P,webdl=720P,web-dl=720P,webrip=720P,hdrip=720P,hdtv=720P,dvdrip=480P,dvd=480P,ts=TS,tc=TS,cam=CAM,camrip=CAM";
    // Для карточек не из CUB (источник TMDB и др.) метку качества берёт клиент лёгким запросом к CUB (tmdb.<cub_domain>/3/movie/<id>), только фильмы
    public bool quality_cub_fetch { get; set; } = true;
    // Фильмы из списка CUB «в высоком качестве» (uhd=true) считаются 4K: запрос по id отдаёт для них грубое webdl
    public bool quality_cub_uhd { get; set; } = true;
    public int cub_writes_per_min { get; set; } = 120;   // записей из данных CUB с одного пользователя в минуту

    // Откуда искать раздачи при открытии карточки (для всех пользователей одинаково):
    // true - сначала парсер Lampa пользователя (при ошибке - серверный поиск), false - сразу серверный поиск
    public bool parser_default { get; set; }

    // Подробные сообщения в консоль Lampac (FILMBADGE) и в консоль браузера ([FB])
    public bool debug { get; set; }

    // Срок актуальности записи, часы: карточка перепроверяется при открытии, если последняя успешная проверка
    // была раньше (любой фильм/сериал, старый или новый). Решает сервер. Финальный 4K перепроверяется реже: см. final_ttl_d.
    public int ttl_h { get; set; } = 24;

    // Срок жизни финального 4K, дни. По истечении запись перепроверяется; если найдено качество ниже (4K пропал), запись
    // заменяется найденным. Пустой результат и ошибка поиска 4K не снимают. 0 - финальный 4K не перепроверяется никогда.
    public int final_ttl_d { get; set; } = 30;


    // Защита от спама отчётами
    public int report_gap_s { get; set; } = 180;     // один клиент - одна карточка не чаще, чем раз в N секунд
    public int reports_per_min { get; set; } = 30;   // всего отчётов с одного адреса в минуту

    public string dbfile { get; set; } = "database/FilmBadge/quality.db";   // SQLite
}

// Прокси для запросов к kinoapi: те же поля, что у прокси TMDB в Lampac (useproxy, globalnameproxy, proxy.list/file/url)
public class RatingsProxyConf : Iproxy
{
    public bool useproxy { get; set; }
    public bool useproxystream { get; set; }
    public string globalnameproxy { get; set; }
    public ProxySettings proxy { get; set; }
}

public class RatingDef
{
    public bool full { get; set; } = true;
    public bool list { get; set; } = true;
    public string style { get; set; } = "color";
    public string label { get; set; } = "name";
    public string llabel { get; set; } = "short";
    public string prov { get; set; } = "auto";
}

public class QRecord
{
    public string q { get; set; }        // "4K","1080P","720P","480P","TS","CAM" или null (не найдено)
    public bool final { get; set; }      // подтверждённый 4K: перепроверяется только после final_ttl_d дней или ручного сброса
    public long t { get; set; }          // checked_at, unix секунды
    public int y { get; set; }           // год выпуска
    public bool o { get; set; }          // сериал ещё выходит
    public int v { get; set; }           // 0 - запись сброшена (нужна перепроверка), 1 - действительна
    public string s { get; set; }        // источник результата: parser / server
}

public class GetItem
{
    public string id { get; set; }
    public string cub { get; set; }           // качество из данных CUB, уже приведённое клиентом к 4K/1080P/720P/480P/TS/CAM (необязательно)
}

public class GetRequest
{
    public List<GetItem> items { get; set; }
}

public class StaleRequest
{
    public string id { get; set; }            // одна карточка (movie:123 / tv:123), включая подтверждённый 4K
    public bool all { get; set; }             // явное подтверждение массового сброса
    public bool include_final { get; set; }   // только вместе с all: сбросить и подтверждённый 4K
}

public class ReportRequest
{
    public string id { get; set; }
    public int year { get; set; }
    public string q { get; set; }
    public bool final { get; set; }
    public bool ongoing { get; set; }
    public string src { get; set; }
}

public class SearchRequest
{
    public string id { get; set; }
    public string title { get; set; }
    public string orig { get; set; }
    public int year { get; set; }
    public string lang { get; set; }
    public bool serial { get; set; }
}

public class Info
{
    public object quality { get; set; }
}

public class Result
{
    public string Tracker { get; set; }
    public string Title { get; set; }
    public long? Size { get; set; }
    public int Seeders { get; set; }
    public Info info { get; set; }
}

public class RootObject
{
    public Result[] Results { get; set; }
}
