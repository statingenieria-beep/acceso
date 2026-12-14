using StatPorteria.Core.Visitas;

namespace StatPorteria.Core.Correspondencia;

public enum CanalAviso
{
    WhatsApp,
    Correo,
}

public sealed record NuevaCorrespondencia
{
    public long PlaceId { get; init; }
    public long ContactId { get; init; }
    public string? Remitente { get; init; }
    public string Descripcion { get; init; } = "";
    public string? Guia { get; init; }
    public bool EsPrueba { get; init; }
}

public sealed record Envio
{
    public long Id { get; init; }
    public long PlaceId { get; init; }
    public string Destino { get; init; } = "";
    public long ContactId { get; init; }
    public string Destinatario { get; init; } = "";
    public string? Remitente { get; init; }
    public string Descripcion { get; init; } = "";
    public string? Guia { get; init; }
    public bool EsPrueba { get; init; }
    public DateTime Recibido { get; init; }
    public DateTime? Entregado { get; init; }
    public string? EntregadoA { get; init; }
    public DateTime? UltimoAviso { get; init; }
    public CanalAviso? CanalUltimoAviso { get; init; }
    public int Avisos { get; init; }
    /// <summary>Usuario que recibió en portería (vacío en registros anteriores a los usuarios).</summary>
    public string? RecibidoPor { get; init; }
    public string? EntregadoPor { get; init; }

    public bool Pendiente => Entregado is null;
    public string Estado => Entregado is not null ? "Entregado" : Avisos > 0 ? "Avisado" : "Pendiente";
}

/// <summary>Borrador de aviso. La app solo lo abre o lo copia; nunca lo envía sola.</summary>
public sealed record BorradorAviso(CanalAviso Canal, string Direccion, string Asunto, string Mensaje, string Enlace);

public sealed record FiltroEnvios
{
    public string? Texto { get; init; }
    public bool SoloPendientes { get; init; }
    public int Limite { get; init; } = 300;
}
