// FilmBadge - Lampac module: video quality badges and ratings
// Copyright (C) 2026 Viacheslav-Sh1
// SPDX-License-Identifier: AGPL-3.0-or-later
// This program is free software: you can redistribute it and/or modify it under the terms of
// the GNU Affero General Public License as published by the Free Software Foundation, either
// version 3 of the License, or (at your option) any later version. It is distributed WITHOUT ANY
// WARRANTY. See the LICENSE file or <https://www.gnu.org/licenses/>.

using System;

namespace FilmBadge;

/// <summary>
/// Решение о доступе к функции FilmBadge (качество или рейтинги) по порогу группы.
/// Пользователя находит штатный accsdb Lampac (CoreInit.conf.accsdb.findUser), здесь только правило.
/// </summary>
public static class AccessRule
{
    /// <summary>
    /// threshold <= 0 - доступ всем (в том числе неавторизованным). Иначе нужен включённый accsdb и найденный пользователь,
    /// не заблокированный, со сроком доступа, который не истёк, и группой не ниже порога.
    /// </summary>
    public static bool Decide(int threshold, bool accsdbEnabled, bool userFound, bool banned, DateTime expires, int group, DateTime now, out string reason)
    {
        if (threshold <= 0) { reason = "порог 0: доступ всем"; return true; }
        if (!accsdbEnabled) { reason = "accsdb выключен: идентификатор пользователя не подтверждён"; return false; }
        if (!userFound) { reason = "пользователь не найден (не авторизован)"; return false; }
        if (banned) { reason = "пользователь заблокирован"; return false; }
        if (expires < now) { reason = "срок доступа истёк"; return false; }
        if (group < threshold) { reason = $"группа {group} ниже порога {threshold}"; return false; }
        reason = $"группа {group} не ниже порога {threshold}";
        return true;
    }
}
