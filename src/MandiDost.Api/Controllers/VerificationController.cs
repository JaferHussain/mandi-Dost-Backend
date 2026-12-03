using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MandiDost.Api.Auth;
using MandiDost.Api.Common;
using MandiDost.Api.Data;
using MandiDost.Api.Services.Sms;
using MandiDost.Api.Services.WhatsApp;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MandiDost.Api.Controllers;

public class WhatsAppStartRequest
{
    /// <summary>"verify" (signed in: your own number) or "reset" (forgot password: give the number).</summary>
    [Required, RegularExpression("^(verify|reset)$")]
    public string Purpose { get; set; } = "";

    [PakistaniMobile]
    public string? PhoneNumber { get; set; }
}

public class WhatsAppResetRequest
{
    [Required, StringLength(64, MinimumLength = 6)]
    public string NewPassword { get; set; } = "";
}

/// <summary>Which ways of proving a number work on this server, and the WhatsApp ("send us the code") flow.</summary>
[ApiController]
[Route("api/verification")]
public class VerificationController(IWhatsAppVerification whatsApp, ISmsSender sms, IOptions<SmsOptions> smsOptions, IHostEnvironment env, AppDbContext db) : ControllerBase
{
    /// <summary>The app shows only the ways that work here.</summary>
    [HttpGet("methods")]
    public object Methods() => new
    {
        whatsapp = whatsApp.Available,
        sms = sms.IsConfigured || (smsOptions.Value.DevShowCodes && !env.IsProduction()),
    };

    [HttpPost("whatsapp/start")]
    [EnableRateLimiting(AuthConstants.AuthRateLimitPolicy)]
    public async Task<ActionResult<WhatsAppStart>> Start(WhatsAppStartRequest request, CancellationToken ct)
    {
        if (request.Purpose == "verify")
        {
            if (User.Identity?.IsAuthenticated != true) return Unauthorized();
            var userId = User.GetUserId();
            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId && u.IsActive, ct)
                ?? throw new NotFoundException(ErrorCodes.UserNotFound, "User not found.");
            if (user.PhoneVerified) throw new ConflictException(ErrorCodes.AlreadyVerified, "This number is already verified.");
            return await whatsApp.StartAsync(user.PhoneNumber, WhatsAppPurpose.VerifyPhone, userId, ct);
        }

        // Forgot password: same answer whether or not the number has an account
        var phone = PhoneNumber.Normalize(request.PhoneNumber ?? "")
            ?? throw new BadRequestException(ErrorCodes.Validation, "Invalid phone number.");
        return await whatsApp.StartAsync(phone, WhatsAppPurpose.ResetPassword, null, ct);
    }

    /// <summary>The app asks every few seconds whether the WhatsApp message has arrived.</summary>
    [HttpGet("whatsapp/{sessionId}")]
    public WhatsAppStatus Status(string sessionId) => whatsApp.Status(sessionId);

    [HttpPost("whatsapp/{sessionId}/reset-password")]
    [EnableRateLimiting(AuthConstants.AuthRateLimitPolicy)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> ResetPassword(string sessionId, WhatsAppResetRequest request, CancellationToken ct)
    {
        await whatsApp.ResetPasswordAsync(sessionId, request.NewPassword, ct);
        return NoContent();
    }
}

/// <summary>
/// Meta's WhatsApp Cloud API webhook. Configure in the Meta app: Callback URL https://your-api/api/whatsapp/webhook,
/// Verify token = WhatsApp:VerifyToken, subscribe to "messages".
/// </summary>
[ApiController]
[Route("api/whatsapp")]
[ApiExplorerSettings(IgnoreApi = true)]
public class WhatsAppWebhookController(IWhatsAppVerification whatsApp, IOptions<WhatsAppOptions> options, IHostEnvironment env, ILogger<WhatsAppWebhookController> log) : ControllerBase
{
    /// <summary>Meta checks the webhook once when it is set up.</summary>
    [HttpGet("webhook")]
    public IActionResult Confirm([FromQuery(Name = "hub.mode")] string? mode, [FromQuery(Name = "hub.verify_token")] string? token, [FromQuery(Name = "hub.challenge")] string? challenge)
    {
        var expected = options.Value.VerifyToken;
        if (mode == "subscribe" && options.Value.IsConfigured && token is not null && expected is not null
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(expected)))
            return Content(challenge ?? "", "text/plain");
        return StatusCode(StatusCodes.Status403Forbidden);
    }

    /// <summary>Incoming messages. Only calls signed with our app secret are believed.</summary>
    [HttpPost("webhook")]
    public async Task<IActionResult> Receive(CancellationToken ct)
    {
        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        var raw = await reader.ReadToEndAsync(ct);
        if (!options.Value.IsConfigured || !SignatureOk(raw, Request.Headers["X-Hub-Signature-256"].ToString(), options.Value.AppSecret!))
        {
            log.LogWarning("WhatsApp webhook call with a missing or wrong signature was ignored");
            return Unauthorized();
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            foreach (var (from, text) in TextMessages(doc.RootElement))
                await whatsApp.ReceiveAsync(from, text, ct);
        }
        catch (JsonException)
        {
            log.LogWarning("WhatsApp webhook body was not JSON");
        }
        return Ok(); // always 200, or Meta keeps re-sending
    }

    /// <summary>Development/testing only: pretend a WhatsApp message arrived (no Meta account needed to try the flow).</summary>
    [HttpPost("dev-receive")]
    public async Task<IActionResult> DevReceive([FromBody] DevMessage message, CancellationToken ct)
    {
        if (env.IsProduction() || !whatsApp.DevSimulate) return NotFound();
        return Ok(new { confirmed = await whatsApp.ReceiveAsync(message.From, message.Text, ct) });
    }

    public record DevMessage(string From, string Text);

    public static bool SignatureOk(string body, string header, string secret)
    {
        if (!header.StartsWith("sha256=", StringComparison.Ordinal)) return false;
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body));
        byte[] given;
        try { given = Convert.FromHexString(header["sha256=".Length..]); } catch (FormatException) { return false; }
        return CryptographicOperations.FixedTimeEquals(expected, given);
    }

    /// <summary>entry[].changes[].value.messages[] of type "text" → (from, body).</summary>
    private static IEnumerable<(string From, string Text)> TextMessages(JsonElement root)
    {
        if (!root.TryGetProperty("entry", out var entries) || entries.ValueKind != JsonValueKind.Array) yield break;
        foreach (var entry in entries.EnumerateArray())
        {
            if (!entry.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array) continue;
            foreach (var change in changes.EnumerateArray())
            {
                if (!change.TryGetProperty("value", out var value) || !value.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array) continue;
                foreach (var m in messages.EnumerateArray())
                {
                    if (m.TryGetProperty("type", out var type) && type.GetString() == "text"
                        && m.TryGetProperty("from", out var from) && m.TryGetProperty("text", out var text) && text.TryGetProperty("body", out var body))
                        yield return (from.GetString() ?? "", body.GetString() ?? "");
                }
            }
        }
    }
}
