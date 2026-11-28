using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Appwebbongda.Data;
using Appwebbongda.Models;
using Appwebbongda.DTOs;
using Appwebbongda.Services;
using Google.Apis.Auth;
using System;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;

namespace Appwebbongda.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [EnableRateLimiting("auth")] // gioi han 5 request/phut/IP cho tat ca endpoint dang nhap/OTP
    public class AuthController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly IJwtService _jwtService;
        private readonly IOtpService _otpService;
        private readonly IEmailSender _emailSender;
        private readonly ISmsSender _smsSender;
        private readonly IConfiguration _config;
        private readonly ISubscriptionService _subscription;
        private readonly AdminNotificationService _notifications;

        private const string AdminEmail = "aadmin588@gmail.com";

        public AuthController(
            AppDbContext context,
            IJwtService jwtService,
            IOtpService otpService,
            IEmailSender emailSender,
            ISmsSender smsSender,
            IConfiguration config,
            ISubscriptionService subscription, AdminNotificationService notifications)
        {
            _context = context;
            _jwtService = jwtService;
            _otpService = otpService;
            _emailSender = emailSender;
            _smsSender = smsSender;
            _config = config;
            _subscription = subscription;
            _notifications = notifications;
        }

        private static string HashPassword(string password) =>
            BCrypt.Net.BCrypt.HashPassword(password);

        private static bool VerifyPassword(string password, string hash)
        {
            try { return BCrypt.Net.BCrypt.Verify(password, hash); }
            catch { return false; }
        }

        private static string RoleForEmail(string email) =>
            string.Equals(email, AdminEmail, StringComparison.OrdinalIgnoreCase) ? "Admin" : "User";

        // ---------- LOGIN thuong ----------
        [HttpPost("login")]
        public async Task<IActionResult> Login([FromBody] LoginRequest request)
        {
            try
            {
                var user = await _context.Users.FirstOrDefaultAsync(u => u.Email == request.Email);
                if (user == null || !VerifyPassword(request.Password, user.PasswordHash))
                    return Unauthorized(new { message = "Email hoac mat khau khong chinh xac!" });

                // Kiem tra goi het han TRUOC khi cap token -> token luon mang dung Role
                if (_subscription.ApplyExpiryIfNeeded(user))
                    await _context.SaveChangesAsync();

                var jwtToken = _jwtService.GenerateToken(user);
                await _notifications.RecordLoginAsync(user);
                return Ok(new
                {
                    token = jwtToken,
                    user = new
                    {
                        user.Id,
                        user.Email,
                        user.FullName,
                        user.Role,
                        user.Plan,
                        user.PlanExpiry,
                        daysRemaining = _subscription.GetDaysRemaining(user)
                    }
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Loi he thong khi dang nhap.", error = ex.Message });
            }
        }

        // ---------- SEND OTP ----------
        [HttpPost("register/send-otp")]
        public async Task<IActionResult> SendOtp([FromBody] RegisterRequest request)
        {
            var email = (request.Email ?? "").Trim();

            if (string.IsNullOrWhiteSpace(email))
                return BadRequest(new { success = false, message = "Email khong hop le." });

            var userExists = await _context.Users.AnyAsync(u => u.Email == email);
            if (userExists)
                return Conflict(new { success = false, message = "Email nay da duoc su dung." });

            // Kiem tra cau hinh Brevo ngay tai controller de khong bi bao thanh cong gia.
            var brevoApiKey = _config["Brevo:ApiKey"];
            var brevoFrom = _config["Brevo:From"];

            if (string.IsNullOrWhiteSpace(brevoApiKey) || string.IsNullOrWhiteSpace(brevoFrom))
            {
                Console.WriteLine("[OTP-REGISTER] Thieu cau hinh Brevo:ApiKey hoac Brevo:From.");
                return StatusCode(500, new
                {
                    success = false,
                    message = "May chu chua cau hinh dich vu gui email."
                });
            }

            try
            {
                var otpCode = _otpService.GenerateOtp(email);

                Console.WriteLine($"[OTP-REGISTER] Dang gui OTP den {email}...");

                await _emailSender.SendEmailAsync(
                    email,
                    "Xac thuc OTP - PNH Football",
                    $"Ma OTP cua ban la: {otpCode}. Hieu luc 5 phut.");

                Console.WriteLine($"[OTP-REGISTER] Gui OTP thanh cong den {email}.");

                return Ok(new { success = true, message = "Da gui OTP den email." });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[OTP-REGISTER-ERROR] {ex.Message}");
                return StatusCode(502, new
                {
                    success = false,
                    message = "Khong gui duoc OTP qua email.",
                    error = ex.Message
                });
            }
        }

        // ---------- VERIFY OTP + tao user ----------
        [HttpPost("register/verify-otp")]
        public async Task<IActionResult> VerifyOtp([FromBody] VerifyOtpRequest request)
        {
            if (!_otpService.ValidateOtp(request.ContactInfo, request.OtpCode))
                return BadRequest(new { success = false, message = "Ma OTP khong chinh xac hoac da het han." });

            if (await _context.Users.AnyAsync(u => u.Email == request.Email))
                return Conflict(new { success = false, message = "Email nay da duoc su dung." });

            var newUser = new User
            {
                FullName = request.FullName,
                Email = request.Email,
                PhoneNumber = null,
                PasswordHash = HashPassword(request.Password),
                Role = RoleForEmail(request.Email),
                CreatedAt = DateTime.UtcNow
            };
            _context.Users.Add(newUser);
            await _context.SaveChangesAsync();

            var token = _jwtService.GenerateToken(newUser);
            return Ok(new
            {
                success = true,
                message = "Dang ky thanh cong.",
                data = new { token, user = new { newUser.Id, newUser.FullName, newUser.Email, newUser.Role } }
            });
        }

        // ---------- GOOGLE LOGIN THAT ----------
        [HttpPost("login/external")]
        public async Task<IActionResult> ExternalLogin([FromBody] ExternalAuthDto dto)
        {
            // Facebook: xu ly rieng (xac minh accessToken qua Graph API)
            if (string.Equals(dto.Provider, "Facebook", StringComparison.OrdinalIgnoreCase))
                return await FacebookLogin(dto);

            if (!string.Equals(dto.Provider, "Google", StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { success = false, message = "Chi ho tro dang nhap Google hoac Facebook." });

            if (string.IsNullOrEmpty(dto.IdToken))
                return BadRequest(new { success = false, message = "Thieu idToken tu Google." });

            GoogleJsonWebSignature.Payload payload;
            try
            {
                var clientId = _config["Google:ClientId"];
                var settings = new GoogleJsonWebSignature.ValidationSettings();
                if (!string.IsNullOrEmpty(clientId))
                    settings.Audience = new[] { clientId };

                payload = await GoogleJsonWebSignature.ValidateAsync(dto.IdToken, settings);
            }
            catch (Exception)
            {
                return Unauthorized(new { success = false, message = "idToken Google khong hop le." });
            }

            var email = payload.Email;
            var name = payload.Name ?? email;
            var googleId = payload.Subject;

            var user = await _context.Users.FirstOrDefaultAsync(u =>
                (u.Provider == "Google" && u.ProviderId == googleId) || u.Email == email);

            if (user == null)
            {
                user = new User
                {
                    FullName = name,
                    Email = email,
                    PasswordHash = HashPassword(Guid.NewGuid().ToString()),
                    Provider = "Google",
                    ProviderId = googleId,
                    Role = RoleForEmail(email),
                    CreatedAt = DateTime.UtcNow
                };
                _context.Users.Add(user);
                await _context.SaveChangesAsync();
            }
            else if (string.IsNullOrEmpty(user.Provider))
            {
                user.Provider = "Google";
                user.ProviderId = googleId;
                user.Role = RoleForEmail(email);
                await _context.SaveChangesAsync();
            }

            // Kiem tra goi het han truoc khi cap token
            if (_subscription.ApplyExpiryIfNeeded(user))
                await _context.SaveChangesAsync();

            var token = _jwtService.GenerateToken(user);
            await _notifications.RecordLoginAsync(user);
            return Ok(new
            {
                success = true,
                message = "Dang nhap Google thanh cong.",
                data = new { token, user = new { user.Id, user.FullName, user.Email, user.Role, user.AvatarUrl, user.Plan, user.PlanExpiry } }
            });
        }

        // ---------- FACEBOOK LOGIN ----------
        // Cau hinh (bien moi truong tren Northflank):
        //   Facebook__AppId      = App ID (Meta for Developers -> Settings -> Basic)
        //   Facebook__AppSecret  = App Secret (cung cho do) - TUYET DOI KHONG dua len frontend/GitHub
        //
        // Luong: frontend dung Facebook JS SDK lay accessToken -> POST /api/Auth/login/external
        //        { provider: "Facebook", accessToken }
        //        Backend KHONG tin token tu client: goi debug_token de chung minh token
        //        cap cho DUNG app cua minh, roi moi lay thong tin nguoi dung.
        private static readonly HttpClient _fbHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        private const string FbGraph = "https://graph.facebook.com/v21.0";

        private async Task<IActionResult> FacebookLogin(ExternalAuthDto dto)
        {
            var appId = _config["Facebook:AppId"]?.Trim();
            var appSecret = _config["Facebook:AppSecret"]?.Trim();
            if (string.IsNullOrEmpty(appId) || string.IsNullOrEmpty(appSecret))
            {
                Console.WriteLine("[FB-LOGIN] Chua cau hinh Facebook__AppId / Facebook__AppSecret.");
                return StatusCode(501, new { success = false, code = "FB_NOT_CONFIGURED", message = "Đăng nhập Facebook chưa được cấu hình trên máy chủ." });
            }

            var accessToken = dto.AccessToken?.Trim();
            if (string.IsNullOrEmpty(accessToken))
                return BadRequest(new { success = false, message = "Thiếu accessToken từ Facebook." });

            string fbId, name, email;
            string? picture = null;
            try
            {
                // 1) Xac minh token: hop le + dung app cua minh
                var dbgUrl = $"{FbGraph}/debug_token?input_token={Uri.EscapeDataString(accessToken)}" +
                             $"&access_token={Uri.EscapeDataString(appId + "|" + appSecret)}";
                using var dbgDoc = JsonDocument.Parse(await _fbHttp.GetStringAsync(dbgUrl));
                var d = dbgDoc.RootElement.GetProperty("data");

                var isValid = d.TryGetProperty("is_valid", out var v) && v.GetBoolean();
                var tokenApp = d.TryGetProperty("app_id", out var a) ? a.GetString() : null;
                var tokenUser = d.TryGetProperty("user_id", out var u) ? u.GetString() : null;
                if (!isValid || tokenApp != appId || string.IsNullOrEmpty(tokenUser))
                    return Unauthorized(new { success = false, message = "accessToken Facebook không hợp lệ." });

                // 2) Lay thong tin nguoi dung
                var meUrl = $"{FbGraph}/me?fields=id,name,email,picture.type(large)&access_token={Uri.EscapeDataString(accessToken)}";
                using var meDoc = JsonDocument.Parse(await _fbHttp.GetStringAsync(meUrl));
                var me = meDoc.RootElement;

                fbId = me.GetProperty("id").GetString() ?? "";
                if (fbId != tokenUser)   // chong gia mao: id phai khop voi chu so huu token
                    return Unauthorized(new { success = false, message = "accessToken Facebook không hợp lệ." });

                name = me.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                email = me.TryGetProperty("email", out var e) ? e.GetString() ?? "" : "";
                if (me.TryGetProperty("picture", out var pic) && pic.TryGetProperty("data", out var pd)
                    && pd.TryGetProperty("url", out var pu))
                    picture = pu.GetString();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FB-LOGIN-ERROR] {ex.Message}");
                return Unauthorized(new { success = false, message = "Không xác minh được tài khoản Facebook. Vui lòng thử lại." });
            }

            email = email.Trim();
            if (string.IsNullOrEmpty(email))
                return UnprocessableEntity(new
                {
                    success = false,
                    code = "FB_NO_EMAIL",
                    message = "Tài khoản Facebook không chia sẻ email. Hãy cho phép quyền Email khi đăng nhập, hoặc đăng ký bằng email/mật khẩu."
                });

            var user = await _context.Users.FirstOrDefaultAsync(u =>
                (u.Provider == "Facebook" && u.ProviderId == fbId) || u.Email == email);

            if (user == null)
            {
                user = new User
                {
                    FullName = string.IsNullOrWhiteSpace(name) ? email : name,
                    Email = email,
                    PasswordHash = HashPassword(Guid.NewGuid().ToString()),
                    Provider = "Facebook",
                    ProviderId = fbId,
                    // KHONG cap quyen Admin qua Facebook (khac Google): Admin chi dang nhap bang cach da xac thuc khac.
                    Role = "User",
                    AvatarUrl = picture,
                    CreatedAt = DateTime.UtcNow
                };
                _context.Users.Add(user);
                await _context.SaveChangesAsync();
            }
            else if (string.IsNullOrEmpty(user.Provider))
            {
                // Tai khoan dang ky bang email/mat khau trung email Facebook -> noi tai khoan, giu nguyen Role.
                user.Provider = "Facebook";
                user.ProviderId = fbId;
                if (string.IsNullOrEmpty(user.AvatarUrl)) user.AvatarUrl = picture;
                await _context.SaveChangesAsync();
            }

            if (_subscription.ApplyExpiryIfNeeded(user))
                await _context.SaveChangesAsync();

            var token = _jwtService.GenerateToken(user);
            await _notifications.RecordLoginAsync(user);
            return Ok(new
            {
                success = true,
                message = "Dang nhap Facebook thanh cong.",
                data = new { token, user = new { user.Id, user.FullName, user.Email, user.Role, user.AvatarUrl, user.Plan, user.PlanExpiry } }
            });
        }

        // ===================================================================
        // MOI: lay id user tu token
        // ===================================================================
        private int? GetCurrentUserId()
        {
            var sub = User.FindFirstValue(ClaimTypes.NameIdentifier)
                   ?? User.FindFirstValue("sub");
            return int.TryParse(sub, out var id) ? id : (int?)null;
        }

        // GET /api/Auth/me
        [HttpGet("me")]
        [Authorize]
        public async Task<IActionResult> Me()
        {
            var uid = GetCurrentUserId();
            if (uid == null) return Unauthorized(new { success = false, message = "Token khong hop le." });

            var user = await _context.Users.FindAsync(uid.Value);
            if (user == null) return NotFound(new { success = false, message = "Khong tim thay nguoi dung." });

            // Kiem tra het han moi lan lay thong tin ca nhan
            if (_subscription.ApplyExpiryIfNeeded(user))
                await _context.SaveChangesAsync();

            return Ok(new
            {
                success = true,
                data = new
                {
                    user.Id,
                    user.Email,
                    user.FullName,
                    user.PhoneNumber,
                    user.Role,
                    user.AvatarUrl,
                    user.Plan,
                    user.PlanExpiry,
                    daysRemaining = _subscription.GetDaysRemaining(user)
                }
            });
        }

        // PUT /api/Auth/profile  -- sua LOI 2
        [HttpPut("profile")]
        [Authorize]
        public async Task<IActionResult> UpdateProfile([FromBody] UpdateProfileDto dto)
        {
            var uid = GetCurrentUserId();
            if (uid == null) return Unauthorized(new { success = false, message = "Token khong hop le." });

            var user = await _context.Users.FindAsync(uid.Value);
            if (user == null) return NotFound(new { success = false, message = "Khong tim thay nguoi dung." });

            if (!string.IsNullOrWhiteSpace(dto.FullName)) user.FullName = dto.FullName.Trim();
            if (dto.PhoneNumber != null) user.PhoneNumber = dto.PhoneNumber;
            // Luu anh dai dien (cho phep chuoi rong = xoa anh)
            if (dto.AvatarUrl != null) user.AvatarUrl = dto.AvatarUrl;

            await _context.SaveChangesAsync();

            return Ok(new
            {
                success = true,
                message = "Cap nhat ho so thanh cong.",
                data = new { user.Id, user.Email, user.FullName, user.PhoneNumber, user.Role, user.AvatarUrl }
            });
        }

        // PUT /api/Auth/change-password  -- sua LOI 7
        [HttpPut("change-password")]
        [Authorize]
        public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordDto dto)
        {
            var uid = GetCurrentUserId();
            if (uid == null) return Unauthorized(new { success = false, message = "Token khong hop le." });

            var user = await _context.Users.FindAsync(uid.Value);
            if (user == null) return NotFound(new { success = false, message = "Khong tim thay nguoi dung." });

            if (!VerifyPassword(dto.CurrentPassword, user.PasswordHash))
                return BadRequest(new { success = false, message = "Mat khau hien tai khong dung." });

            if (string.IsNullOrWhiteSpace(dto.NewPassword) || dto.NewPassword.Length < 6)
                return BadRequest(new { success = false, message = "Mat khau moi phai tu 6 ky tu." });

            user.PasswordHash = HashPassword(dto.NewPassword);
            await _context.SaveChangesAsync();

            return Ok(new { success = true, message = "Doi mat khau thanh cong." });
        }

        // ===================================================================
        // POST /api/Auth/forgot-password -- gui OTP ve email
        // ===================================================================
        [HttpPost("forgot-password")]
        public async Task<IActionResult> ForgotPassword([FromBody] ForgotPasswordDto dto)
        {
            var email = (dto.Email ?? "").Trim();

            if (string.IsNullOrWhiteSpace(email))
                return BadRequest(new { success = false, message = "Email khong hop le." });

            Console.WriteLine($"[OTP-FORGOT] Nhan yeu cau gui OTP cho {email}.");

            var user = await _context.Users.FirstOrDefaultAsync(u => u.Email == email);

            // Neu khong tim thay user thi phai bao loi, khong duoc tra 200 thanh cong.
            // Day la nguyen nhan truoc do frontend bao 'da gui' nhung khong co log BREVO.
            if (user == null)
            {
                Console.WriteLine($"[OTP-FORGOT] Khong tim thay tai khoan voi email {email}.");
                return NotFound(new
                {
                    success = false,
                    message = "Email nay chua dang ky tai khoan."
                });
            }

            // Kiem tra cau hinh Brevo truoc khi tao OTP.
            var brevoApiKey = _config["Brevo:ApiKey"];
            var brevoFrom = _config["Brevo:From"];

            if (string.IsNullOrWhiteSpace(brevoApiKey) || string.IsNullOrWhiteSpace(brevoFrom))
            {
                Console.WriteLine("[OTP-FORGOT] Thieu cau hinh Brevo:ApiKey hoac Brevo:From.");
                return StatusCode(500, new
                {
                    success = false,
                    message = "May chu chua cau hinh dich vu gui email."
                });
            }

            try
            {
                var normalizedEmail = email.ToLowerInvariant();
                var otp = _otpService.GenerateOtp("reset:" + normalizedEmail);

                Console.WriteLine($"[OTP-FORGOT] Dang gui OTP qua Brevo den {email}...");

                await _emailSender.SendEmailAsync(
                    email,
                    "Dat lai mat khau - PNH Football",
                    $"Ma OTP dat lai mat khau cua ban la: {otp}. Hieu luc 5 phut. Neu khong phai ban yeu cau, hay bo qua email nay.");

                Console.WriteLine($"[OTP-FORGOT] Gui OTP thanh cong den {email}.");

                return Ok(new
                {
                    success = true,
                    message = "Da gui ma OTP den email."
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[OTP-FORGOT-ERROR] {ex.Message}");

                return StatusCode(502, new
                {
                    success = false,
                    message = "Khong gui duoc OTP qua email.",
                    error = ex.Message
                });
            }
        }

        // ===================================================================
        // MOI: POST /api/Auth/reset-password -- dat lai mk bang OTP (LOI 4)
        // ===================================================================
        [HttpPost("reset-password")]
        public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordDto dto)
        {
            var email = (dto.Email ?? "").Trim();

            if (!_otpService.ValidateOtp("reset:" + email.ToLowerInvariant(), dto.OtpCode))
                return BadRequest(new { success = false, message = "Ma OTP khong dung hoac da het han." });

            if (string.IsNullOrWhiteSpace(dto.NewPassword) || dto.NewPassword.Length < 6)
                return BadRequest(new { success = false, message = "Mat khau moi phai tu 6 ky tu." });

            var user = await _context.Users.FirstOrDefaultAsync(u => u.Email == email);
            if (user == null)
                return NotFound(new { success = false, message = "Khong tim thay tai khoan." });

            user.PasswordHash = HashPassword(dto.NewPassword);
            await _context.SaveChangesAsync();

            return Ok(new { success = true, message = "Dat lai mat khau thanh cong. Hay dang nhap bang mat khau moi." });
        }

    }
}