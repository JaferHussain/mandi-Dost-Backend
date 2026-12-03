using Microsoft.Extensions.Options;

namespace MandiDost.Api.Services.Sms;

/// <summary>
/// SMS settings (section "Sms"). Most Pakistani SMS gateways take a simple HTTP call with an API key,
/// the number and the text, so one URL template covers them; placeholders are filled and URL-encoded:
/// {key}, {to} (923001234567), {to_e164} (+923001234567), {message}.
/// Example: https://gateway.example.pk/api/send?api_key={key}&amp;to={to}&amp;text={message}
/// </summary>
public class SmsOptions
{
    public const string Section = "Sms";

    public string? Url { get; set; }
    public string? ApiKey { get; set; }
    /// <summary>GET (default) or POST (same filled-in URL, empty body).</summary>
    public string Method { get; set; } = "GET";
    /// <summary>The text sent. {code} is the one-time code. Roman Urdu keeps it one cheap SMS.</summary>
    public string MessageTemplate { get; set; } = "Mandi Dost code: {code}. Ye code kisi ko na batayen. 5 minute tak chalega.";
    /// <summary>
    /// Development/testing only: no SMS is sent; the code is written to the log and returned to the app,
    /// so sign-up and password reset can be tried before an SMS account exists. Ignored in Production.
    /// </summary>
    public bool DevShowCodes { get; set; }

    /// <summary>Set, and not the "PUT_…" placeholder from web.config.template.</summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Url) && !Url.StartsWith("PUT_", StringComparison.Ordinal);
}

public interface ISmsSender
{
    bool IsConfigured { get; }
    Task SendAsync(string e164Phone, string text, CancellationToken ct = default);
}

public class HttpSmsSender(HttpClient http, IOptions<SmsOptions> options, ILogger<HttpSmsSender> log) : ISmsSender
{
    private readonly SmsOptions _o = options.Value;
    public bool IsConfigured => _o.IsConfigured;

    public async Task SendAsync(string e164Phone, string text, CancellationToken ct = default)
    {
        if (!IsConfigured) throw new InvalidOperationException("SMS is not configured.");
        var values = new Dictionary<string, string>
        {
            ["key"] = _o.ApiKey ?? "",
            ["to"] = e164Phone.TrimStart('+'),
            ["to_e164"] = e164Phone,
            ["message"] = text,
        };
        var url = values.Aggregate(_o.Url!, (u, kv) => u.Replace("{" + kv.Key + "}", Uri.EscapeDataString(kv.Value)));

        // Some gateways want POST; they read the same filled-in query string
        using var res = string.Equals(_o.Method, "POST", StringComparison.OrdinalIgnoreCase)
            ? await http.PostAsync(url, null, ct)
            : await http.GetAsync(url, ct);

        if (!res.IsSuccessStatusCode)
        {
            // Never log the text: it contains the code
            log.LogWarning("SMS gateway answered {Status} for a message to ***{Last4}", (int)res.StatusCode, e164Phone[^4..]);
            throw new HttpRequestException($"SMS gateway answered {(int)res.StatusCode}");
        }
    }
}
