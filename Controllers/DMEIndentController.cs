using EMISAPIS.DTOS;
using EMISAPIS.Helpers;
using EMISAPIS.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using MongoDB.Driver.Core.Configuration;
using System.Data;
using System.Globalization;

namespace EMISAPIS.Controllers
{
    /// <summary>EMSRole indent pages: DMEFACHeads.aspx, ConsolidatedIndentDME_MC.aspx.</summary>
    [ApiController]
    [Route("api/[controller]")]
    public class DMEIndentController : ControllerBase
    {
        private readonly string _connectionString;
        private readonly string _emsRoleRoot;
        private readonly string _indentUploadsRoot;
        private readonly string _contentRoot;

        public DMEIndentController(IConfiguration configuration, IWebHostEnvironment env)
        {
            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("DefaultConnection missing.");

            _emsRoleRoot = LegacyFileRoot.Resolve(configuration, env);
            var configured = configuration["FileStorage:IndentUploadsPath"];
            _indentUploadsRoot = string.IsNullOrWhiteSpace(configured)
                ? Path.GetFullPath(Path.Combine(_emsRoleRoot, "Uploads"))
                : Path.GetFullPath(configured);
            _contentRoot = env.ContentRootPath;
        }

        /// <summary>ConsolidatedIndentDME_App.aspx "Download Facility Indent Letter" — mas_indentfacility.path/filename.</summary>
        [HttpGet("Indent/{indentId:int}/facility-letter")]
        public Task<IActionResult> DownloadFacilityIndentLetter(int indentId) =>
            DownloadIndentLetterAsync(indentId,
                "SELECT TOP 1 ISNULL(path, '') AS FilePath, ISNULL(filename, '') AS FileName FROM dbo.mas_indentfacility WHERE indentid = @IndentId",
                $"facility_indent_{indentId}.pdf");

        /// <summary>ConsolidatedIndentDME_App.aspx "Download Directorate Indent Letter" — MAS_DEPApproval.FilePath/FileName.</summary>
        [HttpGet("Indent/{indentId:int}/directorate-letter")]
        public Task<IActionResult> DownloadDirectorateIndentLetter(int indentId) =>
            DownloadIndentLetterAsync(indentId,
                "SELECT TOP 1 ISNULL(FilePath, '') AS FilePath, ISNULL(FileName, '') AS FileName FROM dbo.MAS_DEPApproval WHERE indentid = @IndentId ORDER BY entrydate DESC",
                $"directorate_indent_{indentId}.pdf");

        private async Task<IActionResult> DownloadIndentLetterAsync(int indentId, string sql, string fallbackName)
        {
            if (indentId <= 0)
                return BadRequest(new { message = "indentId is required." });

            try
            {
                string dbPath, fileName;
                await using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    await using var cmd = new SqlCommand(sql, conn);
                    cmd.Parameters.AddWithValue("@IndentId", indentId);
                    await using var reader = await cmd.ExecuteReaderAsync();
                    if (!await reader.ReadAsync())
                        return NotFound(new { message = "File not uploaded for this indent." });
                    dbPath = reader["FilePath"]?.ToString()?.Trim() ?? string.Empty;
                    fileName = reader["FileName"]?.ToString()?.Trim() ?? string.Empty;
                }

                if (string.IsNullOrWhiteSpace(dbPath) && string.IsNullOrWhiteSpace(fileName))
                    return NotFound(new { message = "File not uploaded for this indent." });

                var physicalPath = IndentLetterCandidates(dbPath, fileName).FirstOrDefault(System.IO.File.Exists);
                if (physicalPath == null)
                {
                    var missing = Path.GetFileName(!string.IsNullOrWhiteSpace(fileName) ? fileName : dbPath.Replace('\\', '/'));
                    return NotFound(new { message = $"File {missing} not found on server (Uploads folder)." });
                }

                var downloadName = Path.GetFileName(!string.IsNullOrWhiteSpace(fileName) ? fileName : physicalPath);
                if (string.IsNullOrWhiteSpace(downloadName))
                    downloadName = fallbackName;
                if (!downloadName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                    downloadName += ".pdf";

                return PhysicalFile(physicalPath, "application/pdf", downloadName);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error downloading indent letter.", detail = ex.Message });
            }
        }

        /// <summary>
        /// Legacy stores "~/Uploads/x.pdf" under EMSRole; FreezeAndSendToCGMSC (this API) saves to its own
        /// "Uploads" folder. Look in all of them. Only file names are taken from the DB beyond the legacy root.
        /// </summary>
        private List<string> IndentLetterCandidates(string dbPath, string fileName)
        {
            var candidates = new List<string>();
            void add(string root, string name)
            {
                if (string.IsNullOrWhiteSpace(name)) return;
                var full = Path.GetFullPath(Path.Combine(root, name));
                if (!candidates.Contains(full, StringComparer.OrdinalIgnoreCase))
                    candidates.Add(full);
            }

            var roots = new[]
            {
                _indentUploadsRoot,
                Path.Combine(_emsRoleRoot, "Uploads"),
                Path.Combine(_contentRoot, "Uploads"),
                Path.Combine(Directory.GetCurrentDirectory(), "Uploads"),
            };

            if (!string.IsNullOrWhiteSpace(dbPath))
            {
                var cleaned = dbPath.Replace('\\', '/').TrimStart('~').TrimStart('/');
                var relative = Path.GetFullPath(Path.Combine(_emsRoleRoot, cleaned.Replace('/', Path.DirectorySeparatorChar)));
                if (relative.StartsWith(_emsRoleRoot, StringComparison.OrdinalIgnoreCase))
                    candidates.Add(relative);
                foreach (var root in roots) add(root, Path.GetFileName(cleaned));
            }

            if (!string.IsNullOrWhiteSpace(fileName))
                foreach (var root in roots) add(root, Path.GetFileName(fileName));

            return candidates;
        }

        [HttpGet("budget-heads")]
        public async Task<IActionResult> GetBudgetHeads([FromQuery] int userId)
        {
            if (userId <= 0)
                return BadRequest(new { message = "userId is required." });

            const string sql = @"
SELECT headID, headno, headName
FROM dbo.DMEFACHead
WHERE user_id = @UserId
ORDER BY headName";

            var list = new List<DmeFacHeadDto>();
            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@UserId", userId);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    list.Add(new DmeFacHeadDto
                    {
                        HeadId = Convert.ToInt32(reader["headID"]),
                        HeadNo = reader["headno"]?.ToString() ?? string.Empty,
                        HeadName = reader["headName"]?.ToString() ?? string.Empty,
                    });
                }

                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading budget heads.", detail = ex.Message });
            }
        }

        [HttpPost("budget-heads")]
         public IActionResult CreateBudgetHead([FromBody] CreateDmeFacHeadRequest req)
        {
            // Budget heads are created only by Finance (Main Fund Head Entry).
            return StatusCode(403, new { message = "Budget heads are created by Finance only." });
        }

        [HttpGet("facility-indents")]
        public async Task<IActionResult> GetFacilityIndents(
            [FromQuery] int userId,
            [FromQuery] int financialYearId = 0)
        {
            if (userId <= 0)
                return BadRequest(new { message = "userId is required." });

            var sql = @"
SELECT a.indentid, u.user_name, a.USER_ID,
       CONVERT(VARCHAR(10), a.indentdate, 103) AS CONSOLIDATED_DATE,
       SUM(B.dirappqty) AS FINAL_QTY,
       COUNT(DISTINCT b.itemid) AS nosindentQTY,
       CASE WHEN a.STATUS = 'I' THEN 'Incomplete' WHEN a.STATUS = 'C' THEN 'Completed' ELSE '' END AS EStatus,
       CASE WHEN a.path IS NULL THEN 'Not Uploaded' ELSE 'Uploaded' END AS uploadStatus,
       a.financial_year_id,
       ISNULL(a.DispatchNo, '') AS DispatchNo,
       CONVERT(VARCHAR, a.DispatchDT, 103) AS dispatchdate
FROM dbo.mas_indentfacility a
LEFT OUTER JOIN dbo.mas_item_indent b ON b.indentid = a.indentid
INNER JOIN dbo.users u ON u.user_id = a.location_id
WHERE a.directorate_id = 12 AND u.user_id = @UserId
  AND (@FinancialYearId = 0 OR a.financial_year_id = @FinancialYearId)
GROUP BY a.indentid, a.USER_ID, u.user_name, a.FINANCIAL_YEAR_ID, a.STATUS, a.indentdate,
         a.path, a.DispatchNo, a.DispatchDT
ORDER BY a.indentdate DESC";

            var list = new List<FacilityIndentRowDto>();
            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@UserId", userId);
                cmd.Parameters.AddWithValue("@FinancialYearId", financialYearId);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    list.Add(new FacilityIndentRowDto
                    {
                        IndentId = Convert.ToInt32(reader["indentid"]),
                        McName = reader["user_name"]?.ToString() ?? string.Empty,
                        UserId = Convert.ToInt32(reader["USER_ID"]),
                        ConsolidatedDate = reader["CONSOLIDATED_DATE"]?.ToString() ?? string.Empty,
                        AsLetterNo = string.Empty,
                        AsDate = string.Empty,
                        DispatchNo = reader["DispatchNo"]?.ToString() ?? string.Empty,
                        DispatchDate = reader["dispatchdate"]?.ToString() ?? string.Empty,
                        NosIndentQty = reader["nosindentQTY"] == DBNull.Value ? 0 : Convert.ToInt32(reader["nosindentQTY"]),
                        EStatus = reader["EStatus"]?.ToString() ?? string.Empty,
                        UploadStatus = reader["uploadStatus"]?.ToString() ?? string.Empty,
                        FinancialYearId = reader["financial_year_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["financial_year_id"]),
                    });
                }

                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading facility indents.", detail = ex.Message });
            }
        }

        [HttpPost("facility-indents")]
        public IActionResult CreateFacilityIndent([FromBody] CreateFacilityIndentRequest req)
        {
            // Indents now carry the Finance fund head (MHID/SHID); create them through DMEOrder/facility-indents.
            return StatusCode(403, new { message = "Use DMEOrder/facility-indents to create an indent." });
        }

        private static bool TryParseLegacyDate(string value, out DateTime result)
        {
            var formats = new[] { "dd/MM/yyyy", "d/M/yyyy", "yyyy-MM-dd" };
            return DateTime.TryParseExact(
                value.Trim(),
                formats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out result);
        }

        //byte lomesh
        [HttpGet("Users/GetAuthorityUsers")]
        public async Task<IActionResult> GetAuthorityUsers()
        {
            var list = new List<UserListDTO>();
            try
            {
                string query = @"SELECT 
            user_id AS UserId,
            e_mail_id AS EmailId,
            user_name AS UserName,
            designation AS Designation
         FROM users 
         WHERE authority = 12 AND user_id != 12";

                using (SqlConnection conn = new SqlConnection(_connectionString))
                {
                    using (SqlCommand cmd = new SqlCommand(query, conn))
                    {
                        await conn.OpenAsync();

                        using (SqlDataReader reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                list.Add(new UserListDTO
                                {
                                    UserId = reader["UserId"] == DBNull.Value ? 0 : Convert.ToInt32(reader["UserId"]),
                                    EmailId = reader["EmailId"] == DBNull.Value ? "" : reader["EmailId"].ToString()!,
                                    UserName = reader["UserName"] == DBNull.Value ? "" : reader["UserName"].ToString()!,
                                    Designation = reader["Designation"] == DBNull.Value ? "" : reader["Designation"].ToString()!
                                });
                            }
                        }
                    }
                }

                return Ok(list);
            }
            catch (Exception ex)
            {
                return StatusCode(500, ex.Message);
            }
        }


        [HttpGet("Indent/GetConsolidatedIndentList")]
        public async Task<IActionResult> GetConsolidatedIndentList([FromQuery] string? yearId = null, [FromQuery] string? userId = null)
        {
            var list = new List<ConsolidatedIndentDTO>();

            try
            {
                string whyearid = string.Empty;
                if (!string.IsNullOrWhiteSpace(yearId) && yearId != "0")
                {
                    whyearid = " AND a.financial_year_id = @YearId";
                }

                string whuserid = string.Empty;
                if (!string.IsNullOrWhiteSpace(userId) && userId != "0")
                {
                    whuserid = " AND a.USER_ID = @UserId";
                }
                string query = $@"SELECT
    a.indentno AS description,
    a.indentid,
    a.location_id,
    a.directorate_id,
    a.financial_year_id,
    CONVERT(VARCHAR(10), a.indentdate, 103) AS CONSOLIDATED_DATE,
    CONVERT(VARCHAR(10), a.entrydate, 103) AS Entrydate,
    SUM(b.dirappqty) AS FINAL_QTY,
    COUNT(DISTINCT b.itemid) AS nosindentQTY,
    (CASE WHEN a.STATUS = 'I' THEN 'Incomplete' WHEN a.STATUS = 'C' THEN 'Completed' ELSE '' END) AS EStatus,
    (CASE WHEN a.path IS NULL THEN 'Not Uploaded' ELSE 'Uploaded' END) AS uploadStatus,
    u.user_name,
    a.USER_ID,
    (CASE WHEN a.Isapproved = 'I' THEN 'Incomplete' WHEN a.Isapproved = 'Y' THEN 'Approved' ELSE '' END) AS Dirapproved,
    a.DispatchNo,
    a.DispatchDT
FROM mas_indentfacility a
LEFT OUTER JOIN mas_item_indent b ON b.indentid = a.indentid
INNER JOIN users u ON u.user_id = a.location_id
WHERE 1 = 1
  AND a.directorate_id = 12
  AND a.status = 'C'
  AND a.entrydate >= '20261217'
                   {whuserid}
                   {whyearid}

GROUP BY
    a.indentid,
    a.USER_ID,
    u.user_name,
    a.DIRECTORATE_ID,
    a.FINANCIAL_YEAR_ID,
    a.STATUS,
    a.indentdate,
    a.indentno,
    a.path,
    a.location_id,
    a.Isapproved,
    a.DispatchNo,
    a.DispatchDT,
    a.entrydate
ORDER BY a.entrydate DESC, a.indentid DESC";

                //string query = $@"SELECT
                //    a.indentno AS description,
                //    a.indentid,
                //    a.location_id,
                //    a.directorate_id,
                //    a.financial_year_id,
                //    CONVERT(VARCHAR(10), a.indentdate, 103) AS CONSOLIDATED_DATE,
                //    SUM(b.dirappqty) AS FINAL_QTY,
                //    COUNT(DISTINCT b.itemid) AS nosindentQTY,
                //    (CASE WHEN a.STATUS = 'I' THEN 'Incomplete' WHEN a.STATUS = 'C' THEN 'Completed' ELSE '' END) AS EStatus,
                //    (CASE WHEN a.path IS NULL THEN 'Not Uploaded' ELSE 'Uploaded' END) AS uploadStatus,
                //    u.user_name,
                //    a.USER_ID,
                //    (CASE WHEN a.Isapproved = 'I' THEN 'Incomplete' WHEN a.Isapproved = 'Y' THEN 'Approved' ELSE '' END) AS Dirapproved,
                //    a.DispatchNo,
                //    a.DispatchDT
                // FROM mas_indentfacility a
                // LEFT OUTER JOIN mas_item_indent b ON b.indentid = a.indentid
                // INNER JOIN users u ON u.user_id = a.location_id
                // WHERE 1 = 1
                //   AND a.directorate_id = 12
                //   AND a.status = 'C'
                //   {whuserid}
                //   {whyearid}
                // GROUP BY
                //    a.indentid,
                //    a.USER_ID,
                //    u.user_name,
                //    a.DIRECTORATE_ID,
                //    a.FINANCIAL_YEAR_ID,
                //    a.STATUS,
                //    a.indentdate,
                //    a.indentno,
                //    a.path,
                //    a.location_id,
                //    a.Isapproved,
                //    a.DispatchNo,
                //    a.DispatchDT
                // ORDER BY a.indentdate DESC";

                using (SqlConnection conn = new SqlConnection(_connectionString))
                {
                    using (SqlCommand cmd = new SqlCommand(query, conn))
                    {
                        if (!string.IsNullOrWhiteSpace(whyearid) && int.TryParse(yearId, out int parsedYearId))
                        {
                            cmd.Parameters.Add("@YearId", SqlDbType.Int).Value = parsedYearId;
                        }

                        if (!string.IsNullOrWhiteSpace(whuserid))
                        {
                            cmd.Parameters.Add("@UserId", SqlDbType.NVarChar, 50).Value = userId!.Trim();
                        }

                        await conn.OpenAsync();

                        using (SqlDataReader reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                list.Add(new ConsolidatedIndentDTO
                                {
                                    Description = reader["description"] == DBNull.Value ? "" : reader["description"].ToString()!,
                                    IndentId = reader["indentid"] == DBNull.Value ? 0 : Convert.ToInt32(reader["indentid"]),
                                    LocationId = reader["location_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["location_id"]),
                                    DirectorateId = reader["directorate_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["directorate_id"]),
                                    FinancialYearId = reader["financial_year_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["financial_year_id"]),
                                    ConsolidatedDate = reader["CONSOLIDATED_DATE"] == DBNull.Value ? "" : reader["CONSOLIDATED_DATE"].ToString()!,
                                    Entrydate = reader["Entrydate"] == DBNull.Value ? "" : reader["Entrydate"].ToString()!,
                                    
                                    FinalQty = reader["FINAL_QTY"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["FINAL_QTY"]),
                                    NosIndentQty = reader["nosindentQTY"] == DBNull.Value ? 0 : Convert.ToInt32(reader["nosindentQTY"]),
                                    EStatus = reader["EStatus"] == DBNull.Value ? "" : reader["EStatus"].ToString()!,
                                    UploadStatus = reader["uploadStatus"] == DBNull.Value ? "" : reader["uploadStatus"].ToString()!,
                                    UserName = reader["user_name"] == DBNull.Value ? "" : reader["user_name"].ToString()!,
                                    UserId = reader["USER_ID"] == DBNull.Value ? 0 : Convert.ToInt32(reader["USER_ID"]),
                                    DirApproved = reader["Dirapproved"] == DBNull.Value ? "" : reader["Dirapproved"].ToString()!,
                                    DispatchNo = reader["DispatchNo"] == DBNull.Value ? null : reader["DispatchNo"].ToString(),
                                    DispatchDT = reader["DispatchDT"] == DBNull.Value ? null : Convert.ToDateTime(reader["DispatchDT"])
                                });
                            }
                        }
                    }
                }

                return Ok(list);
            }
            catch (Exception ex)
            {
                return StatusCode(500, ex.Message);
            }
        }



        [HttpGet("GetIndentFacilityById/{indentid:int}")]
        public async Task<IActionResult> GetIndentFacilityById([FromRoute] int indentid)
        {
            if (indentid <= 0)
                return BadRequest(new { message = "Valid indentid is required." });

            string query = @"
        SELECT
            i.user_id,
            u.user_name,
            i.directorate_id,
            f.year,
            i.financial_year_id,
            i.indentno,
            CONVERT(varchar, i.indentdate, 103) AS consolidated_date,
            ISNULL(i.status, 'N') AS status,
            CASE WHEN i.BUDGETID IS NOT NULL THEN h.headName ELSE '' END AS BudgetName,
            i.DispatchNo,
            i.ASLetterNo,
            CONVERT(varchar, i.ASDate, 103) AS ASDate,
            i.Isapproved
        FROM mas_indentfacility i
        LEFT OUTER JOIN DMEFACHead h ON h.headid = i.BUDGETID
        INNER JOIN mas_financial_year f ON f.financial_year_id = i.financial_year_id
        INNER JOIN users u ON u.user_id = i.user_id
        WHERE i.indentid = @IndentId";

            try
            {
                using (SqlConnection conn = new SqlConnection(_connectionString))
                {
                    using (SqlCommand cmd = new SqlCommand(query, conn))
                    {
                        cmd.Parameters.Add("@IndentId", SqlDbType.Int).Value = indentid;

                        await conn.OpenAsync();

                        using (SqlDataReader reader = await cmd.ExecuteReaderAsync())
                        {
                            if (!await reader.ReadAsync())
                                return NotFound(new { message = "Indent facility record not found.", indentid });

                            var dto = new IndentFacilityDetailDto
                            {
                                UserId = reader["user_id"] == DBNull.Value ? null : Convert.ToInt32(reader["user_id"]),
                                UserName = reader["user_name"] == DBNull.Value ? null : reader["user_name"].ToString(),
                                DirectorateId = reader["directorate_id"] == DBNull.Value ? null : Convert.ToInt32(reader["directorate_id"]),
                                Year = reader["year"] == DBNull.Value ? null : reader["year"].ToString(),
                                FinancialYearId = reader["financial_year_id"] == DBNull.Value ? null : Convert.ToInt32(reader["financial_year_id"]),
                                IndentNo = reader["indentno"] == DBNull.Value ? null : reader["indentno"].ToString(),
                                ConsolidatedDate = reader["consolidated_date"] == DBNull.Value ? null : reader["consolidated_date"].ToString(),
                                Status = reader["status"] == DBNull.Value ? "N" : reader["status"].ToString(),
                                BudgetName = reader["BudgetName"] == DBNull.Value ? string.Empty : reader["BudgetName"].ToString(),
                                DispatchNo = reader["DispatchNo"] == DBNull.Value ? null : reader["DispatchNo"].ToString(),
                                ASLetterNo = reader["ASLetterNo"] == DBNull.Value ? null : reader["ASLetterNo"].ToString(),
                                ASDate = reader["ASDate"] == DBNull.Value ? null : reader["ASDate"].ToString(),
                                IsApproved = reader["Isapproved"] == DBNull.Value ? null : reader["Isapproved"].ToString()?.Trim()
                            };

                            return Ok(dto);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                return StatusCode(500, ex.Message);
            }
        }


        [HttpGet("GetIndentedEquipments/{indentId:int}")]
        public async Task<IActionResult> GetIndentedEquipments([FromRoute] int indentId)
        {
            if (indentId <= 0)
                return BadRequest(new { message = "Valid indentId is required." });

            var list = new List<EquipmentDropdownItemDto>
    {
        new EquipmentDropdownItemDto
        {
            ItemId = 0,
            ItemName = "Select All Indented Item"
        }
    };

            string query = @"
        SELECT DISTINCT
            m.item_id,
            m.item_code_as_per_tender + '/' + m.item_name AS itemname
        FROM mas_indentfacility mi
        INNER JOIN mas_item_indent mii ON mii.indentid = mi.indentid
        INNER JOIN masitems m ON m.item_id = mii.itemid
        INNER JOIN maslocations l ON l.location_id = mii.location_id
        -- LEFT OUTER JOIN mas_item_indent_dept mit ON mit.indentitemid = mii.indentitemid
        WHERE mi.indentid = @IndentId";

            try
            {
                using (SqlConnection conn = new SqlConnection(_connectionString))
                {
                    using (SqlCommand cmd = new SqlCommand(query, conn))
                    {
                        cmd.Parameters.Add("@IndentId", SqlDbType.Int).Value = indentId;

                        await conn.OpenAsync();

                        using (SqlDataReader reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                list.Add(new EquipmentDropdownItemDto
                                {
                                    ItemId = reader["item_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["item_id"]),
                                    ItemName = reader["itemname"] == DBNull.Value ? string.Empty : reader["itemname"].ToString()!
                                });
                            }
                        }
                    }
                }

                return Ok(list);
            }
            catch (Exception ex)
            {
                return StatusCode(500, ex.Message);
            }
        }




        [HttpGet("GetSavedIndentItems/{indentId:int}")]
        public async Task<IActionResult> GetSavedIndentItems(
    [FromRoute] int indentId,
    [FromQuery] string? itemId = null)
        {
            if (indentId <= 0)
                return BadRequest(new { message = "Valid indentId is required." });

            var list = new List<SavedIndentItemDto>();

            try
            {
                string whItemId = string.Empty;
                if (!string.IsNullOrWhiteSpace(itemId) && itemId.Trim() != "0")
                {
                    whItemId = " AND m.item_id = @ItemId";
                }

                string query = $@"
            SELECT DISTINCT
                mii.indentitemid,
                l.location_id,
                l.location_name,
                ISNULL(dbo.Getstock(l.location_id, m.item_id), 0) AS CurrentStock,
                ISNULL(dbo.GetPipeline(l.location_id, m.item_id), 0) AS Pipeline,
                m.item_id,
                m.item_name AS itemname,
                mii.facility_ind_qty AS indent_quantity,
                m.estimated_cost,
                CAST(m.estimated_cost * mii.facility_ind_qty AS bigint) AS Value,
                m.item_code_as_per_tender,
                mii.remarks,
                (CASE WHEN aa.contract_end_date IS NOT NULL THEN aa.contract_end_date ELSE 'RC not Valid' END) AS RCstatus,
                mi.location_id AS facilityid,
                ISNULL(mii.dirappqty, mii.facility_ind_qty) AS finalqty,
                (mu.upload_folder_name + '/' + mu.file_name) AS filePath
            FROM mas_indentfacility mi
            INNER JOIN mas_item_indent mii ON mii.indentid = mi.indentid
            INNER JOIN masitems m ON m.item_id = mii.itemid
            LEFT OUTER JOIN masitems_upload mu ON mu.item_id = m.item_id
            INNER JOIN maslocations l ON l.location_id = mii.location_id
            LEFT OUTER JOIN (
                SELECT
                    c.contract_item_id,
                    m.item_id,
                    m.item_code_as_per_tender AS item_code,
                    m.item_name AS item_name,
                    c.make,
                    c.model,
                    s.name,
                    t.tender_no,
                    CONVERT(varchar, ac.contract_date, 103) AS contract_date,
                    ac.contract_duration,
                    CASE
                        WHEN c.contract_new_end_date IS NOT NULL THEN (CONVERT(varchar, c.contract_new_end_date, 103))
                        ELSE (CONVERT(varchar, ac.contract_end_date, 103))
                    END AS contract_end_date,
                    basic_rate,
                    percentage AS GST,
                    single_unit_price,
                    t.tender_id
                FROM contract_items c
                INNER JOIN masitems m ON m.item_id = c.item_id
                INNER JOIN award_of_contract ac ON ac.award_of_contract_id = c.award_of_contract_id
                INNER JOIN massuppliers s ON s.supplier_id = ac.supplier_id
                INNER JOIN tenders t ON t.tender_id = ac.tender_id
                WHERE GETDATE() BETWEEN ac.contract_date AND ac.contract_end_date
                  AND (m.categoryid = 1 OR m.categoryid IS NULL)
            ) aa ON aa.item_id = mii.itemid
            WHERE 1 = 1
              {whItemId}
              AND mi.indentid = @IndentId";

                using (SqlConnection conn = new SqlConnection(_connectionString))
                {
                    using (SqlCommand cmd = new SqlCommand(query, conn))
                    {
                        cmd.Parameters.Add("@IndentId", SqlDbType.Int).Value = indentId;

                        if (!string.IsNullOrWhiteSpace(whItemId))
                        {
                            if (int.TryParse(itemId!.Trim(), out int parsedItemId))
                                cmd.Parameters.Add("@ItemId", SqlDbType.Int).Value = parsedItemId;
                            else
                                cmd.Parameters.Add("@ItemId", SqlDbType.NVarChar, 50).Value = itemId.Trim();
                        }

                        await conn.OpenAsync();

                        using (SqlDataReader reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                list.Add(new SavedIndentItemDto
                                {
                                    IndentItemId = reader["indentitemid"] == DBNull.Value ? 0 : Convert.ToInt32(reader["indentitemid"]),
                                    LocationId = reader["location_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["location_id"]),
                                    LocationName = reader["location_name"] == DBNull.Value ? string.Empty : reader["location_name"].ToString()!,
                                    CurrentStock = reader["CurrentStock"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["CurrentStock"]),
                                    Pipeline = reader["Pipeline"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["Pipeline"]),
                                    ItemId = reader["item_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["item_id"]),
                                    ItemName = reader["itemname"] == DBNull.Value ? string.Empty : reader["itemname"].ToString()!,
                                    IndentQuantity = reader["indent_quantity"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["indent_quantity"]),
                                    EstimatedCost = reader["estimated_cost"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["estimated_cost"]),
                                    Value = reader["Value"] == DBNull.Value ? 0 : Convert.ToInt64(reader["Value"]),
                                    ItemCodeAsPerTender = reader["item_code_as_per_tender"] == DBNull.Value ? string.Empty : reader["item_code_as_per_tender"].ToString()!,
                                    Remarks = reader["remarks"] == DBNull.Value ? string.Empty : reader["remarks"].ToString()!,
                                    RCStatus = reader["RCstatus"] == DBNull.Value ? string.Empty : reader["RCstatus"].ToString()!,
                                    FacilityId = reader["facilityid"] == DBNull.Value ? 0 : Convert.ToInt32(reader["facilityid"]),
                                    FinalQty = reader["finalqty"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["finalqty"]),
                                    FilePath = reader["filePath"] == DBNull.Value ? null : reader["filePath"].ToString()
                                });
                            }
                        }
                    }
                }

                return Ok(list);
            }
            catch (Exception ex)
            {
                return StatusCode(500, ex.Message);
            }
        }


        [HttpPost("UpdateDirApproveQty")]
        public async Task<IActionResult> UpdateDirApproveQty([FromBody] UpdateDirApproveQtyRequestDto request)
        {
            if (request == null || request.IndentId <= 0 || request.IndentItemId <= 0)
                return BadRequest(new { message = "Valid IndentId and IndentItemId are required." });

            if (request.DirApproveQty <= 0)
                return BadRequest(new { message = "Indent QTY Should be Greater than One" });

            string query = @"
        UPDATE mas_item_indent
        SET dirappqty = @DirApproveQty,
            status = 'C',
            dirappdt = GETDATE(),
            isDEPApproved = 'Y'
        WHERE indentitemid = @IndentItemId
          AND indentid = @IndentId";

            try
            {
                using (SqlConnection conn = new SqlConnection(_connectionString))
                {
                    using (SqlCommand cmd = new SqlCommand(query, conn))
                    {
                        cmd.Parameters.Add("@DirApproveQty", SqlDbType.Decimal).Value = request.DirApproveQty;
                        cmd.Parameters.Add("@IndentItemId", SqlDbType.Int).Value = request.IndentItemId;
                        cmd.Parameters.Add("@IndentId", SqlDbType.Int).Value = request.IndentId;

                        await conn.OpenAsync();
                        int rowsAffected = await cmd.ExecuteNonQueryAsync();

                        if (rowsAffected == 0)
                            return NotFound(new { message = "No matching indent item record found to update." });
                    }
                }

                return Ok(new { message = "Saved Successfully for above Consinee" });
            }
            catch (Exception ex)
            {
                return StatusCode(500, ex.Message);
            }
        }


        [HttpPost("FreezeAndSendToCGMSC")]
        [Consumes("multipart/form-data")]
        public async Task<IActionResult> FreezeAndSendToCGMSC([FromForm] FreezeAndSendToCgmscRequestDto request)
        {
            if (request == null || request.IndentId <= 0)
                return BadRequest(new { message = "Invalid Indent ID." });

            string filePath = string.Empty;
            bool everyThingOkForUpload = false;

            if (request.LetterFile != null && request.LetterFile.Length > 0)
            {
                string fileExtension = Path.GetExtension(request.LetterFile.FileName);
                if (fileExtension.ToLower() == ".pdf")
                {
                    if (request.LetterFile.Length <= 2000000)
                    {
                        everyThingOkForUpload = true;
                    }
                    else
                    {
                        return BadRequest(new { message = "You can't upload file more then 2 mb." });
                    }
                }
                else
                {
                    return BadRequest(new { message = "Please upload pdf file only" });
                }
            }
            else
            {
                return BadRequest(new { message = "Please Select Document to Upload." });
            }

            // Freeze once: a second call would replace the letter and add another approval record
            using (SqlConnection check = new SqlConnection(_connectionString))
            using (SqlCommand cmd = new SqlCommand("SELECT COUNT(*) FROM mas_indentfacility WHERE indentid = @Id AND Isapproved = 'Y'", check))
            {
                cmd.Parameters.AddWithValue("@Id", request.IndentId);
                await check.OpenAsync();
                if (Convert.ToInt32(await cmd.ExecuteScalarAsync()) > 0)
                    return BadRequest(new { message = "This indent is already frozen and sent to CGMSC" });
            }

            if (everyThingOkForUpload == true)
            {
                string id = request.IndentId.ToString();

                string indentcode = "ID" + DateTime.Now.Day.ToString() + DateTime.Now.Month.ToString() + DateTime.Now.ToString("yy") + "/" + id.ToString();
                string replacedIndentCode = indentcode.Replace("/", "_");
                string fileName = replacedIndentCode + "_indentDoc" + ".pdf";
                filePath = "~/Uploads/" + fileName;

                // Same folder as the facility letter (FileStorage:IndentUploadsPath, else <LegacyRoot>/Uploads),
                // so the "Download Directorate Indent Letter" lookup finds it on the hosted server.
                Directory.CreateDirectory(_indentUploadsRoot);
                string physicalPath = Path.Combine(_indentUploadsRoot, fileName);

                using (var stream = new FileStream(physicalPath, FileMode.Create))
                {
                    await request.LetterFile.CopyToAsync(stream);
                }

                if (SaveIndentItemsInCons(id))
                {
                    string strUpdate = @"update mas_item_indent set dirappqty=facility_ind_qty,IsDEPApproved='Y',status = 'C'  where dirappqty is null and indentid=" + id;

                    string strinsert = @"insert into MAS_DEPApproval(indentid,dispatchno,dispatchdate,entrydate,filepath,filename,ApprovedBY) 
              values(" + id + ",'" + request.DispatchNo.Trim() + "','" + request.DispatchDate + "', GETDATE(), '" + filePath + "', '" + fileName + "', " + request.ApprovedBy + ")  ";

                    string strAproUp = "update mas_indentfacility set Isapproved='Y',approvedDT= GETDATE()  where indentid= " + id;

                    string strgetdir = " select directorate_id from mas_indentfacility where indentid = " + id;

                    int directorate_id = 0;

                    using (SqlConnection conn = new SqlConnection(_connectionString))
                    {
                        await conn.OpenAsync();

                        using (SqlCommand cmd1 = new SqlCommand(strUpdate, conn))
                            await cmd1.ExecuteNonQueryAsync();

                        using (SqlCommand cmd2 = new SqlCommand(strinsert, conn))
                            await cmd2.ExecuteNonQueryAsync();

                        using (SqlCommand cmd3 = new SqlCommand(strAproUp, conn))
                            await cmd3.ExecuteNonQueryAsync();

                        using (SqlCommand cmd4 = new SqlCommand(strgetdir, conn))
                        {
                            object? dirObj = await cmd4.ExecuteScalarAsync();
                            if (dirObj != null && dirObj != DBNull.Value)
                            {
                                directorate_id = Convert.ToInt32(dirObj);
                            }
                        }
                    }

                    return Ok(new
                    {
                        message = "Uploaded Successfully.",
                        directorateId = directorate_id,
                        filePath = filePath,
                        fileName = fileName
                    });
                }
                else
                {
                    return StatusCode(500, new { message = "Failed to Upload ,Please Retry" });
                }
            }
            else
            {
                return BadRequest(new { message = "Somthing Wrong in Uploading" });
            }
        }

        private bool SaveIndentItemsInCons(string id)
        {
            // Apne existing saveIndentItemsinCons(id) ka logic yahan rakhein
            return true;
        }


        //[HttpPost("FreezeAndSendToCGMSC")]
        //[Consumes("multipart/form-data")]
        //public async Task<IActionResult> FreezeAndSendToCGMSC([FromForm] FreezeAndSendToCgmscRequestDto request)
        //{
        //    if (request == null || request.IndentId <= 0)
        //        return BadRequest(new { message = "Invalid Indent ID." });

        //    if (string.IsNullOrEmpty(request.Otp))
        //        return BadRequest(new { message = "Please Submit 4 digit OTP sent on your mobile/email " });

        //    string filePath = string.Empty;
        //    bool everyThingOkForUpload = false;

        //    if (request.LetterFile != null && request.LetterFile.Length > 0)
        //    {
        //        string fileExtension = Path.GetExtension(request.LetterFile.FileName);
        //        if (fileExtension.ToLower() == ".pdf")
        //        {
        //            if (request.LetterFile.Length <= 2000000)
        //            {
        //                everyThingOkForUpload = true;
        //            }
        //            else
        //            {
        //                return BadRequest(new { message = "You can't upload file more then 2 mb." });
        //            }
        //        }
        //        else
        //        {
        //            return BadRequest(new { message = "Please upload pdf file only" });
        //        }
        //    }
        //    else
        //    {
        //        return BadRequest(new { message = "Please Select Document to Upload." });
        //    }

        //    if (everyThingOkForUpload == true)
        //    {
        //        string id = request.IndentId.ToString();

        //        string indentcode = "ID" + DateTime.Now.Day.ToString() + DateTime.Now.Month.ToString() + DateTime.Now.ToString("yy") + "/" + id.ToString();
        //        string replacedIndentCode = indentcode.Replace("/", "_");
        //        string fileName = replacedIndentCode + "_indentDoc" + ".pdf";
        //        filePath = "~/Uploads/" + fileName;

        //        string uploadsFolder = Path.Combine(Directory.GetCurrentDirectory(), "Uploads");
        //        Directory.CreateDirectory(uploadsFolder);
        //        string physicalPath = Path.Combine(uploadsFolder, fileName);

        //        using (var stream = new FileStream(physicalPath, FileMode.Create))
        //        {
        //            await request.LetterFile.CopyToAsync(stream);
        //        }

        //        if (SaveIndentItemsInCons(id))
        //        {
        //            string strUpdate = @"update mas_item_indent set dirappqty=facility_ind_qty,IsDEPApproved='Y',status = 'C'  where dirappqty is null and indentid=" + id;

        //            string strinsert = @"insert into MAS_DEPApproval(indentid,dispatchno,dispatchdate,entrydate,filepath,filename,ApprovedBY) 
        //              values(" + id + ",'" + request.DispatchNo.Trim() + "','" + request.DispatchDate + "', GETDATE(), '" + filePath + "', '" + fileName + "', " + request.ApprovedBy + ")  ";

        //            string strAproUp = "update mas_indentfacility set Isapproved='Y',approvedDT= GETDATE()  where indentid= " + id;

        //            string strgetdir = " select directorate_id from mas_indentfacility where indentid = " + id;

        //            int directorate_id = 0;

        //            using (SqlConnection conn = new SqlConnection(_connectionString))
        //            {
        //                await conn.OpenAsync();

        //                using (SqlCommand cmd1 = new SqlCommand(strUpdate, conn))
        //                    await cmd1.ExecuteNonQueryAsync();

        //                using (SqlCommand cmd2 = new SqlCommand(strinsert, conn))
        //                    await cmd2.ExecuteNonQueryAsync();

        //                using (SqlCommand cmd3 = new SqlCommand(strAproUp, conn))
        //                    await cmd3.ExecuteNonQueryAsync();

        //                using (SqlCommand cmd4 = new SqlCommand(strgetdir, conn))
        //                {
        //                    object? dirObj = await cmd4.ExecuteScalarAsync();
        //                    if (dirObj != null && dirObj != DBNull.Value)
        //                    {
        //                        directorate_id = Convert.ToInt32(dirObj);
        //                    }
        //                }
        //            }

        //            return Ok(new
        //            {
        //                message = "Uploaded Successfully.",
        //                directorateId = directorate_id,
        //                filePath = filePath,
        //                fileName = fileName
        //            });
        //        }
        //        else
        //        {
        //            return StatusCode(500, new { message = "Failed to Upload ,Please Retry" });
        //        }
        //    }
        //    else
        //    {
        //        return BadRequest(new { message = "Somthing Wrong in Uploading" });
        //    }
        //}

        //private bool SaveIndentItemsInCons(string id)
        //{
        //    // Apne existing saveIndentItemsinCons(id) ka logic yahan rakhein
        //    return true;
        //}


        [HttpGet("GetSavedConsigneeIndentItems/{indentId:int}")]
        public async Task<IActionResult> GetSavedConsigneeIndentItems([FromRoute] int indentId)
        {
            if (indentId <= 0)
                return BadRequest(new { message = "Valid indentId is required." });

            var list = new List<SavedConsigneeIndentItemDto>();

            string query = @"
        WITH TargetIndent AS (
            SELECT
                mi.indentid,
                mii.itemid,
                mii.location_id,
                mii.facility_ind_qty,
                mii.approxrate,
                mii.remarks
            FROM mas_indentfacility mi
            INNER JOIN mas_item_indent mii ON mii.indentid = mi.indentid
            WHERE mii.indentid = @IndentId
        )
        SELECT
            l.location_id,
            l.location_name,
            ISNULL(dbo.Getstock(l.location_id, m.item_id), 0) AS CurrentStock,
            ISNULL(dbo.GetPipeline(l.location_id, m.item_id), 0) AS Pipeline,
            m.item_id,
            m.item_name AS itemname,
            mii.facility_ind_qty AS indent_quantity,
            mii.approxrate AS estimated_cost,
            CAST(mii.approxrate * mii.facility_ind_qty AS bigint) AS Value,
            m.item_code_as_per_tender AS eqpcode,
            mii.remarks,
            (CASE WHEN aa.contract_end_date IS NOT NULL THEN aa.contract_end_date ELSE 'RC not Valid' END) AS RCstatus,
            CASE WHEN rc.rcEndDT IS NOT NULL THEN '' ELSE t.tenderDT END AS tenderDT,
            CASE WHEN rc.rcEndDT IS NOT NULL THEN '' ELSE t.tender_no END AS tender_no,
            CASE WHEN rc.rcEndDT IS NOT NULL THEN '' ELSE t.finalstatus END AS finalstatus,
            rc.Supplier,
            rc.PriceIncGST
        FROM TargetIndent mii
        INNER JOIN masitems m ON m.item_id = mii.itemid
        INNER JOIN maslocations l ON l.location_id = mii.location_id
        LEFT OUTER JOIN (
            SELECT
                c.contract_item_id,
                m.item_id,
                m.item_code_as_per_tender AS item_code,
                m.item_name AS item_name,
                c.make,
                c.model,
                s.name,
                t.tender_no,
                CONVERT(varchar, ac.contract_date, 103) AS contract_date,
                ac.contract_duration,
                CASE
                    WHEN c.contract_new_end_date IS NOT NULL THEN (CONVERT(varchar, c.contract_new_end_date, 103))
                    ELSE (CONVERT(varchar, ac.contract_end_date, 103))
                END AS contract_end_date,
                basic_rate,
                percentage AS GST,
                single_unit_price,
                t.tender_id
            FROM contract_items c
            INNER JOIN masitems m ON m.item_id = c.item_id
            INNER JOIN award_of_contract ac ON ac.award_of_contract_id = c.award_of_contract_id
            INNER JOIN massuppliers s ON s.supplier_id = ac.supplier_id
            INNER JOIN tenders t ON t.tender_id = ac.tender_id
            WHERE GETDATE() BETWEEN ac.contract_date AND ac.contract_end_date
              AND (m.categoryid = 1 OR m.categoryid IS NULL)
              AND m.item_id IN (SELECT DISTINCT itemid FROM TargetIndent)
        ) aa ON aa.item_id = mii.itemid
        LEFT OUTER JOIN (
            SELECT
                r.item_id,
                r.Supplier,
                r.rcStartDT,
                r.rcEndDT,
                r.make,
                r.model,
                r.basic_rate,
                r.percentage,
                r.PriceIncGST
            FROM v_rcvalid r
            WHERE r.item_id IN (SELECT DISTINCT itemid FROM TargetIndent)
        ) rc ON rc.item_id = m.item_id
        LEFT OUTER JOIN (
            SELECT
                t.item_id,
                t.tenderDT,
                ti.tender_no,
                ti.finalstatus
            FROM (
                SELECT item_id, MAX(tender_date) AS tenderDT
                FROM v_Tenderstatus
                WHERE item_id IN (SELECT DISTINCT itemid FROM TargetIndent)
                GROUP BY item_id
            ) t
            INNER JOIN v_Tenderstatus ti
                ON ti.item_id = t.item_id
               AND ti.tender_date = t.tenderDT
        ) t ON t.item_id = m.item_id";

            try
            {
                using (SqlConnection conn = new SqlConnection(_connectionString))
                {
                    using (SqlCommand cmd = new SqlCommand(query, conn))
                    {
                        cmd.CommandTimeout = 120;
                        cmd.Parameters.Add("@IndentId", SqlDbType.Int).Value = indentId;

                        await conn.OpenAsync();

                        using (SqlDataReader reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                list.Add(new SavedConsigneeIndentItemDto
                                {
                                    LocationId = reader["location_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["location_id"]),
                                    LocationName = reader["location_name"] == DBNull.Value ? string.Empty : reader["location_name"].ToString()!,
                                    CurrentStock = reader["CurrentStock"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["CurrentStock"]),
                                    Pipeline = reader["Pipeline"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["Pipeline"]),
                                    ItemId = reader["item_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["item_id"]),
                                    ItemName = reader["itemname"] == DBNull.Value ? string.Empty : reader["itemname"].ToString()!,
                                    IndentQuantity = reader["indent_quantity"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["indent_quantity"]),
                                    EstimatedCost = reader["estimated_cost"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["estimated_cost"]),
                                    Value = reader["Value"] == DBNull.Value ? 0 : Convert.ToInt64(reader["Value"]),
                                    EqpCode = reader["eqpcode"] == DBNull.Value ? string.Empty : reader["eqpcode"].ToString()!,
                                    Remarks = reader["remarks"] == DBNull.Value ? string.Empty : reader["remarks"].ToString()!,
                                    RCStatus = reader["RCstatus"] == DBNull.Value ? string.Empty : reader["RCstatus"].ToString()!,
                                    TenderDT = reader["tenderDT"] == DBNull.Value ? string.Empty : reader["tenderDT"].ToString()!,
                                    TenderNo = reader["tender_no"] == DBNull.Value ? string.Empty : reader["tender_no"].ToString()!,
                                    FinalStatus = reader["finalstatus"] == DBNull.Value ? string.Empty : reader["finalstatus"].ToString()!,
                                    Supplier = reader["Supplier"] == DBNull.Value ? string.Empty : reader["Supplier"].ToString()!,
                                    PriceIncGST = reader["PriceIncGST"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["PriceIncGST"])
                                });
                            }
                        }
                    }
                }

                return Ok(list);
            }
            catch (Exception ex)
            {
                return StatusCode(500, ex.Message);
            }
        }
    }


}
