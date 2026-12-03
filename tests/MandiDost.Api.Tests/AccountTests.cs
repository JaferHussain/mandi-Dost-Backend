using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MandiDost.Api.DTOs;
using Microsoft.AspNetCore.Hosting;

namespace MandiDost.Api.Tests;

/// <summary>Forgot password, phone verification by SMS code, and deleting an account.</summary>
public class AccountTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static async Task<OtpSentResponse> Sent(HttpResponseMessage res)
    {
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<OtpSentResponse>())!;
    }

    private static Task<HttpResponseMessage> Login(HttpClient c, string phone, string password) =>
        c.PostAsJsonAsync("/api/auth/login", new { phoneNumber = phone, password });

    [Fact]
    public async Task Forgot_password_sends_a_code_and_the_code_sets_a_new_password_once()
    {
        var c = factory.CreateClient();
        var phone = TestHelpers.NewPhone();
        await c.RegisterAsync(phone, "Purana#2026");

        var sent = await Sent(await c.PostAsJsonAsync("/api/auth/forgot-password", new { phoneNumber = phone }));
        Assert.Equal(300, sent.ExpiresInSeconds);
        Assert.Equal(60, sent.ResendInSeconds);
        Assert.Matches(@"^\d{6}$", sent.DevCode!);

        // Wrong code
        var wrongCode = sent.DevCode == "000000" ? "111111" : "000000";
        var wrong = await c.PostAsJsonAsync("/api/auth/reset-password", new { phoneNumber = phone, code = wrongCode, newPassword = "Naya#2026x" });
        Assert.Equal("otp_invalid", await wrong.ErrorCodeAsync());

        // Right code (spaces are fine)
        var ok = await c.PostAsJsonAsync("/api/auth/reset-password", new { phoneNumber = phone, code = $" {sent.DevCode} ", newPassword = "Naya#2026x" });
        Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await Login(c, phone, "Purana#2026")).StatusCode);
        var login = await Login(c, phone, "Naya#2026x");
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        // Getting the SMS proved the number
        Assert.True((await login.Content.ReadFromJsonAsync<AuthResponse>())!.User.PhoneVerified);

        // A code works only once
        var again = await c.PostAsJsonAsync("/api/auth/reset-password", new { phoneNumber = phone, code = sent.DevCode, newPassword = "Teesra#2026" });
        Assert.Equal("otp_expired", await again.ErrorCodeAsync());
    }

    [Fact]
    public async Task Forgot_password_answers_the_same_for_an_unknown_number_and_limits_resending()
    {
        var c = factory.CreateClient();
        var unknown = await Sent(await c.PostAsJsonAsync("/api/auth/forgot-password", new { phoneNumber = TestHelpers.NewPhone() }));
        Assert.Equal(300, unknown.ExpiresInSeconds);
        Assert.Null(unknown.DevCode); // nothing was sent

        var phone = TestHelpers.NewPhone();
        await c.RegisterAsync(phone);
        await Sent(await c.PostAsJsonAsync("/api/auth/forgot-password", new { phoneNumber = phone }));
        var tooSoon = await c.PostAsJsonAsync("/api/auth/forgot-password", new { phoneNumber = phone });
        Assert.Equal(HttpStatusCode.TooManyRequests, tooSoon.StatusCode);
        Assert.Equal("otp_wait", await tooSoon.ErrorCodeAsync());
    }

    [Fact]
    public async Task Five_wrong_codes_use_up_the_code()
    {
        var c = factory.CreateClient();
        var phone = TestHelpers.NewPhone();
        await c.RegisterAsync(phone);
        var sent = await Sent(await c.PostAsJsonAsync("/api/auth/forgot-password", new { phoneNumber = phone }));
        var wrongCode = sent.DevCode == "000000" ? "111111" : "000000";
        for (var i = 0; i < 5; i++)
            Assert.Equal("otp_invalid", await (await c.PostAsJsonAsync("/api/auth/reset-password", new { phoneNumber = phone, code = wrongCode, newPassword = "Naya#2026x" })).ErrorCodeAsync());

        // Even the right code no longer works
        var right = await c.PostAsJsonAsync("/api/auth/reset-password", new { phoneNumber = phone, code = sent.DevCode, newPassword = "Naya#2026x" });
        Assert.Equal("otp_too_many_attempts", await right.ErrorCodeAsync());
    }

    [Fact]
    public async Task Signed_in_user_verifies_their_number_with_a_code()
    {
        var c = factory.CreateClient();
        var auth = await c.RegisterAsync();
        Assert.False(auth.User.PhoneVerified);
        c.WithToken(auth.AccessToken);

        var sent = await Sent(await c.PostAsync("/api/users/me/phone/code", null));
        var bad = await c.PostAsJsonAsync("/api/users/me/phone/verify", new { code = "12345" });
        Assert.Equal("validation_failed", await bad.ErrorCodeAsync()); // 5 digits

        var res = await c.PostAsJsonAsync("/api/users/me/phone/verify", new { code = sent.DevCode });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.True((await res.Content.ReadFromJsonAsync<UserDto>())!.PhoneVerified);

        var twice = await c.PostAsync("/api/users/me/phone/code", null);
        Assert.Equal("already_verified", await twice.ErrorCodeAsync());
    }

    [Fact]
    public async Task Deleting_an_account_wipes_personal_data_takes_down_its_requirements_and_frees_the_number()
    {
        var c = factory.CreateClient();
        var phone = TestHelpers.NewPhone();
        var auth = await c.RegisterAsync(phone, "Bakra#2026", "حذف کرنے والا");
        c.WithToken(auth.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await c.PutAsJsonAsync("/api/users/me/business", new { businessName = "پرانا ہوٹل", type = "restaurant", locationId = 1 })).StatusCode);
        var req = await c.PostAsJsonAsync("/api/purchase-requests", new { categoryId = 7, locationId = 1, quantity = 100, quantityUnit = "maund", frequency = "oneTime" });
        Assert.Equal(HttpStatusCode.Created, req.StatusCode);
        var requestId = (await req.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

        // Wrong password: nothing happens
        var wrong = await c.PostAsJsonAsync("/api/users/me/delete", new { password = "galat-password" });
        Assert.Equal("wrong_password", await wrong.ErrorCodeAsync());

        var deleted = await c.PostAsJsonAsync("/api/users/me/delete", new { password = "Bakra#2026" });
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        // Can't log in, can't refresh, the old token no longer reaches the account
        Assert.Equal(HttpStatusCode.Unauthorized, (await Login(factory.CreateClient(), phone, "Bakra#2026")).StatusCode);
        var refresh = await factory.CreateClient().PostAsJsonAsync("/api/auth/refresh", new { refreshToken = auth.RefreshToken });
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/api/users/me")).StatusCode);

        // Their open requirement is closed: no longer public (or, if shown, without their name or business)
        var detail = await factory.CreateClient().GetAsync($"/api/purchase-requests/{requestId}");
        if (detail.StatusCode != HttpStatusCode.NotFound)
        {
            var body = await detail.Content.ReadAsStringAsync();
            Assert.Contains("\"closed\"", body);
            Assert.DoesNotContain("حذف کرنے والا", body);
            Assert.DoesNotContain("پرانا ہوٹل", body);
        }
        var open = await factory.CreateClient().GetStringAsync("/api/purchase-requests");
        Assert.DoesNotContain($"\"id\":{requestId},", open);

        // The number is free for a new account
        var again = await factory.CreateClient().RegisterAsync(phone, "Naya#2026x", "نیا مالک");
        Assert.Equal("نیا مالک", again.User.FullName);
    }

    [Fact]
    public async Task Account_can_be_deleted_from_the_web_page_without_the_app()
    {
        var c = factory.CreateClient();
        var page = await c.GetAsync("/delete-account");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("اکاؤنٹ ختم کریں", await page.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/privacy")).StatusCode);

        var phone = TestHelpers.NewPhone();
        await c.RegisterAsync(phone, "Bakra#2026");
        var form = (string p, string? confirm) => new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["phone"] = phone, ["password"] = p, ["confirm"] = confirm ?? "",
        });

        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsync("/delete-account", form("Bakra#2026", null))).StatusCode); // not ticked
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsync("/delete-account", form("galat", "yes"))).StatusCode);
        var done = await c.PostAsync("/delete-account", form("Bakra#2026", "yes"));
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        Assert.Contains("ختم ہو گیا", await done.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await Login(c, phone, "Bakra#2026")).StatusCode);
    }
}

/// <summary>A server where SMS isn't set up (like production before an SMS account exists).</summary>
public class NoSmsFactory : ApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Sms:DevShowCodes", "false");
    }
}

public class NoSmsTests(NoSmsFactory factory) : IClassFixture<NoSmsFactory>
{
    [Fact]
    public async Task Without_an_sms_service_codes_are_refused_instead_of_pretending()
    {
        var c = factory.CreateClient();
        var phone = TestHelpers.NewPhone();
        await c.RegisterAsync(phone);
        var res = await c.PostAsJsonAsync("/api/auth/forgot-password", new { phoneNumber = phone });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        Assert.Equal("sms_unavailable", await res.ErrorCodeAsync());
    }
}
