using System.Security.Cryptography;
using System.Text.RegularExpressions;
using MandiDost.Api.Auth;
using MandiDost.Api.Common;
using MandiDost.Api.Data;
using MandiDost.Api.Services.Sms;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace MandiDost.Api.Services.WhatsApp;

/// <summary>
/// "Send us the code on WhatsApp" verification (section "WhatsApp"). Free: the person sends one message
/// to the business number; Meta forwards it to our webhook; we never send anything back.
/// WhatsApp itself checked the sender's number with an SMS when they installed it, so a message
/// from +92300… proves the person holds that number.
/// </summary>
public class WhatsAppOptions
{
    public const string Section = "WhatsApp";

    /// <summary>Business number in international digits, e.g. 923001234567 (used in the wa.me link).</summary>
    public string? BusinessNumber { get; set; }
    /// <summary>Meta app secret: every webhook call is signed with it (X-Hub-Signature-256). Calls without a valid signature are ignored.</summary>
    public string? AppSecret { get; set; }
    /// <summary>Any long random text; typed into Meta's webhook settings so Meta can confirm the webhook is ours.</summary>
    public string? VerifyToken { get; set; }
    /// <summary>Development/testing only: lets POST /api/whatsapp/dev-receive act as an incoming message. Ignored in Production.</summary>
    public bool DevSimulate { get; set; }

    private static bool Real(string? v) => !string.IsNullOrWhiteSpace(v) && !v.StartsWith("PUT_", StringComparison.Ordinal);
    public bool IsConfigured => Real(BusinessNumber) && Real(AppSecret) && Real(VerifyToken);
}

public enum WhatsAppPurpose { VerifyPhone, ResetPassword }

public record WhatsAppStart(string SessionId, string Code, string Message, string Link, int ExpiresInSeconds, bool DevSimulate);
public record WhatsAppStatus(bool Confirmed, bool Expired);

public interface IWhatsAppVerification
{
    bool Available { get; }
    bool DevSimulate { get; }
    Task<WhatsAppStart> StartAsync(string e164Phone, WhatsAppPurpose purpose, int? userId, CancellationToken ct = default);
    WhatsAppStatus Status(string sessionId);
    /// <summary>An incoming WhatsApp text (from = international digits). Returns true when it confirmed a session.</summary>
    Task<bool> ReceiveAsync(string from, string text, CancellationToken ct = default);
    Task ResetPasswordAsync(string sessionId, string newPassword, CancellationToken ct = default);
}

public partial class WhatsAppVerification(
    IMemoryCache cache, AppDbContext db, IPasswordService passwords, IOptions<WhatsAppOptions> options,
    IHostEnvironment env, TimeProvider clock, ILogger<WhatsAppVerification> log) : IWhatsAppVerification
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    public const int MaxPerHour = 6;

    private sealed class Session
    {
        public required string Id; public required string Code; public required string Phone;
        public WhatsAppPurpose Purpose; public int? UserId; public DateTime ExpiresUtc; public bool Confirmed; public bool Used;
    }
    private sealed class Counter { public int Count; }

    private readonly WhatsAppOptions _o = options.Value;
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    public bool DevSimulate => _o.DevSimulate && !env.IsProduction();
    public bool Available => _o.IsConfigured || DevSimulate;
    private string BusinessDigits => _o.IsConfigured ? new string(_o.BusinessNumber!.Where(char.IsDigit).ToArray()) : "920000000000";

    public Task<WhatsAppStart> StartAsync(string e164Phone, WhatsAppPurpose purpose, int? userId, CancellationToken ct = default)
    {
        if (!Available) throw new AppException(StatusCodes.Status503ServiceUnavailable, ErrorCodes.WhatsAppUnavailable, "WhatsApp verification is not set up yet.");

        var hour = cache.GetOrCreate($"wa-hour:{e164Phone}", e => { e.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1); return new Counter(); })!;
        if (Interlocked.Increment(ref hour.Count) > MaxPerHour)
            throw new AppException(StatusCodes.Status429TooManyRequests, ErrorCodes.OtpWait, "Too many tries for this number. Try again in an hour.");

        // A code nobody else is waiting with right now
        string code;
        do code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        while (cache.TryGetValue(CodeKey(code), out _));

        var session = new Session
        {
            Id = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', '-').Replace('/', '_'),
            Code = code, Phone = e164Phone, Purpose = purpose, UserId = userId, ExpiresUtc = Now + Lifetime,
        };
        cache.Set(SessionKey(session.Id), session, Lifetime + TimeSpan.FromMinutes(5));
        cache.Set(CodeKey(code), session.Id, Lifetime);

        var message = $"Mandi Dost code MD-{code}";
        var link = $"https://wa.me/{BusinessDigits}?text={Uri.EscapeDataString(message)}";
        return Task.FromResult(new WhatsAppStart(session.Id, code, message, link, (int)Lifetime.TotalSeconds, DevSimulate));
    }

    public WhatsAppStatus Status(string sessionId)
    {
        if (!cache.TryGetValue(SessionKey(sessionId), out Session? s) || s is null) return new WhatsAppStatus(false, true);
        return new WhatsAppStatus(s.Confirmed, !s.Confirmed && s.ExpiresUtc <= Now);
    }

    public async Task<bool> ReceiveAsync(string from, string text, CancellationToken ct = default)
    {
        var match = CodeInText().Match(text ?? "");
        if (!match.Success || !cache.TryGetValue(CodeKey(match.Groups[1].Value), out string? id) || id is null) return false;
        if (!cache.TryGetValue(SessionKey(id), out Session? s) || s is null || s.Confirmed || s.ExpiresUtc <= Now) return false;

        // The message must come from the very number being verified
        var sender = PhoneNumber.Normalize("+" + new string((from ?? "").Where(char.IsDigit).ToArray()));
        if (sender != s.Phone)
        {
            log.LogInformation("WhatsApp code arrived from a different number than the account's; ignored");
            return false;
        }

        s.Confirmed = true;
        cache.Remove(CodeKey(s.Code));
        if (s.Purpose == WhatsAppPurpose.VerifyPhone && s.UserId is { } uid)
        {
            await db.Users.Where(u => u.Id == uid && u.IsActive && u.PhoneNumber == s.Phone)
                .ExecuteUpdateAsync(x => x.SetProperty(u => u.PhoneVerified, true).SetProperty(u => u.UpdatedAtUtc, Now), ct);
            log.LogInformation("User {UserId} verified their number by WhatsApp", uid);
        }
        return true;
    }

    public async Task ResetPasswordAsync(string sessionId, string newPassword, CancellationToken ct = default)
    {
        if (!cache.TryGetValue(SessionKey(sessionId), out Session? s) || s is null || s.Purpose != WhatsAppPurpose.ResetPassword || s.Used)
            throw new BadRequestException(ErrorCodes.OtpExpired, "The code has expired. Start again.");
        if (!s.Confirmed) throw new BadRequestException(ErrorCodes.NotConfirmed, "The WhatsApp message has not arrived yet.");
        if (passwords.IsTooWeak(newPassword))
            throw new BadRequestException("weak_password", "This password is too easy to guess. Choose a different one.");

        var user = await db.Users.FirstOrDefaultAsync(u => u.PhoneNumber == s.Phone && u.IsActive, ct)
            ?? throw new BadRequestException(ErrorCodes.OtpExpired, "The code has expired. Start again.");
        s.Used = true;
        var now = Now;
        user.PasswordHash = passwords.Hash(user, newPassword);
        user.FailedLoginCount = 0;
        user.LockoutEndUtc = null;
        user.PhoneVerified = true;
        user.UpdatedAtUtc = now;
        await db.SaveChangesAsync(ct);
        await db.RefreshTokens.Where(t => t.UserId == user.Id && t.RevokedAtUtc == null)
            .ExecuteUpdateAsync(x => x.SetProperty(t => t.RevokedAtUtc, now), ct);
        log.LogInformation("User {UserId} reset their password after WhatsApp verification", user.Id);
    }

    private static string SessionKey(string id) => $"wa-s:{id}";
    private static string CodeKey(string code) => $"wa-c:{code}";

    /// <summary>"MD-482913", "md 482913", or just the 6 digits.</summary>
    [GeneratedRegex(@"(?:MD[\s\-]*)?(\d{6})", RegexOptions.IgnoreCase)]
    private static partial Regex CodeInText();
}
