using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace StatPorteria.Core.Common;

/// <summary>
/// Normaliza textos para comparar nombres sin importar mayúsculas, tildes ni espacios repetidos.
/// "Torre A - 0203" y "torre a-0203" producen la misma clave.
/// </summary>
public static partial class TextKeys
{
    public static string Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : Spaces().Replace(value.Trim(), " ");

    public static string Key(string? value)
    {
        var text = Clean(value);
        if (text.Length == 0) return text;

        var decomposed = text.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                builder.Append(c);
        }

        var key = builder.ToString().Normalize(NormalizationForm.FormC).ToUpperInvariant();
        return SpacedDash().Replace(key, "-");
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\s*-\s*")]
    private static partial Regex SpacedDash();
}
