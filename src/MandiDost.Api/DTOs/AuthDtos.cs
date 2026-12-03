using System.ComponentModel.DataAnnotations;
using MandiDost.Api.Common;

namespace MandiDost.Api.DTOs;

public class RegisterRequest
{
    [Required, StringLength(80, MinimumLength = 2)]
    public string FullName { get; set; } = "";

    [Required, PakistaniMobile]
    public string PhoneNumber { get; set; } = "";

    /// <summary>Optional CNIC (13 digits, dashes allowed). Must not belong to another account.</summary>
    [PakistaniCnic]
    public string? Cnic { get; set; }

    /// <summary>6–64 characters. A 6-digit PIN is allowed – easier for users who don't type much.</summary>
    [Required, StringLength(64, MinimumLength = 6)]
    public string Password { get; set; } = "";

    public int? LocationId { get; set; }

    /// <summary>ur (Urdu), pa (Punjabi), skr (Saraiki).</summary>
    [RegularExpression("^(ur|pa|skr|en)$")]
    public string? PreferredLanguage { get; set; }
}

public class LoginRequest
{
    [Required, PakistaniMobile]
    public string PhoneNumber { get; set; } = "";

    [Required, StringLength(64)]
    public string Password { get; set; } = "";
}

public class RefreshRequest
{
    [Required, StringLength(128)]
    public string RefreshToken { get; set; } = "";
}

public record AuthResponse(
    string AccessToken,
    DateTime AccessTokenExpiresAtUtc,
    string RefreshToken,
    DateTime RefreshTokenExpiresAtUtc,
    UserDto User);

// ---- One-time codes (SMS), forgot password, phone verification, account deletion ----

/// <summary>Ask for a password-reset code. The answer is the same whether or not the number has an account.</summary>
public class ForgotPasswordRequest
{
    [Required, PakistaniMobile]
    public string PhoneNumber { get; set; } = "";
}

public class ResetPasswordRequest
{
    [Required, PakistaniMobile]
    public string PhoneNumber { get; set; } = "";

    [Required, RegularExpression(@"^\s*\d{6}\s*$", ErrorMessage = "The code has 6 digits.")]
    public string Code { get; set; } = "";

    [Required, StringLength(64, MinimumLength = 6)]
    public string NewPassword { get; set; } = "";
}

public class VerifyPhoneRequest
{
    [Required, RegularExpression(@"^\s*\d{6}\s*$", ErrorMessage = "The code has 6 digits.")]
    public string Code { get; set; } = "";
}

/// <summary>Deleting an account needs the password, so a phone left unlocked can't be used to delete it.</summary>
public class DeleteAccountRequest
{
    [Required, StringLength(64)]
    public string Password { get; set; } = "";
}

/// <summary>A code was sent. DevCode is only filled on a development/test server without SMS (never in production).</summary>
public record OtpSentResponse(int ExpiresInSeconds, int ResendInSeconds, string? DevCode);
