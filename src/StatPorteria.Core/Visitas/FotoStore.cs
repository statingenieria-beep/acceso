using StatPorteria.Core.Common;

namespace StatPorteria.Core.Visitas;

/// <summary>
/// Guarda las fotos de visitantes cifradas (AES-256-GCM) en una carpeta junto a la base de datos,
/// para que la base de datos se mantenga liviana y rápida.
/// </summary>
public sealed class FotoStore(string carpetaBase, Cifrador cifrador)
{
    public const int MaxBytes = 3 * 1024 * 1024;
    public const string ExtensionCifrada = ".stf";

    private readonly string _base = Path.GetFullPath(carpetaBase);

    public string Guardar(byte[] jpg, DateTime fechaUtc)
    {
        if (jpg.Length < 4 || jpg[0] != 0xFF || jpg[1] != 0xD8)
            throw new ValidationException("La foto no es un JPG válido.");
        if (jpg.Length > MaxBytes)
            throw new ValidationException("La foto es demasiado grande después de reducirla.");

        var relative = Path.Combine("Fotos", fechaUtc.ToString("yyyy"), fechaUtc.ToString("MM"),
            Guid.NewGuid().ToString("N") + ExtensionCifrada);
        var full = Ruta(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, cifrador.Cifrar(jpg));
        return relative.Replace('\\', '/');
    }

    /// <summary>Devuelve el JPG de una foto guardada (descifrado en memoria, nunca en disco).</summary>
    public byte[] Leer(string relative)
    {
        var bytes = File.ReadAllBytes(Ruta(relative));
        return relative.EndsWith(ExtensionCifrada, StringComparison.OrdinalIgnoreCase) ? cifrador.Descifrar(bytes) : bytes;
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
