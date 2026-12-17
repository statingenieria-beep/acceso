using StatPorteria.Server.Licencias;

namespace StatPorteria.Server.Seguridad;

/// <summary>Cifra secretos que el servidor guarda en la base (p. ej. la clave de cada portería en la nube) con la clave maestra.</summary>
public sealed class Cofre(string claveMaestra)
{
    private readonly byte[] _llave = FirmaLicencias.DerivarLlave(claveMaestra);

    public byte[] Cifrar(byte[] datos) => FirmaLicencias.Cifrar(datos, _llave);

    public byte[] Descifrar(byte[] blob) => FirmaLicencias.Descifrar(blob, _llave);
}
