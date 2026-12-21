using System.Diagnostics.CodeAnalysis;
using Ferreteria.Data;
using Ferreteria.Models;
using Ferreteria.Models.ViewModels;
using Ferreteria.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Testcontainers.MsSql;

namespace Ferreteria.Tests;

/// <summary>
/// SQL Server temporal en Docker, solo para las pruebas: se crea al empezar y se borra al terminar.
/// Hace falta uno real porque una base en memoria no ejecuta los UPDATE atómicos que protegen el stock.
/// </summary>
public class BaseTemporal : IAsyncLifetime
{
    private readonly MsSqlContainer _sql = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
    private readonly IDataProtectionProvider _proteccion = new EphemeralDataProtectionProvider();

    public ApplicationDbContext NuevoContexto() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlServer(_sql.GetConnectionString()).Options, _proteccion);

    public async Task InitializeAsync()
    {
        await _sql.StartAsync();
        await using var db = NuevoContexto();
        await db.Database.EnsureCreatedAsync();
        db.Categorias.Add(new Categoria { Nombre = "Pruebas" });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => _sql.DisposeAsync().AsTask();
}

[Trait("Categoria", "BaseDeDatos")]
public class PedidoServiceTests : IClassFixture<BaseTemporal>
{
    private const int Precio = 10_000, StockInicial = 5;
    private readonly BaseTemporal _base;
    private readonly PasarelaFalsa _pasarela = new();
    private readonly ColaCorreos _cola = new(NullLogger<ColaCorreos>.Instance);

    public PedidoServiceTests(BaseTemporal bd) => _base = bd;

    // ---------- Comprar ----------

    [Fact]
    public async Task Crear_pedido_reserva_el_stock_y_usa_el_precio_de_la_base()
    {
        var producto = await CrearProductoAsync();
        var pedido = await ComprarAsync(producto, 2);

        Assert.Equal(EstadoPedido.PendientePago, pedido.Estado);
        Assert.Equal(2 * Precio, pedido.Total);
        Assert.True(pedido.OrdenCompra.Length <= 26, "Webpay acepta máximo 26 caracteres");
        Assert.Equal(StockInicial - 2, await StockAsync(producto));
    }

    [Fact]
    public async Task No_se_vende_mas_que_el_stock_aunque_compren_a_la_vez()
    {
        var producto = await CrearProductoAsync(stock: 3);

        var compras = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => IntentarCompraAsync(producto, 1)));

        Assert.Equal(3, compras.Count(p => p is not null));
        Assert.Equal(0, await StockAsync(producto));
    }

    // ---------- Pagar ----------

    [Fact]
    public async Task Pago_aprobado_confirma_el_pedido_y_envia_el_comprobante()
    {
        var pedido = await ComprarAsync(await CrearProductoAsync(), 1);

        await ConServicioAsync(pedido.Id, (s, p) => s.AplicarResultadoPagoAsync(p, Aprobado(p), "Webpay"));

        Assert.Equal(EstadoPedido.Pagado, (await LeerAsync(pedido.Id)).Estado);
        var correo = Assert.Single(await CorreosAsync());
        Assert.Equal("cliente@example.com", correo.Para);
        Assert.Contains(pedido.OrdenCompra, correo.Asunto);
    }

    [Fact]
    public async Task Dos_confirmaciones_a_la_vez_cuentan_una_sola_vez()
    {
        var producto = await CrearProductoAsync();
        var pedido = await ComprarAsync(producto, 1);

        // Cada solicitud lee el pedido como pendiente antes de que la otra lo confirme
        await using var db1 = _base.NuevoContexto();
        await using var db2 = _base.NuevoContexto();
        var (p1, p2) = (await db1.Pedidos.SingleAsync(p => p.Id == pedido.Id), await db2.Pedidos.SingleAsync(p => p.Id == pedido.Id));
        await Task.WhenAll(
            Servicio(db1).AplicarResultadoPagoAsync(p1, Aprobado(p1), "Webpay"),
            Servicio(db2).AplicarResultadoPagoAsync(p2, Aprobado(p2), "Webpay"));

        var final = await LeerAsync(pedido.Id);
        Assert.Equal(EstadoPedido.Pagado, final.Estado);
        Assert.Null(final.EstadoDevolucion);
        Assert.Equal(StockInicial - 1, await StockAsync(producto));
        Assert.Single(await CorreosAsync());
        Assert.Equal(0, _pasarela.Devoluciones);
    }

    [Theory]
    [InlineData(-1, null)]       // monto distinto
    [InlineData(0, "OTRA-ORDEN")]
    public async Task Pago_que_no_coincide_con_el_pedido_no_se_acepta(int diferencia, string? orden)
    {
        var producto = await CrearProductoAsync();
        var pedido = await ComprarAsync(producto, 1);

        await ConServicioAsync(pedido.Id, (s, p) =>
        {
            var r = Aprobado(p);
            r.Monto += diferencia;
            r.OrdenCompra = orden ?? r.OrdenCompra;
            return s.AplicarResultadoPagoAsync(p, r, "Webpay");
        });

        Assert.Equal(EstadoPedido.Rechazado, (await LeerAsync(pedido.Id)).Estado);
        Assert.Equal(StockInicial, await StockAsync(producto));
        Assert.Empty(await CorreosAsync());
    }

    [Theory]
    [InlineData(ResultadoPago.ErrorComunicacion)]
    [InlineData(ResultadoPago.EnCurso)]
    public async Task Sin_resultado_claro_el_pedido_no_cambia(string estado)
    {
        var producto = await CrearProductoAsync();
        var pedido = await ComprarAsync(producto, 1);

        await ConServicioAsync(pedido.Id, (s, p) => s.AplicarResultadoPagoAsync(p, ResultadoPago.SinResultado(estado), "Webpay"));

        Assert.Equal(EstadoPedido.PendientePago, (await LeerAsync(pedido.Id)).Estado);
        Assert.Equal(StockInicial - 1, await StockAsync(producto));
    }

    [Fact]
    public async Task Pago_que_llega_cuando_el_pedido_ya_se_anulo_se_devuelve()
    {
        var producto = await CrearProductoAsync();
        var pedido = await ComprarAsync(producto, 1);

        await using var db = _base.NuevoContexto();
        var leidoAntes = await db.Pedidos.SingleAsync(p => p.Id == pedido.Id);
        await ConServicioAsync(pedido.Id, (s, p) => s.AnularAsync(p));
        await Servicio(db).AplicarResultadoPagoAsync(leidoAntes, Aprobado(leidoAntes), "Webpay");

        var final = await LeerAsync(pedido.Id);
        Assert.Equal(EstadoPedido.Anulado, final.Estado);
        Assert.Equal(EstadoDevolucion.Realizada, final.EstadoDevolucion);
        Assert.Equal(1, _pasarela.Devoluciones);
        Assert.Equal(StockInicial, await StockAsync(producto)); // el stock vuelve una sola vez
    }

    // ---------- Anular ----------

    [Fact]
    public async Task Dos_anulaciones_a_la_vez_devuelven_el_stock_una_sola_vez()
    {
        var producto = await CrearProductoAsync();
        var pedido = await ComprarAsync(producto, 2);

        await using var db1 = _base.NuevoContexto();
        await using var db2 = _base.NuevoContexto();
        var (p1, p2) = (await db1.Pedidos.SingleAsync(p => p.Id == pedido.Id), await db2.Pedidos.SingleAsync(p => p.Id == pedido.Id));
        await Task.WhenAll(Servicio(db1).AnularAsync(p1), Servicio(db2).AnularAsync(p2));

        Assert.Equal(EstadoPedido.Anulado, (await LeerAsync(pedido.Id)).Estado);
        Assert.Equal(StockInicial, await StockAsync(producto));
    }

    [Theory]
    [InlineData(ResultadoPago.EnCurso, ResultadoAnulacion.Anulado, EstadoPedido.Anulado, StockInicial)]
    [InlineData(ResultadoPago.NoEncontrada, ResultadoAnulacion.Anulado, EstadoPedido.Anulado, StockInicial)]
    [InlineData(ResultadoPago.ErrorComunicacion, ResultadoAnulacion.SinRespuesta, EstadoPedido.PendientePago, StockInicial - 1)]
    [InlineData("AUTHORIZED", ResultadoAnulacion.EstabaPagado, EstadoPedido.Pagado, StockInicial - 1)]
    public async Task Antes_de_anular_un_pendiente_se_pregunta_a_la_pasarela(string estado, ResultadoAnulacion esperado, EstadoPedido final, int stock)
    {
        var producto = await CrearProductoAsync();
        var pedido = await ComprarAsync(producto, 1);

        var resultado = await ConServicioAsync(pedido.Id, async (s, p) =>
        {
            _pasarela.Estado = estado == "AUTHORIZED" ? Aprobado(p) : ResultadoPago.SinResultado(estado);
            return await s.AnularPendienteAsync(p);
        });

        Assert.Equal(esperado, resultado);
        Assert.Equal(final, (await LeerAsync(pedido.Id)).Estado);
        Assert.Equal(stock, await StockAsync(producto));
    }

    // ---------- Devolver ----------

    [Fact]
    public async Task Una_devolucion_que_falla_queda_pendiente_y_se_puede_reintentar_una_vez()
    {
        var producto = await CrearProductoAsync();
        var pedido = await ComprarAsync(producto, 1);
        await ConServicioAsync(pedido.Id, (s, p) => s.AplicarResultadoPagoAsync(p, Aprobado(p), "Webpay"));
        await CorreosAsync();

        _pasarela.AceptaDevolucion = false;
        Assert.False(await ConServicioAsync(pedido.Id, async (s, p) => { await s.AnularAsync(p); return await s.DevolverPagoAsync(p); }));
        Assert.Equal(EstadoDevolucion.Pendiente, (await LeerAsync(pedido.Id)).EstadoDevolucion);
        Assert.Empty(await CorreosAsync()); // no se avisa una devolución que no ocurrió

        _pasarela.AceptaDevolucion = true;
        Assert.True(await ConServicioAsync(pedido.Id, (s, p) => s.DevolverPagoAsync(p)));
        Assert.True(await ConServicioAsync(pedido.Id, (s, p) => s.DevolverPagoAsync(p))); // repetir no devuelve otra vez
        Assert.Equal(1, _pasarela.Devoluciones);
        Assert.Single(await CorreosAsync());
        Assert.Equal(StockInicial, await StockAsync(producto));
    }

    [Fact]
    public async Task Anular_un_pedido_sin_pagar_no_genera_devolucion()
    {
        var pedido = await ComprarAsync(await CrearProductoAsync(), 1);
        await ConServicioAsync(pedido.Id, (s, p) => s.AnularAsync(p));
        Assert.Null((await LeerAsync(pedido.Id)).EstadoDevolucion);
    }

    // ---------- Ayudas ----------

    private PedidoService Servicio(ApplicationDbContext db, int productoId = 0, int cantidad = 0)
    {
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        http.HttpContext.Features.Set<ISessionFeature>(new SesionFalsa());
        var carrito = new CarritoService(http);
        if (cantidad > 0) carrito.Agregar(productoId, cantidad);
        var tienda = Options.Create(new OpcionesTienda { UrlPublica = "https://tienda.example" });
        var correos = new CorreosTienda(db, _cola, tienda, http, NullLogger<CorreosTienda>.Instance);
        return new PedidoService(db, carrito, tienda, _pasarela, correos, NullLogger<PedidoService>.Instance);
    }

    private async Task<T> ConServicioAsync<T>(int pedidoId, Func<PedidoService, Pedido, Task<T>> accion)
    {
        await using var db = _base.NuevoContexto();
        return await accion(Servicio(db), await db.Pedidos.SingleAsync(p => p.Id == pedidoId));
    }

    private Task ConServicioAsync(int pedidoId, Func<PedidoService, Pedido, Task> accion) =>
        ConServicioAsync(pedidoId, async (s, p) => { await accion(s, p); return true; });

    private async Task<int> CrearProductoAsync(int stock = StockInicial)
    {
        await using var db = _base.NuevoContexto();
        var producto = new Producto { Sku = Guid.NewGuid().ToString("N")[..20], Nombre = "Martillo", Precio = Precio, Stock = stock, CategoriaId = await db.Categorias.Select(c => c.Id).FirstAsync() };
        db.Productos.Add(producto);
        await db.SaveChangesAsync();
        return producto.Id;
    }

    private async Task<Pedido?> IntentarCompraAsync(int productoId, int cantidad)
    {
        await using var db = _base.NuevoContexto();
        var (pedido, _) = await Servicio(db, productoId, cantidad).CrearPedidoAsync(null, new CheckoutVM
        {
            EmailInvitado = "cliente@example.com", NombreReceptor = "Cliente", Telefono = "+56912345678", TipoEntrega = TipoEntrega.RetiroEnTienda
        });
        return pedido;
    }

    /// <summary>Crea un pedido y le asigna el token de la transacción, como cuando el cliente entra a pagar.</summary>
    private async Task<Pedido> ComprarAsync(int productoId, int cantidad)
    {
        var pedido = await IntentarCompraAsync(productoId, cantidad) ?? throw new InvalidOperationException("No se pudo crear el pedido de prueba");
        await using var db = _base.NuevoContexto();
        await db.Pedidos.Where(p => p.Id == pedido.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.TokenPago, "abc"));
        return pedido;
    }

    private async Task<Pedido> LeerAsync(int id)
    {
        await using var db = _base.NuevoContexto();
        return await db.Pedidos.AsNoTracking().SingleAsync(p => p.Id == id);
    }

    private async Task<int> StockAsync(int productoId)
    {
        await using var db = _base.NuevoContexto();
        return await db.Productos.Where(p => p.Id == productoId).Select(p => p.Stock).SingleAsync();
    }

    /// <summary>Saca de la cola los correos que ya se encolaron.</summary>
    private async Task<List<Correo>> CorreosAsync()
    {
        var correos = new List<Correo>();
        using var limite = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        try { await foreach (var c in _cola.LeerAsync(limite.Token)) correos.Add(c); }
        catch (OperationCanceledException) { }
        return correos;
    }

    private static ResultadoPago Aprobado(Pedido p) => new()
    {
        Aprobado = true, Estado = "AUTHORIZED", Monto = p.Total, OrdenCompra = p.OrdenCompra,
        CodigoAutorizacion = "1213", UltimosDigitosTarjeta = "6623", TipoPago = "VN", Cuotas = 0
    };

    private class PasarelaFalsa : IPasarelaPago
    {
        public ResultadoPago Estado { get; set; } = ResultadoPago.SinResultado(ResultadoPago.EnCurso);
        public bool AceptaDevolucion { get; set; } = true;
        public int Devoluciones { get; private set; }
        public string Nombre => "Webpay";
        public Task<TransaccionCreada> CrearTransaccionAsync(string ordenCompra, string idSesion, int monto, string urlRetorno) => throw new NotSupportedException();
        public Task<ResultadoPago> ConfirmarTransaccionAsync(string token) => throw new NotSupportedException();
        public Task<ResultadoPago> ConsultarEstadoAsync(string token) => Task.FromResult(Estado);
        public Task<bool> DevolverAsync(string token, int monto)
        {
            if (AceptaDevolucion) Devoluciones++;
            return Task.FromResult(AceptaDevolucion);
        }
    }

    private class SesionFalsa : ISession, ISessionFeature
    {
        private readonly Dictionary<string, byte[]> _datos = new();
        public ISession Session { get => this; set { } }
        public bool IsAvailable => true;
        public string Id => "pruebas";
        public IEnumerable<string> Keys => _datos.Keys;
        public void Clear() => _datos.Clear();
        public Task CommitAsync(CancellationToken token = default) => Task.CompletedTask;
        public Task LoadAsync(CancellationToken token = default) => Task.CompletedTask;
        public void Remove(string key) => _datos.Remove(key);
        public void Set(string key, byte[] value) => _datos[key] = value;
        public bool TryGetValue(string key, [NotNullWhen(true)] out byte[]? value) => _datos.TryGetValue(key, out value);
    }
}
