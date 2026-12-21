using Ferreteria.Models;
using Ferreteria.Services;

namespace Ferreteria.Tests;

public class RutChilenoTests
{
    private readonly RutChilenoAttribute _rut = new();

    [Theory]
    [InlineData("12345678-5")]
    [InlineData("11111111-1")]
    [InlineData("7654321-6")]    // 7 dígitos
    [InlineData("10000013-K")]
    [InlineData("10000013-k")]
    [InlineData(" 12345678-5 ")]
    [InlineData("")]             // es opcional
    [InlineData(null)]
    public void Acepta(string? rut) => Assert.True(_rut.IsValid(rut));

    [Theory]
    [InlineData("12345678-9")]   // dígito verificador incorrecto
    [InlineData("12.345.678-5")] // con puntos
    [InlineData("123456785")]    // sin guion
    [InlineData("123456-0")]
    [InlineData("abcdefgh-1")]
    public void Rechaza(string rut) => Assert.False(_rut.IsValid(rut));
}

public class EnviosTests
{
    private const string Santiago = "Metropolitana de Santiago", Magallanes = "Magallanes y de la Antártica Chilena";

    [Theory]
    [InlineData(Santiago, 49_999, 4990)]
    [InlineData(Santiago, 50_000, 0)]
    [InlineData(Magallanes, 49_999, 12990)]
    [InlineData(Magallanes, 50_000, 6495)]          // región extrema: 50% en vez de gratis
    [InlineData("Región inventada", 10_000, 4990)]  // usa la tarifa por defecto
    public void Costo_de_despacho(string region, int subtotal, int esperado) =>
        Assert.Equal(esperado, Envios.Costo(region, subtotal, gratisDesde: 50_000));

    [Fact]
    public void Estan_las_16_regiones() => Assert.Equal(16, Envios.Regiones.Select(r => r.Nombre).Distinct().Count());

    [Theory]
    [InlineData("2026-12-21 10:00", 1, "2026-12-22")] // lunes en la mañana
    [InlineData("2026-12-21 14:00", 1, "2026-12-23")] // desde las 14:00 se procesa al día siguiente
    [InlineData("2026-12-25 10:00", 1, "2026-12-26")] // el sábado cuenta
    [InlineData("2026-12-26 10:00", 1, "2026-12-28")] // salta el domingo
    [InlineData("2026-12-26 15:00", 2, "2026-12-30")]
    public void Dias_habiles(string desde, int dias, string esperado) =>
        Assert.Equal(DateTime.Parse(esperado), Envios.SumarDiasHabiles(DateTime.Parse(desde), dias));
}

public class TextoTests
{
    [Theory]
    [InlineData("=SUMA(A1)", "\"'=SUMA(A1)\"")]
    [InlineData("+56912345678", "\"'+56912345678\"")]
    [InlineData("-1", "\"'-1\"")]
    [InlineData("@cmd", "\"'@cmd\"")]
    [InlineData("dijo \"hola\"", "\"dijo \"\"hola\"\"\"")]
    [InlineData("normal", "\"normal\"")]
    [InlineData(null, "\"\"")]
    public void CeldaCsv_neutraliza_formulas(string? valor, string esperado) => Assert.Equal(esperado, Texto.CeldaCsv(valor));

    [Fact]
    public void Limpiar_quita_caracteres_invisibles_y_recorta()
    {
        Assert.Equal("hola mundo", Texto.Limpiar("  ho​la\u0007 mundo ", 50));
        Assert.Equal("a\n\nb", Texto.Limpiar("a\r\n\r\n\r\n\r\nb", 50));
        Assert.Equal("abc", Texto.Limpiar("abcdef", 3));
        Assert.Null(Texto.Limpiar(" ​ ", 50));
    }
}

public class OrigenHttpsTests
{
    [Theory]
    [InlineData("https://webpay3g.transbank.cl", "https://webpay3g.transbank.cl")]
    [InlineData("https://webpay3g.transbank.cl/ruta; script-src *", "https://webpay3g.transbank.cl")] // no puede agregar reglas a la CSP
    [InlineData("http://webpay3g.transbank.cl", null)]
    [InlineData("webpay", null)]
    [InlineData(null, null)]
    public void Solo_deja_el_origen(string? url, string? esperado) => Assert.Equal(esperado, Seguridad.OrigenHttps(url));
}
