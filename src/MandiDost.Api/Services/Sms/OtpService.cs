using System.Security.Cryptography;
using System.Text;
using MandiDost.Api.Common;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace MandiDost.Api.Services.Sms;

public enum OtpPurpose { VerifyPhone, ResetPassword }

/// <summary>What the app is told after a code is sent. DevCode is only filled in Development/Testing with Sms:DevShowCodes.</summary>
public record OtpSent(int ExpiresInSeconds, int ResendInSeconds, string? DevCode);

public interface IOtpService
{
    /// <summary>Creates a 6-digit code for this number and sends it by SMS.</summary>
    Task<OtpSent> SendAsync(string e164Phone, OtpPurpose purpose, CancellationToken ct = default);
    /// <summary>Checks a code; on success it is used up. Throws with otp_invalid / otp_expired / otp_too_many_attempts.</summary>
    void Verify(string e164Phone, OtpPurpose purpose, string code);
    /// <summary>Timing and limits as they would apply, without sending (used to answer the same way for unknown numbers).</summary>
    OtpSent Pretend(string e164Phone, OtpPurpose purpose);
}

/// <summary>
/// One-time codes kept in memory (the API runs as one server). Only a hash of the code is kept.
/// Limits: valid 5 minutes, 5 tries per code, a new code after 60 seconds, at most 5 codes per number per hour.
/// </summary>
public class OtpService(IMemoryCache cache, ISmsSender sms, IOptions<SmsOptions> options, IHostEnvironment env, TimeProvider clock, ILogger<OtpService> log) : IOtpService
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan ResendAfter = TimeSpan.FromSeconds(60);
    public const int MaxAttempts = 5;
    public const int MaxPerHour = 5;

    private sealed class Entry { public required byte[] Hash; public DateTime ExpiresUtc; public DateTime SentUtc; public int Attempts; }
    private sealed class Counter { public int Count; }

    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private bool DevMode => options.Value.DevShowCodes && !env.IsProduction();
    private static string Key(string phone, OtpPurpose p) => $"otp:{p}:{phone}";
    private static string HourKey(string phone) => $"otp-hour:{phone}";

    public async Task<OtpSent> SendAsync(string e164Phone, OtpPurpose purpose, CancellationToken ct = default)
    {
        CheckLimits(e164Phone, purpose);
        if (!sms.IsConfigured && !DevMode)
            throw new AppException(StatusCodes.Status503ServiceUnavailable, ErrorCodes.SmsUnavailable, "SMS sending is not set up yet.");

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        if (DevMode && !sms.IsConfigured)
        {
            log.LogWarning("DEV ONLY – no SMS sent. Code for ***{Last4} ({Purpose}): {Code}", e164Phone[^4..], purpose, code);
        }
        else
        {
            try { await sms.SendAsync(e164Phone, options.Value.MessageTemplate.Replace("{code}", code), ct); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                throw new AppException(StatusCodes.Status503ServiceUnavailable, ErrorCodes.SmsUnavailable, "The SMS could not be sent. Try again.");
            }
        }

        Remember(e164Phone, purpose, Hash(e164Phone, purpose, code));
        return new OtpSent((int)Lifetime.TotalSeconds, (int)ResendAfter.TotalSeconds, DevMode ? code : null);
    }

    public OtpSent Pretend(string e164Phone, OtpPurpose purpose)
    {
        CheckLimits(e164Phone, purpose);
        if (!sms.IsConfigured && !DevMode)
            throw new AppException(StatusCodes.Status503ServiceUnavailable, ErrorCodes.SmsUnavailable, "SMS sending is not set up yet.");
        // Count it like a real send (no code can ever match), so asking about unknown numbers is limited the same way
        Remember(e164Phone, purpose, RandomNumberGenerator.GetBytes(32));
        return new OtpSent((int)Lifetime.TotalSeconds, (int)ResendAfter.TotalSeconds, null);
    }

    private void Remember(string phone, OtpPurpose purpose, byte[] hash)
    {
        cache.Set(Key(phone, purpose), new Entry { Hash = hash, ExpiresUtc = Now + Lifetime, SentUtc = Now }, Lifetime);
        var hour = cache.GetOrCreate(HourKey(phone), e => { e.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1); return new Counter(); })!;
        Interlocked.Increment(ref hour.Count);
    }

    public void Verify(string e164Phone, OtpPurpose purpose, string code)
    {
        var key = Key(e164Phone, purpose);
        if (!cache.TryGetValue(key, out Entry? entry) || entry is null || entry.ExpiresUtc <= Now)
            throw new BadRequestException(ErrorCodes.OtpExpired, "The code has expired. Ask for a new one.");
        if (entry.Attempts >= MaxAttempts)
        {
            cache.Remove(key);
            throw new BadRequestException(ErrorCodes.OtpTooManyAttempts, "Too many wrong codes. Ask for a new one.");
        }

        var given = new string((code ?? "").Where(char.IsDigit).ToArray());
        if (!CryptographicOperations.FixedTimeEquals(entry.Hash, Hash(e164Phone, purpose, given)))
        {
            entry.Attempts++;
            throw new BadRequestException(ErrorCodes.OtpInvalid, "The code is not correct.");
        }
        cache.Remove(key); // a code works once
    }

    private void CheckLimits(string phone, OtpPurpose purpose)
    {
        if (cache.TryGetValue(Key(phone, purpose), out Entry? last) && last is not null && Now - last.SentUtc < ResendAfter)
        {
            var wait = (int)Math.Ceiling((ResendAfter - (Now - last.SentUtc)).TotalSeconds);
            throw new AppException(StatusCodes.Status429TooManyRequests, ErrorCodes.OtpWait, $"Wait {wait} seconds before asking for a new code.");
        }
        if (cache.TryGetValue(HourKey(phone), out Counter? hour) && hour is not null && hour.Count >= MaxPerHour)
            throw new AppException(StatusCodes.Status429TooManyRequests, ErrorCodes.OtpWait, "Too many codes for this number. Try again in an hour.");
    }

    private static byte[] Hash(string phone, OtpPurpose purpose, string code) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"{purpose}|{phone}|{code}"));
}
