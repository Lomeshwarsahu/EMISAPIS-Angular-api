namespace EMISAPIS.Helpers
{
    /// <summary>
    /// Root folder that holds the legacy EMSRole upload folders (Upload_invoiceDoc, Upload_SDdeatil, Uploads, ...).
    /// Set "FileStorage:LegacyRoot" (e.g. "D:\\EMSAPI\\Documents", or "Documents" = relative to the API folder);
    /// defaults to the "EMSRole" folder next to the API.
    /// </summary>
    public static class LegacyFileRoot
    {
        public static string Resolve(IConfiguration configuration, IWebHostEnvironment env)
        {
            var configured = configuration["FileStorage:LegacyRoot"]?.Trim();
            if (string.IsNullOrWhiteSpace(configured))
                return Path.GetFullPath(Path.Combine(env.ContentRootPath, "..", "EMSRole"));

            // Relative paths are taken from the API folder, not the process working directory (differs under IIS).
            return Path.GetFullPath(Path.IsPathRooted(configured)
                ? configured
                : Path.Combine(env.ContentRootPath, configured));
        }

        /// <summary>Tender conversion letters: &lt;LegacyRoot&gt;/Tender/UploadConv (legacy "~/Tender/UploadConv/").</summary>
        public static string TenderUploadConv(IConfiguration configuration, IWebHostEnvironment env) =>
            Path.Combine(Resolve(configuration, env), "Tender", "UploadConv");

        /// <summary>
        /// Path of a Tender/UploadConv file: legacy root first, then the old API wwwroot copy
        /// (files saved there before the uploads moved to the legacy root). Null when missing.
        /// </summary>
        public static string? FindTenderUploadConvFile(IConfiguration configuration, IWebHostEnvironment env, string fileName)
        {
            foreach (var folder in new[]
            {
                TenderUploadConv(configuration, env),
                Path.Combine(env.ContentRootPath, "wwwroot", "Tender", "UploadConv"),
            })
            {
                var full = Path.Combine(folder, fileName);
                if (File.Exists(full))
                    return full;
            }
            return null;
        }

        /// <summary>PO extension docs: FileStorage:PoExtensionPath, else &lt;LegacyRoot&gt;/PO_Ext_Docs.</summary>
        public static string PoExtensionDocs(IConfiguration configuration, IWebHostEnvironment env)
        {
            var configured = configuration["FileStorage:PoExtensionPath"];
            return string.IsNullOrWhiteSpace(configured)
                ? Path.GetFullPath(Path.Combine(Resolve(configuration, env), "PO_Ext_Docs"))
                : Path.GetFullPath(configured);
        }
    }
}
