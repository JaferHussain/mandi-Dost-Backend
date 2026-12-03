using MandiDost.Api.Auth;
using MandiDost.Api.DTOs;
using MandiDost.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace MandiDost.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/users/me")]
public class UsersController(IUserService users) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<UserDto>> GetMe(CancellationToken ct) =>
        await users.GetMeAsync(User.GetUserId(), ct);

    /// <summary>Partial update – only fields that are sent are changed.</summary>
    [HttpPatch]
    public async Task<ActionResult<UserDto>> UpdateMe(UpdateProfileRequest request, CancellationToken ct) =>
        await users.UpdateMeAsync(User.GetUserId(), request, ct);

    /// <summary>Changes the password and signs out all devices.</summary>
    [HttpPut("password")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> ChangePassword(ChangePasswordRequest request, CancellationToken ct)
    {
        await users.ChangePasswordAsync(User.GetUserId(), request, ct);
        return NoContent();
    }

    /// <summary>Sends a 6-digit code by SMS to the account's own number.</summary>
    [HttpPost("phone/code")]
    [EnableRateLimiting(AuthConstants.AuthRateLimitPolicy)]
    [ProducesResponseType<OtpSentResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<OtpSentResponse>> SendPhoneCode(CancellationToken ct) =>
        await users.SendPhoneCodeAsync(User.GetUserId(), ct);

    /// <summary>Marks the number as verified when the code from the SMS is right.</summary>
    [HttpPost("phone/verify")]
    [EnableRateLimiting(AuthConstants.AuthRateLimitPolicy)]
    public async Task<ActionResult<UserDto>> VerifyPhone(VerifyPhoneRequest request, CancellationToken ct) =>
        await users.VerifyPhoneAsync(User.GetUserId(), request, ct);

    /// <summary>Deletes the account (needs the password). Personal data is wiped and every device is signed out.</summary>
    [HttpPost("delete")]
    [EnableRateLimiting(AuthConstants.AuthRateLimitPolicy)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> DeleteAccount(DeleteAccountRequest request, CancellationToken ct)
    {
        await users.DeleteAccountAsync(User.GetUserId(), request, ct);
        return NoContent();
    }
}
