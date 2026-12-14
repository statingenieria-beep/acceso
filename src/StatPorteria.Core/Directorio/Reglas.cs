using System.Text.RegularExpressions;
using StatPorteria.Core.Common;

namespace StatPorteria.Core.Directorio;

/// <summary>Reglas de validación del directorio (heredadas de la v0.11).</summary>
public static partial class Reglas
{
    public const int MaxLabel = 60;
    public const int MaxName = 100;
    public const int MaxPhone = 30;
    public const int MaxEmail = 254;

    public static string Label(string? value)
    {
        var text = Required(value, "el nombre o número del lugar", MaxLabel);
        return text;
    }

    public static string FullName(string? value)
    {
        var text = Required(value, "el nombre del contacto", MaxName);
        if (!PersonName().IsMatch(text) || !Letter().IsMatch(text))
            throw new ValidationException("Revisa el nombre del contacto: escribe solo el nombre, sin números ni documentos.");
        return text;
    }

    public static string Phone(string? value)
    {
        var text = Required(value, "el teléfono", MaxPhone);
        if (!PhoneChars().IsMatch(text) || Digits(text).Length < 7)
            throw new ValidationException("Escribe un teléfono válido.");
        return text;
    }

    public static string? Email(string? value, bool required)
    {
        var text = TextKeys.Clean(value);
        if (text.Length == 0)
        {
            if (required)
                throw new ValidationException("Para avisos por correo escribe el correo del contacto.");
            return null;
        }
        if (text.Length > MaxEmail || !EmailPattern().IsMatch(text))
            throw new ValidationException("Escribe un correo válido, sin espacios ni nombre visible.");
        return text;
    }

    /// <summary>
    /// Devuelve el número listo para wa.me (solo dígitos con indicativo) o lanza error.
    /// Acepta celular colombiano de 10 dígitos (3XXXXXXXXX), 573XXXXXXXXX o internacional con +.
    /// </summary>
    public static string WhatsAppNumber(string phone)
    {
        var text = TextKeys.Clean(phone);
        if (text.Contains('x', StringComparison.OrdinalIgnoreCase) || !WhatsAppChars().IsMatch(text))
            throw new ValidationException("Para WhatsApp usa un móvil sin extensión, con indicativo internacional si no es colombiano.");

        var digits = Digits(text);
        if (ColombianMobile().IsMatch(digits)) return "57" + digits;
        if (ColombianMobileWithCode().IsMatch(digits)) return digits;
        if (text.StartsWith('+') && International().IsMatch(digits)) return digits;

        throw new ValidationException("Para WhatsApp escribe un celular colombiano de 10 dígitos o el número internacional con + y el indicativo.");
    }

    private static string Required(string? value, string field, int max)
    {
        var text = TextKeys.Clean(value);
        if (text.Length == 0)
            throw new ValidationException($"Escribe {field}.");
        if (text.Length > max)
            throw new ValidationException($"Escribe {field}: máximo {max} caracteres.");
        if (text.Any(char.IsControl))
            throw new ValidationException($"{Capitalize(field)} contiene caracteres no válidos.");
        return text;
    }

    private static string Capitalize(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    private static string Digits(string text) => NonDigits().Replace(text, string.Empty);

    [GeneratedRegex(@"\A[\p{L}\p{M} .'-]+\z")]
    private static partial Regex PersonName();

    [GeneratedRegex(@"\p{L}")]
    private static partial Regex Letter();

    [GeneratedRegex(@"\A[0-9+(). xX-]+\z")]
    private static partial Regex PhoneChars();

    [GeneratedRegex(@"\A\+?[0-9(). -]+\z")]
    private static partial Regex WhatsAppChars();

    [GeneratedRegex(@"[^0-9]")]
    private static partial Regex NonDigits();

    [GeneratedRegex(@"\A3[0-9]{9}\z")]
    private static partial Regex ColombianMobile();

    [GeneratedRegex(@"\A573[0-9]{9}\z")]
    private static partial Regex ColombianMobileWithCode();

    [GeneratedRegex(@"\A[1-9][0-9]{7,14}\z")]
    private static partial Regex International();

    [GeneratedRegex(@"\A[A-Za-z0-9.!#$%&'*+/=?^_`{|}~-]+@[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,63}\z")]
    private static partial Regex EmailPattern();
}
