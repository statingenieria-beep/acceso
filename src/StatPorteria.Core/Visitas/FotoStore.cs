using StatPorteria.Core.Common;

namespace StatPorteria.Core.Visitas;

/// <summary>
/// Guarda las fotos de visitantes como archivos JPG en una carpeta junto a la base de datos,
/// para que la base de datos se mantenga liviana y rápida.
/// </summary>
public sealed class FotoStore(string carpetaBase)
{
    public const int MaxBytes = 3 * 1024 * 1024;

    private readonly string _base = Path.GetFullPath(carpetaBase);

    public string Guardar(byte[] jpg, DateTime fechaUtc)
    {
        if (jpg.Length < 4 || jpg[0] != 0xFF || jpg[1] != 0xD8)
            throw new ValidationException("La foto no es un JPG válido.");
        if (jpg.Length > MaxBytes)
            throw new ValidationException("La foto es demasiado grande después de reducirla.");

        var relative = Path.Combine("Fotos", fechaUtc.ToString("yyyy"), fechaUtc.ToString("MM"),
            Guid.NewGuid().ToString("N") + ".jpg");
        var full = Ruta(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, jpg);
        return relative.Replace('\\', '/');
    }

    /// <summary>Ruta completa de una foto guardada; rechaza rutas fuera de la carpeta de datos.</summary>
    public string Ruta(string relative)
    {
        var full = Path.GetFullPath(Path.Combine(_base, relative));
        var root = _base.EndsWith(Path.DirectorySeparatorChar) ? _base : _base + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Ruta de foto no válida.");
        return full;
    }

    public void Borrar(string? relative)
    {
        if (string.IsNullOrEmpty(relative)) return;
        try { File.Delete(Ruta(relative)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
