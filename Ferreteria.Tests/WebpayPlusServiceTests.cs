using System.Net;
using System.Text;
using Ferreteria.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Ferreteria.Tests;

/// <summary>Prueba la integración con Webpay con respuestas falsas: nunca se conecta a Transbank.</summary>
public class WebpayPlusServiceTests
{
    private const string Aprobada = """{"status":"AUTHORIZED","response_code":0,"amount":12990,"buy_order":"F1","card_detail":{"card_number":"6623"}}""";
    private const string EnCurso = """{"status":"INITIALIZED","amount":12990,"buy_order":"F1"}""";
    private const string NoEncontrada = """{"error_message":"Invalid value for parameter: token"}""";
    private const string DevolucionOk = """{"type":"REVERSED"}""";

    private class TransbankFalso : HttpMessageHandler
    {
        private readonly Dictionary<string, (int Codigo, string Cuerpo)> _respuestas = new();
        public List<string> Llamadas { get; } = new();

        /// <summary>operacion: "PUT" (confirmar), "GET" (estado) o "POST" (devolver). Sin respuesta definida = sin conexión.</summary>
        public TransbankFalso Responde(string operacion, int codigo, string cuerpo) { _respuestas[operacion] = (codigo, cuerpo); return this; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage solicitud, CancellationToken token)
        {
            Llamadas.Add(solicitud.Method.Method);
            if (!_respuestas.TryGetValue(solicitud.Method.Method, out var r)) throw new HttpRequestException("sin conexión");
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)r.Codigo) { Content = new StringContent(r.Cuerpo, Encoding.UTF8, "application/json") });
        }
    }

    private static WebpayPlusService Crear(TransbankFalso transbank) => new(new HttpClient(transbank),
        Options.Create(new OpcionesPago { Modo = "Webpay", CodigoComercio = "1", ApiKeySecret = "x" }), NullLogger<WebpayPlusService>.Instance);

    [Fact]
    public async Task Confirmar_un_pago_aprobado()
    {
        var r = await Crear(new TransbankFalso().Responde("PUT", 200, Aprobada)).ConfirmarTransaccionAsync("abc");
        Assert.True(r.Aprobado);
        Assert.Equal((12990, "F1", "6623"), (r.Monto, r.OrdenCompra, r.UltimosDigitosTarjeta));
    }

    [Fact]
    public async Task Confirmar_un_pago_rechazado_por_el_banco()
    {
        var r = await Crear(new TransbankFalso().Responde("PUT", 200, """{"status":"FAILED","response_code":-1,"amount":12990,"buy_order":"F1"}""")).ConfirmarTransaccionAsync("abc");
        Assert.False(r.Aprobado);
        Assert.NotEqual(ResultadoPago.ErrorComunicacion, r.Estado);
    }

    [Fact]
    public async Task Si_la_confirmacion_falla_consulta_el_estado_real()
    {
        var transbank = new TransbankFalso().Responde("PUT", 500, "").Responde("GET", 200, Aprobada);
        Assert.True((await Crear(transbank).ConfirmarTransaccionAsync("abc")).Aprobado);
        Assert.Equal(new[] { "PUT", "GET" }, transbank.Llamadas);
    }

    [Theory]
    [InlineData(401, ResultadoPago.ErrorComunicacion)] // llaves incorrectas: no se sabe si se pagó
    [InlineData(429, ResultadoPago.ErrorComunicacion)]
    [InlineData(503, ResultadoPago.ErrorComunicacion)]
    [InlineData(404, ResultadoPago.NoEncontrada)]
    [InlineData(422, ResultadoPago.NoEncontrada)]
    public async Task Consultar_distingue_un_rechazo_de_no_saber(int codigo, string esperado)
    {
        var r = await Crear(new TransbankFalso().Responde("GET", codigo, NoEncontrada)).ConsultarEstadoAsync("abc");
        Assert.False(r.Aprobado);
        Assert.Equal(esperado, r.Estado);
    }

    [Fact]
    public async Task Sin_conexion_no_se_sabe_el_resultado() =>
        Assert.Equal(ResultadoPago.ErrorComunicacion, (await Crear(new TransbankFalso()).ConfirmarTransaccionAsync("abc")).Estado);

    [Theory]
    [InlineData("")]
    [InlineData("abc/../otro")]
    [InlineData("abc?x=1")]
    public async Task Un_token_con_formato_invalido_no_llega_a_Transbank(string token)
    {
        var transbank = new TransbankFalso().Responde("PUT", 200, Aprobada).Responde("GET", 200, Aprobada);
        Assert.False((await Crear(transbank).ConfirmarTransaccionAsync(token)).Aprobado);
        Assert.Empty(transbank.Llamadas);
    }

    [Theory]
    [InlineData("""{"type":"REVERSED"}""", true)]
    [InlineData("""{"type":"NULLIFIED","response_code":0}""", true)]
    [InlineData("""{"type":"NULLIFIED","response_code":-1}""", false)]
    public async Task Devolver_segun_la_respuesta(string cuerpo, bool esperado) =>
        Assert.Equal(esperado, await Crear(new TransbankFalso().Responde("GET", 200, Aprobada).Responde("POST", 200, cuerpo)).DevolverAsync("abc", 12990));

    [Theory]
    [InlineData("REVERSED")]
    [InlineData("NULLIFIED")]
    public async Task Devolver_no_repite_una_devolucion_ya_hecha(string estado)
    {
        var transbank = new TransbankFalso().Responde("GET", 200, $$"""{"status":"{{estado}}"}""").Responde("POST", 200, DevolucionOk);
        Assert.True(await Crear(transbank).DevolverAsync("abc", 12990));
        Assert.DoesNotContain("POST", transbank.Llamadas);
    }

    [Fact]
    public async Task Devolver_no_pide_dinero_de_un_pago_sin_terminar()
    {
        var transbank = new TransbankFalso().Responde("GET", 200, EnCurso).Responde("POST", 200, DevolucionOk);
        Assert.False(await Crear(transbank).DevolverAsync("abc", 12990));
        Assert.DoesNotContain("POST", transbank.Llamadas);
    }

    /// <summary>Transbank solo informa el estado durante 7 días. Después, la devolución igual se tiene que intentar.</summary>
    [Fact]
    public async Task Devolver_intenta_aunque_el_estado_ya_no_se_pueda_consultar() =>
        Assert.True(await Crear(new TransbankFalso().Responde("GET", 422, NoEncontrada).Responde("POST", 200, DevolucionOk)).DevolverAsync("abc", 12990));

    [Fact]
    public async Task Devolver_sin_conexion_queda_pendiente() => Assert.False(await Crear(new TransbankFalso()).DevolverAsync("abc", 12990));
}
