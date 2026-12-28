namespace StatPorteria.Core.Visitas;

/// <summary>Datos que portería escribe al registrar un ingreso.</summary>
public sealed record NuevoIngreso
{
    public string? Documento { get; init; }
    public string Nombres { get; init; } = "";
    public string Apellidos { get; init; } = "";
    public long PlaceId { get; init; }
    public long? ContactId { get; init; }
    /// <summary>true cuando la persona visitada confirmó (por llamada o WhatsApp).</summary>
    public bool AutorizoVisitado { get; init; }
    /// <summary>Ley 1581: el visitante conoció el aviso de privacidad y autorizó el uso de sus datos.</summary>
    public bool AceptoDatos { get; init; }
    /// <summary>Nombre de quien autorizó cuando no fue la persona visitada.</summary>
    public string? Autorizador { get; init; }
    public bool ConVehiculo { get; init; }
    public string? Placa { get; init; }
    /// <summary>Foto ya reducida a JPG (la interfaz la prepara).</summary>
    public byte[]? FotoJpg { get; init; }
    /// <summary>Pase preautorizado con el que entra: se gasta junto con el ingreso.</summary>
    public long? PaseId { get; init; }
    public bool EsPrueba { get; init; }
}

public sealed record Visita
{
    public long Id { get; init; }
    /// <summary>Solo los últimos 4 dígitos; la cédula completa queda cifrada en la base de datos.</summary>
    public string DocumentoEnmascarado { get; init; } = "";
    public string Nombres { get; init; } = "";
    public string Apellidos { get; init; } = "";
    public long PlaceId { get; init; }
    public string Destino { get; init; } = "";
    public long? ContactId { get; init; }
    public string? Visitado { get; init; }
    public string Autorizo { get; init; } = "";
    public bool AutorizoVisitado { get; init; }
    public string? Placa { get; init; }
    public string? Foto { get; init; }
    public bool EsPrueba { get; init; }
    public DateTime Ingreso { get; init; }
    public DateTime? Salida { get; init; }
    /// <summary>Usuario que registró el ingreso (vacío en registros anteriores a los usuarios).</summary>
    public string? RegistroIngreso { get; init; }
    public string? RegistroSalida { get; init; }
    /// <summary>Portería (PC o celular) donde se registró el ingreso o la salida.</summary>
    public string? PorteriaIngreso { get; init; }
    public string? PorteriaSalida { get; init; }

    public string NombreCompleto => string.IsNullOrEmpty(Apellidos) ? Nombres : $"{Nombres} {Apellidos}";
    public bool Dentro => Salida is null;
}

/// <summary>Resultado de consultar una cédula antes de registrar el ingreso.</summary>
public sealed record ConsultaCedula(string Documento, string? Nombres, string? Apellidos, Visita? IngresoActivo)
{
    public bool Conocida => Nombres is not null;
}

public sealed record FiltroVisitas
{
    public string? Texto { get; init; }
    public string? Documento { get; init; }
    /// <summary>Placa completa o parte de ella (sin importar espacios, guiones ni mayúsculas).</summary>
    public string? Placa { get; init; }
    public bool SoloDentro { get; init; }
    public int Limite { get; init; } = 300;
}
