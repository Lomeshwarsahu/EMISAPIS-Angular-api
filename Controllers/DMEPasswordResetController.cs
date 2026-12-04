using System.Collections.Concurrent;
using System.Security.Cryptography;
using EMISAPIS.Helpers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace EMISAPIS.Controllers
{
    /// <summary>
    /// DME "Forgot Password" from the login page (no login needed).
    /// OTP goes only to the user's registered mobile (users.storeOfficerMob) and is kept in users.pwdChangeOTP
    /// (same column as ChangePasswordForcefully). Expiry, wrong-try limit and resend cooldown are kept in memory.
    /// </summary>
    [Route("api/DMEPasswordReset")]
    [ApiController]
    [AllowAnonymous]
    public class DMEPasswordResetController : ControllerBase
    {
        private static readonly TimeSpan OtpLifetime = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan ResendCooldown = TimeSpan.FromSeconds(30);
        private const int MaxWrongTries = 5;

        // ponytail: in-memory state is per API process — an app-pool recycle drops it (user just sends a new OTP).
        // Move to a DB column if the API ever runs on more than one instance.
        private static readonly ConcurrentDictionary<int, OtpState> States = new();

        private readonly string _connectionString;
        private readonly OtpSmsService _otpSms;

        public DMEPasswordResetController(IConfiguration configuration, OtpSmsService otpSms)
        {
            _otpSms = otpSms;
            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("DefaultConnection is not configured.");
        }

        public class SendOtpRequest
        {
            public int UserId { get; set; }
        }

        public class ResetRequest
        {
            public int UserId { get; set; }
            public string? Otp { get; set; }
            public string? NewPassword { get; set; }
            public string? ConfirmPassword { get; set; }
        }

        private sealed class OtpState
        {
            public DateTime IssuedAtUtc { get; init; }
            public int WrongTries { get; set; }
        }

        /// <summary>Send OTP to the registered mobile of a DME login user.</summary>
        [HttpPost("send-otp")]
        public async Task<IActionResult> SendOtp([FromBody] SendOtpRequest req)
        {
            if (req == null || req.UserId <= 0)
                return BadRequest(new { message = "Please select your User ID." });

            if (States.TryGetValue(req.UserId, out var prev))
            {
                var wait = ResendCooldown - (DateTime.UtcNow - prev.IssuedAtUtc);
                if (wait > TimeSpan.Zero)
                    return StatusCode(429, new { message = $"Please wait {Math.Ceiling(wait.TotalSeconds)} seconds before requesting a new OTP." });
            }

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();

                string mobile;
                // Same user list as the DME tab on the login page (AuthController case 4).
                await using (var cmd = new SqlCommand(
                    "SELECT ISNULL(storeOfficerMob, '') FROM dbo.users WHERE user_id = @UserId AND authority = 12 AND user_id <> 12", conn))
                {
                    cmd.Parameters.AddWithValue("@UserId", req.UserId);
                    var result = await cmd.ExecuteScalarAsync();
                    if (result == null || result == DBNull.Value)
                        return NotFound(new { message = "User not found. Please select your User ID again." });
                    mobile = result.ToString()!.Trim();
                }

                if (mobile.Length < 10 || mobile == "0")
                {
                    return BadRequest(new
                    {
                        message = "No mobile number is registered for this user. Please contact the CGMSC IT section to reset your password.",
                    });
                }

                var otp = RandomNumberGenerator.GetInt32(1000, 10000).ToString();
                await using (var update = new SqlCommand(
                    "UPDATE dbo.users SET pwdChangeOTP = @Otp WHERE user_id = @UserId", conn))
                {
                    update.Parameters.AddWithValue("@Otp", otp);
                    update.Parameters.AddWithValue("@UserId", req.UserId);
                    await update.ExecuteNonQueryAsync();
                }
                States[req.UserId] = new OtpState { IssuedAtUtc = DateTime.UtcNow };

                try
                {
                    await using var log = new SqlCommand(
                        @"INSERT INTO dbo.smslog(mobno, sms, entrydate, module, reason)
                          VALUES(@Mob, @Sms, GETDATE(), 'FAC', 'Password Change due to forget Password')", conn);
                    log.Parameters.AddWithValue("@Mob", mobile);
                    log.Parameters.AddWithValue("@Sms", _otpSms.BuildMessage(otp));
                    await log.ExecuteNonQueryAsync();
                }
                catch
                {
                    // smslog schema may differ; OTP is already on users.
                }

                var templateId = _otpSms.Options.Templates?.SupplierAuth ?? "1407163911599431374";
                var (sent, detail) = await _otpSms.TrySendOtpAsync(mobile, otp, templateId);
                if (!sent && _otpSms.Options.Enabled)
                    return StatusCode(502, OtpSmsService.FailureBody(detail));

                var masked = "xxxxxx" + mobile[^4..];
                return Ok(new
                {
                    message = $"OTP sent to your registered mobile {masked}.",
                    mobileMask = masked,
                    validMinutes = (int)OtpLifetime.TotalMinutes,
                });
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new
                {
                    message = "Could not send OTP right now. Please try again.",
                    developerError = ex.Message,
                });
            }
        }

        /// <summary>Verify OTP and set the new password.</summary>
        [HttpPost("reset")]
        public async Task<IActionResult> Reset([FromBody] ResetRequest req)
        {
            if (req == null || req.UserId <= 0)
                return BadRequest(new { message = "Please select your User ID." });

            var otp = (req.Otp ?? string.Empty).Trim();
            if (otp.Length == 0)
                return BadRequest(new { message = "Please enter the OTP." });

            var newPassword = req.NewPassword ?? string.Empty;
            var pwdError = PasswordRuleError(newPassword);
            if (pwdError != null)
                return BadRequest(new { message = pwdError });
            if (newPassword != (req.ConfirmPassword ?? string.Empty))
                return BadRequest(new { message = "New password and confirm password do not match." });

            if (!States.TryGetValue(req.UserId, out var state))
                return BadRequest(new { message = "Please request an OTP first." });

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();

                if (DateTime.UtcNow - state.IssuedAtUtc > OtpLifetime)
                {
                    await ClearOtpAsync(conn, req.UserId);
                    return BadRequest(new { message = "OTP has expired. Please request a new OTP." });
                }

                string storedOtp;
                await using (var cmd = new SqlCommand(
                    "SELECT ISNULL(CAST(pwdChangeOTP AS VARCHAR(20)), '') FROM dbo.users WHERE user_id = @UserId AND authority = 12 AND user_id <> 12", conn))
                {
                    cmd.Parameters.AddWithValue("@UserId", req.UserId);
                    storedOtp = (await cmd.ExecuteScalarAsync())?.ToString()?.Trim() ?? string.Empty;
                }

                if (storedOtp.Length == 0)
                    return BadRequest(new { message = "Please request an OTP first." });

                if (!string.Equals(storedOtp, otp, StringComparison.Ordinal))
                {
                    state.WrongTries++;
                    if (state.WrongTries >= MaxWrongTries)
                    {
                        await ClearOtpAsync(conn, req.UserId);
                        return BadRequest(new { message = "Too many wrong attempts. Please request a new OTP." });
                    }
                    var left = MaxWrongTries - state.WrongTries;
                    return BadRequest(new { message = $"Incorrect OTP. {left} attempt{(left == 1 ? "" : "s")} left." });
                }

                await using (var update = new SqlCommand(
                    @"UPDATE dbo.users
                      SET password = @Password, passcommon = @Password, flagPwdChange = 'Y',
                          lastPwdChangeDate = GETDATE(), pwdChangeOTP = NULL
                      WHERE user_id = @UserId", conn))
                {
                    update.Parameters.AddWithValue("@Password", SaltedHash.CreateStored(newPassword));
                    update.Parameters.AddWithValue("@UserId", req.UserId);
                    await update.ExecuteNonQueryAsync();
                }
                States.TryRemove(req.UserId, out _);

                try
                {
                    await using var log = new SqlCommand(
                        @"INSERT INTO dbo.smslog(mobno, sms, entrydate, module, reason)
                          VALUES('', @Sms, GETDATE(), 'FAC', 'Password Change due to forget Password')", conn);
                    log.Parameters.AddWithValue("@Sms", $"Password reset for user {req.UserId}.");
                    await log.ExecuteNonQueryAsync();
                }
                catch
                {
                    // smslog schema may differ; password already updated.
                }

                return Ok(new { message = "Your password has been reset. Please login with your new password." });
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new
                {
                    message = "Could not reset password right now. Please try again.",
                    developerError = ex.Message,
                });
            }
        }

        /// <summary>Same rule as the forgot-password page: 8+ chars with at least one letter and one number.</summary>
        private static string? PasswordRuleError(string p)
        {
            if (string.IsNullOrWhiteSpace(p) || p.Length < 8)
                return "Password must be at least 8 characters.";
            if (!p.Any(char.IsLetter) || !p.Any(char.IsDigit))
                return "Password must contain at least one letter and one number.";
            return null;
        }

        private static async Task ClearOtpAsync(SqlConnection conn, int userId)
        {
            States.TryRemove(userId, out _);
            await using var cmd = new SqlCommand("UPDATE dbo.users SET pwdChangeOTP = NULL WHERE user_id = @UserId", conn);
            cmd.Parameters.AddWithValue("@UserId", userId);
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
