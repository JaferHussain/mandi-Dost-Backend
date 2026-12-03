using System.Net;
using MandiDost.Api.Common;
using MandiDost.Api.DTOs;
using MandiDost.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace MandiDost.Api.Controllers;

/// <summary>
/// Public web pages Google Play asks for: the privacy policy, and a page where an account can be deleted
/// without the app. Contact details come from settings (Legal:ContactEmail, Legal:ContactPhone).
/// </summary>
[ApiController]
[ApiExplorerSettings(IgnoreApi = true)]
public class LegalController(IAuthService auth, IUserService users, IConfiguration config) : ControllerBase
{
    private string Contact()
    {
        // "PUT_…" placeholders from web.config.template are treated as not set
        static string? Real(string? v) => string.IsNullOrWhiteSpace(v) || v.StartsWith("PUT_", StringComparison.Ordinal) ? null : v;
        var email = Real(config["Legal:ContactEmail"]);
        var phone = Real(config["Legal:ContactPhone"]);
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(email)) parts.Add($"<a href=\"mailto:{Enc(email)}\">{Enc(email)}</a>");
        if (!string.IsNullOrWhiteSpace(phone)) parts.Add($"<span dir=\"ltr\">{Enc(phone)}</span>");
        return parts.Count == 0 ? "" : string.Join(" · ", parts);
    }

    [HttpGet("/privacy")]
    public ContentResult Privacy()
    {
        var contact = Contact();
        var body = $"""
            <h1>منڈی دوست – رازداری کی پالیسی</h1>
            <p class="muted">Mandi Dost – Privacy Policy · آخری تبدیلی: {DateTime.UtcNow:yyyy-MM-dd}</p>

            <h2>ہم کیا معلومات رکھتے ہیں</h2>
            <ul>
              <li><b>اکاؤنٹ:</b> نام، موبائل نمبر، پاس ورڈ (صرف محفوظ ہیش کی شکل میں)، اور اگر آپ دیں تو شناختی کارڈ نمبر۔</li>
              <li><b>پروفائل اور کاروبار:</b> آپ کا شہر، واٹس ایپ نمبر، کاروبار کا نام اور پتا – جو آپ خود لکھیں۔</li>
              <li><b>اشتہار اور ضرورتیں:</b> جانور یا مال کی تفصیل، قیمت، تصویریں، اور جگہ (شہر/گاؤں جو آپ لکھیں)۔ ہم فون کا GPS استعمال نہیں کرتے۔</li>
              <li><b>پیغامات:</b> خریدار اور بیچنے والے کے درمیان پیغامات اور آواز والے پیغام۔</li>
              <li><b>آواز سے لکھنا:</b> جب آپ مائیک دبا کر بولتے ہیں تو آواز کو لکھائی میں بدلنے کے لیے فون کی Google سروس (یا ہمارا سرور) استعمال ہوتی ہے۔ یہ آواز ہم محفوظ نہیں رکھتے۔</li>
              <li><b>تکنیکی:</b> لاگ اِن کے وقت آئی پی ایڈریس (حفاظت کے لیے) اور غلطیوں کی معلومات۔</li>
            </ul>

            <h2>ہم یہ معلومات کس لیے استعمال کرتے ہیں</h2>
            <ul>
              <li>آپ کا اکاؤنٹ چلانے، اشتہار دکھانے، اور خریدار و بیچنے والے کو ملانے کے لیے۔</li>
              <li>آپ کا نمبر تصدیق کرنے اور پاس ورڈ بھولنے پر کوڈ بھیجنے کے لیے (SMS)۔</li>
              <li>دھوکے، جعلی اشتہار اور غلط استعمال روکنے کے لیے۔</li>
            </ul>
            <p>ہم آپ کی معلومات بیچتے نہیں۔ آپ کا نمبر دوسروں کو صرف تب نظر آتا ہے جب آپ نے پروفائل میں "نمبر دکھائیں" چنا ہو۔</p>

            <h2>کون سی سروسز استعمال ہوتی ہیں</h2>
            <ul>
              <li>سرور اور ڈیٹا بیس کی ہوسٹنگ کمپنی (معلومات وہیں محفوظ ہوتی ہیں)۔</li>
              <li>SMS بھیجنے والی کمپنی (صرف نمبر اور کوڈ)۔</li>
              <li>آواز سے لکھنے کے لیے Google کی سروس (اینڈرائیڈ فون پر)۔</li>
            </ul>

            <h2>آپ کے اختیار</h2>
            <ul>
              <li>پروفائل میں اپنی معلومات بدل سکتے ہیں۔</li>
              <li><b>اکاؤنٹ ختم کرنا:</b> ایپ میں "میرا کھاتہ ← اکاؤنٹ ختم کریں"، یا <a href="/delete-account">یہ صفحہ</a>۔ اس سے آپ کا نام، نمبر، شناختی کارڈ، پروفائل، کاروبار، پسندیدہ اور اطلاعات مٹ جاتے ہیں اور اشتہار ہٹ جاتے ہیں۔ پرانے پیغامات دوسرے شخص کے پاس "حذف شدہ صارف" کے نام سے رہتے ہیں۔</li>
            </ul>

            <h2>بچے</h2>
            <p>منڈی دوست 18 سال سے کم عمر بچوں کے لیے نہیں ہے۔</p>

            {(contact == "" ? "" : $"<h2>رابطہ</h2><p>{contact}</p>")}

            <hr>
            <h2 dir="ltr" lang="en">Summary in English</h2>
            <div dir="ltr" lang="en">
              <p>Mandi Dost stores the account details you give (name, mobile number, a hashed password, optional CNIC), your profile and business details,
              your listings and requirements (description, price, photos, the place you type – no GPS), and chat messages including voice notes.
              Speech-to-text for the microphone buttons uses Google's speech service on Android (or our server); recordings are not kept.
              We use the data to run the marketplace, verify your number and send reset codes by SMS, and to prevent fraud. We do not sell your data.
              Service providers: our hosting company, an SMS gateway (number and code only) and Google speech recognition.
              You can delete your account in the app (Profile → Delete account) or on <a href="/delete-account">this page</a>: your name, number, CNIC, profile,
              business, favourites and alerts are erased and your listings removed; past chats remain for the other person under "Deleted user".
              Not intended for children under 18.{(contact == "" ? "" : $" Contact: {contact}")}</p>
            </div>
            """;
        return Page("رازداری کی پالیسی – منڈی دوست", body);
    }

    [HttpGet("/delete-account")]
    public ContentResult DeleteAccountPage() => Page("اکاؤنٹ ختم کریں – منڈی دوست", DeleteForm(null, false));

    /// <summary>Delete without the app: the same checks as logging in (wrong tries lock the account for a while).</summary>
    [HttpPost("/delete-account")]
    [EnableRateLimiting(Auth.AuthConstants.AuthRateLimitPolicy)]
    [Consumes("application/x-www-form-urlencoded")]
    public async Task<ContentResult> DeleteAccountSubmit([FromForm] string? phone, [FromForm] string? password, [FromForm] string? confirm, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(phone) || string.IsNullOrWhiteSpace(password))
            return Page("اکاؤنٹ ختم کریں – منڈی دوست", DeleteForm("موبائل نمبر اور پاس ورڈ دونوں لکھیں۔", false), 400);
        if (confirm != "yes")
            return Page("اکاؤنٹ ختم کریں – منڈی دوست", DeleteForm("نیچے والے خانے پر نشان لگا کر تصدیق کریں۔", false), 400);
        try
        {
            var session = await auth.LoginAsync(new LoginRequest { PhoneNumber = phone, Password = password }, HttpContext.Connection.RemoteIpAddress?.ToString(), ct);
            await users.DeleteAccountAsync(session.User.Id, new DeleteAccountRequest { Password = password }, ct);
            return Page("اکاؤنٹ ختم ہو گیا – منڈی دوست", DeleteForm(null, true));
        }
        catch (AppException e) when (e.Code is ErrorCodes.InvalidCredentials or ErrorCodes.AccountLocked or ErrorCodes.AccountDisabled)
        {
            var msg = e.Code == ErrorCodes.AccountLocked ? "بہت بار غلط پاس ورڈ لکھا گیا۔ تھوڑی دیر بعد کوشش کریں۔" : "موبائل نمبر یا پاس ورڈ درست نہیں۔";
            return Page("اکاؤنٹ ختم کریں – منڈی دوست", DeleteForm(msg, false), 400);
        }
    }

    private string DeleteForm(string? error, bool done)
    {
        if (done)
            return """
                <h1>آپ کا اکاؤنٹ ختم ہو گیا</h1>
                <p>آپ کا نام، نمبر، شناختی کارڈ، پروفائل، کاروبار، پسندیدہ اور اطلاعات مٹا دی گئی ہیں، اور آپ کے اشتہار ہٹا دیے گئے ہیں۔ یہی نمبر چاہیں تو دوبارہ نیا اکاؤنٹ بنا سکتے ہیں۔</p>
                <p dir="ltr" lang="en">Your account has been deleted. Your personal details were erased and your listings removed.</p>
                """;
        var contact = Contact();
        return $"""
            <h1>منڈی دوست کا اکاؤنٹ ختم کریں</h1>
            <p><b>ایپ میں:</b> میرا کھاتہ ← اکاؤنٹ ختم کریں۔ یا یہاں اپنا نمبر اور پاس ورڈ لکھیں:</p>
            <p dir="ltr" lang="en" class="muted">Delete your Mandi Dost account: in the app go to Profile → Delete account, or enter your number and password below.</p>
            {(error is null ? "" : $"<p class=\"error\">{Enc(error)}</p>")}
            <form method="post" action="/delete-account">
              <label>موبائل نمبر<input name="phone" inputmode="tel" dir="ltr" placeholder="03001234567" required></label>
              <label>پاس ورڈ<input name="password" type="password" dir="ltr" required></label>
              <label class="check"><input type="checkbox" name="confirm" value="yes" required> میں سمجھتا ہوں کہ اکاؤنٹ ہمیشہ کے لیے ختم ہو جائے گا</label>
              <button type="submit">اکاؤنٹ ختم کریں</button>
            </form>
            <h2>کیا مٹ جائے گا</h2>
            <ul>
              <li>نام، موبائل نمبر، شناختی کارڈ نمبر، پروفائل اور کاروبار کی معلومات</li>
              <li>پسندیدہ، اطلاعات، اور ہر فون پر لاگ اِن</li>
              <li>آپ کے اشتہار ہٹا دیے جائیں گے اور کھلی ضرورتیں بند ہو جائیں گی</li>
            </ul>
            <p class="muted">پرانے پیغامات اور ریویو دوسرے شخص کے پاس "حذف شدہ صارف" کے نام سے رہتے ہیں تاکہ ان کی بات چیت مکمل رہے۔</p>
            {(contact == "" ? "" : $"<p>مدد: {contact}</p>")}
            """;
    }

    private static string Enc(string s) => WebUtility.HtmlEncode(s);

    private ContentResult Page(string title, string body, int status = 200) => new()
    {
        StatusCode = status,
        ContentType = "text/html; charset=utf-8",
        Content = $$"""
            <!doctype html>
            <html lang="ur" dir="rtl"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{{Enc(title)}}</title>
            <style>
              body{font-family:"Noto Nastaliq Urdu","Jameel Noori Nastaleeq",Tahoma,sans-serif;max-width:760px;margin:0 auto;padding:16px;line-height:2.1;color:#1d2b1f;background:#faf7f0}
              h1{color:#14532d;font-size:1.5em} h2{color:#14532d;font-size:1.15em;margin-top:1.6em}
              .muted{color:#6b7280;font-size:.9em} .error{background:#fef2f2;color:#b91c1c;padding:10px;border-radius:10px}
              form{display:grid;gap:12px;background:#fff;padding:16px;border-radius:16px;border:1px solid #e5e7eb}
              label{display:grid;gap:4px} input{font-size:18px;padding:10px;border:1px solid #d1d5db;border-radius:10px}
              .check{display:flex;gap:8px;align-items:center} button{background:#b91c1c;color:#fff;border:0;border-radius:12px;padding:12px;font-size:18px}
              [dir=ltr]{font-family:system-ui,sans-serif;line-height:1.6}
            </style></head><body>{{body}}</body></html>
            """,
    };
}
