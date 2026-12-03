using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MandiDost.Api.DTOs;
using Microsoft.AspNetCore.Hosting;

namespace MandiDost.Api.Tests;

/// <summary>A server set up with a (fake) WhatsApp business number and Meta app secret.</summary>
public class WhatsAppFactory : ApiFactory
{
    public const string Secret = "test-meta-app-secret";
    public const string VerifyToken = "test-verify-token-123";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("WhatsApp:BusinessNumber", "92 300 0000999");
        builder.UseSetting("WhatsApp:AppSecret", Secret);
        builder.UseSetting("WhatsApp:VerifyToken", VerifyToken);
    }
}

/// <summary>"Send us the code on WhatsApp": free number verification and password reset.</summary>
public class WhatsAppTests(WhatsAppFactory factory) : IClassFixture<WhatsAppFactory>
{
    private record Start(string SessionId, string Code, string Message, string Link, int ExpiresInSeconds, bool DevSimulate);
    private record Status(bool Confirmed, bool Expired);

    /// <summary>What Meta sends when someone messages the business number, signed like Meta signs it.</summary>
    private async Task<HttpResponseMessage> IncomingAsync(string fromDigits, string text, string? secret = WhatsAppFactory.Secret)
    {
        var body = JsonSerializer.Serialize(new
        {
            @object = "whatsapp_business_account",
            entry = new[] { new { changes = new[] { new { field = "messages", value = new
            {
                messaging_product = "whatsapp",
                messages = new[] { new { from = fromDigits, id = "wamid.test", type = "text", text = new { body = text } } },
            } } } } },
        });
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/whatsapp/webhook") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (secret is not null)
            req.Headers.Add("X-Hub-Signature-256", "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body))).ToLowerInvariant());
        return await factory.CreateClient().SendAsync(req);
    }

    private static string Intl(string local) => "92" + local[1..]; // 03001234567 → 923001234567

    [Fact]
    public async Task Methods_say_whatsapp_works_on_this_server()
    {
        var m = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/verification/methods");
        Assert.True(m.GetProperty("whatsapp").GetBoolean());
    }

    [Fact]
    public async Task Meta_can_confirm_the_webhook_only_with_our_token()
    {
        var c = factory.CreateClient();
        var ok = await c.GetAsync($"/api/whatsapp/webhook?hub.mode=subscribe&hub.verify_token={WhatsAppFactory.VerifyToken}&hub.challenge=4242");
        Assert.Equal("4242", await ok.Content.ReadAsStringAsync());
        var bad = await c.GetAsync("/api/whatsapp/webhook?hub.mode=subscribe&hub.verify_token=wrong&hub.challenge=4242");
        Assert.Equal(HttpStatusCode.Forbidden, bad.StatusCode);
    }

    [Fact]
    public async Task Signed_in_user_verifies_by_sending_the_code_from_their_own_number()
    {
        var c = factory.CreateClient();
        var phone = TestHelpers.NewPhone();
        c.WithToken((await c.RegisterAsync(phone)).AccessToken);

        var start = (await (await c.PostAsJsonAsync("/api/verification/whatsapp/start", new { purpose = "verify" })).Content.ReadFromJsonAsync<Start>())!;
        Assert.StartsWith("https://wa.me/923000000999?text=", start.Link);
        Assert.Contains($"MD-{start.Code}", Uri.UnescapeDataString(start.Link));
        Assert.False(start.DevSimulate);

        // From another number: ignored
        Assert.Equal(HttpStatusCode.OK, (await IncomingAsync("923339998877", start.Message)).StatusCode);
        Assert.False((await c.GetFromJsonAsync<Status>($"/api/verification/whatsapp/{start.SessionId}"))!.Confirmed);

        // Not signed by Meta: refused
        Assert.Equal(HttpStatusCode.Unauthorized, (await IncomingAsync(Intl(phone), start.Message, secret: "someone-else")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await IncomingAsync(Intl(phone), start.Message, secret: null)).StatusCode);
        Assert.False((await c.GetFromJsonAsync<Status>($"/api/verification/whatsapp/{start.SessionId}"))!.Confirmed);

        // The real thing (people may change the wording a little)
        await IncomingAsync(Intl(phone), $"Salam. mandi dost code md {start.Code}");
        Assert.True((await c.GetFromJsonAsync<Status>($"/api/verification/whatsapp/{start.SessionId}"))!.Confirmed);
        Assert.True((await c.GetFromJsonAsync<UserDto>("/api/users/me"))!.PhoneVerified);
    }

    [Fact]
    public async Task Forgot_password_by_whatsapp_sets_a_new_password_once()
    {
        var c = factory.CreateClient();
        var phone = TestHelpers.NewPhone();
        await c.RegisterAsync(phone, "Purana#2026");

        var start = (await (await c.PostAsJsonAsync("/api/verification/whatsapp/start", new { purpose = "reset", phoneNumber = phone })).Content.ReadFromJsonAsync<Start>())!;

        // Too early: the message hasn't arrived
        var early = await c.PostAsJsonAsync($"/api/verification/whatsapp/{start.SessionId}/reset-password", new { newPassword = "Naya#2026x" });
        Assert.Equal("not_confirmed", await early.ErrorCodeAsync());

        await IncomingAsync(Intl(phone), start.Message);
        var ok = await c.PostAsJsonAsync($"/api/verification/whatsapp/{start.SessionId}/reset-password", new { newPassword = "Naya#2026x" });
        Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync("/api/auth/login", new { phoneNumber = phone, password = "Purana#2026" })).StatusCode);
        var login = await c.PostAsJsonAsync("/api/auth/login", new { phoneNumber = phone, password = "Naya#2026x" });
        Assert.True((await login.Content.ReadFromJsonAsync<AuthResponse>())!.User.PhoneVerified);

        // The same session can't be used again
        var again = await c.PostAsJsonAsync($"/api/verification/whatsapp/{start.SessionId}/reset-password", new { newPassword = "Teesra#2026" });
        Assert.Equal("otp_expired", await again.ErrorCodeAsync());
    }

    [Fact]
    public async Task Verify_needs_a_signed_in_user()
    {
        var res = await factory.CreateClient().PostAsJsonAsync("/api/verification/whatsapp/start", new { purpose = "verify" });
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }
}

/// <summary>Development: no Meta account yet, but the flow can be tried with a pretend incoming message.</summary>
public class WhatsAppDevFactory : ApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("WhatsApp:DevSimulate", "true");
    }
}

public class WhatsAppDevTests(WhatsAppDevFactory factory) : IClassFixture<WhatsAppDevFactory>
{
    [Fact]
    public async Task Dev_server_can_pretend_the_message_arrived_but_the_real_webhook_stays_closed()
    {
        var c = factory.CreateClient();
        var phone = TestHelpers.NewPhone();
        c.WithToken((await c.RegisterAsync(phone)).AccessToken);
        var start = await (await c.PostAsJsonAsync("/api/verification/whatsapp/start", new { purpose = "verify" })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(start.GetProperty("devSimulate").GetBoolean());

        // Without Meta settings the real webhook refuses everything
        var webhook = await c.PostAsync("/api/whatsapp/webhook", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, webhook.StatusCode);

        var dev = await c.PostAsJsonAsync("/api/whatsapp/dev-receive", new { from = "92" + phone[1..], text = start.GetProperty("message").GetString() });
        Assert.True((await dev.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("confirmed").GetBoolean());
        Assert.True((await c.GetFromJsonAsync<UserDto>("/api/users/me"))!.PhoneVerified);
    }

    [Fact]
    public async Task Normal_test_server_has_no_pretend_endpoint()
    {
        // The plain test factory (no DevSimulate) answers 404
        using var plain = new ApiFactory();
        var res = await plain.CreateClient().PostAsJsonAsync("/api/whatsapp/dev-receive", new { from = "923001234567", text = "MD-123456" });
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }
}
