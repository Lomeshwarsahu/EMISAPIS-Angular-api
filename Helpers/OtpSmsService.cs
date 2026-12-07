using System.Net;
using System.Security;
using System.Xml.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace EMISAPIS.Helpers
{
    /// <summary>
    /// Sends OTP SMS via mGov DLT gateway (ported from EMSRole SMSHttpPostClient.sendOTPMSG).
    /// Credentials come from <see cref="OtpSmsOptions"/> / appsettings / env.
    /// </summary>
    public class OtpSmsService
    {
        private readonly OtpSmsOptions _options;
        private readonly ILogger<OtpSmsService> _logger;
        private readonly IHttpClientFactory _httpClientFactory;

        public OtpSmsService(
            IOptions<OtpSmsOptions> options,
            ILogger<OtpSmsService> logger,
            IHttpClientFactory httpClientFactory)
        {
            _options = options.Value;
            _logger = logger;
            _httpClientFactory = httpClientFactory;
        }

        public OtpSmsOptions Options => _options;

        /// <summary>Message shown to the end user when the SMS gateway fails.</summary>
        public const string UserFailureMessage =
            "OTP could not be sent to your mobile right now. Please try again after some time.";

        /// <summary>
        /// Error body for a failed OTP SMS: friendly <c>message</c>/<c>userError</c> for the screen,
        /// technical <c>developerError</c> (gateway / SSL detail) for the browser console and logs.
        /// </summary>
        public static object FailureBody(string developerDetail) => new
        {
            message = UserFailureMessage,
            userError = UserFailureMessage,
            developerError = $"OTP saved but SMS gateway failed: {developerDetail}",
        };

        public string BuildMessage(string otp, string? messageTemplate = null) =>
            (messageTemplate ?? _options.MessageTemplate ?? string.Empty)
                .Replace("{otp}", otp ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                .Replace("{portal}", _options.PortalName ?? "EMIS", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Sends OTP SMS when Enabled and credentials are configured.
        /// Returns true if gateway accepted the request (or SMS disabled — DB-only mode).
        /// </summary>
        public async Task<(bool Sent, string Detail)> TrySendOtpAsync(
            string mobile,
            string otp,
            string templateId,
            CancellationToken cancellationToken = default,
            string? messageTemplate = null)
        {
            if (!_options.Enabled)
                return (true, "OTP SMS gateway disabled — OTP stored in database only.");

            if (string.IsNullOrWhiteSpace(mobile) || mobile.Trim() == "0")
                return (false, "Mobile number is missing.");

            var useWs = !string.IsNullOrWhiteSpace(_options.WsUrl);
            if (!useWs
                && (string.IsNullOrWhiteSpace(_options.Username)
                || string.IsNullOrWhiteSpace(_options.Password)
                || string.IsNullOrWhiteSpace(_options.SecureKey)
                || string.IsNullOrWhiteSpace(_options.SenderId)))
            {
                return (false, "OtpSms credentials are incomplete in configuration.");
            }

            if (string.IsNullOrWhiteSpace(templateId))
                return (false, "OTP SMS template id is missing.");

            var message = BuildMessage(otp, messageTemplate);
            try
            {
                var responseBody = useWs
                    ? await PostViaWebServiceAsync(mobile.Trim(), message, templateId.Trim(), cancellationToken)
                    : await PostOtpMessageAsync(mobile.Trim(), message, templateId.Trim(), cancellationToken);
                _logger.LogInformation("OTP SMS gateway response for {MobileMask}: {Response}",
                    MaskMobile(mobile),
                    Truncate(responseBody, 200));
                return (true, responseBody);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "OTP SMS gateway failed for {MobileMask}", MaskMobile(mobile));
                // Include the root cause (e.g. SSL "UntrustedRoot" / cipher mismatch) — the outer message alone hides it.
                var root = ex.GetBaseException();
                return (false, root == ex ? ex.Message : $"{ex.Message} → {root.Message}");
            }
        }

        /// <summary>
        /// Sends a mail through the legacy SMS/mail web service (WSSmsEmail.Service.SendMail),
        /// as EMSRole does next to every OTP SMS. Needs <see cref="OtpSmsOptions.WsUrl"/>.
        /// </summary>
        public async Task<(bool Sent, string Detail)> TrySendMailAsync(
            string email,
            string subject,
            string body,
            string recipientName,
            CancellationToken cancellationToken = default)
        {
            if (!_options.Enabled)
                return (true, "OTP gateway disabled — mail not sent.");
            if (string.IsNullOrWhiteSpace(_options.WsUrl))
                return (false, "OtpSms__WsUrl is not configured — mail not sent.");
            if (string.IsNullOrWhiteSpace(email) || email.Trim() == "-")
                return (false, "Email is missing.");
            try
            {
                var result = await CallWebServiceAsync("SendMail", new[]
                {
                    ("SupplierEmail", email.Trim()),
                    ("mSubject", subject),
                    ("mailBody", body),
                    ("smsTo", recipientName ?? string.Empty),
                }, cancellationToken);
                _logger.LogInformation("OTP mail web service response: {Response}", Truncate(result, 200));
                // ponytail: the service answers "Not Send" on failure; success text is not documented,
                // so anything empty or containing "not" counts as failed.
                var ok = result.Length > 0 && result.IndexOf("not", StringComparison.OrdinalIgnoreCase) < 0;
                return (ok, result);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "OTP mail web service failed");
                return (false, ex.Message);
            }
        }

        /// <summary>
        /// Legacy live path: EMSRole LoginEmsSUP → WSSmsEmail.Service.sendsmsHIMIS (SOAP 1.1).
        /// The web service holds the working mGov credentials.
        /// </summary>
        private async Task<string> PostViaWebServiceAsync(
            string mobile,
            string message,
            string templateId,
            CancellationToken cancellationToken)
        {
            var result = await CallWebServiceAsync("sendsmsHIMIS", new[]
            {
                ("mobile", mobile),
                ("sms", message.Trim()),
                ("mtemplateid", templateId),
            }, cancellationToken);
            // Same rule as the direct gateway: only "402,MsgID = …" means submitted.
            if (!result.StartsWith("402", StringComparison.Ordinal))
                throw new InvalidOperationException($"SMS gateway rejected: {Truncate(result, 300)}");
            return result;
        }

        /// <summary>SOAP 1.1 call to the WSSmsEmail web service; returns the &lt;{method}Result&gt; text.</summary>
        private async Task<string> CallWebServiceAsync(
            string method,
            (string Name, string Value)[] args,
            CancellationToken cancellationToken)
        {
            var ns = string.IsNullOrWhiteSpace(_options.WsNamespace)
                ? "http://141.148.193.157/ws_stock/"
                : _options.WsNamespace.Trim();
            var sb = new StringBuilder()
                .Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>")
                .Append("<soap:Envelope xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\"><soap:Body>")
                .Append($"<{method} xmlns=\"{SecurityElement.Escape(ns)}\">");
            foreach (var (name, value) in args)
                sb.Append($"<{name}>{SecurityElement.Escape(value)}</{name}>");
            sb.Append($"</{method}></soap:Body></soap:Envelope>");

            var client = _httpClientFactory.CreateClient(nameof(OtpSmsService));
            using var request = new HttpRequestMessage(HttpMethod.Post, _options.WsUrl!.Trim())
            {
                Content = new StringContent(sb.ToString(), Encoding.UTF8, "text/xml"),
            };
            request.Headers.TryAddWithoutValidation("SOAPAction", $"\"{ns}{method}\"");
            using var response = await client.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"SMS web service HTTP {(int)response.StatusCode}: {Truncate(body, 300)}");

            return XDocument.Parse(body).Descendants(XName.Get(method + "Result", ns)).FirstOrDefault()?.Value?.Trim() ?? string.Empty;
        }

        private async Task<string> PostOtpMessageAsync(
            string mobile,
            string message,
            string templateId,
            CancellationToken cancellationToken)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

            var encryptedPassword = EncryptPasswordSha1(_options.Password);
            var key = HashGenerator(
                _options.Username.Trim(),
                _options.SenderId.Trim(),
                message.Trim(),
                _options.SecureKey.Trim());

            var form = new Dictionary<string, string>
            {
                ["username"] = _options.Username.Trim(),
                ["password"] = encryptedPassword,
                ["smsservicetype"] = string.IsNullOrWhiteSpace(_options.ServiceType) ? "otpmsg" : _options.ServiceType.Trim(),
                ["content"] = message.Trim(),
                ["mobileno"] = mobile,
                ["senderid"] = _options.SenderId.Trim(),
                ["key"] = key,
                ["templateid"] = templateId,
            };

            var client = _httpClientFactory.CreateClient(nameof(OtpSmsService));
            using var content = new FormUrlEncodedContent(form);
            using var response = await client.PostAsync(_options.GatewayUrl, content, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"SMS gateway HTTP {(int)response.StatusCode}: {Truncate(body, 300)}");
            // ponytail: mGov returns HTTP 200 even on failure ("401 : Credentials Incorrect");
            // only "402,MsgID = …" means submitted. Update if the gateway adds other success codes.
            if (!body.TrimStart().StartsWith("402", StringComparison.Ordinal))
                throw new InvalidOperationException($"SMS gateway rejected: {Truncate(body.Trim(), 300)}");
            return body;
        }

        private static string EncryptPasswordSha1(string password)
        {
            var encPwd = Encoding.UTF8.GetBytes(password);
            var hash = SHA1.HashData(encPwd);
            var sb = new StringBuilder(hash.Length * 2);
            foreach (var b in hash)
                sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        private static string HashGenerator(string username, string senderId, string message, string secureKey)
        {
            var raw = Encoding.UTF8.GetBytes(username + senderId + message + secureKey);
            var hash = SHA512.HashData(raw);
            var sb = new StringBuilder(hash.Length * 2);
            foreach (var b in hash)
                sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        private static string MaskMobile(string mobile)
        {
            var m = mobile?.Trim() ?? string.Empty;
            return m.Length >= 4 ? "xxxxxx" + m[^4..] : m;
        }

        private static string Truncate(string value, int max) =>
            string.IsNullOrEmpty(value) ? string.Empty : value.Length <= max ? value : value[..max] + "…";
    }
}
