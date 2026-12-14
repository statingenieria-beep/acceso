namespace StatPorteria.Core.Common;

/// <summary>Error de datos que se muestra tal cual al usuario de portería.</summary>
public sealed class ValidationException(string message) : Exception(message);
