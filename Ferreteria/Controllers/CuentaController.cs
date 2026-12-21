using Ferreteria.Services;
using Microsoft.AspNetCore.RateLimiting;
using Ferreteria.Data;
using Ferreteria.Models;
using Ferreteria.Models.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using System.Text;

namespace Ferreteria.Controllers;

public class CuentaController : Controller
{
    private readonly UserManager<Usuario> _userManager;
    private readonly SignInManager<Usuario> _signInManager;
    private readonly CorreosTienda _correos;
    private readonly IMemoryCache _cache;

    public CuentaController(UserManager<Usuario> userManager, SignInManager<Usuario> signInManager, CorreosTienda correos, IMemoryCache cache)
    {
        _correos = correos;
        _cache = cache;
        _userManager = userManager;
        _signInManager = signInManager;
    }

    [HttpGet]
    public IActionResult Login(string? returnUrl = null) => View(new LoginVM { ReturnUrl = returnUrl });

    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting(Seguridad.PoliticaLogin)]
    public async Task<IActionResult> Login(LoginVM vm)
    {
        if (!ModelState.IsValid) return View(vm);

        var resultado = await _signInManager.PasswordSignInAsync(vm.Email, vm.Password, vm.Recordarme, lockoutOnFailure: true);
        if (resultado.Succeeded)
        {
            if (!string.IsNullOrEmpty(vm.ReturnUrl) && Url.IsLocalUrl(vm.ReturnUrl))
                return LocalRedirect(vm.ReturnUrl);

            var usuario = await _userManager.FindByEmailAsync(vm.Email);
            if (usuario is not null && await _userManager.IsInRoleAsync(usuario, SeedData.RolAdmin))
                return RedirectToAction("Index", "Dashboard", new { area = "Admin" });

            return RedirectToAction("Index", "Home");
        }

        ModelState.AddModelError(string.Empty, resultado.IsLockedOut
            ? "Cuenta bloqueada por demasiados intentos. Intenta de nuevo en unos minutos."
            : "Correo o contraseña incorrectos.");
        return View(vm);
    }

    [HttpGet]
    public IActionResult Registro(string? returnUrl = null) => View(new RegistroVM { ReturnUrl = returnUrl });

    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting(Seguridad.PoliticaLogin), ValidarHumano]
    public async Task<IActionResult> Registro(RegistroVM vm)
    {
        if (!ModelState.IsValid) return View(vm);

        var usuario = new Usuario
        {
            UserName = vm.Email,
            Email = vm.Email,
            NombreCompleto = vm.NombreCompleto.Trim(),
            Rut = vm.Rut?.ToUpperInvariant(),
            PhoneNumber = vm.Telefono,
            FechaAceptacionTerminos = DateTime.Now,
            AceptaComunicaciones = vm.AceptaComunicaciones
        };

        var resultado = await _userManager.CreateAsync(usuario, vm.Password);
        if (!resultado.Succeeded)
        {
            foreach (var descripcion in resultado.Errors.Select(e => e.Description).Distinct())
                ModelState.AddModelError(string.Empty, descripcion);
            return View(vm);
        }

        await _userManager.AddToRoleAsync(usuario, SeedData.RolCliente);
        await _signInManager.SignInAsync(usuario, isPersistent: false);
        TempData["Exito"] = $"¡Bienvenido/a, {usuario.NombreCompleto}! Tu cuenta fue creada.";

        if (!string.IsNullOrEmpty(vm.ReturnUrl) && Url.IsLocalUrl(vm.ReturnUrl))
            return LocalRedirect(vm.ReturnUrl);
        return RedirectToAction("Index", "Home");
    }

    // ---------- Recuperar contraseña ----------

    [HttpGet]
    public IActionResult OlvideClave() => View(new OlvideClaveVM());

    /// <summary>
    /// Envía el enlace para crear una nueva contraseña. La respuesta es siempre la misma, para no revelar qué correos
    /// tienen cuenta. Las cuentas de administrador quedan fuera: su acceso no debe depender de un buzón de correo.
    /// </summary>
    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting(Seguridad.PoliticaLogin), ValidarHumano]
    public async Task<IActionResult> OlvideClave(OlvideClaveVM vm)
    {
        if (!ModelState.IsValid) return View(vm);

        var usuario = await _userManager.FindByEmailAsync(vm.Email.Trim());
        if (usuario?.Email is not null && !await _userManager.IsInRoleAsync(usuario, SeedData.RolAdmin))
        {
            // Máximo un correo cada 2 minutos por cuenta: evita usar el formulario para llenar el buzón de otra persona
            var clave = "recuperar:" + usuario.Id;
            if (!_cache.TryGetValue(clave, out _))
            {
                _cache.Set(clave, true, TimeSpan.FromMinutes(2));
                var token = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(await _userManager.GeneratePasswordResetTokenAsync(usuario)));
                _correos.RestablecerClave(usuario.Email, Url.Action(nameof(RestablecerClave), "Cuenta", new { id = usuario.Id, token })!);
            }
        }
        ViewBag.Enviado = true;
        return View(vm);
    }

    [HttpGet]
    public IActionResult RestablecerClave(string? id, string? token)
    {
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(token)) return RedirectToAction(nameof(OlvideClave));
        return View(new RestablecerClaveVM { Id = id, Token = token });
    }

    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting(Seguridad.PoliticaLogin)]
    public async Task<IActionResult> RestablecerClave(RestablecerClaveVM vm)
    {
        if (!ModelState.IsValid) return View(vm);

        string token;
        try { token = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(vm.Token)); }
        catch (FormatException) { token = ""; }

        var usuario = await _userManager.FindByIdAsync(vm.Id);
        if (usuario is null || await _userManager.IsInRoleAsync(usuario, SeedData.RolAdmin))
        {
            ModelState.AddModelError(string.Empty, _userManager.ErrorDescriber.InvalidToken().Description);
            return View(vm);
        }

        // Al cambiar la contraseña el enlace deja de servir y las sesiones abiertas se cierran
        var resultado = await _userManager.ResetPasswordAsync(usuario, token, vm.Password);
        if (!resultado.Succeeded)
        {
            foreach (var descripcion in resultado.Errors.Select(e => e.Description).Distinct())
                ModelState.AddModelError(string.Empty, descripcion);
            return View(vm);
        }

        await _userManager.ResetAccessFailedCountAsync(usuario);
        await _userManager.SetLockoutEndDateAsync(usuario, null);
        if (usuario.Email is not null) _correos.ClaveCambiada(usuario.Email);
        TempData["Exito"] = "Tu contraseña fue cambiada. Ya puedes ingresar.";
        return RedirectToAction(nameof(Login));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        await _signInManager.SignOutAsync();
        return RedirectToAction("Index", "Home");
    }

    [Authorize, HttpGet]
    public async Task<IActionResult> Perfil()
    {
        var u = await _userManager.GetUserAsync(User);
        if (u is null) return Challenge();
        return View(new PerfilVM
        {
            Email = u.Email ?? "",
            NombreCompleto = u.NombreCompleto,
            Rut = u.Rut,
            Telefono = u.PhoneNumber,
            Direccion = u.Direccion,
            Comuna = u.Comuna,
            AceptaComunicaciones = u.AceptaComunicaciones
        });
    }

    [Authorize, HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Perfil(PerfilVM vm)
    {
        var u = await _userManager.GetUserAsync(User);
        if (u is null) return Challenge();
        vm.Email = u.Email ?? "";
        if (!ModelState.IsValid) return View(vm);

        u.NombreCompleto = vm.NombreCompleto.Trim();
        u.Rut = vm.Rut?.ToUpperInvariant();
        u.PhoneNumber = vm.Telefono;
        u.Direccion = vm.Direccion;
        u.Comuna = vm.Comuna;
        u.AceptaComunicaciones = vm.AceptaComunicaciones;
        await _userManager.UpdateAsync(u);

        TempData["Exito"] = "Tus datos fueron actualizados.";
        return RedirectToAction(nameof(Perfil));
    }

    public IActionResult AccesoDenegado() => View();
}
