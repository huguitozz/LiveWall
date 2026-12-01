using System;

namespace LiveWall.Services;

/// <summary>Localización simple Español / Inglés.</summary>
public static class Loc
{
    public static string Current { get; private set; } = "es";
    public static bool IsEnglish => Current == "en";

    public static void SetLanguage(string? lang)
    {
        Current = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "es";
    }

    public static string T(string es, string en) => IsEnglish ? en : es;
}
