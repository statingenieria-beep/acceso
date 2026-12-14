using StatPorteria.Core.Common;
using StatPorteria.Core.Directorio;

namespace StatPorteria.Core.Tests;

public class ReglasTests
{
    [Theory]
    [InlineData("3001234567", "573001234567")]
    [InlineData("300 123 4567", "573001234567")]
    [InlineData("+57 300 123 4567", "573001234567")]
    [InlineData("573001234567", "573001234567")]
    [InlineData("+1 (305) 555-0100", "13055550100")]
    public void WhatsApp_acepta_moviles_validos(string input, string expected) =>
        Assert.Equal(expected, Reglas.WhatsAppNumber(input));

    [Theory]
    [InlineData("6011234567")]      // fijo de Bogotá
    [InlineData("300 123 4567 x2")]  // extensión
    [InlineData("13055550100")]      // internacional sin +
    public void WhatsApp_rechaza_no_moviles(string input) =>
        Assert.Throws<ValidationException>(() => Reglas.WhatsAppNumber(input));

    [Theory]
    [InlineData("Ana María Pérez")]
    [InlineData("O'Neil Smith-Gómez")]
    public void Nombre_valido(string name) => Assert.Equal(name, Reglas.FullName(name));

    [Theory]
    [InlineData("Ana 123")]
    [InlineData("   ")]
    [InlineData("...")]
    public void Nombre_invalido(string name) =>
        Assert.Throws<ValidationException>(() => Reglas.FullName(name));

    [Fact]
    public void Correo_obligatorio_si_acepta_avisos() =>
        Assert.Throws<ValidationException>(() => Reglas.Email("", required: true));

    [Theory]
    [InlineData("ana@correo.com")]
    [InlineData("ana.perez+porteria@empresa.com.co")]
    public void Correo_valido(string email) => Assert.Equal(email, Reglas.Email(email, required: false));

    [Theory]
    [InlineData("Ana <ana@correo.com>")]
    [InlineData("ana@correo")]
    [InlineData("ana @correo.com")]
    public void Correo_invalido(string email) =>
        Assert.Throws<ValidationException>(() => Reglas.Email(email, required: false));

    [Fact]
    public void Claves_ignoran_tildes_mayusculas_y_espacios() =>
        Assert.Equal(TextKeys.Key("Torre A - 0203"), TextKeys.Key("  torre  á-0203 "));
}
