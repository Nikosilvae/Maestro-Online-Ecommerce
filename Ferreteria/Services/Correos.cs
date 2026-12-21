using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.Channels;
using Ferreteria.Data;
using Ferreteria.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Ferreteria.Services;

/// <summary>Configuración leída desde appsettings.json → sección "Correo". Sin servidor configurado no se envía nada.</summary>
public class OpcionesCorreo
{
    public string Servidor { get; set; } = "";
    public int Puerto { get; set; } = 587;
    /// <summary>Usar STARTTLS. Solo se desactiva con el buzón de pruebas local.</summary>
    public bool UsarTls { get; set; } = true;
    public string Usuario { get; set; } = "";
    /// <summary>Se configura con secretos de usuario o variables de entorno, nunca en el repositorio.</summary>
    public string Clave { get; set; } = "";
    /// <summary>Dirección que aparece como remitente. Vacía = el correo de la tienda.</summary>
    public string Remitente { get; set; } = "";
}

public record Correo(string Para, string Asunto, string Html, string TextoPlano);

/// <summary>Correos por enviar. Quien los encola no espera al servidor de correo, así una falla no afecta la compra.</summary>
public class ColaCorreos
{
    private readonly Channel<Correo> _canal = Channel.CreateBounded<Correo>(500);
    private readonly ILogger<ColaCorreos> _logger;

    public ColaCorreos(ILogger<ColaCorreos> logger) => _logger = logger;

    public void Encolar(Correo correo)
    {
        if (!_canal.Writer.TryWrite(correo))
            _logger.LogError("Cola de correos llena: no se enviará \"{Asunto}\"", correo.Asunto);
    }

    public IAsyncEnumerable<Correo> LeerAsync(CancellationToken detener) => _canal.Reader.ReadAllAsync(detener);
}

/// <summary>Envía en segundo plano los correos de la cola, con hasta 3 intentos cada uno.</summary>
public class EnvioCorreos : BackgroundService
{
    private const int Intentos = 3;
    private readonly ColaCorreos _cola;
    private readonly OpcionesCorreo _opciones;
    private readonly OpcionesTienda _tienda;
    private readonly ILogger<EnvioCorreos> _logger;

    public EnvioCorreos(ColaCorreos cola, IOptions<OpcionesCorreo> opciones, IOptions<OpcionesTienda> tienda, ILogger<EnvioCorreos> logger)
    {
        _cola = cola;
        _opciones = opciones.Value;
        _tienda = tienda.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken detener)
    {
        await foreach (var correo in _cola.LeerAsync(detener))
        {
            // No se registra el destinatario ni el contenido: son datos personales y puede haber enlaces secretos
            if (string.IsNullOrWhiteSpace(_opciones.Servidor))
            {
                _logger.LogWarning("Correo sin configurar (Correo:Servidor): no se envió \"{Asunto}\"", correo.Asunto);
                continue;
            }
            for (var intento = 1; intento <= Intentos; intento++)
            {
                try
                {
                    await EnviarAsync(correo, detener);
                    _logger.LogInformation("Correo enviado: \"{Asunto}\"", correo.Asunto);
                    break;
                }
                catch (Exception ex) when (!detener.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Falló el envío de \"{Asunto}\" (intento {Intento} de {Total})", correo.Asunto, intento, Intentos);
                    if (intento < Intentos) await Task.Delay(TimeSpan.FromSeconds(5 * intento), detener);
                    else _logger.LogError("No se pudo enviar \"{Asunto}\"", correo.Asunto);
                }
            }
        }
    }

    private async Task EnviarAsync(Correo correo, CancellationToken detener)
    {
        using var mensaje = new MailMessage
        {
            From = new MailAddress(string.IsNullOrWhiteSpace(_opciones.Remitente) ? _tienda.Email : _opciones.Remitente, _tienda.Nombre, Encoding.UTF8),
            Subject = correo.Asunto,
            SubjectEncoding = Encoding.UTF8,
            Body = correo.TextoPlano,
            BodyEncoding = Encoding.UTF8
        };
        mensaje.To.Add(new MailAddress(correo.Para));
        mensaje.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(correo.Html, Encoding.UTF8, MediaTypeNames.Text.Html));

        using var smtp = new SmtpClient(_opciones.Servidor, _opciones.Puerto) { EnableSsl = _opciones.UsarTls };
        if (!string.IsNullOrEmpty(_opciones.Usuario))
            smtp.Credentials = new NetworkCredential(_opciones.Usuario, _opciones.Clave);

        using var limite = CancellationTokenSource.CreateLinkedTokenSource(detener);
        limite.CancelAfter(TimeSpan.FromSeconds(30));
        await smtp.SendMailAsync(mensaje, limite.Token);
    }
}

/// <summary>Arma los correos de la tienda y los deja en la cola de envío.</summary>
public class CorreosTienda
{
    private readonly ApplicationDbContext _db;
    private readonly ColaCorreos _cola;
    private readonly OpcionesTienda _tienda;
    private readonly IHttpContextAccessor _http;
    private readonly ILogger<CorreosTienda> _logger;

    public CorreosTienda(ApplicationDbContext db, ColaCorreos cola, IOptions<OpcionesTienda> tienda, IHttpContextAccessor http, ILogger<CorreosTienda> logger)
    {
        _db = db;
        _cola = cola;
        _tienda = tienda.Value;
        _http = http;
        _logger = logger;
    }

    // ---------- Pedidos ----------

    public Task PagoConfirmadoAsync(Pedido pedido) => EnviarPedidoAsync(pedido, "Comprobante de tu compra",
        "Tu pago fue aprobado. " + (pedido.TipoEntrega == TipoEntrega.RetiroEnTienda
            ? "Te escribiremos cuando tu pedido esté listo para retirar."
            : "Te escribiremos cuando despachemos tu pedido."),
        new()
        {
            ("Fecha de pago", pedido.FechaPago?.ToString("dd-MM-yyyy HH:mm")),
            ("Medio de pago", $"{pedido.MetodoPago}, tarjeta terminada en {pedido.UltimosDigitosTarjeta}"),
            ("Código de autorización", pedido.CodigoAutorizacion),
            ("Entrega", pedido.TipoEntrega.Nombre()),
            ("Fecha estimada", pedido.FechaEstimadaEntrega?.ToString("dd-MM-yyyy"))
        }, conDetalle: true);

    public Task ListoParaRetiroAsync(Pedido pedido) => EnviarPedidoAsync(pedido, "Tu pedido está listo para retirar",
        "Ya puedes pasar a buscar tu pedido. Trae el número de orden.",
        new() { ("Dónde", _tienda.Direccion), ("Retira", pedido.NombreReceptor) });

    public Task DespachadoAsync(Pedido pedido) => EnviarPedidoAsync(pedido, "Tu pedido va en camino",
        "Despachamos tu pedido.",
        new()
        {
            ("Transportista", pedido.Transportista),
            ("Código de seguimiento", pedido.CodigoSeguimiento),
            ("Fecha estimada", pedido.FechaEstimadaEntrega?.ToString("dd-MM-yyyy"))
        });

    public Task DevolucionRealizadaAsync(Pedido pedido) => EnviarPedidoAsync(pedido, "Devolvimos tu dinero",
        "Tu pedido fue anulado y devolvimos el total a tu medio de pago. El plazo en que lo verás depende de tu banco.",
        new() { ("Monto devuelto", pedido.Total.Clp()), ("Fecha", pedido.FechaDevolucion?.ToString("dd-MM-yyyy HH:mm")) });

    private async Task EnviarPedidoAsync(Pedido pedido, string titulo, string mensaje, List<(string, string?)> datos, bool conDetalle = false)
    {
        try
        {
            var para = pedido.UsuarioId is null
                ? pedido.EmailInvitado
                : await _db.Users.Where(u => u.Id == pedido.UsuarioId).Select(u => u.Email).FirstOrDefaultAsync();
            if (string.IsNullOrWhiteSpace(para)) return;

            var filas = new List<(string, string?)> { ("Orden de compra", pedido.OrdenCompra) };
            filas.AddRange(datos);
            var productos = new List<(string, string?)>();
            if (conDetalle)
            {
                var detalles = await _db.DetallesPedido.AsNoTracking().Where(d => d.PedidoId == pedido.Id).ToListAsync();
                foreach (var d in detalles)
                    productos.Add(($"{d.Cantidad} × {d.NombreProducto}", (d.PrecioUnitario * d.Cantidad).Clp()));
                productos.Add(("Despacho", pedido.CostoDespacho == 0 ? "Gratis" : pedido.CostoDespacho.Clp()));
                productos.Add(("Total", pedido.Total.Clp()));
            }
            var enlace = Enlace($"/Info/Seguimiento?codigo={Uri.EscapeDataString(pedido.OrdenCompra)}&email={Uri.EscapeDataString(para)}");
            Encolar(para, $"{titulo} · {pedido.OrdenCompra}", titulo, mensaje, filas, productos, enlace, "Ver mi pedido");
        }
        catch (Exception ex)
        {
            // El pedido ya cambió: un problema con el correo no debe mostrarse como un error de la compra
            _logger.LogError(ex, "No se pudo preparar el correo \"{Titulo}\" del pedido {Orden}", titulo, pedido.OrdenCompra);
        }
    }

    // ---------- Cuenta ----------

    public void RestablecerClave(string para, string ruta) => Encolar(para, "Restablece tu contraseña", "Restablece tu contraseña",
        "Recibimos una solicitud para cambiar la contraseña de tu cuenta. El enlace dura 1 hora y sirve una sola vez. " +
        "Si no fuiste tú, ignora este correo: tu contraseña no cambia.",
        new(), new(), Enlace(ruta), "Crear nueva contraseña");

    public void ClaveCambiada(string para) => Encolar(para, "Tu contraseña cambió", "Tu contraseña cambió",
        $"La contraseña de tu cuenta se cambió el {DateTime.Now:dd-MM-yyyy} a las {DateTime.Now:HH:mm}. Si no fuiste tú, escríbenos a {_tienda.Email}.",
        new(), new(), null, "");

    // ---------- Plantilla ----------

    /// <summary>
    /// Enlace absoluto a la tienda. Usa Tienda:UrlPublica: la dirección de la solicitud la controla quien la envía y permitiría
    /// mandar enlaces a otro sitio. Solo en desarrollo se usa como alternativa (Program.cs exige UrlPublica fuera de él).
    /// </summary>
    private string? Enlace(string ruta)
    {
        if (!string.IsNullOrWhiteSpace(_tienda.UrlPublica)) return _tienda.UrlPublica.TrimEnd('/') + ruta;
        return _http.HttpContext?.Request is { } r ? $"{r.Scheme}://{r.Host}{ruta}" : null;
    }

    private void Encolar(string para, string asunto, string titulo, string mensaje,
        List<(string Nombre, string? Valor)> datos, List<(string Nombre, string? Valor)> productos, string? enlace, string textoEnlace)
    {
        static string E(string? s) => HtmlEncoder.Default.Encode(s ?? "");
        static string Tabla(IEnumerable<(string Nombre, string? Valor)> filas) =>
            "<table width=\"100%\" cellpadding=\"6\" style=\"border-collapse:collapse;font-size:14px;margin:16px 0\">" +
            string.Concat(filas.Select(f => $"<tr><td style=\"border-bottom:1px solid #eee;color:#555\">{E(f.Nombre)}</td><td align=\"right\" style=\"border-bottom:1px solid #eee\"><strong>{E(f.Valor)}</strong></td></tr>")) +
            "</table>";

        var visibles = datos.Where(d => !string.IsNullOrWhiteSpace(d.Valor)).ToList();
        var html = new StringBuilder("<!DOCTYPE html><html lang=\"es\"><body style=\"margin:0;background:#f3f4f6;font-family:Arial,sans-serif;color:#1f2329\">")
            .Append("<div style=\"max-width:560px;margin:0 auto;padding:24px\">")
            .Append($"<div style=\"background:#1f2329;color:#fff;padding:18px 24px;font-size:18px;font-weight:bold\">{E(_tienda.Nombre)}</div>")
            .Append("<div style=\"background:#fff;padding:24px\">")
            .Append($"<h1 style=\"font-size:20px;margin:0 0 12px\">{E(titulo)}</h1><p style=\"line-height:1.5\">{E(mensaje)}</p>");
        var texto = new StringBuilder().AppendLine(titulo).AppendLine().AppendLine(mensaje).AppendLine();

        if (visibles.Count > 0) html.Append(Tabla(visibles));
        if (productos.Count > 0) html.Append(Tabla(productos));
        foreach (var (nombre, valor) in visibles.Concat(productos)) texto.AppendLine($"{nombre}: {valor}");

        if (enlace is not null)
        {
            html.Append($"<p style=\"margin:24px 0\"><a href=\"{E(enlace)}\" style=\"background:#c2410c;color:#fff;padding:12px 20px;text-decoration:none;font-weight:bold\">{E(textoEnlace)}</a></p>");
            texto.AppendLine().AppendLine($"{textoEnlace}: {enlace}");
        }
        html.Append($"</div><p style=\"font-size:12px;color:#666;padding:12px 24px\">{E(_tienda.Nombre)} · {E(_tienda.Direccion)} · {E(_tienda.Email)}</p></div></body></html>");
        texto.AppendLine().AppendLine($"{_tienda.Nombre} · {_tienda.Email}");

        _cola.Encolar(new Correo(para, asunto, html.ToString(), texto.ToString()));
    }
}
