using EMISAPIS.DTOS;
using EMISAPIS.Helpers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using System.Data;

namespace EMISAPIS.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [AllowAnonymous]
    public class PublicController : ControllerBase
    {
        private readonly IConfiguration _config;
        private readonly IWebHostEnvironment _env;

        public PublicController(IConfiguration config, IWebHostEnvironment env)
        {
            _config = config;
            _env = env;
        }

        [HttpGet("GetPublicFacilityList")]
        [AllowAnonymous]
        public async Task<IActionResult> GetFacilityList()
        {
            var facilities = new List<FacilityAuthDTOnew>();

            try
            {
                using (SqlConnection conn = new SqlConnection(_config.GetConnectionString("DefaultConnection")))
                {
                    string sql = @"SELECT facility_aut_id, facility_aut_name, facility_aut_code 
                                   FROM facility_aut 
                                   WHERE ordercase IS NOT NULL 
                                   ORDER BY ordercase";

                    using (SqlCommand cmd = new SqlCommand(sql, conn))
                    {
                        await conn.OpenAsync();
                        using (SqlDataReader dr = await cmd.ExecuteReaderAsync())
                        {
                            while (await dr.ReadAsync())
                            {
                                facilities.Add(new FacilityAuthDTOnew
                                {
                                    FacilityAutId = Convert.ToInt32(dr["facility_aut_id"]),
                                    FacilityAutName = dr["facility_aut_name"]?.ToString() ?? "",
                                    FacilityAutCode = dr["facility_aut_code"]?.ToString() ?? ""
                                });
                            }
                        }
                    }
                }
                return Ok(facilities);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Error fetching facilities", details = ex.Message });
            }
        }

        [HttpGet("GetPublicMainHeadById/{id:int}")]
        public async Task<IActionResult> GetMainHeadById(int id)
        {
            string connString = _config.GetConnectionString("DefaultConnection");
            var list = new List<MainHeadResponseDto>();
            string selectSql = @"SELECT MHID, MainHead_Eng, MainHead_Hindi, IsActive, CreatedDate FROM Mas_MainHead
                                 WHERE (@MHID = 0 OR MHID = @MHID) ORDER BY MHID ASC";
            try
            {
                using SqlConnection conn = new SqlConnection(connString);
                await conn.OpenAsync();
                using SqlCommand cmd = new SqlCommand(selectSql, conn);
                cmd.Parameters.AddWithValue("@MHID", id);
                using SqlDataReader reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    list.Add(new MainHeadResponseDto
                    {
                        MHID = Convert.ToInt32(reader["MHID"]),
                        MainHead_Eng = reader["MainHead_Eng"] != DBNull.Value ? reader["MainHead_Eng"].ToString() : string.Empty,
                        MainHead_Hindi = reader["MainHead_Hindi"] != DBNull.Value ? reader["MainHead_Hindi"].ToString() : string.Empty,
                        IsActive = reader["IsActive"] != DBNull.Value ? reader["IsActive"].ToString() : string.Empty,
                        CreatedDate = reader["CreatedDate"] != DBNull.Value ? Convert.ToDateTime(reader["CreatedDate"]) : null
                    });
                }

                if (id == 0) return Ok(list);
                return list.Count > 0 ? Ok(list[0]) : NotFound(new { message = "Main head not found." });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Database fetch failed.", error = ex.Message });
            }
        }



        [HttpGet("GetPublicFundReceiptsGridSummary/{directorateId}/{id}")]
        public async Task<IActionResult> GetFundReceiptsGridSummary(int directorateId, int id, [FromQuery] int mhid = 0)
        {
            var list = new List<FundReceiptGridDto>();
            string connString = _config.GetConnectionString("DefaultConnection");

            string query = @"
SELECT 
    d.facility_aut_name AS user_name, 
    ISNULL(facName, '-') AS facName, 
    ISNULL(b.BUDGETNAME, 'N/A') AS BUDGETNAME, 
    CONVERT(VARCHAR, mbd.receiveddate, 105) AS recdate, 
    CAST(mbd.amount AS BIGINT) AS amount,
    mbd.filename, 
    mbd.remarks, 
    mbd.bgid, 
    mbd.BUDGETID, 
    mbd.isop, 
    mbd.MHID, 
    mbd.SHID,
    ISNULL(mmh.MainHead_Eng, '-') AS MainHead_Eng,
    ISNULL(mmh.MainHead_Hindi, '-') AS MainHead_Hindi,
    ISNULL(sh.SubHead_Eng, '-') AS SubHead_Eng,
    ISNULL(sh.SubHead_Hindi, '-') AS SubHead_Hindi,
    mbd.filepath,
    CASE 
        WHEN mbd.Isop = 'Y' THEN 'Opening Balance' 
        WHEN mbd.Isop = 'U' THEN 'Unidentified Fund'
        ELSE 'Received from Directorate' 
    END AS RecType,
    CASE WHEN isprovisional = 'Y' THEN 'Provisional' ELSE 'Actual' END AS Pentry,
    CASE WHEN isprovisional = 'Y' THEN 'Anticipatory' ELSE 'Actual' END AS PentryShow,
    CASE 
        WHEN isprovisional = 'Y' THEN CAST(ISNULL(act.actamt, 0) AS BIGINT) 
        ELSE CAST(ISNULL(mbd.amount, 0) AS BIGINT) 
    END AS ActualAmountReceived 
FROM MASBUDGETDETAILS mbd 
LEFT JOIN MASBUDGET b ON b.BUDGETID = mbd.BUDGETID 
INNER JOIN facility_aut d ON d.facility_aut_id = mbd.directorate_id 
LEFT JOIN Mas_MainHead mmh ON mmh.MHID = mbd.MHID
LEFT JOIN SubHead sh ON sh.SHID = mbd.SHID AND (mbd.MHID IS NULL OR sh.MHID = mbd.MHID)
LEFT OUTER JOIN (
    SELECT designation + '-' + user_name AS facName, user_id 
    FROM users 
    WHERE authority = 12 AND user_id != 12 
) f ON f.user_id = mbd.FACILITYID 
LEFT OUTER JOIN (
    SELECT SUM(Amount) AS actamt, BGID 
    FROM MASBUDGETDETAILSActualEntry 
    GROUP BY BGID 
) act ON act.BGID = mbd.BGID 
WHERE 1=1";

            if (directorateId > 0)
                query += " AND mbd.directorate_id = @DirId";

            if (id > 0)
                query += " AND mbd.BGID = @Id";

            if (mhid > 0)
                query += " AND mbd.MHID = @Mhid";

            query += " ORDER BY mbd.receiveddate DESC";

            using (SqlConnection conn = new SqlConnection(connString))
            {
                using (SqlCommand cmd = new SqlCommand(query, conn))
                {
                    if (directorateId > 0)
                        cmd.Parameters.AddWithValue("@DirId", directorateId);

                    if (id > 0)
                        cmd.Parameters.AddWithValue("@Id", id);

                    if (mhid > 0)
                        cmd.Parameters.AddWithValue("@Mhid", mhid);

                    await conn.OpenAsync();

                    using (SqlDataReader dr = await cmd.ExecuteReaderAsync())
                    {
                        while (await dr.ReadAsync())
                        {
                            list.Add(new FundReceiptGridDto
                            {
                                Bgid = dr["bgid"] == DBNull.Value ? 0 : Convert.ToInt32(dr["bgid"]),
                                Budgetid = dr["BUDGETID"] == DBNull.Value ? 0 : Convert.ToInt32(dr["BUDGETID"]),
                                UserName = dr["user_name"] == DBNull.Value ? "" : dr["user_name"].ToString(),
                                FacName = dr["facName"] == DBNull.Value ? "-" : dr["facName"].ToString(),
                                BudgetName = dr["BUDGETNAME"] == DBNull.Value ? "" : dr["BUDGETNAME"].ToString(),
                                RecDate = dr["recdate"] == DBNull.Value ? "" : dr["recdate"].ToString(),
                                Amount = dr["amount"] == DBNull.Value ? 0 : Convert.ToInt64(dr["amount"]),
                                FileName = dr["filename"] == DBNull.Value ? "" : dr["filename"].ToString(),
                                Remarks = dr["remarks"] == DBNull.Value ? "" : dr["remarks"].ToString(),
                                RecType = dr["RecType"] == DBNull.Value ? "" : dr["RecType"].ToString(),
                                Pentry = dr["Pentry"] == DBNull.Value ? "" : dr["Pentry"].ToString(),
                                PentryShow = dr["PentryShow"] == DBNull.Value ? "" : dr["PentryShow"].ToString(),
                                ActualAmountReceived = dr["ActualAmountReceived"] == DBNull.Value ? 0 : Convert.ToInt64(dr["ActualAmountReceived"]),
                                IsOp = dr["isop"] == DBNull.Value ? "" : dr["isop"].ToString(),
                                FilePath = dr["filepath"] == DBNull.Value ? "" : dr["filepath"].ToString(),
                                MHID = dr["MHID"] == DBNull.Value ? (int?)null : Convert.ToInt32(dr["MHID"]),
                                SHID = dr["SHID"] == DBNull.Value ? (int?)null : Convert.ToInt32(dr["SHID"]),
                                MainHeadEng = dr["MainHead_Eng"] == DBNull.Value ? "-" : dr["MainHead_Eng"].ToString(),
                                MainHeadHindi = dr["MainHead_Hindi"] == DBNull.Value ? "-" : dr["MainHead_Hindi"].ToString(),
                                SubHeadEng = dr["SubHead_Eng"] == DBNull.Value ? "-" : dr["SubHead_Eng"].ToString(),
                                SubHeadHindi = dr["SubHead_Hindi"] == DBNull.Value ? "-" : dr["SubHead_Hindi"].ToString()
                            });
                        }
                    }
                }
            }

            return Ok(list);
        }

        [HttpGet("GetPublicFundReceiptFile")]
        public async Task<IActionResult> GetFundReceiptFile([FromQuery] string? filePath)
        {
            // Only the file name is used, so a path like "../x" cannot leave the FundReceipts folder
            var fileName = Path.GetFileName(filePath ?? string.Empty);
            if (string.IsNullOrWhiteSpace(fileName) || !fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { message = "A PDF file path is required." });

            var fullPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "Uploads", "FundReceipts", fileName);
            if (!System.IO.File.Exists(fullPath))
                return NotFound(new { message = "Document not found for this record." });

            var bytes = await System.IO.File.ReadAllBytesAsync(fullPath);
            return File(bytes, "application/pdf");
        }




    }
}