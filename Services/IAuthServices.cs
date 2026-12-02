using System;
using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using Appwebbongda.Models;

namespace Appwebbongda.Services
{
    public interface IJwtService
    {
        string GenerateToken(User user);
    }

    public interface IOtpService
    {
        string GenerateOtp(string contactInfo);
        bool ValidateOtp(string contactInfo, string otpCode);
    }

    public interface IEmailSender
    {
        Task SendEmailAsync(string email, string subject, string message);
    }

    public interface ISmsSender
    {
        Task SendSmsAsync(string phoneNumber, string message);
    }

    // ========== JWT THAT ==========
    public class JwtService : IJwtService
    {
        private readonly IConfiguration _config;
        public JwtService(IConfiguration config) => _config = config;

        public string GenerateToken(User user)
        {
            var key = _config["Jwt:Key"]
                ?? throw new InvalidOperationException("Thieu Jwt:Key. Dat qua bien moi truong Jwt__Key.");
            var issuer = _config["Jwt:Issuer"] ?? "PNHFootball";
            var audience = _config["Jwt:Audience"] ?? "PNHFootballUsers";

            var claims = new[]
            {
                new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
                new Claim(JwtRegisteredClaimNames.Email, user.Email),
                new Claim("fullName", user.FullName),
                // Role rong/null -> mac dinh "User".
                // Neu de null, viec tao Claim se NEM LOI va khong dang nhap duoc.
                new Claim(ClaimTypes.Role,
                    string.IsNullOrWhiteSpace(user.Role) ? "User" : user.Role.Trim()),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
            };

            var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key));
            var creds = new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256);

            // So gio token con hieu luc: doc tu config Jwt:ExpireHours, mac dinh 24 gio (1 ngay).
            // Token cang song ngan cang an toan: neu bi lo thi cung nhanh het han.
            var expireHours = int.TryParse(_config["Jwt:ExpireHours"], out var h) && h > 0 ? h : 24;

            var token = new JwtSecurityToken(
                issuer: issuer,
                audience: audience,
                claims: claims,
                expires: DateTime.UtcNow.AddHours(expireHours),
                signingCredentials: creds);

            return new JwtSecurityTokenHandler().WriteToken(token);
        }
    }

    // ========== OTP THAT (ngau nhien 6 so, luu tam, het han 5 phut) ==========
    public class OtpService : IOtpService
    {
        // Luu ma OTP kem han dung va SO LAN THU (de chan do ma).
        private class OtpEntry
        {
            public string Code { get; set; } = "";
            public DateTime Expiry { get; set; }
            public int Attempts { get; set; }
        }

        private static readonly ConcurrentDictionary<string, OtpEntry> _store
            = new ConcurrentDictionary<string, OtpEntry>();

        // So lan nhap sai toi da truoc khi ma bi huy (phai gui lai OTP moi)
        private const int MaxAttempts = 5;

        public string GenerateOtp(string contactInfo)
        {
            var number = RandomNumberGenerator.GetInt32(0, 1000000);
            var code = number.ToString("D6");

            var key = (contactInfo ?? "").Trim().ToLowerInvariant();
            _store[key] = new OtpEntry
            {
                Code = code,
                Expiry = DateTime.UtcNow.AddMinutes(5),
                Attempts = 0
            };
            return code;
        }

        public bool ValidateOtp(string contactInfo, string otpCode)
        {
            var key = (contactInfo ?? "").Trim().ToLowerInvariant();
            if (!_store.TryGetValue(key, out var entry)) return false;

            // Het han -> huy
            if (DateTime.UtcNow > entry.Expiry)
            {
                _store.TryRemove(key, out _);
                return false;
            }

            // Dem so lan thu; sai qua MaxAttempts -> huy ma, buoc gui lai OTP moi
            entry.Attempts++;
            if (entry.Attempts > MaxAttempts)
            {
                _store.TryRemove(key, out _);
                return false;
            }

            var ok = entry.Code == (otpCode ?? "").Trim();
            if (ok) _store.TryRemove(key, out _); // dung roi thi xoa luon
            return ok;
        }
    }

    // ========== EMAIL THAT qua MAILJET API (HTTPS cong 443) ==========
    // Mailjet free: 200 email/ngay (6000/thang). Can XAC MINH email nguoi gui (Sender)
    // trong Mailjet: Account > Senders & domains.
    // Bien moi truong (Northflank):
    //   Mailjet__ApiKey, Mailjet__SecretKey, Mailjet__From, Mailjet__FromName
    public class EmailSender : IEmailSender
    {
        private readonly IConfiguration _config;
        private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };

        public EmailSender(IConfiguration config) => _config = config;

        private static string Clean(string? v) => (v ?? "").Trim().Trim('"', '\'').Trim();

        /// <summary>Da cau hinh du ApiKey + SecretKey + From chua?</summary>
        public static bool IsConfigured(IConfiguration config) =>
            !string.IsNullOrWhiteSpace(Clean(config["Mailjet:ApiKey"]))
            && !string.IsNullOrWhiteSpace(Clean(config["Mailjet:SecretKey"]))
            && !string.IsNullOrWhiteSpace(Clean(config["Mailjet:From"]));

        public async Task SendEmailAsync(string email, string subject, string message)
        {
            var apiKey = Clean(_config["Mailjet:ApiKey"]);
            var secret = Clean(_config["Mailjet:SecretKey"]);
            var fromEmail = Clean(_config["Mailjet:From"]);   // phai la Sender da xac minh trong Mailjet
            var fromName = Clean(_config["Mailjet:FromName"]);
            if (string.IsNullOrWhiteSpace(fromName)) fromName = "PNH Football";

            if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(fromEmail))
            {
                Console.WriteLine($"[EMAIL - CHUA CAU HINH MAILJET] -> {email} | {subject}");
                throw new InvalidOperationException("Chua cau hinh Mailjet (ApiKey/SecretKey/From).");
            }

            // JsonSerializer giu nguyen ten thuoc tinh (Messages, From, To...) dung chuan Mailjet v3.1
            var payload = new
            {
                Messages = new[]
                {
                    new
                    {
                        From = new { Email = fromEmail, Name = fromName },
                        To = new[] { new { Email = email } },
                        Subject = subject,
                        TextPart = message,
                        HTMLPart = BuildHtml(message)
                    }
                }
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.mailjet.com/v3.1/send");
            req.Headers.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{apiKey}:{secret}")));
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var res = await _http.SendAsync(req);
            var body = await res.Content.ReadAsStringAsync();

            if (!res.IsSuccessStatusCode)
            {
                // KHONG in key/secret ra log
                Console.WriteLine($"[MAILJET LOI {(int)res.StatusCode}] {body}");
                throw new Exception($"Gui email that bai: {(int)res.StatusCode}");
            }

            // Mailjet co the tra 200 nhung tung thu bi loi -> kiem tra Messages[0].Status
            try
            {
                using var doc = JsonDocument.Parse(body);
                var first = doc.RootElement.GetProperty("Messages")[0];
                var status = first.GetProperty("Status").GetString();
                if (!string.Equals(status, "success", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine($"[MAILJET TRANG THAI] {status} | {body}");
                    throw new Exception("Gui email that bai: Mailjet tu choi thu.");
                }
            }
            catch (JsonException) { /* khong doc duoc JSON -> coi nhu da gui (HTTP 2xx) */ }
            catch (KeyNotFoundException) { }

            Console.WriteLine($"[EMAIL DA GUI qua Mailjet] -> {email} | {subject}");
        }

        // Email dep: ma OTP 6 so duoc hien to, de doc tren dien thoai
        private static string BuildHtml(string message)
        {
            var safe = WebUtility.HtmlEncode(message);
            safe = Regex.Replace(safe, @"\b(\d{6})\b",
                "<div style=\"font-size:32px;font-weight:700;letter-spacing:8px;margin:16px 0;color:#0f766e\">$1</div>");
            return "<div style=\"font-family:Arial,Helvetica,sans-serif;max-width:480px;margin:auto;padding:24px;"
                 + "border:1px solid #e5e7eb;border-radius:12px;color:#111827;line-height:1.5\">"
                 + "<h2 style=\"margin:0 0 12px;color:#0f766e\">PNH Football</h2>"
                 + "<div>" + safe + "</div>"
                 + "<p style=\"margin-top:24px;font-size:12px;color:#6b7280\">Email tu dong, vui long khong tra loi.</p>"
                 + "</div>";
        }
    }

    public class SmsSender : ISmsSender
    {
        public Task SendSmsAsync(string phoneNumber, string message)
        {
            Console.WriteLine($"[SMS] -> {phoneNumber} | {message}");
            return Task.CompletedTask;
        }
    }
}