using System;
using System.Collections.Generic;
using System.Linq;
using LiveWall.Models;

namespace LiveWall.Services;

public static class ScheduleHelper
{
    /// <summary>Acepta «8:00», «08:00» o «8.30». Devuelve false si no es una hora válida.</summary>
    public static bool TryParseTime(string? text, out TimeSpan time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split(':', '.');
        if (parts.Length != 2) return false;
        if (!int.TryParse(parts[0], out int h) || !int.TryParse(parts[1], out int m)) return false;
        if (h < 0 || h > 23 || m < 0 || m > 59) return false;
        time = new TimeSpan(h, m, 0);
        return true;
    }

    public static string Format(TimeSpan t) => $"{t.Hours:00}:{t.Minutes:00}";

    /// <summary>Franjas válidas (hora correcta y vídeo elegido) ordenadas por hora de inicio.</summary>
    public static List<(ScheduleSlot Slot, TimeSpan Start)> Valid(IEnumerable<ScheduleSlot> slots) =>
        slots.Where(s => !string.IsNullOrEmpty(s.Video))
             .Select(s => (Slot: s, Ok: TryParseTime(s.Start, out var t), T: t))
             .Where(x => x.Ok)
             .Select(x => (Slot: x.Slot, Start: x.T))
             .OrderBy(x => x.Start)
             .ToList();

    /// <summary>La franja que toca a esa hora: la última que ya empezó (o la última del día anterior).</summary>
    public static (ScheduleSlot Slot, TimeSpan Start)? GetActive(IEnumerable<ScheduleSlot> slots, TimeSpan now)
    {
        var valid = Valid(slots);
        if (valid.Count == 0) return null;
        for (int i = valid.Count - 1; i >= 0; i--)
            if (valid[i].Start <= now) return valid[i];
        return valid[^1];
    }
}
