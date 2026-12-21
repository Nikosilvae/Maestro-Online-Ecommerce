using Ferreteria.Data;
using Ferreteria.Models;
using Ferreteria.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Ferreteria.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = SeedData.RolAdmin)]
public class PedidosController : Controller
{
    private readonly ApplicationDbContext _db;
    private readonly PedidoService _pedidos;
    private readonly CorreosTienda _correos;

    public PedidosController(ApplicationDbContext db, PedidoService pedidos, CorreosTienda correos)
    {
        _correos = correos;
        _db = db;
        _pedidos = pedidos;
    }

    public async Task<IActionResult> Index(EstadoPedido? estado, string? q)
    {
        var consulta = _db.Pedidos.Include(p => p.Usuario).AsQueryable();
        if (estado.HasValue)
            consulta = consulta.Where(p => p.Estado == estado.Value);
        if (!string.IsNullOrWhiteSpace(q))
            consulta = consulta.Where(p => p.OrdenCompra.Contains(q) || p.NombreReceptor.Contains(q)
                                           || (p.Usuario != null && p.Usuario.Email!.Contains(q))
                                           || (p.EmailInvitado != null && p.EmailInvitado.Contains(q)));

        ViewBag.Estado = estado;
        ViewBag.Q = q;
        return View(await consulta.OrderByDescending(p => p.Fecha).Take(200).ToListAsync());
    }

    public async Task<IActionResult> Detalle(int id)
    {
        var pedido = await _db.Pedidos
            .Include(p => p.Usuario)
            .Include(p => p.Detalles).ThenInclude(d => d.Producto)
            .FirstOrDefaultAsync(p => p.Id == id);
        return pedido is null ? NotFound() : View(pedido);
    }

    /// <summary>Avanza el pedido: Pagado → En preparación → Despachado → Entregado.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Avanzar(int id, string? transportista, string? codigoSeguimiento)
    {
        var pedido = await _db.Pedidos.FindAsync(id);
        if (pedido is null) return NotFound();

        var siguiente = SiguienteEstado(pedido);
        if (siguiente is null)
        {
            TempData["Error"] = "Este pedido no se puede avanzar de estado.";
        }
        else
        {
            // Logística: al despachar se registra el transportista y el código de seguimiento
            if (siguiente == EstadoPedido.Despachado)
            {
                pedido.Transportista = Envios.Transportistas.Contains(transportista) ? transportista : Envios.Transportistas[0];
                pedido.CodigoSeguimiento = string.IsNullOrWhiteSpace(codigoSeguimiento)
                    ? Envios.GenerarCodigoSeguimiento()
                    : codigoSeguimiento.Trim().ToUpperInvariant()[..Math.Min(codigoSeguimiento.Trim().Length, 40)];
                pedido.FechaDespacho = DateTime.Now;
                pedido.FechaEstimadaEntrega = Envios.RangoEntrega(pedido.Region, DateTime.Now).Hasta;
            }
            if (siguiente == EstadoPedido.Entregado)
                pedido.FechaEntrega = DateTime.Now;

            pedido.Estado = siguiente.Value;
            try
            {
                await _db.SaveChangesAsync();
                TempData["Exito"] = $"Pedido {pedido.OrdenCompra} ahora está \"{pedido.Estado.Nombre()}\".";
                if (pedido.Estado == EstadoPedido.Despachado) await _correos.DespachadoAsync(pedido);
            }
            catch (DbUpdateConcurrencyException)
            {
                TempData["Error"] = "El pedido cambió de estado mientras lo editabas. Revisa su estado actual.";
            }
        }
        return RedirectToAction(nameof(Detalle), new { id });
    }

    /// <summary>Avisa por correo que un pedido con retiro en tienda ya se puede pasar a buscar.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AvisarRetiro(int id)
    {
        var pedido = await _db.Pedidos.FindAsync(id);
        if (pedido is null) return NotFound();
        if (await _pedidos.AvisarRetiroAsync(pedido)) TempData["Exito"] = "Pedido marcado como listo para retiro. Le avisaremos al cliente por correo.";
        else TempData["Error"] = "Solo se puede avisar una vez, y con el pedido en preparación.";
        return RedirectToAction(nameof(Detalle), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Anular(int id)
    {
        var pedido = await _db.Pedidos.FindAsync(id);
        if (pedido is null) return NotFound();

        if (pedido.Estado is EstadoPedido.Despachado or EstadoPedido.Entregado or EstadoPedido.Anulado or EstadoPedido.Rechazado)
        {
            TempData["Error"] = "Este pedido ya no se puede anular.";
        }
        else if (pedido.Estado == EstadoPedido.PendientePago)
        {
            switch (await _pedidos.AnularPendienteAsync(pedido))
            {
                case ResultadoAnulacion.Anulado:
                    TempData["Exito"] = "Pedido anulado y stock devuelto."; break;
                case ResultadoAnulacion.EstabaPagado:
                    TempData["Aviso"] = "El pedido no se anuló porque su pago ya fue procesado. Si aún quieres anularlo, hazlo de nuevo y se devolverá el dinero."; break;
                default:
                    TempData["Error"] = "No pudimos consultar el pago con la pasarela, así que el pedido no se anuló. Intenta en unos minutos."; break;
            }
        }
        else
        {
            await _pedidos.AnularAsync(pedido);
            if (pedido.Estado != EstadoPedido.Anulado)
                TempData["Error"] = "El pedido cambió de estado mientras lo anulabas. Revisa su estado actual.";
            else
                await DevolverAsync(pedido);
        }
        return RedirectToAction(nameof(Detalle), new { id });
    }

    /// <summary>Reintenta una devolución que quedó pendiente.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Devolver(int id)
    {
        var pedido = await _db.Pedidos.FindAsync(id);
        if (pedido is null) return NotFound();
        if (pedido.EstadoDevolucion is null) TempData["Error"] = "Este pedido no tiene dinero por devolver.";
        else await DevolverAsync(pedido);
        return RedirectToAction(nameof(Detalle), new { id });
    }

    private async Task DevolverAsync(Pedido pedido)
    {
        if (await _pedidos.DevolverPagoAsync(pedido))
            TempData["Exito"] = "Pedido anulado, stock devuelto y dinero devuelto al cliente.";
        else
            TempData["Error"] = "El pedido está anulado, pero no se pudo devolver el dinero. Reintenta la devolución o gestiónala en el portal de Transbank.";
    }

    public static EstadoPedido? SiguienteEstado(Pedido p) => p.Estado switch
    {
        EstadoPedido.Pagado => EstadoPedido.EnPreparacion,
        EstadoPedido.EnPreparacion => p.TipoEntrega == TipoEntrega.Despacho ? EstadoPedido.Despachado : EstadoPedido.Entregado,
        EstadoPedido.Despachado => EstadoPedido.Entregado,
        _ => null
    };
}
