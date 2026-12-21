using Microsoft.AspNetCore.Identity;

namespace Ferreteria.Services;

/// <summary>Mensajes de error de Identity traducidos al español.</summary>
public class IdentityErrorDescriberEs : IdentityErrorDescriber
{
    public override IdentityError InvalidToken() => new() { Code = nameof(InvalidToken), Description = "El enlace no es válido, ya se usó o venció. Pide uno nuevo." };
    public override IdentityError DuplicateEmail(string email) =>
        new() { Code = nameof(DuplicateEmail), Description = MensajeCuentaNoDisponible };

    public override IdentityError DuplicateUserName(string userName) =>
        new() { Code = nameof(DuplicateUserName), Description = MensajeCuentaNoDisponible };

    /// <summary>Mensaje genérico: no confirma ni niega que el correo ya tenga cuenta (evita enumerar usuarios).</summary>
    public const string MensajeCuentaNoDisponible =
        "No pudimos crear la cuenta con ese correo. Si ya tienes una, ingresa con tu contraseña o escríbenos desde Contacto.";

    public override IdentityError InvalidEmail(string? email) =>
        new() { Code = nameof(InvalidEmail), Description = $"El correo '{email}' no es válido." };

    public override IdentityError PasswordTooShort(int length) =>
        new() { Code = nameof(PasswordTooShort), Description = $"La contraseña debe tener al menos {length} caracteres." };

    public override IdentityError PasswordRequiresDigit() =>
        new() { Code = nameof(PasswordRequiresDigit), Description = "La contraseña debe tener al menos un número." };

    public override IdentityError PasswordRequiresLower() =>
        new() { Code = nameof(PasswordRequiresLower), Description = "La contraseña debe tener al menos una letra minúscula." };

    public override IdentityError PasswordRequiresUpper() =>
        new() { Code = nameof(PasswordRequiresUpper), Description = "La contraseña debe tener al menos una letra mayúscula." };

    public override IdentityError PasswordRequiresNonAlphanumeric() =>
        new() { Code = nameof(PasswordRequiresNonAlphanumeric), Description = "La contraseña debe tener al menos un símbolo." };

    public override IdentityError PasswordMismatch() =>
        new() { Code = nameof(PasswordMismatch), Description = "La contraseña actual no es correcta." };
}
