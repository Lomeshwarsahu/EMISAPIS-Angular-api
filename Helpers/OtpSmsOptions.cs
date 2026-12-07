namespace EMISAPIS.Helpers
{
    /// <summary>
    /// OTP SMS gateway settings (legacy EMSRole SMSHttpPostClient / Web.config).
    /// Override via env: OtpSms__Username, OtpSms__Password, OtpSms__SecureKey, …
    /// </summary>
    public class OtpSmsOptions
    {
        public const string SectionName = "OtpSms";

        /// <summary>When false, OTP is stored in DB only (no gateway call).</summary>
        public bool Enabled { get; set; }

        /// <summary>
        /// TEMPORARY (2026-12-07): when true, the after-login OTP (DME indent finalize) is not checked,
        /// because the server cannot reach the SMS gateway yet. Password change / forgot password and
        /// supplier login OTP are not affected. Env: OtpSms__SkipAfterLoginOtp. Set false (or remove)
        /// once SMS works on the server — see documentation/dme-ems-migration/otp-bypass.md.
        /// </summary>
        public bool SkipAfterLoginOtp { get; set; }

        public string GatewayUrl { get; set; } = "https://msdgweb.mgov.gov.in/esms/sendsmsrequestDLT";

        /// <summary>
        /// When set, SMS goes through the legacy SMS web service (WSSmsEmail sendsmsHIMIS),
        /// e.g. https://dpdmis.in/Ws_stock/Service.asmx — Username/Password/SecureKey are then not needed.
        /// </summary>
        public string? WsUrl { get; set; }

        /// <summary>SOAP namespace of the SMS web service.</summary>
        public string WsNamespace { get; set; } = "http://141.148.193.157/ws_stock/";

        public string Username { get; set; } = string.Empty;

        public string Password { get; set; } = string.Empty;

        public string SenderId { get; set; } = "CGMSCL";

        public string SecureKey { get; set; } = string.Empty;

        /// <summary>Gateway smsservicetype — legacy OTP uses otpmsg.</summary>
        public string ServiceType { get; set; } = "otpmsg";

        public string PortalName { get; set; } = "EMIS";

        /// <summary>Message body; use {otp} and {portal} placeholders.</summary>
        public string MessageTemplate { get; set; } =
            "OTP for submission in {portal} is {otp}. Please do not share with anyone.";

        /// <summary>
        /// Supplier login OTP body — must match DLT template <see cref="OtpSmsTemplateIds.SupplierAuth"/>.
        /// Legacy live LoginEmsSUP.btnSendOTP_Click uses the "submission" text (sendsmsHIMIS).
        /// </summary>
        public string LoginMessageTemplate { get; set; } = "OTP for submission in {portal} is {otp}. Please do not share with anyone.";

        public OtpSmsTemplateIds Templates { get; set; } = new();
    }

    public class OtpSmsTemplateIds
    {
        /// <summary>LoginEmsSUP.btnSendOTP_Click DLT template (live legacy).</summary>
        public string SupplierAuth { get; set; } = "1407163911599431374";

        /// <summary>DMEFACADDIndent finalize DLT template.</summary>
        public string IndentFinalize { get; set; } = "1407163911599431374";
    }
}
