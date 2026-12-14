namespace StatPorteria.Core.Directorio;

public enum PlaceKind
{
    Apartamento = 1,
    Oficina = 2,
}

public enum ContactKind
{
    Residente = 1,
    Empleado = 2,
}

/// <summary>Apartamento u oficina que portería puede elegir como destino.</summary>
public sealed record Place
{
    public long Id { get; init; }
    public PlaceKind Kind { get; init; }
    public string Label { get; init; } = string.Empty;
    public bool Active { get; init; } = true;

    public string DisplayName => $"{Kind} {Label}";
}

/// <summary>Residente o empleado asociado a un destino.</summary>
public sealed record Contact
{
    public long Id { get; init; }
    public long PlaceId { get; init; }
    public ContactKind Kind { get; init; }
    public string FullName { get; init; } = string.Empty;
    public string Phone { get; init; } = string.Empty;
    public string? Email { get; init; }
    public bool WhatsAppOptIn { get; init; }
    public bool EmailOptIn { get; init; }
    public bool Active { get; init; } = true;
}
