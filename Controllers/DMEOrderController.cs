using EMISAPIS.DTOS;
using EMISAPIS.Helpers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using System.Globalization;
using System.Linq;

namespace EMISAPIS.Controllers
{
    /// <summary>EMSRole/Order/PODashboardDMEFAC.aspx.</summary>
    [ApiController]
    [Route("api/[controller]")]
    public class DMEOrderController : ControllerBase
    {
        private readonly string _connectionString;
        private readonly string _emsRoleRoot;
        private readonly string _indentUploadsRoot;
        private readonly MongoService _mongoService;
        private readonly OtpSmsService _otpSms;

        public DMEOrderController(IConfiguration configuration, IWebHostEnvironment env, OtpSmsService otpSms)
        {
            _otpSms = otpSms;
            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("DefaultConnection missing.");

            _emsRoleRoot = LegacyFileRoot.Resolve(configuration, env);
            var configured = configuration["FileStorage:IndentUploadsPath"];
            _indentUploadsRoot = string.IsNullOrWhiteSpace(configured)
                ? Path.GetFullPath(Path.Combine(_emsRoleRoot, "Uploads"))
                : Path.GetFullPath(configured);
            _mongoService = new MongoService();
        }

        [HttpGet("financial-years")]
        public async Task<IActionResult> GetFinancialYears()
        {
            const string sql = @"
SELECT financial_year_id, year
FROM dbo.mas_financial_year
ORDER BY financial_year_id DESC";

            var list = new List<FinancialYearOptionDto> { new() { FinancialYearId = 0, Year = "Select Fin Year" } };

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    list.Add(new FinancialYearOptionDto
                    {
                        FinancialYearId = Convert.ToInt32(reader["financial_year_id"]),
                        Year = reader["year"]?.ToString() ?? string.Empty,
                    });
                }

                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading financial years.", detail = ex.Message });
            }
        }

        [HttpGet("po-equipment-options")]
        public async Task<IActionResult> GetPoEquipmentOptions()
        {
            const string sql = @"
SELECT DISTINCT m.item_id, m.item_name + '-' + m.item_code_as_per_tender AS item_name, m.item_code_as_per_tender
FROM dbo.po_items pi
INNER JOIN dbo.masitems m ON m.item_id = pi.item_id
UNION
SELECT DISTINCT m.item_id, m.item_name + '-' + m.item_code_as_per_tender AS item_name, m.item_code_as_per_tender
FROM dbo.indent_cons_items c
INNER JOIN dbo.masitems m ON m.item_id = c.item_id
ORDER BY item_name";

            var list = new List<PoEquipmentOptionDto> { new() { ItemId = 0, ItemName = "--All--", ItemCodeAsPerTender = "0" } };

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    list.Add(new PoEquipmentOptionDto
                    {
                        ItemId = Convert.ToInt32(reader["item_id"]),
                        ItemName = reader["item_name"]?.ToString() ?? string.Empty,
                        ItemCodeAsPerTender = reader["item_code_as_per_tender"]?.ToString() ?? string.Empty,
                    });
                }

                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading equipment list.", detail = ex.Message });
            }
        }

        [HttpGet("po-dashboard")]
        public async Task<IActionResult> GetPoDashboard(
            [FromQuery] int userId,
            [FromQuery] int financialYearId = 0,
            [FromQuery] string? itemCode = null,
            [FromQuery] int page = 0,
            [FromQuery] int pageSize = 10)
        {
            if (userId <= 0)
                return BadRequest(new { message = "userId is required." });

            // page=0 = full list (legacy shape); page>0 = one page + total count
            var paged = page > 0;
            pageSize = Math.Clamp(pageSize, 1, 500);

            // financialYearId=0 and empty/0 itemCode = All
            var sql = @"
SELECT COUNT(*) OVER () AS TotalRows,
       A.PO_ID,
       CONVERT(VARCHAR, a.po_date, 103) AS po_date,
       a.PO_NO,
       b.NAME AS SUPPLIER_NAME,
       c.TENDER_NO,
       CONVERT(VARCHAR, c.TENDER_DATE, 103) AS TENDER_DATE,
       ISNULL(R.item_name, a.item_id) AS ITEM_NAME,
       R.ITEM_CODE_AS_PER_TENDER AS CODE,
       E.YEAR AS POYear,
       iy.year AS indentYear,
       CONVERT(VARCHAR, id.consolidated_date, 103) AS IndentDT,
       ISNULL(im.indent_quantity, 0) AS indent_quantity,
       ISNULL(pi.quantity, 0) AS POQTY,
       ltp.filePathAccessories,
       ltp.filePathReagent,
       ltp.tender_item_id
FROM dbo.PURCHASE_ORDER a
-- same INNER joins as PODashboardDMEFAC.aspx (rows without indent / tender / live price are not listed)
INNER JOIN dbo.po_items pi ON pi.po_id = a.po_id
INNER JOIN dbo.indent_consolidation id ON id.indent_consolidation_id = pi.INDENT_CONSOLIDATION_ID
INNER JOIN dbo.indent i ON i.indent_id = pi.indent_id
INNER JOIN dbo.indent_items im ON im.indent_item_id = pi.indent_item_id AND im.indent_id = pi.indent_id
INNER JOIN dbo.indent_cons_items ci ON ci.indent_cons_items_id = i.indent_cons_items_id AND ci.indent_consolidated_id = id.indent_consolidation_id
INNER JOIN dbo.maslocations l ON l.location_id = pi.consignee_id
INNER JOIN dbo.MASSUPPLIERS b ON a.SUPPLIER_ID = b.SUPPLIER_ID
INNER JOIN dbo.MASITEMS R ON R.ITEM_ID = a.ITEM_ID
INNER JOIN dbo.TENDERS c ON c.TENDER_ID = a.TENDER_ID
INNER JOIN dbo.tender_items ti ON ti.tender_id = c.tender_id AND ti.item_id = pi.item_id
INNER JOIN dbo.live_tender_price ltp ON ltp.supplier_id = a.supplier_id AND ltp.tender_item_id = ti.tender_item_id
INNER JOIN dbo.MAS_FINANCIAL_YEAR E ON E.FINANCIAL_YEAR_ID = a.FINANCIAL_YEAR_ID
INNER JOIN dbo.mas_financial_year iy ON iy.financial_year_id = id.financial_year_id
WHERE a.status NOT IN ('Incomplete', 'Waiting For Approval', 'Cancelled')
  -- PODashboardDMEFAC.aspx: only POs whose consignee belongs to the logged-in user
  AND l.user_id = @UserId
  AND (@FinancialYearId = 0 OR a.FINANCIAL_YEAR_ID = @FinancialYearId)
  AND (@ItemCode IS NULL OR @ItemCode = '' OR @ItemCode = '0' OR R.item_code_as_per_tender = @ItemCode)
ORDER BY a.po_date DESC, a.PO_ID DESC, pi.po_item_id";
            if (paged)
                sql += "\nOFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY";

            var list = new List<PoDashboardRowDto>();
            var totalCount = 0;

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@UserId", userId);
                cmd.Parameters.AddWithValue("@FinancialYearId", financialYearId);
                cmd.Parameters.AddWithValue("@ItemCode", string.IsNullOrWhiteSpace(itemCode) ? DBNull.Value : itemCode.Trim());
                if (paged)
                {
                    cmd.Parameters.AddWithValue("@Offset", (page - 1) * pageSize);
                    cmd.Parameters.AddWithValue("@PageSize", pageSize);
                }

                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    totalCount = Convert.ToInt32(reader["TotalRows"]);
                    list.Add(new PoDashboardRowDto
                    {
                        PoId = reader["PO_ID"] != DBNull.Value ? Convert.ToInt32(reader["PO_ID"]) : 0,
                        ItemName = reader["ITEM_NAME"]?.ToString() ?? string.Empty,
                        Code = reader["CODE"]?.ToString() ?? string.Empty,
                        IndentDt = reader["IndentDT"]?.ToString() ?? string.Empty,
                        IndentYear = reader["indentYear"]?.ToString() ?? string.Empty,
                        IndentQuantity = reader["indent_quantity"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["indent_quantity"]),
                        PoNo = reader["PO_NO"]?.ToString() ?? string.Empty,
                        PoDate = reader["po_date"]?.ToString() ?? string.Empty,
                        PoYear = reader["POYear"]?.ToString() ?? string.Empty,
                        PoQty = reader["POQTY"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["POQTY"]),
                        TenderNo = reader["TENDER_NO"]?.ToString() ?? string.Empty,
                        TenderDate = reader["TENDER_DATE"]?.ToString() ?? string.Empty,
                        SupplierName = reader["SUPPLIER_NAME"]?.ToString() ?? string.Empty,
                        FilePathReagent = reader["filePathReagent"]?.ToString(),
                        FilePathAccessories = reader["filePathAccessories"]?.ToString(),
                    });
                }

                if (paged)
                    return Ok(new PagedListDto<PoDashboardRowDto> { Items = list, TotalCount = totalCount, Page = page, PageSize = pageSize });
                return Ok(list);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { userError = "Error loading purchase orders.", developerError = ex.Message, message = "Error loading purchase orders.", detail = ex.Message });
            }
        }

        /// <summary>PODashboardDMEFAC — download reagent / accessories list PDF from live_tender_price.</summary>
        [HttpGet("po-attachment")]
        public async Task<IActionResult> DownloadPoAttachment(
            [FromQuery] int userId,
            [FromQuery] int poId,
            [FromQuery] string fileType)
        {
            if (userId <= 0 || poId <= 0)
                return BadRequest(new { message = "userId and poId are required." });

            var kind = (fileType ?? string.Empty).Trim().ToLowerInvariant();
            if (kind is not ("reagent" or "accessories"))
                return BadRequest(new { message = "fileType must be reagent or accessories." });

            const string sql = @"
SELECT TOP 1
       ltp.tPpriceid,
       ltp.filePathReagent,
       ltp.filePathAccessories,
       ltp.isMongoReagent,
       ltp.isMongoAccessories
FROM dbo.PURCHASE_ORDER a
INNER JOIN dbo.po_items pi ON pi.po_id = a.po_id
INNER JOIN dbo.maslocations l ON l.location_id = pi.consignee_id
INNER JOIN dbo.tender_items ti ON ti.tender_id = a.tender_id AND ti.item_id = pi.item_id
INNER JOIN dbo.live_tender_price ltp ON ltp.supplier_id = a.supplier_id AND ltp.tender_item_id = ti.tender_item_id
WHERE a.po_id = @PoId AND (l.user_id = @UserId OR l.location_id IN (SELECT location_id FROM dbo.users WHERE user_id = @UserId) OR l.location_id = @UserId)";

            try
            {
                await using var con = new SqlConnection(_connectionString);
                await con.OpenAsync();

                if (!await PoBelongsToFacilityUserAsync(con, poId, userId))
                    return NotFound(new { message = "Purchase order not found for this facility user." });

                await using var cmd = new SqlCommand(sql, con);
                cmd.Parameters.AddWithValue("@PoId", poId);
                cmd.Parameters.AddWithValue("@UserId", userId);
                return await ServeTenderPriceAttachmentAsync(cmd, poId, kind);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Error downloading attachment.", detail = ex.Message });
            }
        }

        /// <summary>
        /// PO Cell EMSPODashboard "Reagent List" / "Accessories List" download (legacy Download_Reagent /
        /// Download_Accessories). Same file lookup as <see cref="DownloadPoAttachment"/>, without the facility filter.
        /// </summary>
        [HttpGet("pocell-po-attachment")]
        public async Task<IActionResult> DownloadPoCellAttachment([FromQuery] int poId, [FromQuery] string fileType)
        {
            if (poId <= 0)
                return BadRequest(new { message = "poId is required." });

            var kind = (fileType ?? string.Empty).Trim().ToLowerInvariant();
            if (kind is not ("reagent" or "accessories"))
                return BadRequest(new { message = "fileType must be reagent or accessories." });

            const string sql = @"
SELECT TOP 1
       ltp.tPpriceid,
       ltp.filePathReagent,
       ltp.filePathAccessories,
       ltp.isMongoReagent,
       ltp.isMongoAccessories
FROM dbo.PURCHASE_ORDER a
INNER JOIN dbo.po_items pi ON pi.po_id = a.po_id
INNER JOIN dbo.tender_items ti ON ti.tender_id = a.tender_id AND ti.item_id = pi.item_id
INNER JOIN dbo.live_tender_price ltp ON ltp.supplier_id = a.supplier_id AND ltp.tender_item_id = ti.tender_item_id
WHERE a.po_id = @PoId";

            try
            {
                await using var con = new SqlConnection(_connectionString);
                await con.OpenAsync();
                await using var cmd = new SqlCommand(sql, con);
                cmd.Parameters.AddWithValue("@PoId", poId);
                return await ServeTenderPriceAttachmentAsync(cmd, poId, kind);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Error downloading attachment.", detail = ex.Message });
            }
        }

        /// <summary>Reads one live_tender_price row from <paramref name="cmd"/> and returns its reagent/accessories file.</summary>
        private async Task<IActionResult> ServeTenderPriceAttachmentAsync(SqlCommand cmd, int poId, string kind)
        {
            await using var reader = await cmd.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                return NotFound(new { message = "Attachment not found for this purchase order." });

            var isReagent = kind == "reagent";
            var dbPath = reader[isReagent ? "filePathReagent" : "filePathAccessories"]?.ToString()?.Trim() ?? string.Empty;
            var isMongo = string.Equals(
                reader[isReagent ? "isMongoReagent" : "isMongoAccessories"]?.ToString()?.Trim(), "Y",
                StringComparison.OrdinalIgnoreCase);
            var tPriceId = reader["tPpriceid"] == DBNull.Value ? 0 : Convert.ToInt32(reader["tPpriceid"]);

            if (string.IsNullOrWhiteSpace(dbPath))
                return NotFound(new { message = "File not uploaded." });

            // Legacy stores either "~/Upload_Reagent/<file>" (disk) or a bare file name with isMongo* = 'Y'
            // (TenderItemsPriceGEM/AR → Mongo PriceRAFile / PriceAccFile keyed by tPpriceid).
            var physicalPath = ResolveIndentPhysicalPath(dbPath, Path.GetFileName(dbPath));
            if (physicalPath == null)
            {
                var typedFolder = Path.Combine(_emsRoleRoot, isReagent ? "Upload_Reagent" : "Upload_Accessories", Path.GetFileName(dbPath));
                if (System.IO.File.Exists(typedFolder))
                    physicalPath = typedFolder;
            }

            if (physicalPath == null)
            {
                if (isMongo && tPriceId > 0)
                {
                    var mongoFile = await _mongoService.GetTenderPriceFile(tPriceId, isReagent);
                    if (mongoFile?.ExtFile is { Length: > 0 })
                    {
                        var mongoName = string.IsNullOrWhiteSpace(mongoFile.ExtFileName)
                            ? $"{kind}_{poId}.pdf"
                            : Path.GetFileName(mongoFile.ExtFileName);
                        return File(mongoFile.ExtFile, "application/pdf", mongoName);
                    }
                }
                return NotFound(new { message = "File not found on disk." });
            }

            var downloadName = Path.GetFileName(physicalPath);
            if (string.IsNullOrWhiteSpace(downloadName))
                downloadName = $"{kind}_{poId}.pdf";

            var contentType = downloadName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
                ? "application/pdf"
                : "application/octet-stream";

            return PhysicalFile(physicalPath, contentType, downloadName);
        }

        /// <summary>PODashboardDMEFAC Print → rdlcPoReport.aspx — printable purchase order for facility user.</summary>
        [HttpGet("po-report/print")]
        public async Task<IActionResult> GetFacilityPoPrintReport(
            [FromQuery] int userId,
            [FromQuery] int poId)
        {
            if (userId <= 0)
                return BadRequest(new { message = "userId is required." });
            if (poId <= 0)
                return BadRequest(new { message = "PO id is required." });

            try
            {
                await using var con = new SqlConnection(_connectionString);
                await con.OpenAsync();

                if (!await PoBelongsToFacilityUserAsync(con, poId, userId))
                    return NotFound(new { message = "Purchase order not found for this facility user." });

                var report = await PoPrintReportLoader.LoadAsync(con, poId);
                if (report == null)
                    return NotFound(new { message = "Purchase order report not found." });

                return Ok(report);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Error loading PO print report.", detail = ex.Message });
            }
        }

        [HttpGet("po-receipt-items")]
        public async Task<IActionResult> GetPoReceiptItems()
        {
            const string sql = @"
SELECT A.ITEM_CODE_AS_PER_TENDER, A.item_name
FROM dbo.MASITEMS A
WHERE A.PARENT_ITEM_ID IS NOT NULL
ORDER BY A.item_name";

            var list = new List<PoEquipmentOptionDto> { new() { ItemId = 0, ItemName = "--All--", ItemCodeAsPerTender = "0" } };

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    list.Add(new PoEquipmentOptionDto
                    {
                        ItemName = reader["item_name"]?.ToString() ?? string.Empty,
                        ItemCodeAsPerTender = reader["ITEM_CODE_AS_PER_TENDER"]?.ToString() ?? string.Empty,
                    });
                }

                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading items.", detail = ex.Message });
            }
        }

        /// <summary>Facilitypo_supply_editDME.aspx — PO receipt desk list.</summary>
        [HttpGet("po-receipt-desk")]
        public async Task<IActionResult> GetPoReceiptDesk(
            [FromQuery] int userId,
            [FromQuery] string? authorityId = null,
            [FromQuery] int financialYearId = 0,
            [FromQuery] string? itemCode = null,
            [FromQuery] string? receiptStatus = null,
            [FromQuery] string? search = null,
            [FromQuery] int page = 0,
            [FromQuery] int pageSize = 10)
        {
            if (userId <= 0)
                return BadRequest(new { message = "userId is required." });

            // receiptStatus: received | pending | notdispatched (anything else = all)
            var status = (receiptStatus ?? string.Empty).Trim().ToLowerInvariant();
            if (status != "received" && status != "pending" && status != "notdispatched")
                status = string.Empty;
            var searchText = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
            if (searchText != null && searchText.Length > 100)
                searchText = searchText[..100];

            // page=0 = full list (legacy shape); page>0 = one page + total count, batches loaded for that page only
            var paged = page > 0;
            pageSize = Math.Clamp(pageSize, 1, 500);

            var sql = @"
SELECT COUNT(*) OVER () AS TotalRows,
       a.po_item_id, a.po_id, a.quantity, a.consignee_id,
       c1.location_name, CONVERT(VARCHAR, b.po_date, 103) AS po_date, b.PO_NO,
       ISNULL(c.item_name, a.item_id) AS item_name, c.item_code_as_per_tender AS item_code, s.name AS supplier_name,
       ISNULL(x.single_unit_price * a.quantity, 0) AS Total_Price
FROM dbo.po_items a
-- same joins as Facilitypo_supply_editDME.aspx
INNER JOIN dbo.MASITEMS R ON R.ITEM_ID = a.item_id
INNER JOIN dbo.purchase_order b ON a.po_id = b.po_id
INNER JOIN dbo.MASSUPPLIERS s ON s.SUPPLIER_ID = b.supplier_id
LEFT OUTER JOIN (
    SELECT F.SUPPLIER_ID, F.TENDER_ID, D.ITEM_ID, D.single_unit_price
    FROM dbo.AWARD_OF_CONTRACT F
    INNER JOIN dbo.CONTRACT_ITEMS D ON D.AWARD_OF_CONTRACT_ID = F.AWARD_OF_CONTRACT_ID
) x ON x.TENDER_ID = b.TENDER_ID AND b.SUPPLIER_ID = x.SUPPLIER_ID AND a.ITEM_ID = x.ITEM_ID
LEFT OUTER JOIN dbo.maslocations c1 ON c1.location_id = a.consignee_id
LEFT OUTER JOIN dbo.masitems c ON a.item_id = c.item_id
WHERE b.status NOT IN ('Incomplete', 'Waiting For Approval', 'Cancelled')
  -- Facilitypo_supply_editDME.aspx: only consignees of the logged-in user (+ their authority)
  AND c1.user_id = @UserId
  AND (@AuthorityId IS NULL OR @AuthorityId = '' OR c1.authority = @AuthorityId)
  AND (@FinancialYearId = 0 OR b.financial_year_id = @FinancialYearId)
  AND (@ItemCode IS NULL OR @ItemCode = '' OR @ItemCode = '0' OR R.item_code_as_per_tender = @ItemCode)
  -- Receipt status (dispatches/receipts are per PO + consignee, same as the batch list)
  AND (@ReceiptStatus = ''
       OR (@ReceiptStatus = 'received' AND EXISTS (
              SELECT 1 FROM dbo.receipts rr
              WHERE rr.po_id = a.po_id AND rr.location_id = a.consignee_id AND rr.status = 'C'))
       OR (@ReceiptStatus = 'pending' AND EXISTS (
              SELECT 1 FROM dbo.SupplierDispatch sd
              WHERE sd.po_id = a.po_id AND sd.location_id = a.consignee_id
                AND NOT EXISTS (SELECT 1 FROM dbo.receipts rr
                                WHERE rr.issue_id = sd.Issue_id AND rr.po_id = sd.po_id
                                  AND rr.location_id = sd.location_id AND rr.status = 'C')))
       OR (@ReceiptStatus = 'notdispatched' AND NOT EXISTS (
              SELECT 1 FROM dbo.SupplierDispatch sd
              WHERE sd.po_id = a.po_id AND sd.location_id = a.consignee_id)))
  -- Text search: PO no, item name/code, supplier, consignee, dispatch no, receipt no
  AND (@Search IS NULL
       OR b.PO_NO LIKE @SearchLike
       OR c.item_name LIKE @SearchLike
       OR c.item_code_as_per_tender LIKE @SearchLike
       OR s.name LIKE @SearchLike
       OR c1.location_name LIKE @SearchLike
       OR EXISTS (SELECT 1 FROM dbo.SupplierDispatch sd
                  WHERE sd.po_id = a.po_id AND sd.location_id = a.consignee_id AND sd.dispatch_no LIKE @SearchLike)
       OR EXISTS (SELECT 1 FROM dbo.receipts rr
                  WHERE rr.po_id = a.po_id AND rr.location_id = a.consignee_id AND rr.receipt_no LIKE @SearchLike))
ORDER BY b.po_date DESC, a.po_id DESC, a.po_item_id";
            if (paged)
                sql += "\nOFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY";

            try
            {
                var rows = new List<PoReceiptDeskRowDto>();
                var totalCount = 0;
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@UserId", userId);
                cmd.Parameters.AddWithValue("@AuthorityId", string.IsNullOrWhiteSpace(authorityId) ? DBNull.Value : authorityId.Trim());
                cmd.Parameters.AddWithValue("@FinancialYearId", financialYearId);
                cmd.Parameters.AddWithValue("@ItemCode", string.IsNullOrWhiteSpace(itemCode) ? DBNull.Value : itemCode.Trim());
                cmd.Parameters.AddWithValue("@ReceiptStatus", status);
                cmd.Parameters.AddWithValue("@Search", (object?)searchText ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@SearchLike", searchText == null
                    ? DBNull.Value
                    : "%" + searchText.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%");
                if (paged)
                {
                    cmd.Parameters.AddWithValue("@Offset", (page - 1) * pageSize);
                    cmd.Parameters.AddWithValue("@PageSize", pageSize);
                }

                await using (var reader = await cmd.ExecuteReaderAsync())
                {
                    while (await reader.ReadAsync())
                    {
                        totalCount = Convert.ToInt32(reader["TotalRows"]);
                        rows.Add(new PoReceiptDeskRowDto
                        {
                            PoItemId = reader["po_item_id"] != DBNull.Value ? Convert.ToInt32(reader["po_item_id"]) : 0,
                            PoId = reader["po_id"] != DBNull.Value ? Convert.ToInt32(reader["po_id"]) : 0,
                            ConsigneeId = reader["consignee_id"] != DBNull.Value ? Convert.ToInt32(reader["consignee_id"]) : 0,
                            LocationName = reader["location_name"]?.ToString() ?? string.Empty,
                            PoNo = reader["PO_NO"]?.ToString() ?? string.Empty,
                            PoDate = reader["po_date"]?.ToString() ?? string.Empty,
                            ItemName = reader["item_name"]?.ToString() ?? string.Empty,
                            ItemCode = reader["item_code"]?.ToString() ?? string.Empty,
                            SupplierName = reader["supplier_name"]?.ToString() ?? string.Empty,
                            Quantity = reader["quantity"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["quantity"]),
                            TotalPrice = reader["Total_Price"] == DBNull.Value ? null : Convert.ToDecimal(reader["Total_Price"]),
                        });
                    }
                }

                foreach (var row in rows)
                {
                    row.Batches = await LoadReceiptBatchesAsync(conn, row.PoId, row.ConsigneeId);
                }

                if (paged)
                    return Ok(new PagedListDto<PoReceiptDeskRowDto> { Items = rows, TotalCount = totalCount, Page = page, PageSize = pageSize });
                return Ok(rows);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { userError = "Error loading PO receipt desk.", developerError = ex.Message, message = "Error loading PO receipt desk.", detail = ex.Message });
            }
        }

        // --- DMEFACHeads / ConsolidatedIndentDME_MC (also on api/DMEIndent after API restart) ---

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

        /// <summary>
        /// Finance fund heads for DME (read-only). Heads and sub heads are created only by Finance
        /// (Main Fund Head Entry, GMFI/SaveMainHead + SaveSubHead). Only Active ones are returned.
        /// </summary>
        /// When <paramref name="userId"/> is passed, only the heads Finance has allotted to that DME login
        /// (MASBUDGETDETAILS.facilityid = userId) are returned; a receipt without SHID allots all its sub heads.
        [HttpGet("fund-heads")]
        public async Task<IActionResult> GetFundHeads([FromQuery] int userId = 0)
        {
            const string allSql = @"
SELECT m.MHID, m.MainHead_Eng, s.SHID, s.SubHead_Eng
FROM dbo.Mas_MainHead m
LEFT OUTER JOIN dbo.SubHead s ON s.MHID = m.MHID AND ISNULL(s.IsActive, 'Active') = 'Active'
WHERE ISNULL(m.IsActive, 'Active') = 'Active'
ORDER BY m.MainHead_Eng, s.SubHead_Eng";

            const string userSql = @"
SELECT m.MHID, m.MainHead_Eng, s.SHID, s.SubHead_Eng
FROM dbo.Mas_MainHead m
LEFT OUTER JOIN dbo.SubHead s ON s.MHID = m.MHID AND ISNULL(s.IsActive, 'Active') = 'Active'
    AND EXISTS (SELECT 1 FROM dbo.MASBUDGETDETAILS d
                WHERE d.facilityid = @UserId AND d.MHID = m.MHID
                  AND (d.SHID IS NULL OR d.SHID = 0 OR d.SHID = s.SHID))
WHERE ISNULL(m.IsActive, 'Active') = 'Active'
  AND EXISTS (SELECT 1 FROM dbo.MASBUDGETDETAILS d WHERE d.facilityid = @UserId AND d.MHID = m.MHID)
ORDER BY m.MainHead_Eng, s.SubHead_Eng";

            var heads = new List<FundHeadDto>();
            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(userId > 0 ? userSql : allSql, conn);
                if (userId > 0) cmd.Parameters.AddWithValue("@UserId", userId);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var mhid = Convert.ToInt32(reader["MHID"]);
                    var head = heads.LastOrDefault();
                    if (head == null || head.MHID != mhid)
                    {
                        head = new FundHeadDto { MHID = mhid, MainHead = reader["MainHead_Eng"]?.ToString() ?? string.Empty };
                        heads.Add(head);
                    }
                    if (reader["SHID"] != DBNull.Value)
                    {
                        head.SubHeads.Add(new FundSubHeadDto
                        {
                            SHID = Convert.ToInt32(reader["SHID"]),
                            SubHead = reader["SubHead_Eng"]?.ToString() ?? string.Empty,
                        });
                    }
                }

                return Ok(heads);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading fund heads.", detail = ex.Message });
            }
        }

        /// <summary>Disabled: budget heads are created only by Finance (Main Fund Head Entry).</summary>
        [HttpPost("budget-heads")]
        public IActionResult CreateBudgetHead([FromBody] CreateDmeFacHeadRequest req)
        {
            return StatusCode(403, new { message = "Budget heads are created by Finance only." });
        }

        [HttpGet("facility-indents")]
        public async Task<IActionResult> GetFacilityIndents(
            [FromQuery] int userId,
            [FromQuery] int financialYearId = 0)
        {
            if (userId <= 0)
                return BadRequest(new { message = "userId is required." });

            var list = new List<FacilityIndentRowDto>();
            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                var hasAsColumns = await TableHasColumnsAsync(conn, "mas_indentfacility", "ASLetterNo", "ASDate");
                var asSelect = hasAsColumns
                    ? @"ISNULL(a.ASLetterNo, '') AS ASLetterNo,
       CONVERT(VARCHAR, a.ASDate, 103) AS ASDate,"
                    : @"'' AS ASLetterNo,
       '' AS ASDate,";
                var asGroup = hasAsColumns ? ", a.ASLetterNo, a.ASDate" : "";

                var sql = $@"
SELECT a.indentid, u.user_name, a.USER_ID,
       CONVERT(VARCHAR(10), a.indentdate, 103) AS CONSOLIDATED_DATE,
       SUM(B.dirappqty) AS FINAL_QTY,
       COUNT(DISTINCT b.itemid) AS nosindentQTY,
       CASE WHEN a.STATUS = 'I' THEN 'Incomplete' WHEN a.STATUS = 'C' THEN 'Completed' ELSE '' END AS EStatus,
       CASE WHEN a.path IS NULL THEN 'Not Uploaded' ELSE 'Uploaded' END AS uploadStatus,
       a.financial_year_id,
       {asSelect}
       ISNULL(a.DispatchNo, '') AS DispatchNo,
       CONVERT(VARCHAR, a.DispatchDT, 103) AS dispatchdate
FROM dbo.mas_indentfacility a
LEFT OUTER JOIN dbo.mas_item_indent b ON b.indentid = a.indentid
INNER JOIN dbo.users u ON u.user_id = a.location_id
WHERE a.directorate_id = 12 AND u.user_id = @UserId
  AND (@FinancialYearId = 0 OR a.financial_year_id = @FinancialYearId)
GROUP BY a.indentid, a.USER_ID, u.user_name, a.FINANCIAL_YEAR_ID, a.STATUS, a.indentdate,
         a.path, a.DispatchNo, a.DispatchDT{asGroup}
ORDER BY a.indentdate DESC";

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
                        AsLetterNo = reader["ASLetterNo"]?.ToString() ?? string.Empty,
                        AsDate = reader["ASDate"]?.ToString() ?? string.Empty,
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
        public async Task<IActionResult> CreateFacilityIndent([FromBody] CreateFacilityIndentRequest req)
        {
            if (req.UserId <= 0)
                return BadRequest(new { message = "userId is required." });
            if (req.MHID <= 0 || req.FinancialYearId <= 0)
                return BadRequest(new { message = "Fund Head and Financial Year are required." });
            if (string.IsNullOrWhiteSpace(req.IndentDate) || string.IsNullOrWhiteSpace(req.AsDate))
                return BadRequest(new { message = "Indent Date and AS Date are required." });

            if (!TryParseLegacyDate(req.IndentDate, out var indentDt))
                return BadRequest(new { message = "Invalid Indent Date. Use dd/MM/yyyy." });
            if (!TryParseLegacyDate(req.AsDate, out var asDt))
                return BadRequest(new { message = "Invalid AS Date. Use dd/MM/yyyy." });

            if (indentDt.Date > DateTime.Today)
                return BadRequest(new { message = "Indent Date cannot be greater than Today." });

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();

                if (!await TableHasColumnsAsync(conn, "mas_indentfacility", "MHID", "SHID"))
                    return StatusCode(500, new { message = "Database update pending: mas_indentfacility needs MHID and SHID columns (see DME database-documentation)." });

                // Fund head must be an active Finance head; sub head is optional (SHID 0 = none), but if given it must be an active sub head of that head.
                const string headSql = @"
SELECT
    (SELECT COUNT(*) FROM dbo.Mas_MainHead WHERE MHID = @MHID AND ISNULL(IsActive, 'Active') = 'Active') AS MainOk,
    (SELECT COUNT(*) FROM dbo.SubHead WHERE MHID = @MHID AND ISNULL(IsActive, 'Active') = 'Active') AS SubCount,
    (SELECT COUNT(*) FROM dbo.SubHead WHERE MHID = @MHID AND SHID = @SHID AND ISNULL(IsActive, 'Active') = 'Active') AS SubOk";
                await using (var headCmd = new SqlCommand(headSql, conn))
                {
                    headCmd.Parameters.AddWithValue("@MHID", req.MHID);
                    headCmd.Parameters.AddWithValue("@SHID", req.SHID);
                    await using var hr = await headCmd.ExecuteReaderAsync();
                    await hr.ReadAsync();
                    if (Convert.ToInt32(hr["MainOk"]) == 0)
                        return BadRequest(new { message = "Select a valid Fund Head." });
                    if (req.SHID > 0 && Convert.ToInt32(hr["SubCount"]) > 0 && Convert.ToInt32(hr["SubOk"]) == 0)
                        return BadRequest(new { message = "Selected Sub Head is not valid for the selected Fund Head." });
                    if (Convert.ToInt32(hr["SubCount"]) == 0 && req.SHID > 0)
                        return BadRequest(new { message = "Selected Fund Head has no Sub Heads." });
                }

                // Fund head must be allotted by Finance to this DME login.
                const string allotSql = @"
SELECT COUNT(*) FROM dbo.MASBUDGETDETAILS
WHERE facilityid = @UserId AND MHID = @MHID
  AND (@SHID = 0 OR SHID IS NULL OR SHID = 0 OR SHID = @SHID)";
                await using (var allotCmd = new SqlCommand(allotSql, conn))
                {
                    allotCmd.Parameters.AddWithValue("@UserId", req.UserId);
                    allotCmd.Parameters.AddWithValue("@MHID", req.MHID);
                    allotCmd.Parameters.AddWithValue("@SHID", req.SHID);
                    if (Convert.ToInt32(await allotCmd.ExecuteScalarAsync()) == 0)
                        return BadRequest(new { message = "Selected Fund Head is not allotted to your login." });
                }

                var hasAsColumns = await TableHasColumnsAsync(conn, "mas_indentfacility", "ASLetterNo", "ASDate");
                var sql = hasAsColumns
                    ? @"INSERT INTO dbo.mas_indentfacility
    (MHID, SHID, indentdate, location_id, directorate_id, financial_year_id, status, entrydate, user_id, ASLetterNo, ASDate)
VALUES
    (@MHID, @SHID, @IndentDate, @UserId, 12, @FinancialYearId, 'I', GETDATE(), @UserId, @AsLetterNo, @AsDate)"
                    : @"INSERT INTO dbo.mas_indentfacility
    (MHID, SHID, indentdate, location_id, directorate_id, financial_year_id, status, entrydate, user_id)
VALUES
    (@MHID, @SHID, @IndentDate, @UserId, 12, @FinancialYearId, 'I', GETDATE(), @UserId)";

                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@MHID", req.MHID);
                cmd.Parameters.AddWithValue("@SHID", req.SHID > 0 ? req.SHID : DBNull.Value);
                cmd.Parameters.AddWithValue("@IndentDate", indentDt);
                cmd.Parameters.AddWithValue("@UserId", req.UserId);
                cmd.Parameters.AddWithValue("@FinancialYearId", req.FinancialYearId);
                if (hasAsColumns)
                {
                    cmd.Parameters.AddWithValue("@AsLetterNo", req.AsLetterNo.Trim());
                    cmd.Parameters.AddWithValue("@AsDate", asDt);
                }

                await cmd.ExecuteNonQueryAsync();
                return Ok(new { message = "Indent created successfully." });
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error creating indent.", detail = ex.Message });
            }
        }

        /// <summary>DMEFACADDIndent.aspx — indent header by ICID.</summary>
        [HttpGet("facility-indents/{indentId:int}")]
        public async Task<IActionResult> GetFacilityIndentHeader(int indentId, [FromQuery] int userId)
        {
            if (indentId <= 0 || userId <= 0)
                return BadRequest(new { message = "indentId and userId are required." });

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                var (budgetSelect, budgetJoin) = await IndentBudgetNameSqlAsync(conn);
                var hasAsColumns = await TableHasColumnsAsync(conn, "mas_indentfacility", "ASLetterNo", "ASDate");
                var asSelect = hasAsColumns
                    ? @"ISNULL(i.ASLetterNo, '') AS ASLetterNo,
       CONVERT(VARCHAR, i.ASDate, 103) AS ASDate"
                    : @"'' AS ASLetterNo,
       '' AS ASDate";

                var sql = $@"
SELECT i.indentid, i.user_id, u.user_name, i.financial_year_id, f.year,
       CONVERT(VARCHAR, i.indentdate, 103) AS indentdate,
       ISNULL(i.status, 'N') AS status,
       {budgetSelect},
       ISNULL(i.DispatchNo, '') AS DispatchNo,
       {asSelect}
FROM dbo.mas_indentfacility i
LEFT OUTER JOIN dbo.DMEFACHead h ON h.headid = i.BUDGETID{budgetJoin}
INNER JOIN dbo.mas_financial_year f ON f.financial_year_id = i.financial_year_id
INNER JOIN dbo.users u ON u.user_id = i.user_id
WHERE i.indentid = @IndentId AND i.user_id = @UserId AND i.directorate_id = 12";

                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@IndentId", indentId);
                cmd.Parameters.AddWithValue("@UserId", userId);
                await using var reader = await cmd.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                    return NotFound(new { message = "Indent not found." });

                var status = reader["status"]?.ToString() ?? "N";
                var completed = string.Equals(status, "C", StringComparison.OrdinalIgnoreCase);
                return Ok(new FacilityIndentHeaderDto
                {
                    IndentId = Convert.ToInt32(reader["indentid"]),
                    UserId = Convert.ToInt32(reader["user_id"]),
                    McName = reader["user_name"]?.ToString() ?? string.Empty,
                    BudgetName = reader["BudgetName"]?.ToString() ?? string.Empty,
                    IndentDate = reader["indentdate"]?.ToString() ?? string.Empty,
                    FinancialYearId = reader["financial_year_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["financial_year_id"]),
                    Year = reader["year"]?.ToString() ?? string.Empty,
                    Status = status,
                    StatusLabel = completed ? "Completed" : "Incomplete",
                    AsLetterNo = reader["ASLetterNo"]?.ToString() ?? string.Empty,
                    AsDate = reader["ASDate"]?.ToString() ?? string.Empty,
                    DispatchNo = reader["DispatchNo"]?.ToString() ?? string.Empty,
                    IsCompleted = completed,
                });
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading indent header.", detail = ex.Message });
            }
        }

        /// <summary>DMEFACADDIndent.aspx — saved cart lines.</summary>
        [HttpGet("facility-indents/{indentId:int}/items")]
        public async Task<IActionResult> GetFacilityIndentItems(int indentId, [FromQuery] int userId)
        {
            if (indentId <= 0 || userId <= 0)
                return BadRequest(new { message = "indentId and userId are required." });

            const string sql = @"
SELECT l.location_id, l.location_name,
       ISNULL(dbo.Getstock(l.location_id, m.item_id), 0) AS CurrentStock,
       ISNULL(dbo.GetPipeline(l.location_id, m.item_id), 0) AS Pipeline,
       m.item_id, m.item_name AS itemname,
       mii.facility_ind_qty AS indent_quantity,
       ROUND(mii.approxrate, 0) AS estimated_cost,
       CAST(mii.approxrate * mii.facility_ind_qty AS bigint) AS Value,
       m.item_code_as_per_tender, ISNULL(mii.remarks, '') AS remarks,
       CASE WHEN aa.contract_end_date IS NOT NULL THEN aa.contract_end_date ELSE 'RC not Valid' END AS RCstatus,
       mii.indentitemid
FROM dbo.mas_indentfacility mi
INNER JOIN dbo.mas_item_indent mii ON mii.indentid = mi.indentid
INNER JOIN dbo.masitems m ON m.item_id = mii.itemid
INNER JOIN dbo.maslocations l ON l.location_id = mii.location_id
LEFT OUTER JOIN (
    SELECT m2.item_id,
           CASE WHEN c.contract_new_end_date IS NOT NULL
                THEN CONVERT(VARCHAR, c.contract_new_end_date, 103)
                ELSE CONVERT(VARCHAR, ac.contract_end_date, 103) END AS contract_end_date
    FROM dbo.contract_items c
    INNER JOIN dbo.masitems m2 ON m2.item_id = c.item_id
    INNER JOIN dbo.award_of_contract ac ON ac.award_of_contract_id = c.award_of_contract_id
    WHERE GETDATE() BETWEEN ac.contract_date AND ac.contract_end_date
      AND (m2.categoryid = 1 OR m2.categoryid IS NULL)
) aa ON aa.item_id = mii.itemid
WHERE mi.indentid = @IndentId AND mi.user_id = @UserId AND mi.directorate_id = 12
ORDER BY m.item_name, l.location_name";

            var list = new List<FacilityIndentItemRowDto>();
            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@IndentId", indentId);
                cmd.Parameters.AddWithValue("@UserId", userId);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    list.Add(new FacilityIndentItemRowDto
                    {
                        IndentItemId = Convert.ToInt32(reader["indentitemid"]),
                        LocationId = Convert.ToInt32(reader["location_id"]),
                        LocationName = reader["location_name"]?.ToString() ?? string.Empty,
                        ItemId = Convert.ToInt32(reader["item_id"]),
                        ItemCode = reader["item_code_as_per_tender"]?.ToString() ?? string.Empty,
                        ItemName = reader["itemname"]?.ToString() ?? string.Empty,
                        EstimatedCost = reader["estimated_cost"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["estimated_cost"]),
                        IndentQuantity = reader["indent_quantity"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["indent_quantity"]),
                        Value = reader["Value"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["Value"]),
                        CurrentStock = reader["CurrentStock"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["CurrentStock"]),
                        Pipeline = reader["Pipeline"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["Pipeline"]),
                        Remarks = reader["remarks"]?.ToString() ?? string.Empty,
                        RcStatus = reader["RCstatus"]?.ToString() ?? string.Empty,
                    });
                }

                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading indent items.", detail = ex.Message });
            }
        }

        /// <summary>DMEFACADDIndent.aspx — EEL equipment dropdown.</summary>
        [HttpGet("facility-indent-equipment")]
        public async Task<IActionResult> GetFacilityIndentEquipment([FromQuery] int itemId = 0)
        {
            var list = new List<FacilityIndentEquipmentDto>();
            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();

                // Legacy uses CME_EEL; some EMIS DBs only have iseel.
                var hasCmeEel = await TableHasColumnsAsync(conn, "masitems", "CME_EEL");
                var hasIseel = await TableHasColumnsAsync(conn, "masitems", "iseel");
                var eelFilter = hasCmeEel
                    ? "ISNULL(m.CME_EEL, 'N') = 'Y'"
                    : hasIseel
                        ? "ISNULL(m.iseel, 'N') = 'Y'"
                        : "1 = 1";

                var priceEelFilter = hasIseel
                    ? "AND ISNULL(m2.iseel, 'N') = 'Y'"
                    : hasCmeEel
                        ? "AND ISNULL(m2.CME_EEL, 'N') = 'Y'"
                        : "";

                // Same category as "CME EEL - Specifications Upload" (shared resolver: maseqpcat A/B/C via
                // masitems.eqpcatid, else mascategory). LEFT JOIN so items without a category still list.
                var cat = await ReportSpecificationSchemaResolver.ResolveAsync(conn);
                var categorySelect = cat.HasCategoryTable ? $"ISNULL(cat.{cat.CategoryNameColumn}, '')" : "''";
                var categoryJoin = cat.HasCategoryTable
                    ? $"LEFT JOIN dbo.{cat.CategoryTable} cat ON cat.{cat.CategoryIdColumn} = m.{cat.ItemCategoryFkColumn}"
                    : string.Empty;

                var sql = $@"
SELECT m.item_id, m.item_code_as_per_tender AS item_code, m.item_name AS item_name,
       {categorySelect} AS category_name,
       RTRIM(LTRIM(m.item_name)) + '(' + RTRIM(LTRIM(ISNULL(m.item_code_as_per_tender, ''))) + ')' AS item_nameE,
       ISNULL((
           SELECT TOP 1 c.single_unit_price
           FROM dbo.contract_items c
           INNER JOIN dbo.award_of_contract ac ON ac.award_of_contract_id = c.award_of_contract_id
           INNER JOIN dbo.masitems m2 ON m2.item_id = c.item_id
           WHERE c.item_id = m.item_id
             AND GETDATE() BETWEEN ac.contract_date AND ac.contract_end_date
             {priceEelFilter}
           ORDER BY ac.contract_end_date DESC
       ), 0) AS approxrate
FROM dbo.masitems m
{categoryJoin}
WHERE {eelFilter}
  AND (@ItemId = 0 OR m.item_id = @ItemId)
ORDER BY m.item_name";

                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@ItemId", itemId);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    list.Add(new FacilityIndentEquipmentDto
                    {
                        ItemId = Convert.ToInt32(reader["item_id"]),
                        ItemCode = reader["item_code"]?.ToString() ?? string.Empty,
                        ItemName = reader["item_name"]?.ToString() ?? string.Empty,
                        ItemNameDisplay = reader["item_nameE"]?.ToString() ?? string.Empty,
                        ApproxRate = reader["approxrate"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["approxrate"]),
                        CategoryName = reader["category_name"]?.ToString()?.Trim() ?? string.Empty,
                    });
                }

                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading equipment list.", detail = ex.Message });
            }
        }

        /// <summary>DMEFACADDIndent.aspx — department rows for selected equipment.</summary>
        [HttpGet("facility-indents/{indentId:int}/departments")]
        public async Task<IActionResult> GetFacilityIndentDepartments(
            int indentId,
            [FromQuery] int userId,
            [FromQuery] int itemId)
        {
            if (indentId <= 0 || userId <= 0 || itemId <= 0)
                return BadRequest(new { message = "indentId, userId and itemId are required." });

            const string priceSql = @"
SELECT TOP 1 c.single_unit_price
FROM dbo.contract_items c
INNER JOIN dbo.award_of_contract ac ON ac.award_of_contract_id = c.award_of_contract_id
INNER JOIN dbo.masitems m ON m.item_id = c.item_id
WHERE c.item_id = @ItemId
  AND GETDATE() BETWEEN ac.contract_date AND ac.contract_end_date
  AND ISNULL(m.iseel, 'N') = 'Y'
ORDER BY ac.contract_end_date DESC";

            const string sql = @"
SELECT l.location_name AS LOCATION_NAME, l.location_id AS LOCATION_ID,
       ISNULL(st.stkQTY, 0) AS CurrentStock,
       ISNULL(pip.pipelineQTY, 0) AS Pipeline,
       ISNULL(b.facility_ind_qty, 0) AS INDENT_QUANTITY
FROM dbo.maslocations l
LEFT OUTER JOIN (
    SELECT pi.consignee_id, SUM(r.receipt_qty) AS stkQTY
    FROM dbo.po_items pi
    INNER JOIN dbo.receipts r ON r.po_id = pi.po_id AND r.location_id = pi.consignee_id
    INNER JOIN dbo.purchase_order p ON p.po_id = pi.po_id
    WHERE p.directorate_id = 12 AND r.status = 'C' AND pi.item_id = @ItemId
    GROUP BY pi.consignee_id
) st ON st.consignee_id = l.location_id
LEFT OUTER JOIN (
    SELECT pi.consignee_id, SUM(pi.quantity) - ISNULL(pip.rqty, 0) AS pipelineQTY
    FROM dbo.po_items pi
    LEFT OUTER JOIN (
        SELECT r.location_id, SUM(r.receipt_qty) AS rqty
        FROM dbo.receipts r
        INNER JOIN dbo.purchase_order p ON p.po_id = r.po_id
        INNER JOIN dbo.po_items pi2 ON pi2.po_id = p.po_id AND pi2.consignee_id = r.location_id
        WHERE p.directorate_id = 12 AND r.status = 'C' AND pi2.item_id = @ItemId AND pi2.directorate_id = 12
        GROUP BY r.location_id
    ) pip ON pip.location_id = pi.consignee_id
    WHERE pi.directorate_id = 12 AND pi.item_id = @ItemId
    GROUP BY pi.consignee_id, pip.rqty
) pip ON pip.consignee_id = l.location_id
INNER JOIN dbo.mas_indentfacility mi ON mi.user_id = l.user_id
LEFT OUTER JOIN dbo.mas_item_indent b
  ON b.location_id = l.location_id AND b.itemid = @ItemId AND b.indentid = @IndentId
WHERE mi.indentid = @IndentId
  AND mi.user_id = @UserId
  AND l.Isactive IS NULL
  AND l.user_id = @UserId
ORDER BY l.location_name";

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();

                decimal approxRate = 0;
                await using (var priceCmd = new SqlCommand(priceSql, conn))
                {
                    priceCmd.Parameters.AddWithValue("@ItemId", itemId);
                    var priceObj = await priceCmd.ExecuteScalarAsync();
                    if (priceObj != null && priceObj != DBNull.Value)
                        approxRate = Convert.ToDecimal(priceObj);
                }

                var list = new List<FacilityIndentDeptRowDto>();
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@IndentId", indentId);
                cmd.Parameters.AddWithValue("@UserId", userId);
                cmd.Parameters.AddWithValue("@ItemId", itemId);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    list.Add(new FacilityIndentDeptRowDto
                    {
                        LocationId = Convert.ToInt32(reader["LOCATION_ID"]),
                        LocationName = reader["LOCATION_NAME"]?.ToString() ?? string.Empty,
                        CurrentStock = reader["CurrentStock"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["CurrentStock"]),
                        Pipeline = reader["Pipeline"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["Pipeline"]),
                        ExistingIndentQty = reader["INDENT_QUANTITY"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["INDENT_QUANTITY"]),
                        ApproxRate = approxRate,
                    });
                }

                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading departments.", detail = ex.Message });
            }
        }

        /// <summary>DMEFACADDIndent.aspx — add indent line.</summary>
        [HttpPost("facility-indents/{indentId:int}/items")]
        public async Task<IActionResult> AddFacilityIndentItem(int indentId, [FromBody] AddFacilityIndentItemRequest req)
        {
            if (indentId <= 0 || req.UserId <= 0 || req.ItemId <= 0 || req.LocationId <= 0)
                return BadRequest(new { message = "indentId, userId, itemId and locationId are required." });
            if (req.FacilityIndQty <= 0)
                return BadRequest(new { message = "Indent qty should be greater than zero." });
            // Approx rate is optional; blank is saved as 0.
            if (req.ApproxRate < 0)
                return BadRequest(new { message = "Approx rate cannot be negative." });

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();

                const string headerSql = @"
SELECT ISNULL(status, 'N') AS status
FROM dbo.mas_indentfacility
WHERE indentid = @IndentId AND user_id = @UserId AND directorate_id = 12";
                await using (var headerCmd = new SqlCommand(headerSql, conn))
                {
                    headerCmd.Parameters.AddWithValue("@IndentId", indentId);
                    headerCmd.Parameters.AddWithValue("@UserId", req.UserId);
                    var statusObj = await headerCmd.ExecuteScalarAsync();
                    if (statusObj == null || statusObj == DBNull.Value)
                        return NotFound(new { message = "Indent not found." });
                    if (string.Equals(Convert.ToString(statusObj), "C", StringComparison.OrdinalIgnoreCase))
                        return BadRequest(new { message = "Indent is completed. New items cannot be added." });
                }

                const string dupSql = @"
SELECT COUNT(1) FROM dbo.mas_item_indent
WHERE indentid = @IndentId AND itemid = @ItemId AND location_id = @LocationId";
                await using (var dupCmd = new SqlCommand(dupSql, conn))
                {
                    dupCmd.Parameters.AddWithValue("@IndentId", indentId);
                    dupCmd.Parameters.AddWithValue("@ItemId", req.ItemId);
                    dupCmd.Parameters.AddWithValue("@LocationId", req.LocationId);
                    var count = Convert.ToInt32(await dupCmd.ExecuteScalarAsync());
                    if (count > 0)
                        return BadRequest(new { message = "Indent already placed for this item for same department." });
                }

                var approxIndVal = req.ApproxRate * req.FacilityIndQty;
                const string insertSql = @"
INSERT INTO dbo.mas_item_indent
    (location_id, remarks, status, indentid, facility_ind_qty, facilityentrydt, itemid, approxrate, approxindval)
VALUES
    (@LocationId, @Remarks, 'I', @IndentId, @Qty, GETDATE(), @ItemId, @ApproxRate, @ApproxIndVal)";
                await using var insertCmd = new SqlCommand(insertSql, conn);
                insertCmd.Parameters.AddWithValue("@LocationId", req.LocationId);
                insertCmd.Parameters.AddWithValue("@Remarks", (req.Remarks ?? string.Empty).Trim());
                insertCmd.Parameters.AddWithValue("@IndentId", indentId);
                insertCmd.Parameters.AddWithValue("@Qty", req.FacilityIndQty);
                insertCmd.Parameters.AddWithValue("@ItemId", req.ItemId);
                insertCmd.Parameters.AddWithValue("@ApproxRate", req.ApproxRate);
                insertCmd.Parameters.AddWithValue("@ApproxIndVal", approxIndVal);
                await insertCmd.ExecuteNonQueryAsync();

                return Ok(new { message = "Saved successfully for selected department." });
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error saving indent item.", detail = ex.Message });
            }
        }

        /// <summary>DMEFACADDIndent.aspx — delete selected cart lines.</summary>
        [HttpPost("facility-indents/{indentId:int}/items/delete")]
        public async Task<IActionResult> DeleteFacilityIndentItems(int indentId, [FromBody] DeleteFacilityIndentItemsRequest req)
        {
            if (indentId <= 0 || req.UserId <= 0 || req.IndentItemIds == null || req.IndentItemIds.Count == 0)
                return BadRequest(new { message = "indentId, userId and indentItemIds are required." });

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();

                const string headerSql = @"
SELECT ISNULL(status, 'N') AS status
FROM dbo.mas_indentfacility
WHERE indentid = @IndentId AND user_id = @UserId AND directorate_id = 12";
                await using (var headerCmd = new SqlCommand(headerSql, conn))
                {
                    headerCmd.Parameters.AddWithValue("@IndentId", indentId);
                    headerCmd.Parameters.AddWithValue("@UserId", req.UserId);
                    var statusObj = await headerCmd.ExecuteScalarAsync();
                    if (statusObj == null || statusObj == DBNull.Value)
                        return NotFound(new { message = "Indent not found." });
                    if (string.Equals(Convert.ToString(statusObj), "C", StringComparison.OrdinalIgnoreCase))
                        return BadRequest(new { message = "Indent is completed. Delete not allowed." });
                }

                var ids = req.IndentItemIds.Where(id => id > 0).Distinct().ToList();
                if (ids.Count == 0)
                    return BadRequest(new { message = "No valid indent item ids." });

                var paramNames = ids.Select((_, i) => $"@Id{i}").ToList();
                var deleteSql = $@"
DELETE FROM dbo.mas_item_indent
WHERE indentid = @IndentId
  AND indentitemid IN ({string.Join(", ", paramNames)})
  AND location_id IN (
      SELECT location_id FROM dbo.maslocations WHERE user_id = @UserId
  )";
                await using var deleteCmd = new SqlCommand(deleteSql, conn);
                deleteCmd.Parameters.AddWithValue("@IndentId", indentId);
                deleteCmd.Parameters.AddWithValue("@UserId", req.UserId);
                for (var i = 0; i < ids.Count; i++)
                    deleteCmd.Parameters.AddWithValue(paramNames[i], ids[i]);

                var affected = await deleteCmd.ExecuteNonQueryAsync();
                return Ok(new { message = $"{affected} item(s) deleted." });
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error deleting indent items.", detail = ex.Message });
            }
        }

        /// <summary>ConsolidatedIndentDME_MC.aspx — download AI letter PDF (path/filename on mas_indentfacility).</summary>
        [HttpGet("facility-indents/{indentId:int}/download")]
        public async Task<IActionResult> DownloadFacilityIndentFile(int indentId, [FromQuery] int userId)
        {
            if (indentId <= 0 || userId <= 0)
                return BadRequest(new { message = "indentId and userId are required." });

            const string sql = @"
SELECT ISNULL(path, '') AS path, ISNULL(filename, '') AS filename
FROM dbo.mas_indentfacility
WHERE indentid = @IndentId AND user_id = @UserId AND directorate_id = 12";

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@IndentId", indentId);
                cmd.Parameters.AddWithValue("@UserId", userId);
                await using var reader = await cmd.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                    return NotFound(new { message = "Indent not found." });

                var dbPath = reader["path"]?.ToString()?.Trim() ?? string.Empty;
                var fileName = reader["filename"]?.ToString()?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(dbPath) && string.IsNullOrWhiteSpace(fileName))
                    return NotFound(new { message = "File not uploaded for this indent." });

                var physicalPath = ResolveIndentPhysicalPath(dbPath, fileName);
                if (physicalPath == null || !System.IO.File.Exists(physicalPath))
                    return NotFound(new { message = "File not found on disk." });

                var downloadName = !string.IsNullOrWhiteSpace(fileName)
                    ? Path.GetFileName(fileName)
                    : Path.GetFileName(physicalPath);
                if (string.IsNullOrWhiteSpace(downloadName))
                    downloadName = $"indent_{indentId}.pdf";
                if (!downloadName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                    downloadName += ".pdf";

                return PhysicalFile(physicalPath, "application/pdf", downloadName);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error downloading indent file.", detail = ex.Message });
            }
        }

        /// <summary>DMEFACADDIndent.aspx FillOTPDetails — store officer mobile/email for finalize modal.</summary>
        [HttpGet("facility-indents/{indentId:int}/otp-contact")]
        public async Task<IActionResult> GetFacilityIndentOtpContact(int indentId, [FromQuery] int userId)
        {
            if (indentId <= 0 || userId <= 0)
                return BadRequest(new { message = "indentId and userId are required." });

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();

                if (!await FacilityIndentBelongsToUserAsync(conn, indentId, userId))
                    return NotFound(new { message = "Indent not found." });

                const string sql = @"
SELECT ISNULL(storeOfficerMob, '') AS storeOfficerMob,
       ISNULL(emailID, '') AS emailID,
       ISNULL(user_name, '') AS user_name
FROM dbo.users WHERE user_id = @UserId";

                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@UserId", userId);
                await using var reader = await cmd.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                    return NotFound(new { message = "User not found." });

                return Ok(new FacilityIndentOtpContactDto
                {
                    Mobile = reader["storeOfficerMob"]?.ToString()?.Trim() ?? string.Empty,
                    Email = reader["emailID"]?.ToString()?.Trim() ?? string.Empty,
                    FacilityName = reader["user_name"]?.ToString()?.Trim() ?? string.Empty,
                });
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading OTP contact.", detail = ex.Message });
            }
        }

        /// <summary>DMEFACADDIndent.aspx lnkSentOtp — store OTP on users.pwdChangeOTP + smslog.</summary>
        [HttpPost("facility-indents/{indentId:int}/send-otp")]
        public async Task<IActionResult> SendFacilityIndentOtp(int indentId, [FromBody] FacilityIndentSendOtpRequest req)
        {
            if (indentId <= 0 || req == null || req.UserId <= 0)
                return BadRequest(new { message = "indentId and userId are required." });

            var mobile = (req.Mobile ?? string.Empty).Trim();
            var email = (req.Email ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(mobile))
                return BadRequest(new { message = "Please Provide Mobile Number." });
            if (string.IsNullOrWhiteSpace(email))
                return BadRequest(new { message = "Please Provide Email Id." });

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();

                var status = await GetFacilityIndentStatusAsync(conn, indentId, req.UserId);
                if (status == null)
                    return NotFound(new { message = "Indent not found." });
                if (string.Equals(status, "C", StringComparison.OrdinalIgnoreCase))
                    return BadRequest(new { message = "Indent is Complete , Now No updation is allowed." });

                var itemCount = await CountFacilityIndentItemsAsync(conn, indentId);
                if (itemCount <= 0)
                    return BadRequest(new { message = "Please Enter Indent First" });

                var otp = Random.Shared.Next(1000, 9999).ToString();

                await using (var updateCmd = new SqlCommand(
                    "UPDATE dbo.users SET pwdChangeOTP = @Otp WHERE user_id = @UserId", conn))
                {
                    updateCmd.Parameters.AddWithValue("@Otp", otp);
                    updateCmd.Parameters.AddWithValue("@UserId", req.UserId);
                    if (await updateCmd.ExecuteNonQueryAsync() == 0)
                        return NotFound(new { message = "User not found." });
                }

                try
                {
                    var sms = _otpSms.BuildMessage(otp);
                    await using var logCmd = new SqlCommand(
                        @"INSERT INTO dbo.smslog(mobno, sms, entrydate, module, reason)
                          VALUES(@Mob, @Sms, GETDATE(), 'FAC', 'New Indent')", conn);
                    logCmd.Parameters.AddWithValue("@Mob", mobile);
                    logCmd.Parameters.AddWithValue("@Sms", sms);
                    await logCmd.ExecuteNonQueryAsync();
                }
                catch
                {
                    // smslog schema may differ; OTP is already on users.
                }

                var templateId = _otpSms.Options.Templates?.IndentFinalize
                    ?? "1407163911599431374";
                var (sent, detail) = await _otpSms.TrySendOtpAsync(mobile, otp, templateId);
                if (!sent && _otpSms.Options.Enabled)
                {
                    return StatusCode(502, OtpSmsService.FailureBody(detail));
                }

                var mobileMask = mobile.Length >= 4 ? "xxxxxx" + mobile[^4..] : mobile;
                return Ok(new
                {
                    message = $"OTP is sent to Your Mobile Number ({mobileMask}) / Email.",
                });
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Failed to send OTP.", detail = ex.Message });
            }
        }

        /// <summary>
        /// DMEFACADDIndent.aspx btnYes — verify OTP, save letter+spec PDFs, set Status=C + dispatch fields.
        /// </summary>
        [HttpPost("facility-indents/{indentId:int}/finalize")]
        [RequestSizeLimit(8_000_000)]
        public async Task<IActionResult> FinalizeFacilityIndent(int indentId)
        {
            if (indentId <= 0)
                return BadRequest(new { message = "indentId is required." });

            if (!int.TryParse(Request.Form["userId"], out var userId) || userId <= 0)
                return BadRequest(new { message = "userId is required." });

            var otp = (Request.Form["otp"].ToString() ?? string.Empty).Trim();
            var dispatchNo = (Request.Form["dispatchNo"].ToString() ?? string.Empty).Trim();
            var dispatchDateRaw = (Request.Form["dispatchDate"].ToString() ?? string.Empty).Trim();
            var letter = Request.Form.Files.GetFile("letter") ?? Request.Form.Files.GetFile("Letter");
            var spec = Request.Form.Files.GetFile("spec") ?? Request.Form.Files.GetFile("Spec");

            // TEMPORARY OTP bypass (OtpSms__SkipAfterLoginOtp) — see documentation/dme-ems-migration/otp-bypass.md.
            var skipOtp = _otpSms.Options.SkipAfterLoginOtp;
            if (!skipOtp && string.IsNullOrWhiteSpace(otp))
                return BadRequest(new { message = "Please Submit 4 digit OTP sent on your mobile/email " });
            if (string.IsNullOrWhiteSpace(dispatchNo))
                return BadRequest(new { message = "Please enter Dispatch No." });
            if (string.IsNullOrWhiteSpace(dispatchDateRaw))
                return BadRequest(new { message = "Please enter Dispatch Date." });

            if (!DateTime.TryParseExact(
                    dispatchDateRaw,
                    new[] { "dd/MM/yyyy", "d/M/yyyy", "yyyy-MM-dd" },
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var dispatchDate))
            {
                return BadRequest(new { message = "Dispatch Date must be dd/MM/yyyy." });
            }

            if (letter == null || letter.Length == 0)
                return BadRequest(new { message = "Please Select Document to Upload." });
            // Specification PDF is optional; covering letter is mandatory.
            if (spec != null && spec.Length == 0)
                spec = null;

            static bool IsPdf(IFormFile f) =>
                Path.GetExtension(f.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase);

            if (!IsPdf(letter) || (spec != null && !IsPdf(spec)))
                return BadRequest(new { message = "Please upload pdf file only" });
            if (letter.Length > 2_000_000)
                return BadRequest(new { message = "You can't upload file more then 2 mb." });
            if (spec != null && spec.Length > 5_000_000)
                return BadRequest(new { message = "You can't upload file more then 5 mb." });

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();

                var status = await GetFacilityIndentStatusAsync(conn, indentId, userId);
                if (status == null)
                    return NotFound(new { message = "Indent not found." });
                if (string.Equals(status, "C", StringComparison.OrdinalIgnoreCase))
                    return BadRequest(new { message = "Indent is Complete , Now No updation is allowed." });

                var itemCount = await CountFacilityIndentItemsAsync(conn, indentId);
                if (itemCount <= 0)
                    return BadRequest(new { message = "Please Enter Indent First" });

                string storedOtp;
                await using (var otpCmd = new SqlCommand(
                    "SELECT ISNULL(CAST(pwdChangeOTP AS VARCHAR(20)), '') AS otp FROM dbo.users WHERE user_id = @UserId",
                    conn))
                {
                    otpCmd.Parameters.AddWithValue("@UserId", userId);
                    storedOtp = (await otpCmd.ExecuteScalarAsync())?.ToString()?.Trim() ?? string.Empty;
                }

                if (!skipOtp)
                {
                    if (string.IsNullOrWhiteSpace(storedOtp))
                        return BadRequest(new { message = "Please click to send OTP first" });
                    if (!string.Equals(storedOtp, otp, StringComparison.Ordinal))
                        return BadRequest(new { message = "The OTP Entered is incorrect." });
                }

                Directory.CreateDirectory(_indentUploadsRoot);
                var stamp = $"ID{DateTime.Now.Day}{DateTime.Now.Month}{DateTime.Now:yy}_{indentId}";
                var letterName = $"{stamp}_indentDoc.pdf";
                string? specName = $"{stamp}_indentSpex.pdf";
                var letterPhysical = Path.Combine(_indentUploadsRoot, letterName);
                var specPhysical = Path.Combine(_indentUploadsRoot, specName);
                var letterDbPath = $"~/Uploads/{letterName}";
                string? specDbPath = $"~/Uploads/{specName}";
                if (spec == null)
                {
                    specName = null;
                    specDbPath = null;
                }

                await using (var letterStream = System.IO.File.Create(letterPhysical))
                    await letter.CopyToAsync(letterStream);
                if (spec != null)
                {
                    await using var specStream = System.IO.File.Create(specPhysical);
                    await spec.CopyToAsync(specStream);
                }

                const string updateSql = @"
UPDATE dbo.mas_indentfacility
SET pathSpex = COALESCE(@PathSpex, pathSpex),
    filenameSpex = COALESCE(@FileSpex, filenameSpex),
    path = @Path,
    filename = @FileName,
    Status = 'C',
    DispatchNo = @DispatchNo,
    DispatchDT = @DispatchDT,
    DispatchEntryDT = GETDATE()
WHERE indentid = @IndentId AND user_id = @UserId AND directorate_id = 12";

                await using (var updateCmd = new SqlCommand(updateSql, conn))
                {
                    updateCmd.Parameters.AddWithValue("@PathSpex", (object?)specDbPath ?? DBNull.Value);
                    updateCmd.Parameters.AddWithValue("@FileSpex", (object?)specName ?? DBNull.Value);
                    updateCmd.Parameters.AddWithValue("@Path", letterDbPath);
                    updateCmd.Parameters.AddWithValue("@FileName", letterName);
                    updateCmd.Parameters.AddWithValue("@DispatchNo", dispatchNo);
                    updateCmd.Parameters.AddWithValue("@DispatchDT", dispatchDate);
                    updateCmd.Parameters.AddWithValue("@IndentId", indentId);
                    updateCmd.Parameters.AddWithValue("@UserId", userId);
                    if (await updateCmd.ExecuteNonQueryAsync() == 0)
                        return NotFound(new { message = "Indent not found." });
                }

                try
                {
                    await using var clearOtp = new SqlCommand(
                        "UPDATE dbo.users SET pwdChangeOTP = NULL WHERE user_id = @UserId", conn);
                    clearOtp.Parameters.AddWithValue("@UserId", userId);
                    await clearOtp.ExecuteNonQueryAsync();
                }
                catch
                {
                    // optional clear
                }

                return Ok(new { message = "Uploaded Successfully." });
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Failed to Upload ,Please Retry", detail = ex.Message });
            }
            catch (IOException ex)
            {
                return StatusCode(500, new { message = "Somthing Wrong in Uploading", detail = ex.Message });
            }
        }

        /// <summary>ChangePasswordForcefully.aspx setfields — store officer mobile/email/name.</summary>
        [HttpGet("change-password/contact")]
        public async Task<IActionResult> GetChangePasswordContact([FromQuery] int userId)
        {
            if (userId <= 0)
                return BadRequest(new { message = "Invalid user id." });

            const string sql = @"
SELECT user_id, user_name,
       ISNULL(emailID, '') AS emailID,
       ISNULL(storeOfficerMob, '') AS storeOfficerMob
FROM dbo.users WHERE user_id = @UserId";

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@UserId", userId);
                await using var reader = await cmd.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                    return NotFound(new { message = "User not found." });

                return Ok(new ChangePasswordContactDto
                {
                    UserId = userId,
                    UserName = reader["user_name"]?.ToString()?.Trim() ?? string.Empty,
                    Email = reader["emailID"]?.ToString()?.Trim() ?? string.Empty,
                    Mobile = reader["storeOfficerMob"]?.ToString()?.Trim() ?? string.Empty,
                });
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading user contact.", detail = ex.Message });
            }
        }

        /// <summary>ChangePasswordForcefully.aspx lnkBtnSendOTP — store OTP + send SMS/email.</summary>
        [HttpPost("change-password/send-otp")]
        public async Task<IActionResult> SendChangePasswordOtp([FromBody] ChangePasswordSendOtpRequest req)
        {
            if (req == null || req.UserId <= 0)
                return BadRequest(new { message = "userId is required." });

            var mobile = (req.Mobile ?? string.Empty).Trim();
            var email = (req.Email ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(mobile))
                return BadRequest(new { message = "Please Provide Mobile Number." });
            if (string.IsNullOrWhiteSpace(email))
                return BadRequest(new { message = "Please Provide Email Id." });

            try
            {
                var otp = Random.Shared.Next(1000, 9999).ToString();

                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();

                await using (var updateCmd = new SqlCommand(
                    "UPDATE dbo.users SET pwdChangeOTP = @Otp, emailID = @Email, storeOfficerMob = @Mobile WHERE user_id = @UserId", conn))
                {
                    updateCmd.Parameters.AddWithValue("@Otp", otp);
                    updateCmd.Parameters.AddWithValue("@Email", email);
                    updateCmd.Parameters.AddWithValue("@Mobile", mobile);
                    updateCmd.Parameters.AddWithValue("@UserId", req.UserId);
                    if (await updateCmd.ExecuteNonQueryAsync() == 0)
                        return NotFound(new { message = "User not found." });
                }

                var smsContent = _otpSms.BuildMessage(otp);
                var templateId = _otpSms.Options.Templates?.SupplierAuth ?? "1407163911599431374";
                var (sent, detail) = await _otpSms.TrySendOtpAsync(mobile, otp, templateId);
                if (!sent && _otpSms.Options.Enabled)
                {
                    return StatusCode(502, OtpSmsService.FailureBody(detail));
                }

                return Ok(new { message = "OTP is sent to Your Mobile Number." });
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Failed to send OTP.", detail = ex.Message });
            }
        }

        /// <summary>ChangePasswordForcefully.aspx btnChange — verify OTP and update password.</summary>
        [HttpPost("change-password/update")]
        public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest req)
        {
            if (req == null || req.UserId <= 0)
                return BadRequest(new { message = "Invalid user." });

            var otp = (req.OTP ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(otp))
                return BadRequest(new { message = "Please Provide OTP." });

            var newPassword = req.NewPassword ?? string.Empty;
            if (string.IsNullOrWhiteSpace(newPassword) || newPassword != (req.ConfirmPassword ?? string.Empty))
                return BadRequest(new { message = "Password confirmation does not match." });

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();

                string storedOtp;
                await using (var otpCmd = new SqlCommand(
                    "SELECT ISNULL(CAST(pwdChangeOTP AS VARCHAR(20)), '') FROM dbo.users WHERE user_id = @UserId", conn))
                {
                    otpCmd.Parameters.AddWithValue("@UserId", req.UserId);
                    storedOtp = (await otpCmd.ExecuteScalarAsync())?.ToString()?.Trim() ?? string.Empty;
                }

                if (string.IsNullOrWhiteSpace(storedOtp))
                    return BadRequest(new { message = "Please Send the OTP first." });
                if (!string.Equals(storedOtp, otp, StringComparison.Ordinal))
                    return BadRequest(new { message = "The OTP you entered is invalid. Please enter the correct OTP." });

                var storedPassword = SaltedHash.CreateStored(newPassword);
                await using (var updateCmd = new SqlCommand(
                    @"UPDATE dbo.users
                      SET password = @Password, passcommon = @Password, flagPwdChange = 'Y', lastPwdChangeDate = GETDATE()
                      WHERE user_id = @UserId", conn))
                {
                    updateCmd.Parameters.AddWithValue("@Password", storedPassword);
                    updateCmd.Parameters.AddWithValue("@UserId", req.UserId);
                    if (await updateCmd.ExecuteNonQueryAsync() == 0)
                        return NotFound(new { message = "User not found." });
                }

                var reason = string.IsNullOrWhiteSpace(req.Reason) ? "Password Change By User After Login" : req.Reason.Trim();
                try
                {
                    await using var logCmd = new SqlCommand(
                        @"INSERT INTO dbo.smslog(mobno, sms, entrydate, module, reason)
                          VALUES(@Mob, @Sms, GETDATE(), 'FAC', @Reason)", conn);
                    logCmd.Parameters.AddWithValue("@Mob", (req.Mobile ?? string.Empty).Trim());
                    logCmd.Parameters.AddWithValue("@Sms", $"Password changed for user {req.UserId}.");
                    logCmd.Parameters.AddWithValue("@Reason", reason);
                    await logCmd.ExecuteNonQueryAsync();
                }
                catch
                {
                    // smslog schema may differ; password already updated.
                }

                return Ok(new { message = "Your password has been successfully changed. Please login with new password." });
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Password not saved.", detail = ex.Message });
            }
        }

        private static async Task<bool> FacilityIndentBelongsToUserAsync(SqlConnection conn, int indentId, int userId)
        {
            const string sql = @"
SELECT 1 FROM dbo.mas_indentfacility
WHERE indentid = @IndentId AND user_id = @UserId AND directorate_id = 12";
            await using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@IndentId", indentId);
            cmd.Parameters.AddWithValue("@UserId", userId);
            var result = await cmd.ExecuteScalarAsync();
            return result != null && result != DBNull.Value;
        }

        private static async Task<string?> GetFacilityIndentStatusAsync(SqlConnection conn, int indentId, int userId)
        {
            const string sql = @"
SELECT ISNULL(status, 'N') FROM dbo.mas_indentfacility
WHERE indentid = @IndentId AND user_id = @UserId AND directorate_id = 12";
            await using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@IndentId", indentId);
            cmd.Parameters.AddWithValue("@UserId", userId);
            var result = await cmd.ExecuteScalarAsync();
            return result == null || result == DBNull.Value ? null : result.ToString();
        }

        private static async Task<int> CountFacilityIndentItemsAsync(SqlConnection conn, int indentId)
        {
            const string sql = "SELECT COUNT(1) FROM dbo.mas_item_indent WHERE indentid = @IndentId";
            await using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@IndentId", indentId);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync());
        }

        /// <summary>Indent_ReportDME_MCwise.aspx — annual indent report by ICID.</summary>
        [HttpGet("facility-indents/{indentId:int}/report")]
        public async Task<IActionResult> GetFacilityIndentReport(int indentId, [FromQuery] int userId)
        {
            if (indentId <= 0 || userId <= 0)
                return BadRequest(new { message = "indentId and userId are required." });

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();

                var (budgetSelect, budgetJoin) = await IndentBudgetNameSqlAsync(conn);
                var hasAsColumns = await TableHasColumnsAsync(conn, "mas_indentfacility", "ASLetterNo", "ASDate");
                var asSelect = hasAsColumns
                    ? @"ISNULL(i.ASLetterNo, '') AS ASLetterNo,
       CONVERT(VARCHAR, i.ASDate, 103) AS ASDate"
                    : @"'' AS ASLetterNo,
       '' AS ASDate";

                var headerSql = $@"
SELECT i.indentid, i.user_id, u.user_name, i.financial_year_id, f.year,
       CONVERT(VARCHAR, i.indentdate, 103) AS indentdate,
       ISNULL(i.status, 'N') AS status,
       {budgetSelect},
       ISNULL(i.DispatchNo, '') AS DispatchNo,
       {asSelect}
FROM dbo.mas_indentfacility i
LEFT OUTER JOIN dbo.DMEFACHead h ON h.headid = i.BUDGETID{budgetJoin}
INNER JOIN dbo.mas_financial_year f ON f.financial_year_id = i.financial_year_id
INNER JOIN dbo.users u ON u.user_id = i.user_id
WHERE i.indentid = @IndentId AND i.user_id = @UserId AND i.directorate_id = 12";

                FacilityIndentHeaderDto? header = null;
                await using (var headerCmd = new SqlCommand(headerSql, conn))
                {
                    headerCmd.Parameters.AddWithValue("@IndentId", indentId);
                    headerCmd.Parameters.AddWithValue("@UserId", userId);
                    await using var reader = await headerCmd.ExecuteReaderAsync();
                    if (!await reader.ReadAsync())
                        return NotFound(new { message = "Indent not found." });

                    var status = reader["status"]?.ToString() ?? "N";
                    var completed = string.Equals(status, "C", StringComparison.OrdinalIgnoreCase);
                    header = new FacilityIndentHeaderDto
                    {
                        IndentId = Convert.ToInt32(reader["indentid"]),
                        UserId = Convert.ToInt32(reader["user_id"]),
                        McName = reader["user_name"]?.ToString() ?? string.Empty,
                        BudgetName = reader["BudgetName"]?.ToString() ?? string.Empty,
                        IndentDate = reader["indentdate"]?.ToString() ?? string.Empty,
                        FinancialYearId = reader["financial_year_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["financial_year_id"]),
                        Year = reader["year"]?.ToString() ?? string.Empty,
                        Status = status,
                        StatusLabel = completed ? "Completed" : "Incomplete",
                        AsLetterNo = reader["ASLetterNo"]?.ToString() ?? string.Empty,
                        AsDate = reader["ASDate"]?.ToString() ?? string.Empty,
                        DispatchNo = reader["DispatchNo"]?.ToString() ?? string.Empty,
                        IsCompleted = completed,
                    };
                }

                // Prefer legacy report query (RC supplier + tender). Fall back if views missing.
                var lines = await TryLoadIndentReportLinesAsync(conn, indentId, rich: true);
                if (lines == null)
                    lines = await TryLoadIndentReportLinesAsync(conn, indentId, rich: false) ?? new List<FacilityIndentReportLineDto>();

                return Ok(new FacilityIndentReportDto { Header = header, Lines = lines });
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading indent report.", detail = ex.Message });
            }
        }

        private static async Task<List<FacilityIndentReportLineDto>?> TryLoadIndentReportLinesAsync(
            SqlConnection conn, int indentId, bool rich)
        {
            var sql = rich
                ? @"
SELECT m.item_code_as_per_tender AS eqpcode, m.item_name AS itemname, l.location_name,
       mii.facility_ind_qty AS indent_quantity, mii.approxrate AS estimated_cost,
       CAST(mii.approxrate * mii.facility_ind_qty AS bigint) AS Value,
       ISNULL(mii.remarks, '') AS remarks,
       CASE WHEN aa.contract_end_date IS NOT NULL THEN aa.contract_end_date ELSE 'RC not Valid' END AS RCstatus,
       ISNULL(rc.Supplier, '') AS Supplier,
       ISNULL(CAST(rc.PriceIncGST AS VARCHAR(50)), '') AS PriceIncGST,
       CASE WHEN rc.rcEndDT IS NOT NULL THEN '' ELSE ISNULL(t.tender_no, '') END AS tender_no,
       CASE WHEN rc.rcEndDT IS NOT NULL THEN '' ELSE ISNULL(t.finalstatus, '') END AS finalstatus
FROM dbo.mas_indentfacility mi
INNER JOIN dbo.mas_item_indent mii ON mii.indentid = mi.indentid
INNER JOIN dbo.masitems m ON m.item_id = mii.itemid
INNER JOIN dbo.maslocations l ON l.location_id = mii.location_id
LEFT OUTER JOIN (
    SELECT m2.item_id,
           CASE WHEN c.contract_new_end_date IS NOT NULL
                THEN CONVERT(VARCHAR, c.contract_new_end_date, 103)
                ELSE CONVERT(VARCHAR, ac.contract_end_date, 103) END AS contract_end_date
    FROM dbo.contract_items c
    INNER JOIN dbo.masitems m2 ON m2.item_id = c.item_id
    INNER JOIN dbo.award_of_contract ac ON ac.award_of_contract_id = c.award_of_contract_id
    WHERE GETDATE() BETWEEN ac.contract_date AND ac.contract_end_date
      AND (m2.categoryid = 1 OR m2.categoryid IS NULL)
) aa ON aa.item_id = mii.itemid
LEFT OUTER JOIN (
    SELECT r.item_id, r.Supplier, r.rcStartDT, r.rcEndDT, r.PriceIncGST
    FROM dbo.v_rcvalid r
) rc ON rc.item_id = m.item_id
LEFT OUTER JOIN (
    SELECT ti.item_id, ti.tender_no, ti.finalstatus
    FROM (
        SELECT item_id, MAX(tender_date) AS tenderDT
        FROM dbo.v_Tenderstatus
        GROUP BY item_id
    ) tmax
    INNER JOIN dbo.v_Tenderstatus ti ON ti.item_id = tmax.item_id AND ti.tender_date = tmax.tenderDT
) t ON t.item_id = m.item_id
WHERE mii.indentid = @IndentId
ORDER BY m.item_name, l.location_name"
                : @"
SELECT m.item_code_as_per_tender AS eqpcode, m.item_name AS itemname, l.location_name,
       mii.facility_ind_qty AS indent_quantity, mii.approxrate AS estimated_cost,
       CAST(mii.approxrate * mii.facility_ind_qty AS bigint) AS Value,
       ISNULL(mii.remarks, '') AS remarks,
       CASE WHEN aa.contract_end_date IS NOT NULL THEN aa.contract_end_date ELSE 'RC not Valid' END AS RCstatus,
       '' AS Supplier, '' AS PriceIncGST, '' AS tender_no, '' AS finalstatus
FROM dbo.mas_indentfacility mi
INNER JOIN dbo.mas_item_indent mii ON mii.indentid = mi.indentid
INNER JOIN dbo.masitems m ON m.item_id = mii.itemid
INNER JOIN dbo.maslocations l ON l.location_id = mii.location_id
LEFT OUTER JOIN (
    SELECT m2.item_id,
           CASE WHEN c.contract_new_end_date IS NOT NULL
                THEN CONVERT(VARCHAR, c.contract_new_end_date, 103)
                ELSE CONVERT(VARCHAR, ac.contract_end_date, 103) END AS contract_end_date
    FROM dbo.contract_items c
    INNER JOIN dbo.masitems m2 ON m2.item_id = c.item_id
    INNER JOIN dbo.award_of_contract ac ON ac.award_of_contract_id = c.award_of_contract_id
    WHERE GETDATE() BETWEEN ac.contract_date AND ac.contract_end_date
      AND (m2.categoryid = 1 OR m2.categoryid IS NULL)
) aa ON aa.item_id = mii.itemid
WHERE mii.indentid = @IndentId
ORDER BY m.item_name, l.location_name";

            try
            {
                var list = new List<FacilityIndentReportLineDto>();
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@IndentId", indentId);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    list.Add(new FacilityIndentReportLineDto
                    {
                        ItemCode = reader["eqpcode"]?.ToString() ?? string.Empty,
                        ItemName = reader["itemname"]?.ToString() ?? string.Empty,
                        LocationName = reader["location_name"]?.ToString() ?? string.Empty,
                        IndentQuantity = reader["indent_quantity"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["indent_quantity"]),
                        EstimatedCost = reader["estimated_cost"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["estimated_cost"]),
                        Value = reader["Value"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["Value"]),
                        Remarks = reader["remarks"]?.ToString() ?? string.Empty,
                        RcStatus = reader["RCstatus"]?.ToString() ?? string.Empty,
                        Supplier = reader["Supplier"]?.ToString() ?? string.Empty,
                        PriceIncGst = reader["PriceIncGST"]?.ToString() ?? string.Empty,
                        TenderNo = reader["tender_no"]?.ToString() ?? string.Empty,
                        TenderStatus = reader["finalstatus"]?.ToString() ?? string.Empty,
                    });
                }

                return list;
            }
            catch (SqlException)
            {
                return null;
            }
        }

        private string? ResolveIndentPhysicalPath(string dbPath, string fileName) =>
            IndentPathCandidates(dbPath, fileName).FirstOrDefault(System.IO.File.Exists);

        /// <summary>Every place an indent/attachment file is looked for, in order.</summary>
        private List<string> IndentPathCandidates(string dbPath, string fileName)
        {
            var candidates = new List<string>();

            void addCandidate(string? path)
            {
                if (string.IsNullOrWhiteSpace(path))
                    return;
                var full = Path.GetFullPath(path);
                if (!candidates.Contains(full, StringComparer.OrdinalIgnoreCase))
                    candidates.Add(full);
            }

            // Legacy stores "~/Uploads/ID….pdf"
            if (!string.IsNullOrWhiteSpace(dbPath))
            {
                var cleaned = dbPath.Trim().Replace('\\', '/');
                if (cleaned.StartsWith("~/", StringComparison.Ordinal))
                    cleaned = cleaned[2..];
                else if (cleaned.StartsWith("~", StringComparison.Ordinal))
                    cleaned = cleaned[1..].TrimStart('/');

                if (Path.IsPathRooted(dbPath.Trim()))
                    addCandidate(dbPath.Trim());

                addCandidate(Path.Combine(_emsRoleRoot, cleaned.Replace('/', Path.DirectorySeparatorChar)));
                addCandidate(Path.Combine(_indentUploadsRoot, Path.GetFileName(cleaned)));
                addCandidate(Path.Combine(_emsRoleRoot, "Uploads", Path.GetFileName(cleaned)));
            }

            if (!string.IsNullOrWhiteSpace(fileName))
            {
                var name = Path.GetFileName(fileName.Trim());
                addCandidate(Path.Combine(_indentUploadsRoot, name));
                addCandidate(Path.Combine(_emsRoleRoot, "Uploads", name));
            }

            return candidates;
        }

        /// <summary>
        /// Budget name for an indent: Finance "Main Head / Sub Head" (MHID/SHID) when set, else the legacy
        /// DMEFACHead name for indents created before Finance heads. Works before the MHID/SHID columns exist.
        /// </summary>
        private static async Task<(string Select, string Join)> IndentBudgetNameSqlAsync(SqlConnection conn)
        {
            if (!await TableHasColumnsAsync(conn, "mas_indentfacility", "MHID", "SHID"))
                return ("ISNULL(h.headName, '') AS BudgetName", string.Empty);

            return (
                @"CASE WHEN i.MHID IS NOT NULL
            THEN mh.MainHead_Eng + CASE WHEN sh.SubHead_Eng IS NOT NULL THEN ' / ' + sh.SubHead_Eng ELSE '' END
            ELSE ISNULL(h.headName, '') END AS BudgetName",
                @"
LEFT OUTER JOIN dbo.Mas_MainHead mh ON mh.MHID = i.MHID
LEFT OUTER JOIN dbo.SubHead sh ON sh.SHID = i.SHID");
        }

        private static async Task<bool> TableHasColumnsAsync(SqlConnection conn, string tableName, params string[] columns)
        {
            var sql = @"
SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS
WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = @Table
  AND COLUMN_NAME IN (" + string.Join(", ", columns.Select((_, i) => $"@C{i}")) + ")";

            await using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@Table", tableName);
            for (var i = 0; i < columns.Length; i++)
                cmd.Parameters.AddWithValue($"@C{i}", columns[i]);

            var count = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            return count == columns.Length;
        }

        // --- CMCdetail.aspx (also on api/DMEReports after API restart) ---

        [HttpGet("cmc-items")]
        public async Task<IActionResult> GetCmcItems()
        {
            const string sql = @"
SELECT A.ITEM_CODE_AS_PER_TENDER, A.item_code_as_per_tender + '-' + A.item_name AS item_name
FROM dbo.MASITEMS A
INNER JOIN dbo.tender_items TI ON TI.item_id = A.item_id
WHERE A.item_code_as_per_tender IS NOT NULL
ORDER BY A.ITEM_CODE_AS_PER_TENDER";

            var list = new List<CmcItemOptionDto> { new() { ItemCodeAsPerTender = "0", ItemName = "--ALL--" } };

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    list.Add(new CmcItemOptionDto
                    {
                        ItemCodeAsPerTender = reader["ITEM_CODE_AS_PER_TENDER"]?.ToString() ?? string.Empty,
                        ItemName = reader["item_name"]?.ToString() ?? string.Empty,
                    });
                }

                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading items.", detail = ex.Message });
            }
        }

        [HttpGet("cmc-tenders")]
        public async Task<IActionResult> GetCmcTenders([FromQuery] string itemCode)
        {
            if (string.IsNullOrWhiteSpace(itemCode) || itemCode == "0")
                return Ok(new List<CmcTenderOptionDto> { new() { TenderId = 0, TenderNo = "--Select--" } });

            const string sql = @"
SELECT i.item_id, t.tender_id, t.tender_no
FROM dbo.masitems i
INNER JOIN dbo.tender_items ti ON ti.item_id = i.item_id
INNER JOIN dbo.tenders t ON t.tender_id = ti.tender_id
WHERE i.item_code_as_per_tender = @ItemCode";

            var list = new List<CmcTenderOptionDto> { new() { TenderId = 0, TenderNo = "--Select--" } };

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@ItemCode", itemCode.Trim());
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    list.Add(new CmcTenderOptionDto
                    {
                        TenderId = Convert.ToInt32(reader["tender_id"]),
                        TenderNo = reader["tender_no"]?.ToString() ?? string.Empty,
                    });
                }

                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading tenders.", detail = ex.Message });
            }
        }

        [HttpGet("cmc-detail")]
        public async Task<IActionResult> GetCmcDetail(
            [FromQuery] string? itemCode = null,
            [FromQuery] int tenderId = 0)
        {
            var sql = @"
SELECT i.item_id, t.tender_id, i.item_code, i.item_code_as_per_tender, i.item_name, t.tender_no,
       tp.CMC1, tp.CMC2, tp.CMC3, tp.CMC4, tp.CMC5
FROM dbo.masitems i
INNER JOIN dbo.tender_items ti ON ti.item_id = i.item_id
INNER JOIN dbo.tenders t ON t.tender_id = ti.tender_id
INNER JOIN dbo.live_tender_price tp ON tp.tender_item_id = ti.tender_item_id
WHERE 1 = 1
  AND (@ItemCode IS NULL OR @ItemCode = '' OR @ItemCode = '0' OR i.item_code_as_per_tender = @ItemCode)
  AND (@TenderId = 0 OR t.tender_id = @TenderId)
ORDER BY i.item_code_as_per_tender";

            var list = new List<CmcDetailRowDto>();
            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@ItemCode", string.IsNullOrWhiteSpace(itemCode) ? DBNull.Value : itemCode.Trim());
                cmd.Parameters.AddWithValue("@TenderId", tenderId);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    list.Add(new CmcDetailRowDto
                    {
                        ItemId = Convert.ToInt32(reader["item_id"]),
                        TenderId = Convert.ToInt32(reader["tender_id"]),
                        ItemCode = reader["item_code"]?.ToString() ?? string.Empty,
                        ItemCodeAsPerTender = reader["item_code_as_per_tender"]?.ToString() ?? string.Empty,
                        ItemName = reader["item_name"]?.ToString() ?? string.Empty,
                        TenderNo = reader["tender_no"]?.ToString() ?? string.Empty,
                        Cmc1 = reader["CMC1"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["CMC1"]),
                        Cmc2 = reader["CMC2"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["CMC2"]),
                        Cmc3 = reader["CMC3"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["CMC3"]),
                        Cmc4 = reader["CMC4"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["CMC4"]),
                        Cmc5 = reader["CMC5"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["CMC5"]),
                    });
                }

                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading CMC detail.", detail = ex.Message });
            }
        }

        // --- Facility PO receipt / installation entry (FacilityPO_ReceiptDME) ---

        /// <summary>FacilityPO_ReceiptDME.aspx — load receipt entry page for facility DME.</summary>
        [HttpGet("receipt-entry")]
        public async Task<IActionResult> GetReceiptEntryPage(
            [FromQuery] int userId,
            [FromQuery] int poId,
            [FromQuery] int locId,
            [FromQuery] int issueId)
        {
            if (userId <= 0)
                return BadRequest(new { message = "Invalid user id." });
            if (poId <= 0 || locId <= 0 || issueId <= 0)
                return BadRequest(new { message = "PO, consignee and issue are required." });

            try
            {
                await using var con = new SqlConnection(_connectionString);
                await con.OpenAsync();
                if (!await LocationBelongsToUserAsync(con, locId, userId))
                    return NotFound(new { message = "Location not found for this facility user." });

                var page = await LoadDmeReceiptEntryPageAsync(con, userId, poId, locId, issueId);
                return Ok(page);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Error loading receipt entry page.", error = ex.Message });
            }
        }

        [HttpPost("receipt-entry")]
        public async Task<IActionResult> SaveReceiptEntry([FromBody] DmeReceiptSaveRequestDto request)
        {
            if (request == null || request.UserId <= 0)
                return BadRequest(new { message = "Invalid user id." });
            if (request.PoId <= 0 || request.LocationId <= 0 || request.IssueId <= 0)
                return BadRequest(new { message = "PO, consignee and issue are required." });
            if (string.IsNullOrWhiteSpace(request.ReceivedDate) ||
                string.IsNullOrWhiteSpace(request.ReceiptNo) ||
                string.IsNullOrWhiteSpace(request.ReceiptQty) ||
                string.IsNullOrWhiteSpace(request.ReceiptRemarks))
                return BadRequest(new { message = "Received date, receipt no, qty and remarks are required." });

            if (!TryParseLegacyDate(request.ReceivedDate, out DateTime receivedDate))
                return BadRequest(new { message = "Invalid received date format." });
            if (!decimal.TryParse(request.ReceiptQty, out decimal receiptQty) || receiptQty <= 0)
                return BadRequest(new { message = "Receipt qty should be greater than zero." });

            try
            {
                await using var con = new SqlConnection(_connectionString);
                await con.OpenAsync();
                if (!await LocationBelongsToUserAsync(con, request.LocationId, request.UserId))
                    return NotFound(new { message = "Location not found for this facility user." });

                var page = await LoadDmeReceiptEntryPageAsync(
                    con, request.UserId, request.PoId, request.LocationId, request.IssueId);

                if (!TryParseLegacyDate(page.DispatchDate, out DateTime dispatchDate))
                    return BadRequest(new { message = "Dispatch date is missing on issue." });
                if (receivedDate < dispatchDate)
                    return BadRequest(new { message = "Received date cannot be before supplier dispatch date." });
                if (receivedDate.Date > DateTime.Today)
                    return BadRequest(new { message = "Received date cannot be greater than today." });
                if (TryParseLegacyDate(page.LastReceiptDate, out DateTime lastReceiptDate) &&
                    receivedDate.Date > lastReceiptDate.Date)
                    return BadRequest(new
                    {
                        message = $"Received date cannot be greater than last date to be received of PO ({page.LastReceiptDate}). Please contact BME for further clarification.",
                    });

                if (receiptQty > page.DispatchedQty)
                    return BadRequest(new { message = "You cannot receive more than dispatched quantity." });

                int receiptId = page.ReceiptId;
                if (receiptId > 0)
                {
                    const string updateSql = @"
UPDATE dbo.receipts
SET recieved_date = @ReceivedDate,
    receipt_no = @ReceiptNo,
    receipt_qty = @ReceiptQty,
    remarks = @ReceiptRemarks,
    status = 'Received',
    entryDT = GETDATE()
WHERE receipt_id = @ReceiptId";
                    await using var updateCmd = new SqlCommand(updateSql, con);
                    updateCmd.Parameters.AddWithValue("@ReceivedDate", receivedDate);
                    updateCmd.Parameters.AddWithValue("@ReceiptNo", request.ReceiptNo.Trim());
                    updateCmd.Parameters.AddWithValue("@ReceiptQty", request.ReceiptQty.Trim());
                    updateCmd.Parameters.AddWithValue("@ReceiptRemarks", request.ReceiptRemarks.Trim());
                    updateCmd.Parameters.AddWithValue("@ReceiptId", receiptId);
                    await updateCmd.ExecuteNonQueryAsync();
                }
                else
                {
                    const string insertSql = @"
INSERT INTO dbo.receipts(issue_id, po_id, location_id, remarks, status, challan_no, challan_date, recieved_date,
                     receipt_no, SupplierRemarks, receipt_qty, entryDT)
VALUES(@IssueId, @PoId, @LocId, @SupplierRemarks, 'Received', @ChallanNo, @ChallanDate, @ReceivedDate,
       @ReceiptNo, @ReceiptRemarks, @ReceiptQty, GETDATE());
SELECT CAST(SCOPE_IDENTITY() AS INT);";
                    await using var insertCmd = new SqlCommand(insertSql, con);
                    insertCmd.Parameters.AddWithValue("@IssueId", request.IssueId);
                    insertCmd.Parameters.AddWithValue("@PoId", request.PoId);
                    insertCmd.Parameters.AddWithValue("@LocId", request.LocationId);
                    insertCmd.Parameters.AddWithValue("@SupplierRemarks", page.SupplierRemarks);
                    insertCmd.Parameters.AddWithValue("@ChallanNo", page.ChallanNo);
                    insertCmd.Parameters.AddWithValue("@ChallanDate",
                        TryParseLegacyDate(page.ChallanDate, out DateTime challanDate) ? challanDate : DBNull.Value);
                    insertCmd.Parameters.AddWithValue("@ReceivedDate", receivedDate);
                    insertCmd.Parameters.AddWithValue("@ReceiptNo", request.ReceiptNo.Trim());
                    insertCmd.Parameters.AddWithValue("@ReceiptRemarks", request.ReceiptRemarks.Trim());
                    insertCmd.Parameters.AddWithValue("@ReceiptQty", request.ReceiptQty.Trim());
                    receiptId = Convert.ToInt32(await insertCmd.ExecuteScalarAsync());
                }

                return Ok(new { message = "Receipt details saved successfully.", receiptId });
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Error saving receipt details.", error = ex.Message });
            }
        }

        [HttpPost("receipt-entry/installation")]
        public async Task<IActionResult> SaveReceiptInstallation(
            [FromBody] DmeReceiptInstallationSaveRequestDto request)
        {
            if (request == null || request.UserId <= 0)
                return BadRequest(new { message = "Invalid user id." });
            if (request.ReceiptId <= 0 || request.IssueDetailId <= 0)
                return BadRequest(new { message = "Receipt id and issue detail are required." });
            if (request.ReceivedQty <= 0)
                return BadRequest(new { message = "Installed qty should be greater than zero." });
            if (string.IsNullOrWhiteSpace(request.WarrantyCardNo) ||
                string.IsNullOrWhiteSpace(request.InstallationBy) ||
                string.IsNullOrWhiteSpace(request.InstallationLocation) ||
                string.IsNullOrWhiteSpace(request.InstallationDate))
                return BadRequest(new { message = "Warranty card, installation by/location/date are required." });
            if (!TryParseLegacyDate(request.InstallationDate, out DateTime installationDate))
                return BadRequest(new { message = "Invalid installation date format." });

            try
            {
                await using var con = new SqlConnection(_connectionString);
                await con.OpenAsync();
                if (!await ReceiptBelongsToFacilityUserAsync(con, request.ReceiptId, request.UserId))
                    return NotFound(new { message = "Receipt not found for this facility user." });

                const string issueSql = @"
SELECT i.issue_detail_id, i.make_no, i.warranty_certificate_no, i.Supplyqty,
       d.issue_id, d.recieved_date
FROM dbo.Issue_item_details i
INNER JOIN dbo.SupplierDispatch d ON d.Issue_id = i.Issue_id
INNER JOIN dbo.receipts r ON r.issue_id = d.Issue_id AND r.receipt_id = @ReceiptId
WHERE i.issue_detail_id = @IssueDetailId";
                string warrantyCertificate = string.Empty;
                decimal dispatchQty = 0;
                await using (var issueCmd = new SqlCommand(issueSql, con))
                {
                    issueCmd.Parameters.AddWithValue("@ReceiptId", request.ReceiptId);
                    issueCmd.Parameters.AddWithValue("@IssueDetailId", request.IssueDetailId);
                    await using var reader = await issueCmd.ExecuteReaderAsync();
                    if (!await reader.ReadAsync())
                        return NotFound(new { message = "Dispatch serial detail not found." });
                    warrantyCertificate = ReadStringColumn(reader, "warranty_certificate_no", "Warranty_CertificateNo");
                    dispatchQty = ReadDecimalColumn(reader, "Supplyqty");
                }

                if (request.ReceivedQty > dispatchQty)
                    return BadRequest(new { message = "Installed qty cannot be more than dispatched qty." });

                DateTime? receiptDate = null;
                const string receiptDateSql = "SELECT recieved_date FROM dbo.receipts WHERE receipt_id = @ReceiptId";
                await using (var recCmd = new SqlCommand(receiptDateSql, con))
                {
                    recCmd.Parameters.AddWithValue("@ReceiptId", request.ReceiptId);
                    object? result = await recCmd.ExecuteScalarAsync();
                    if (result != null && result != DBNull.Value)
                        receiptDate = Convert.ToDateTime(result);
                }

                if (receiptDate == null)
                    return BadRequest(new { message = "Please save receipt details first." });
                if (installationDate.Date < receiptDate.Value.Date)
                    return BadRequest(new { message = "Installation date cannot be before received date." });
                if (installationDate.Date > DateTime.Today)
                    return BadRequest(new { message = "Installation date cannot be greater than today." });

                int warrantyYears = 1;
                const string warrantySql = @"
SELECT ISNULL(t.warranty_year, 1)
FROM dbo.receipts r
INNER JOIN dbo.purchase_order p ON p.po_id = r.po_id
LEFT JOIN dbo.tenders t ON t.tender_id = p.tender_id
WHERE r.receipt_id = @ReceiptId";
                await using (var warrantyCmd = new SqlCommand(warrantySql, con))
                {
                    warrantyCmd.Parameters.AddWithValue("@ReceiptId", request.ReceiptId);
                    object? warrantyResult = await warrantyCmd.ExecuteScalarAsync();
                    if (warrantyResult != null && warrantyResult != DBNull.Value)
                        warrantyYears = Convert.ToInt32(warrantyResult);
                }
                if (warrantyYears <= 0)
                    warrantyYears = 1;

                DateTime warrantyFrom = installationDate.Date;
                DateTime warrantyTo = installationDate.Date.AddYears(warrantyYears);
                const string updateExistingSql = @"
UPDATE dbo.receipt_item_details
SET installation_date = @InstallationDate,
    warenty_from = @WarrantyFrom,
    warenty_to = @WarrantyTo,
    status = 'I',
    installation_location = @InstallationLocation,
    received_qty = @ReceivedQty,
    warranty_card_no = @WarrantyCardNo,
    installation_by = @InstallationBy,
    cgmsc_log_printed = @CgmscLogoPrinted,
    warranty_validity = @WarrantyValidity,
    manual_provided = @ServiceManual,
    calibration_certificate_prov = @CalibrationCertificate,
    org_warranty_card_rec = @WarrantyCard,
    other_statutory = @OtherStatutory,
    inticated_po_are_received = @PoDocuments,
    opening_manual_provided = @OperatingManual,
    warranty_certificate_no = @WarrantyCertificateNo,
    entryDT = GETDATE()
WHERE receipt_id = @ReceiptId AND issue_detail_id = @IssueDetailId";
                await using var updateCmd = new SqlCommand(updateExistingSql, con);
                updateCmd.Parameters.AddWithValue("@InstallationDate", installationDate);
                updateCmd.Parameters.AddWithValue("@WarrantyFrom", warrantyFrom);
                updateCmd.Parameters.AddWithValue("@WarrantyTo", warrantyTo);
                updateCmd.Parameters.AddWithValue("@InstallationLocation", request.InstallationLocation.Trim());
                updateCmd.Parameters.AddWithValue("@ReceivedQty", request.ReceivedQty);
                updateCmd.Parameters.AddWithValue("@WarrantyCardNo", request.WarrantyCardNo.Trim());
                updateCmd.Parameters.AddWithValue("@InstallationBy", request.InstallationBy.Trim());
                updateCmd.Parameters.AddWithValue("@CgmscLogoPrinted", request.CgmscLogoPrinted);
                updateCmd.Parameters.AddWithValue("@WarrantyValidity", request.WarrantyValidity);
                updateCmd.Parameters.AddWithValue("@ServiceManual", request.ServiceManual);
                updateCmd.Parameters.AddWithValue("@CalibrationCertificate", request.CalibrationCertificate);
                updateCmd.Parameters.AddWithValue("@WarrantyCard", request.WarrantyCard);
                updateCmd.Parameters.AddWithValue("@OtherStatutory", request.OtherStatutory);
                updateCmd.Parameters.AddWithValue("@PoDocuments", request.PoDocuments);
                updateCmd.Parameters.AddWithValue("@OperatingManual", request.OperatingManual);
                updateCmd.Parameters.AddWithValue("@WarrantyCertificateNo", warrantyCertificate);
                updateCmd.Parameters.AddWithValue("@ReceiptId", request.ReceiptId);
                updateCmd.Parameters.AddWithValue("@IssueDetailId", request.IssueDetailId);
                int affected = await updateCmd.ExecuteNonQueryAsync();

                if (affected == 0)
                {
                    const string insertSql = @"
INSERT INTO dbo.receipt_item_details(model_no, make_no, installation_date, warenty_from, warenty_to, status,
    equpitment_code, make, installation_location, receipt_id, issue_detail_id, received_qty, warranty_card_no,
    installation_by, cgmsc_log_printed, warranty_validity, manual_provided, calibration_certificate_prov,
    org_warranty_card_rec, other_statutory, inticated_po_are_received, opening_manual_provided,
    warranty_certificate_no, entryDT)
SELECT ISNULL(ci.model, '') AS model_no, i.make_no, @InstallationDate, @WarrantyFrom, @WarrantyTo, 'I',
       mi.item_code_as_per_tender, ISNULL(ci.make, ''), @InstallationLocation, @ReceiptId, @IssueDetailId, @ReceivedQty,
       @WarrantyCardNo, @InstallationBy, @CgmscLogoPrinted, @WarrantyValidity, @ServiceManual,
       @CalibrationCertificate, @WarrantyCard, @OtherStatutory, @PoDocuments, @OperatingManual,
       @WarrantyCertificateNo, GETDATE()
FROM dbo.Issue_item_details i
INNER JOIN dbo.SupplierDispatch d ON d.Issue_id = i.Issue_id
INNER JOIN dbo.purchase_order po ON po.po_id = d.po_id
INNER JOIN dbo.po_items pi ON pi.po_id = d.po_id AND pi.consignee_id = d.location_id
LEFT JOIN dbo.contract_items ci ON ci.contract_item_id = pi.contract_item_id
INNER JOIN dbo.masitems mi ON mi.item_id = pi.item_id
WHERE i.issue_detail_id = @IssueDetailId";
                    await using var insertCmd = new SqlCommand(insertSql, con);
                    insertCmd.Parameters.AddWithValue("@InstallationDate", installationDate);
                    insertCmd.Parameters.AddWithValue("@WarrantyFrom", warrantyFrom);
                    insertCmd.Parameters.AddWithValue("@WarrantyTo", warrantyTo);
                    insertCmd.Parameters.AddWithValue("@InstallationLocation", request.InstallationLocation.Trim());
                    insertCmd.Parameters.AddWithValue("@ReceiptId", request.ReceiptId);
                    insertCmd.Parameters.AddWithValue("@IssueDetailId", request.IssueDetailId);
                    insertCmd.Parameters.AddWithValue("@ReceivedQty", request.ReceivedQty);
                    insertCmd.Parameters.AddWithValue("@WarrantyCardNo", request.WarrantyCardNo.Trim());
                    insertCmd.Parameters.AddWithValue("@InstallationBy", request.InstallationBy.Trim());
                    insertCmd.Parameters.AddWithValue("@CgmscLogoPrinted", request.CgmscLogoPrinted);
                    insertCmd.Parameters.AddWithValue("@WarrantyValidity", request.WarrantyValidity);
                    insertCmd.Parameters.AddWithValue("@ServiceManual", request.ServiceManual);
                    insertCmd.Parameters.AddWithValue("@CalibrationCertificate", request.CalibrationCertificate);
                    insertCmd.Parameters.AddWithValue("@WarrantyCard", request.WarrantyCard);
                    insertCmd.Parameters.AddWithValue("@OtherStatutory", request.OtherStatutory);
                    insertCmd.Parameters.AddWithValue("@PoDocuments", request.PoDocuments);
                    insertCmd.Parameters.AddWithValue("@OperatingManual", request.OperatingManual);
                    insertCmd.Parameters.AddWithValue("@WarrantyCertificateNo", warrantyCertificate);
                    await insertCmd.ExecuteNonQueryAsync();
                }

                const string bulkSql = @"
UPDATE dbo.receipts
SET BulkInst = @BulkInst
WHERE receipt_id = @ReceiptId";
                await using (var bulkCmd = new SqlCommand(bulkSql, con))
                {
                    bulkCmd.Parameters.AddWithValue("@BulkInst", request.BulkInst ? "Y" : "N");
                    bulkCmd.Parameters.AddWithValue("@ReceiptId", request.ReceiptId);
                    await bulkCmd.ExecuteNonQueryAsync();
                }

                return Ok(new { message = "Installation details saved successfully." });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Error saving installation details.", error = ex.Message });
            }
        }

        /// <summary>Complete installation with PDF file checks and installation dispatch no/date.</summary>
        [HttpPost("receipt-entry/complete")]
        public async Task<IActionResult> CompleteReceiptEntry([FromBody] DmeReceiptCompleteRequestDto request)
        {
            if (request == null || request.UserId <= 0)
                return BadRequest(new { message = "Invalid user id." });
            if (request.PoId <= 0 || request.LocationId <= 0 || request.IssueId <= 0 || request.ReceiptId <= 0)
                return BadRequest(new { message = "PO, consignee, issue and receipt are required." });
            if (string.IsNullOrWhiteSpace(request.InstallDispatchNo) ||
                string.IsNullOrWhiteSpace(request.InstallDispatchDate))
                return BadRequest(new { message = "Please enter installation dispatch no and date." });
            if (!DateTime.TryParseExact(
                    request.InstallDispatchDate.Trim(),
                    "dd/MM/yyyy",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out DateTime installDispatchDate))
                return BadRequest(new { message = "Invalid installation dispatch date. Use DD/MM/YYYY." });

            try
            {
                await using var con = new SqlConnection(_connectionString);
                await con.OpenAsync();
                if (!await ReceiptBelongsToFacilityUserAsync(con, request.ReceiptId, request.UserId))
                    return NotFound(new { message = "Receipt not found for this facility user." });

                const string countSql = "SELECT COUNT(*) FROM dbo.receipt_item_details WHERE receipt_id = @ReceiptId";
                await using (var countCmd = new SqlCommand(countSql, con))
                {
                    countCmd.Parameters.AddWithValue("@ReceiptId", request.ReceiptId);
                    int count = Convert.ToInt32(await countCmd.ExecuteScalarAsync());
                    if (count == 0)
                        return BadRequest(new { message = "Please save installation details before completion." });
                }

                const string dispatchCountSql = "SELECT COUNT(*) FROM dbo.Issue_item_details WHERE Issue_id = @IssueId";
                int dispatchCount;
                await using (var dispatchCountCmd = new SqlCommand(dispatchCountSql, con))
                {
                    dispatchCountCmd.Parameters.AddWithValue("@IssueId", request.IssueId);
                    dispatchCount = Convert.ToInt32(await dispatchCountCmd.ExecuteScalarAsync());
                }

                int installedCount;
                await using (var installedCountCmd = new SqlCommand(countSql, con))
                {
                    installedCountCmd.Parameters.AddWithValue("@ReceiptId", request.ReceiptId);
                    installedCount = Convert.ToInt32(await installedCountCmd.ExecuteScalarAsync());
                }

                if (dispatchCount != installedCount)
                    return BadRequest(new { message = "Number of dispatched items and installed items do not match." });

                bool bulkInst = false;
                const string bulkFlagSql = "SELECT ISNULL(BulkInst, 'N') FROM dbo.receipts WHERE receipt_id = @ReceiptId";
                await using (var bulkFlagCmd = new SqlCommand(bulkFlagSql, con))
                {
                    bulkFlagCmd.Parameters.AddWithValue("@ReceiptId", request.ReceiptId);
                    object? bulkResult = await bulkFlagCmd.ExecuteScalarAsync();
                    bulkInst = bulkResult?.ToString()?.Equals("Y", StringComparison.OrdinalIgnoreCase) == true;
                }

                if (bulkInst)
                {
                    const string bulkFilesSql = @"
SELECT ISNULL(InstalationReportFile, '') AS InstalationReportFile,
       ISNULL(InstalationPhoto, '') AS InstalationPhoto,
       ISNULL(Challanfile, '') AS Challanfile,
       ISNULL(WarrantyCardFile, '') AS WarrantyCardFile
FROM dbo.receipts
WHERE receipt_id = @ReceiptId";
                    await using var bulkFilesCmd = new SqlCommand(bulkFilesSql, con);
                    bulkFilesCmd.Parameters.AddWithValue("@ReceiptId", request.ReceiptId);
                    await using var reader = await bulkFilesCmd.ExecuteReaderAsync();
                    if (!await reader.ReadAsync())
                        return BadRequest(new { message = "Receipt not found." });
                    if (!HasInstallationFileValue(ReadStringColumn(reader, "InstalationReportFile")))
                        return BadRequest(new { message = "Please upload signed copy of combined receipt and installation file in PDF." });
                    if (!HasInstallationFileValue(ReadStringColumn(reader, "InstalationPhoto")))
                        return BadRequest(new { message = "Please upload installation photos in PDF." });
                    if (!HasInstallationFileValue(ReadStringColumn(reader, "Challanfile")))
                        return BadRequest(new { message = "Please upload challan and invoice copies in PDF." });
                    if (!HasInstallationFileValue(ReadStringColumn(reader, "WarrantyCardFile")))
                        return BadRequest(new { message = "Please upload warranty cards in PDF." });
                }
                else
                {
                    const string rowFilesSql = @"
SELECT InstalationReportFile, InstalationPhoto, Challanfile, WarrantyCardFile
FROM dbo.receipt_item_details
WHERE receipt_id = @ReceiptId";
                    await using var rowFilesCmd = new SqlCommand(rowFilesSql, con);
                    rowFilesCmd.Parameters.AddWithValue("@ReceiptId", request.ReceiptId);
                    await using var reader = await rowFilesCmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        if (!HasInstallationFileValue(ReadStringColumn(reader, "InstalationReportFile"))
                            || !HasInstallationFileValue(ReadStringColumn(reader, "InstalationPhoto"))
                            || !HasInstallationFileValue(ReadStringColumn(reader, "Challanfile"))
                            || !HasInstallationFileValue(ReadStringColumn(reader, "WarrantyCardFile")))
                        {
                            return BadRequest(new
                            {
                                message = "Please upload receipt, installation report, photos, challan and warranty card in PDF for each serial before completion.",
                            });
                        }
                    }
                }

                const string updateReceiptSql = @"
UPDATE dbo.receipts
SET IsSUPInstEntry = 'Y', status = 'C', entryDT = GETDATE(),
    dispatch_no = @DispatchNo, dispatch_date = @DispatchDate
WHERE receipt_id = @ReceiptId";
                await using (var recCmd = new SqlCommand(updateReceiptSql, con))
                {
                    recCmd.Parameters.AddWithValue("@ReceiptId", request.ReceiptId);
                    recCmd.Parameters.AddWithValue("@DispatchNo", request.InstallDispatchNo.Trim());
                    recCmd.Parameters.AddWithValue("@DispatchDate", installDispatchDate);
                    await recCmd.ExecuteNonQueryAsync();
                }

                const string updateDetailsSql = @"
UPDATE dbo.receipt_item_details
SET status = 'C', entryDT = GETDATE()
WHERE receipt_id = @ReceiptId";
                await using (var detCmd = new SqlCommand(updateDetailsSql, con))
                {
                    detCmd.Parameters.AddWithValue("@ReceiptId", request.ReceiptId);
                    await detCmd.ExecuteNonQueryAsync();
                }

                const string updateDispatchSql = @"
UPDATE dbo.SupplierDispatch
SET status = 'C'
WHERE Issue_id = @IssueId AND po_id = @PoId AND location_id = @LocId";
                await using (var dspCmd = new SqlCommand(updateDispatchSql, con))
                {
                    dspCmd.Parameters.AddWithValue("@IssueId", request.IssueId);
                    dspCmd.Parameters.AddWithValue("@PoId", request.PoId);
                    dspCmd.Parameters.AddWithValue("@LocId", request.LocationId);
                    await dspCmd.ExecuteNonQueryAsync();
                }

                return Ok(new { message = "Equipment installation completed successfully." });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Error completing installation.", error = ex.Message });
            }
        }

        [HttpPost("receipt-entry/file")]
        public async Task<IActionResult> UploadReceiptInstallationFile(
            [FromForm] int userId,
            [FromForm] int receiptId,
            [FromForm] string fileType,
            [FromForm] int itemDetailId = 0,
            [FromForm] bool bulk = false,
            IFormFile? file = null)
        {
            if (userId <= 0)
                return BadRequest(new { message = "Invalid user id." });
            if (receiptId <= 0)
                return BadRequest(new { message = "Receipt id is required." });
            if (!bulk && itemDetailId <= 0)
                return BadRequest(new { message = "Item detail id is required." });
            if (file == null || file.Length == 0)
                return BadRequest(new { message = "Please select a file to upload." });
            if (!file.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { message = "Please upload pdf file only." });
            if (file.Length > 5_000_000)
                return BadRequest(new { message = "Your can't upload file more than 3mb." });

            string normalizedType = (fileType ?? string.Empty).Trim().ToLowerInvariant();
            if (normalizedType is not ("insreport" or "insphoto" or "waranty" or "chalan"))
                return BadRequest(new { message = "Invalid file type." });

            try
            {
                await using var con = new SqlConnection(_connectionString);
                await con.OpenAsync();
                if (!await ReceiptBelongsToFacilityUserAsync(con, receiptId, userId))
                    return NotFound(new { message = "Receipt not found for this facility user." });

                byte[] fileBytes;
                await using (var memory = new MemoryStream())
                {
                    await file.CopyToAsync(memory);
                    fileBytes = memory.ToArray();
                }

                string columnName = normalizedType switch
                {
                    "insreport" => "InstalationReportFile",
                    "insphoto" => "InstalationPhoto",
                    "waranty" => "WarrantyCardFile",
                    _ => "Challanfile",
                };

                string fileToken = normalizedType switch
                {
                    "insreport" => bulk ? $"InstallationReport_{receiptId}" : $"InstallationReport_{itemDetailId}",
                    "insphoto" => bulk ? $"InstalPhoto__{receiptId}" : $"InstalPhoto_{itemDetailId}",
                    "waranty" => bulk ? $"WarrantyCard__{receiptId}" : $"WarrantyCard_{itemDetailId}",
                    _ => bulk ? $"Chalan_{receiptId}" : $"Chalan_{itemDetailId}",
                };

                int mongoLookupId = bulk ? receiptId : itemDetailId;
                await _mongoService.UpsertInstallationFile(mongoLookupId, normalizedType, fileBytes);

                if (bulk)
                {
                    string bulkSql = $@"
UPDATE dbo.receipts SET {columnName} = @FileToken WHERE receipt_id = @ReceiptId;
UPDATE dbo.receipt_item_details SET bulkinst = 'Y', {columnName} = @FileToken, ISmongo = 'Y' WHERE receipt_id = @ReceiptId;";
                    await using var bulkCmd = new SqlCommand(bulkSql, con);
                    bulkCmd.Parameters.AddWithValue("@FileToken", fileToken);
                    bulkCmd.Parameters.AddWithValue("@ReceiptId", receiptId);
                    await bulkCmd.ExecuteNonQueryAsync();
                }
                else
                {
                    string rowSql = $@"
UPDATE dbo.receipt_item_details
SET {columnName} = @FileToken, ISmongo = 'Y'
WHERE item_detail_id = @ItemDetailId AND receipt_id = @ReceiptId";
                    await using var rowCmd = new SqlCommand(rowSql, con);
                    rowCmd.Parameters.AddWithValue("@FileToken", fileToken);
                    rowCmd.Parameters.AddWithValue("@ItemDetailId", itemDetailId);
                    rowCmd.Parameters.AddWithValue("@ReceiptId", receiptId);
                    int affected = await rowCmd.ExecuteNonQueryAsync();
                    if (affected == 0)
                        return NotFound(new { message = "Receipt item not found." });
                }

                return Ok(new { message = "File uploaded successfully." });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Error uploading installation file.", error = ex.Message });
            }
        }

        /// <summary>Facility_InstallationReportDME.aspx — readonly installation lines.</summary>
        [HttpGet("installation-report")]
        public async Task<IActionResult> GetInstallationReport(
            [FromQuery] int userId,
            [FromQuery] int receiptId)
        {
            if (userId <= 0)
                return BadRequest(new { message = "Invalid user id." });
            if (receiptId <= 0)
                return BadRequest(new { message = "Receipt id is required." });

            try
            {
                await using var con = new SqlConnection(_connectionString);
                await con.OpenAsync();

                if (!await ReceiptBelongsToFacilityUserAsync(con, receiptId, userId))
                    return NotFound(new { message = "Receipt not found for this facility user." });

                const string headerSql = @"
SELECT receipt_id,
       CONVERT(VARCHAR, recieved_date, 103) AS received_date,
       ISNULL(BulkInst, 'N') AS BulkInst,
       ISNULL(InstalationReportFile, 'N') AS InstalationReportFile,
       ISNULL(InstalationPhoto, 'N') AS InstalationPhoto,
       ISNULL(Challanfile, 'N') AS Challanfile,
       ISNULL(WarrantyCardFile, 'N') AS WarrantyCardFile
FROM dbo.receipts
WHERE receipt_id = @ReceiptId";

                const string rowsSql = @"
SELECT ri.item_detail_id,
       ri.make_no,
       CONVERT(VARCHAR, ri.installation_date, 103) AS installation_date,
       CONVERT(VARCHAR, ri.warenty_from, 103) AS warenty_from,
       CONVERT(VARCHAR, ri.warenty_to, 103) AS warenty_to,
       ri.received_qty,
       ri.warranty_certificate_no,
       ri.installation_location,
       ISNULL(ri.ISmongo, 'N') AS ISmongo,
       ISNULL(ri.InstalationReportFile, '') AS InstalationReportFile,
       ISNULL(ri.InstalationPhoto, '') AS InstalationPhoto,
       ISNULL(ri.Challanfile, '') AS Challanfile,
       ISNULL(ri.WarrantyCardFile, '') AS WarrantyCardFile
FROM dbo.receipt_item_details ri
WHERE ri.receipt_id = @ReceiptId
ORDER BY ri.item_detail_id";

                var page = new DmeInstallationReportPageDto { ReceiptId = receiptId };

                await using (var headerCmd = new SqlCommand(headerSql, con))
                {
                    headerCmd.Parameters.AddWithValue("@ReceiptId", receiptId);
                    await using var reader = await headerCmd.ExecuteReaderAsync();
                    if (!await reader.ReadAsync())
                        return NotFound(new { message = "Receipt not found." });

                    page.ReceivedDate = ReadStringColumn(reader, "received_date");
                    page.BulkInst = ReadStringColumn(reader, "BulkInst").Equals("Y", StringComparison.OrdinalIgnoreCase);
                    page.HasBulkInstallationReport = HasInstallationFileValue(
                        ReadStringColumn(reader, "InstalationReportFile"));
                    page.HasBulkInstallationPhoto = HasInstallationFileValue(
                        ReadStringColumn(reader, "InstalationPhoto"));
                    page.HasBulkWarrantyCard = HasInstallationFileValue(
                        ReadStringColumn(reader, "WarrantyCardFile"));
                    page.HasBulkChallan = HasInstallationFileValue(
                        ReadStringColumn(reader, "Challanfile"));
                }

                int slNo = 0;
                await using (var rowsCmd = new SqlCommand(rowsSql, con))
                {
                    rowsCmd.Parameters.AddWithValue("@ReceiptId", receiptId);
                    await using var reader = await rowsCmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        slNo++;
                        bool isMongo = ReadStringColumn(reader, "ISmongo")
                            .Equals("Y", StringComparison.OrdinalIgnoreCase);

                        page.Rows.Add(new DmeInstallationReportRowDto
                        {
                            SlNo = slNo,
                            ItemDetailId = ReadIntColumn(reader, "item_detail_id"),
                            SerialNo = ReadStringColumn(reader, "make_no"),
                            InstallationDate = ReadStringColumn(reader, "installation_date"),
                            WarrantyFrom = ReadStringColumn(reader, "warenty_from"),
                            WarrantyTo = ReadStringColumn(reader, "warenty_to"),
                            ReceivedQty = ReadDecimalColumn(reader, "received_qty"),
                            WarrantyCardNo = ReadStringColumn(reader, "warranty_certificate_no"),
                            InstallationLocation = ReadStringColumn(reader, "installation_location"),
                            IsMongo = isMongo,
                            HasInstallationReport = HasInstallationFileValue(
                                ReadStringColumn(reader, "InstalationReportFile")),
                            HasInstallationPhoto = HasInstallationFileValue(
                                ReadStringColumn(reader, "InstalationPhoto")),
                            HasWarrantyCard = HasInstallationFileValue(
                                ReadStringColumn(reader, "WarrantyCardFile")),
                            HasChallan = HasInstallationFileValue(
                                ReadStringColumn(reader, "Challanfile")),
                        });
                    }
                }

                return Ok(page);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Error loading installation report.", error = ex.Message });
            }
        }

        /// <summary>Facility_InstallationReportDME.aspx — download installation attachment.</summary>
        [HttpGet("installation-report/file")]
        public async Task<IActionResult> DownloadInstallationFile(
            [FromQuery] int userId,
            [FromQuery] int receiptId,
            [FromQuery] string fileType,
            [FromQuery] int itemDetailId = 0,
            [FromQuery] bool bulk = false)
        {
            if (userId <= 0)
                return BadRequest(new { message = "Invalid user id." });
            if (receiptId <= 0)
                return BadRequest(new { message = "Receipt id is required." });
            if (!bulk && itemDetailId <= 0)
                return BadRequest(new { message = "Item detail id is required." });

            string normalizedType = (fileType ?? string.Empty).Trim().ToLowerInvariant();
            if (normalizedType is not ("insreport" or "insphoto" or "waranty" or "chalan"))
                return BadRequest(new { message = "Invalid file type." });

            try
            {
                await using var con = new SqlConnection(_connectionString);
                await con.OpenAsync();

                if (!await ReceiptBelongsToFacilityUserAsync(con, receiptId, userId))
                    return NotFound(new { message = "Receipt not found for this facility user." });

                string columnName = normalizedType switch
                {
                    "insreport" => "InstalationReportFile",
                    "insphoto" => "InstalationPhoto",
                    "waranty" => "WarrantyCardFile",
                    _ => "Challanfile",
                };

                string? fileRef;
                bool isMongo;
                string? photoExt = null;
                int mongoLookupId;

                if (bulk)
                {
                    const string bulkSql = @"
SELECT ISNULL(InstalationReportFile, 'N') AS InstalationReportFile,
       ISNULL(InstalationPhoto, 'N') AS InstalationPhoto,
       ISNULL(Challanfile, 'N') AS Challanfile,
       ISNULL(WarrantyCardFile, 'N') AS WarrantyCardFile
FROM receipts
WHERE receipt_id = @ReceiptId";

                    await using var bulkCmd = new SqlCommand(bulkSql, con);
                    bulkCmd.Parameters.AddWithValue("@ReceiptId", receiptId);
                    await using var reader = await bulkCmd.ExecuteReaderAsync();
                    if (!await reader.ReadAsync())
                        return NotFound(new { message = "Receipt not found." });

                    fileRef = ReadStringColumn(reader, columnName);
                    isMongo = true;
                    mongoLookupId = receiptId;
                }
                else
                {
                    string itemSql = $@"
SELECT ISNULL({columnName}, '') AS FileRef,
       ISNULL(ISmongo, 'N') AS ISmongo,
       ISNULL(InstalationPhoto, '') AS InstalationPhoto
FROM receipt_item_details
WHERE item_detail_id = @ItemDetailId AND receipt_id = @ReceiptId";

                    await using var itemCmd = new SqlCommand(itemSql, con);
                    itemCmd.Parameters.AddWithValue("@ItemDetailId", itemDetailId);
                    itemCmd.Parameters.AddWithValue("@ReceiptId", receiptId);
                    await using var reader = await itemCmd.ExecuteReaderAsync();
                    if (!await reader.ReadAsync())
                        return NotFound(new { message = "Receipt item not found." });

                    fileRef = ReadStringColumn(reader, "FileRef");
                    isMongo = ReadStringColumn(reader, "ISmongo")
                        .Equals("Y", StringComparison.OrdinalIgnoreCase);
                    photoExt = Path.GetExtension(ReadStringColumn(reader, "InstalationPhoto"));
                    mongoLookupId = itemDetailId;
                }

                if (!HasInstallationFileValue(fileRef))
                    return NotFound(new { message = "File not found." });

                byte[]? fileBytes;
                string contentType;
                string downloadName;

                if (isMongo)
                {
                    ReceiptItemFiles? mongoFile = await _mongoService.GetFile(mongoLookupId);
                    if (mongoFile == null)
                        return NotFound(new { message = "File not found." });

                    fileBytes = normalizedType switch
                    {
                        "chalan" => mongoFile.FileChalan,
                        "waranty" => mongoFile.FileWarrantyCard,
                        "insphoto" => mongoFile.FilePhoto,
                        _ => mongoFile.File,
                    };

                    string extension = normalizedType == "insphoto" && !string.IsNullOrWhiteSpace(photoExt)
                        ? photoExt
                        : ".pdf";
                    contentType = GetInstallationContentType(extension);
                    downloadName = $"{fileRef}{extension}";
                }
                else
                {
                    string physicalPath = ResolveLegacyVirtualPath(fileRef!);
                    if (!System.IO.File.Exists(physicalPath))
                        return NotFound(new { message = "File not found on server." });

                    fileBytes = await System.IO.File.ReadAllBytesAsync(physicalPath);
                    contentType = GetInstallationContentType(Path.GetExtension(physicalPath));
                    downloadName = Path.GetFileName(physicalPath);
                }

                if (fileBytes == null || fileBytes.Length == 0)
                    return NotFound(new { message = "File not found." });

                return File(fileBytes, contentType, downloadName);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Error downloading installation file.", error = ex.Message });
            }
        }

        private static async Task<bool> LocationBelongsToUserAsync(SqlConnection con, int locId, int userId)
        {
            const string sql = @"
SELECT 1
FROM dbo.maslocations
WHERE location_id = @LocId AND (user_id = @UserId OR location_id IN (SELECT location_id FROM dbo.users WHERE user_id = @UserId) OR location_id = @UserId)";
            await using var cmd = new SqlCommand(sql, con);
            cmd.Parameters.AddWithValue("@LocId", locId);
            cmd.Parameters.AddWithValue("@UserId", userId);
            object? result = await cmd.ExecuteScalarAsync();
            return result != null && result != DBNull.Value;
        }

        private static async Task<bool> ReceiptBelongsToFacilityUserAsync(
            SqlConnection con, int receiptId, int userId)
        {
            const string sql = @"
SELECT 1
FROM dbo.receipts r
INNER JOIN dbo.maslocations ml ON ml.location_id = r.location_id
WHERE r.receipt_id = @ReceiptId AND (ml.user_id = @UserId OR ml.location_id IN (SELECT location_id FROM dbo.users WHERE user_id = @UserId) OR ml.location_id = @UserId)";
            await using var cmd = new SqlCommand(sql, con);
            cmd.Parameters.AddWithValue("@ReceiptId", receiptId);
            cmd.Parameters.AddWithValue("@UserId", userId);
            object? result = await cmd.ExecuteScalarAsync();
            return result != null && result != DBNull.Value;
        }

        private static async Task<bool> PoBelongsToFacilityUserAsync(
            SqlConnection con, int poId, int userId)
        {
            const string sql = @"
SELECT TOP 1 1
FROM dbo.po_items pi
INNER JOIN dbo.maslocations l ON l.location_id = pi.consignee_id
WHERE pi.po_id = @PoId AND (l.user_id = @UserId OR l.location_id IN (SELECT location_id FROM dbo.users WHERE user_id = @UserId) OR l.location_id = @UserId)";
            await using var cmd = new SqlCommand(sql, con);
            cmd.Parameters.AddWithValue("@PoId", poId);
            cmd.Parameters.AddWithValue("@UserId", userId);
            object? result = await cmd.ExecuteScalarAsync();
            return result != null && result != DBNull.Value;
        }

        private static async Task<DmeReceiptEntryPageDto> LoadDmeReceiptEntryPageAsync(
            SqlConnection con,
            int userId,
            int poId,
            int locId,
            int issueId)
        {
            const string headerSql = @"
SELECT TOP 1
       d.po_id,
       d.location_id,
       d.issue_id,
       mi.categoryid,
       mi.item_code_as_per_tender AS item_code,
       mi.item_name,
       CAST(poi.percentage AS VARCHAR(10)) + ' %' AS taxPercent,
       po.outward_no + '-' + po.po_no AS po_no,
       CASE WHEN po.soissueDT IS NOT NULL THEN CONVERT(VARCHAR, po.soissueDT, 103)
            ELSE CONVERT(VARCHAR, po.po_date, 103) END AS po_date,
       t.tender_no,
       ml.location_name,
       ISNULL(ci.model, '') AS model,
       ISNULL(ci.make, '') AS make,
       poi.basicrate,
       poi.totalbasicPrice,
       poi.totalprice,
       (SELECT SUM(quantity) FROM dbo.po_items WHERE po_id = @PoId) AS poqty_all,
       poi.quantity AS poqty_consignee,
       ISNULL(sup.Supplyqty, 0) AS dispatched_qty,
       poi.quantity - ISNULL(sup.Supplyqty, 0) AS bal_qty,
       CAST(pt.tranche_days AS VARCHAR(20)) AS tranche_days,
       ISNULL(t.warranty_year, 1) AS warranty_year,
       CASE
           WHEN t.cancellationdays IS NULL THEN ''
           ELSE CAST(t.cancellationdays AS VARCHAR(20))
       END AS cancellation_days,
       CASE
           WHEN po.extendeddate > po.po_date THEN CONVERT(VARCHAR, po.extendeddate, 103)
           WHEN t.cancellationdays IS NOT NULL THEN CONVERT(
               VARCHAR,
               DATEADD(DAY, t.cancellationdays, CASE WHEN po.soissueDT IS NOT NULL THEN po.soissueDT ELSE po.po_date END),
               103)
           ELSE '-'
       END AS ldate,
       d.challan_no,
       CONVERT(VARCHAR, d.challan_date, 103) AS challan_date,
       d.invoice_no,
       CONVERT(VARCHAR, d.invoice_date, 103) AS invoice_date,
       d.dispatch_no,
       CONVERT(VARCHAR, d.dispatch_date, 103) AS dispatch_date,
       d.remarks AS supplier_remarks
FROM dbo.SupplierDispatch d
INNER JOIN dbo.purchase_order po ON po.po_id = d.po_id
INNER JOIN dbo.po_items poi ON poi.po_id = d.po_id AND poi.consignee_id = d.location_id
LEFT JOIN dbo.po_tranche pt ON pt.po_id = po.po_id
LEFT JOIN dbo.contract_items ci ON ci.contract_item_id = poi.contract_item_id
INNER JOIN dbo.masitems mi ON mi.item_id = poi.item_id
LEFT OUTER JOIN dbo.tenders t ON t.tender_id = po.tender_id
INNER JOIN dbo.maslocations ml ON ml.location_id = d.location_id
LEFT OUTER JOIN (
    SELECT sd.issue_id, SUM(i.Supplyqty) AS Supplyqty
    FROM dbo.SupplierDispatch sd
    INNER JOIN dbo.Issue_item_details i ON i.Issue_id = sd.Issue_id
    GROUP BY sd.issue_id
) sup ON sup.issue_id = d.issue_id
WHERE d.po_id = @PoId AND d.location_id = @LocId AND d.issue_id = @IssueId
  AND (ml.user_id = @UserId OR ml.location_id IN (SELECT location_id FROM dbo.users WHERE user_id = @UserId) OR ml.location_id = @UserId)";

            DmeReceiptEntryPageDto? page = null;
            await using (var cmd = new SqlCommand(headerSql, con))
            {
                cmd.Parameters.AddWithValue("@PoId", poId);
                cmd.Parameters.AddWithValue("@LocId", locId);
                cmd.Parameters.AddWithValue("@IssueId", issueId);
                cmd.Parameters.AddWithValue("@UserId", userId);
                await using var reader = await cmd.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    page = new DmeReceiptEntryPageDto
                    {
                        PoId = ReadIntColumn(reader, "po_id"),
                        LocationId = ReadIntColumn(reader, "location_id"),
                        IssueId = ReadIntColumn(reader, "issue_id"),
                        CategoryId = ReadIntColumn(reader, "categoryid"),
                        ItemCode = ReadStringColumn(reader, "item_code"),
                        ItemName = ReadStringColumn(reader, "item_name"),
                        TaxPercent = ReadStringColumn(reader, "taxPercent"),
                        PoNo = ReadStringColumn(reader, "po_no"),
                        PoDate = ReadStringColumn(reader, "po_date"),
                        TenderNo = ReadStringColumn(reader, "tender_no"),
                        ConsigneeName = ReadStringColumn(reader, "location_name"),
                        ModelNo = ReadStringColumn(reader, "model"),
                        Make = ReadStringColumn(reader, "make"),
                        BasicRate = ReadDecimalColumn(reader, "basicrate"),
                        TotalNetPoValue = ReadDecimalColumn(reader, "totalbasicPrice"),
                        TotalGrossPoValue = ReadDecimalColumn(reader, "totalprice"),
                        PoQtyAllConsignees = ReadDecimalColumn(reader, "poqty_all"),
                        PoQtyConsignee = ReadDecimalColumn(reader, "poqty_consignee"),
                        DispatchedQty = ReadDecimalColumn(reader, "dispatched_qty"),
                        BalanceQty = ReadDecimalColumn(reader, "bal_qty"),
                        SupplyDays = ReadStringColumn(reader, "tranche_days"),
                        WarrantyYears = ReadIntColumn(reader, "warranty_year"),
                        CancellationDays = ReadStringColumn(reader, "cancellation_days"),
                        LastReceiptDate = ReadStringColumn(reader, "ldate"),
                        ChallanNo = ReadStringColumn(reader, "challan_no"),
                        ChallanDate = ReadStringColumn(reader, "challan_date"),
                        InvoiceNo = ReadStringColumn(reader, "invoice_no"),
                        InvoiceDate = ReadStringColumn(reader, "invoice_date"),
                        DispatchNo = ReadStringColumn(reader, "dispatch_no"),
                        DispatchDate = ReadStringColumn(reader, "dispatch_date"),
                        SupplierRemarks = ReadStringColumn(reader, "supplier_remarks"),
                    };
                }
            }

            if (page == null)
                throw new InvalidOperationException("Receipt issue not found for this facility.");

            const string receiptSql = @"
SELECT TOP 1 receipt_id,
       CONVERT(VARCHAR, recieved_date, 103) AS recieved_date,
       receipt_no,
       receipt_qty,
       remarks,
       ISNULL(dispatch_no, '') AS install_dispatch_no,
       CASE WHEN dispatch_date IS NULL THEN '' ELSE CONVERT(VARCHAR, dispatch_date, 103) END AS install_dispatch_date,
       ISNULL(BulkInst, 'N') AS BulkInst,
       ISNULL(InstalationReportFile, '') AS InstalationReportFile,
       ISNULL(InstalationPhoto, '') AS InstalationPhoto,
       ISNULL(WarrantyCardFile, '') AS WarrantyCardFile,
       ISNULL(Challanfile, '') AS Challanfile
FROM dbo.receipts
WHERE issue_id = @IssueId AND po_id = @PoId AND location_id = @LocId
ORDER BY receipt_id DESC";
            await using (var receiptCmd = new SqlCommand(receiptSql, con))
            {
                receiptCmd.Parameters.AddWithValue("@IssueId", issueId);
                receiptCmd.Parameters.AddWithValue("@PoId", poId);
                receiptCmd.Parameters.AddWithValue("@LocId", locId);
                await using var reader = await receiptCmd.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    page.ReceiptId = ReadIntColumn(reader, "receipt_id");
                    page.ReceivedDate = ReadStringColumn(reader, "recieved_date");
                    page.ReceiptNo = ReadStringColumn(reader, "receipt_no");
                    page.ReceiptQty = ReadStringColumn(reader, "receipt_qty");
                    page.ReceiptRemarks = ReadStringColumn(reader, "remarks");
                    page.InstallDispatchNo = ReadStringColumn(reader, "install_dispatch_no");
                    page.InstallDispatchDate = ReadStringColumn(reader, "install_dispatch_date");
                    page.BulkInst = ReadStringColumn(reader, "BulkInst")
                        .Equals("Y", StringComparison.OrdinalIgnoreCase);
                    page.HasBulkInstallationReport = HasInstallationFileValue(
                        ReadStringColumn(reader, "InstalationReportFile"));
                    page.HasBulkInstallationPhoto = HasInstallationFileValue(
                        ReadStringColumn(reader, "InstalationPhoto"));
                    page.HasBulkWarrantyCard = HasInstallationFileValue(
                        ReadStringColumn(reader, "WarrantyCardFile"));
                    page.HasBulkChallan = HasInstallationFileValue(
                        ReadStringColumn(reader, "Challanfile"));
                }
            }

            const string issueDetailsSql = @"
SELECT issue_detail_id, make_no, warranty_certificate_no, Supplyqty
FROM dbo.Issue_item_details
WHERE Issue_id = @IssueId
ORDER BY issue_detail_id";
            await using (var itemCmd = new SqlCommand(issueDetailsSql, con))
            {
                itemCmd.Parameters.AddWithValue("@IssueId", issueId);
                await using var reader = await itemCmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    page.IssueDetailOptions.Add(new DmeReceiptIssueDetailOptionDto
                    {
                        IssueDetailId = ReadIntColumn(reader, "issue_detail_id"),
                        SerialNo = ReadStringColumn(reader, "make_no"),
                        WarrantyCertificateNo = ReadStringColumn(reader, "warranty_certificate_no", "Warranty_CertificateNo"),
                        DispatchedQty = ReadDecimalColumn(reader, "Supplyqty"),
                    });
                }
            }

            if (page.ReceiptId > 0)
            {
                const string linesSql = @"
SELECT item_detail_id, issue_detail_id, make_no, warranty_certificate_no, warranty_card_no, received_qty,
       CONVERT(VARCHAR, installation_date, 103) AS installation_date,
       CONVERT(VARCHAR, warenty_from, 103) AS warenty_from,
       CONVERT(VARCHAR, warenty_to, 103) AS warenty_to,
       installation_by, installation_location, cgmsc_log_printed, warranty_validity, manual_provided,
       opening_manual_provided, calibration_certificate_prov, org_warranty_card_rec, other_statutory,
       inticated_po_are_received,
       ISNULL(InstalationReportFile, '') AS InstalationReportFile,
       ISNULL(InstalationPhoto, '') AS InstalationPhoto,
       ISNULL(WarrantyCardFile, '') AS WarrantyCardFile,
       ISNULL(Challanfile, '') AS Challanfile
FROM dbo.receipt_item_details
WHERE receipt_id = @ReceiptId
ORDER BY item_detail_id";
                await using var linesCmd = new SqlCommand(linesSql, con);
                linesCmd.Parameters.AddWithValue("@ReceiptId", page.ReceiptId);
                await using var reader = await linesCmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    page.InstallationLines.Add(new DmeReceiptInstallationLineDto
                    {
                        ItemDetailId = ReadIntColumn(reader, "item_detail_id"),
                        IssueDetailId = ReadIntColumn(reader, "issue_detail_id"),
                        SerialNo = ReadStringColumn(reader, "make_no"),
                        WarrantyCertificateNo = ReadStringColumn(reader, "warranty_certificate_no"),
                        WarrantyCardNo = ReadStringColumn(reader, "warranty_card_no"),
                        ReceivedQty = ReadDecimalColumn(reader, "received_qty"),
                        InstallationDate = ReadStringColumn(reader, "installation_date"),
                        WarrantyFromDate = ReadStringColumn(reader, "warenty_from"),
                        WarrantyToDate = ReadStringColumn(reader, "warenty_to"),
                        InstallationBy = ReadStringColumn(reader, "installation_by"),
                        InstallationLocation = ReadStringColumn(reader, "installation_location"),
                        CgmscLogoPrinted = ReadStringColumn(reader, "cgmsc_log_printed"),
                        WarrantyValidity = ReadStringColumn(reader, "warranty_validity"),
                        ServiceManual = ReadStringColumn(reader, "manual_provided"),
                        OperatingManual = ReadStringColumn(reader, "opening_manual_provided"),
                        CalibrationCertificate = ReadStringColumn(reader, "calibration_certificate_prov"),
                        WarrantyCard = ReadStringColumn(reader, "org_warranty_card_rec"),
                        OtherStatutory = ReadStringColumn(reader, "other_statutory"),
                        PoDocuments = ReadStringColumn(reader, "inticated_po_are_received"),
                        HasInstallationReport = HasInstallationFileValue(
                            ReadStringColumn(reader, "InstalationReportFile")),
                        HasInstallationPhoto = HasInstallationFileValue(
                            ReadStringColumn(reader, "InstalationPhoto")),
                        HasWarrantyCard = HasInstallationFileValue(
                            ReadStringColumn(reader, "WarrantyCardFile")),
                        HasChallan = HasInstallationFileValue(
                            ReadStringColumn(reader, "Challanfile")),
                    });
                }
            }

            return page;
        }

        private static bool HasInstallationFileValue(string? value) =>
            !string.IsNullOrWhiteSpace(value) && !value.Trim().Equals("N", StringComparison.OrdinalIgnoreCase);

        private string ResolveLegacyVirtualPath(string virtualPath)
        {
            string relative = virtualPath.Trim();
            if (relative.StartsWith("~/", StringComparison.Ordinal))
                relative = relative[2..];
            else if (relative.StartsWith('/'))
                relative = relative.TrimStart('/');

            return Path.GetFullPath(Path.Combine(
                _emsRoleRoot,
                relative.Replace('/', Path.DirectorySeparatorChar)));
        }

        private static string GetInstallationContentType(string extension)
        {
            return extension.ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".pdf" => "application/pdf",
                _ => "application/octet-stream",
            };
        }

        private static int ReadIntColumn(SqlDataReader reader, params string[] columnNames)
        {
            foreach (string columnName in columnNames)
            {
                try
                {
                    int ordinal = reader.GetOrdinal(columnName);
                    if (!reader.IsDBNull(ordinal))
                        return Convert.ToInt32(reader.GetValue(ordinal));
                }
                catch (IndexOutOfRangeException)
                {
                }
            }

            return 0;
        }

        private static string ReadStringColumn(SqlDataReader reader, params string[] columnNames)
        {
            foreach (string columnName in columnNames)
            {
                try
                {
                    int ordinal = reader.GetOrdinal(columnName);
                    if (!reader.IsDBNull(ordinal))
                        return reader.GetValue(ordinal)?.ToString() ?? string.Empty;
                }
                catch (IndexOutOfRangeException)
                {
                }
            }

            return string.Empty;
        }

        private static decimal ReadDecimalColumn(SqlDataReader reader, params string[] columnNames)
        {
            foreach (string columnName in columnNames)
            {
                try
                {
                    int ordinal = reader.GetOrdinal(columnName);
                    if (!reader.IsDBNull(ordinal))
                        return Convert.ToDecimal(reader.GetValue(ordinal));
                }
                catch (IndexOutOfRangeException)
                {
                }
            }

            return 0;
        }

        private static bool TryParseLegacyDate(string? value, out DateTime result)
        {
            result = DateTime.MinValue;
            if (string.IsNullOrWhiteSpace(value) || value.Trim() == "-")
                return false;

            var formats = new[] { "dd/MM/yyyy", "d/M/yyyy", "yyyy-MM-dd" };
            return DateTime.TryParseExact(
                value.Trim(),
                formats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out result);
        }

        private static async Task<List<PoReceiptBatchDto>> LoadReceiptBatchesAsync(SqlConnection conn, int poId, int locationId)
        {
            const string sql = @"
SELECT d.Issue_id,
       CONVERT(VARCHAR, Tentative_Sdate, 103) AS Tentative_Sdate,
       CASE WHEN re.receipt_no IS NOT NULL THEN re.receipt_no ELSE '' END AS receipt_no,
       CASE
           WHEN re.status IS NOT NULL THEN CASE WHEN re.status = 'C' THEN 'Installation Completed' ELSE 'Installation Pending' END
           ELSE CASE WHEN d.status = 'C' THEN 'Receipt' ELSE 'Not Supplied' END
       END AS SupplyStatus,
       CONVERT(VARCHAR, dispatch_date, 103) AS dispatch_date,
       dispatch_no,
       SUM(i.Supplyqty) AS quantity,
       d.po_id,
       d.location_id,
       CASE WHEN re.recieved_date IS NULL THEN 'Not Receipt' ELSE CONVERT(VARCHAR, re.recieved_date, 103) END AS recieved_date,
       re.receipt_id
FROM dbo.SupplierDispatch d
INNER JOIN dbo.Issue_item_details i ON d.Issue_id = i.Issue_id
LEFT OUTER JOIN (
    SELECT r.issue_id, r.recieved_date, r.po_id, r.location_id, r.status, r.receipt_no, r.receipt_id
    FROM dbo.receipts r
    WHERE r.status = 'C'
) re ON re.issue_id = d.Issue_id AND re.po_id = d.po_id AND re.location_id = d.location_id
WHERE d.po_id = @PoId AND d.location_id = @LocationId
GROUP BY re.receipt_id, d.Issue_id, dispatch_date, Tentative_Sdate, d.status, dispatch_no,
         d.po_id, d.location_id, re.recieved_date, re.status, re.receipt_no";

            var list = new List<PoReceiptBatchDto>();
            await using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@PoId", poId);
            cmd.Parameters.AddWithValue("@LocationId", locationId);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                list.Add(new PoReceiptBatchDto
                {
                    IssueId = reader["Issue_id"]?.ToString() ?? string.Empty,
                    TentativeSupplyDate = reader["Tentative_Sdate"]?.ToString() ?? string.Empty,
                    ReceiptNo = reader["receipt_no"]?.ToString() ?? string.Empty,
                    SupplyStatus = reader["SupplyStatus"]?.ToString() ?? string.Empty,
                    DispatchDate = reader["dispatch_date"]?.ToString() ?? string.Empty,
                    DispatchNo = reader["dispatch_no"]?.ToString() ?? string.Empty,
                    SuppliedQty = reader["quantity"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["quantity"]),
                    PoId = reader["po_id"] != DBNull.Value ? Convert.ToInt32(reader["po_id"]) : 0,
                    LocationId = reader["location_id"] != DBNull.Value ? Convert.ToInt32(reader["location_id"]) : 0,
                    ReceiptDate = reader["recieved_date"]?.ToString() ?? string.Empty,
                    ReceiptId = reader["receipt_id"] == DBNull.Value ? null : Convert.ToInt32(reader["receipt_id"]),
                });
            }

            return list;
        }

        /// <summary>MasFileNo.aspx — financial year options for outward-no search.</summary>
        [HttpGet("file-no-years")]
        public async Task<IActionResult> GetFileNoYears()
        {
            const string sql = @"SELECT financial_year_id, year FROM dbo.mas_financial_year ORDER BY OrderDP DESC";
            var list = new List<KeyValuePair<int, string>>();

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    list.Add(new KeyValuePair<int, string>(
                        Convert.ToInt32(reader["financial_year_id"]),
                        reader["year"]?.ToString() ?? string.Empty));
                }
                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading financial years.", detail = ex.Message });
            }
        }

        /// <summary>MasFileNo.aspx — search PO by PO number or outward no + financial year.</summary>
        [HttpGet("file-no-search")]
        public async Task<IActionResult> SearchFileNo(
            [FromQuery] string? poNo = null,
            [FromQuery] string? outwardNo = null,
            [FromQuery] int? financialYearId = null)
        {
            string whereClause;
            if (!string.IsNullOrWhiteSpace(poNo))
            {
                whereClause = $"so.po_no LIKE '%{poNo.Trim().Replace("'", "''")}%'";
            }
            else if (!string.IsNullOrWhiteSpace(outwardNo) && financialYearId.HasValue && financialYearId.Value > 0)
            {
                whereClause = $"so.financial_year_id = '{financialYearId.Value}' AND so.outward_no = '{outwardNo.Trim().Replace("'", "''")}'";
            }
            else
            {
                return BadRequest(new { message = "Provide PO number or outward number with financial year." });
            }

            var sql = $@"
SELECT DISTINCT so.po_id AS ponoid, so.po_no AS pono, CONVERT(VARCHAR, so.po_date, 103) AS PODT,
mc.tender_no AS schemecode, m.item_code_as_per_tender AS itemcode,
s.name AS suppliername, s.supplier_id AS supplierid, ISNULL(so.fileNo, '-') AS fileNo,
CONVERT(VARCHAR, so.fileDT, 103) AS fileDT
FROM purchase_order so
INNER JOIN po_items OI ON oi.po_id = so.po_id
INNER JOIN masitems m ON m.item_id = oi.item_id
INNER JOIN tenders mc ON mc.tender_id = so.tender_id
INNER JOIN massuppliers s ON s.supplier_id = so.supplier_id
WHERE so.status NOT IN ('Incomplete', 'Waiting For Approval', 'Cancelled') AND {whereClause}";

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                await using var reader = await cmd.ExecuteReaderAsync();
                var list = new List<MasFileNoRowDto>();
                while (await reader.ReadAsync())
                {
                    list.Add(ReadMasFileNoRow(reader));
                }
                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error searching PO for file number.", detail = ex.Message });
            }
        }

        /// <summary>MasFileNo.aspx — POs that already have a file number.</summary>
        [HttpGet("file-no-list")]
        public async Task<IActionResult> GetFileNoList()
        {
            const string sql = @"
SELECT DISTINCT so.po_id AS ponoid, so.po_no AS pono, CONVERT(VARCHAR, so.po_date, 103) AS PODT,
mc.tender_no AS schemecode, m.item_code_as_per_tender AS itemcode,
s.name AS suppliername, s.supplier_id AS supplierid, ISNULL(so.fileNo, '-') AS fileNo,
CONVERT(VARCHAR, so.fileDT, 103) AS fileDT
FROM purchase_order so
INNER JOIN po_items OI ON oi.po_id = so.po_id
INNER JOIN masitems m ON m.item_id = oi.item_id
INNER JOIN tenders mc ON mc.tender_id = so.tender_id
INNER JOIN massuppliers s ON s.supplier_id = so.supplier_id
WHERE so.status NOT IN ('Incomplete', 'Waiting For Approval', 'Cancelled') AND so.fileNo IS NOT NULL";

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                await using var reader = await cmd.ExecuteReaderAsync();
                var list = new List<MasFileNoRowDto>();
                while (await reader.ReadAsync())
                {
                    list.Add(ReadMasFileNoRow(reader));
                }
                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading file number list.", detail = ex.Message });
            }
        }

        /// <summary>MasFileNo.aspx — save generated file number for a PO.</summary>
        [HttpPost("file-no-save")]
        public async Task<IActionResult> SaveFileNo([FromBody] MasFileNoSaveRequest request)
        {
            if (request.PoId <= 0)
                return BadRequest(new { message = "poId is required." });
            if (string.IsNullOrWhiteSpace(request.FileNo))
                return BadRequest(new { message = "Please Enter File No" });
            if (!DateTime.TryParse(request.FileDt, out DateTime fileDt))
                return BadRequest(new { message = "Please enter a valid file creation date." });

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                const string sql = @"UPDATE purchase_order SET fileNo = @FileNo, fileDT = @FileDt, FileEntryDT = GETDATE() WHERE po_id = @PoId";
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@FileNo", request.FileNo.Trim());
                cmd.Parameters.AddWithValue("@FileDt", fileDt.Date);
                cmd.Parameters.AddWithValue("@PoId", request.PoId);
                await cmd.ExecuteNonQueryAsync();
                return Ok(new { message = "Generated Successfully" });
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error saving file number.", detail = ex.Message });
            }
        }

        /// <summary>PORealloaction.aspx — header summary for a PO (by PoNoID).</summary>
        [HttpGet("po-reallocation/header")]
        public async Task<IActionResult> GetPoReallocationHeader([FromQuery] int poId)
        {
            if (poId <= 0)
                return BadRequest(new { message = "poId is required." });

            const string sql = @"
SELECT p.po_id, m.item_name, m.item_code_as_per_tender AS itemcode,
       CONVERT(VARCHAR, p.po_date, 103) AS po_date, s.name AS SupplierName,
       SUM(pi.quantity) AS poqty, dir.facility_aut_name, dir.facility_aut_id
FROM purchase_order p
INNER JOIN po_items pi ON pi.po_id = p.po_id
INNER JOIN masitems m ON m.item_id = pi.item_id
INNER JOIN massuppliers s ON s.supplier_id = p.supplier_id
INNER JOIN facility_aut dir ON dir.facility_aut_id = p.directorate_id
WHERE p.po_id = @PoId
GROUP BY p.po_id, m.item_name, m.item_code_as_per_tender, p.po_date, s.name,
         dir.facility_aut_name, dir.facility_aut_id";

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@PoId", poId);
                await using var reader = await cmd.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                    return NotFound(new { message = "PO not found." });

                return Ok(new PoReallocationHeaderDto
                {
                    PoId = poId,
                    ItemName = reader["item_name"]?.ToString() ?? string.Empty,
                    ItemCode = reader["itemcode"]?.ToString() ?? string.Empty,
                    PoNo = reader["po_no"]?.ToString() ?? string.Empty,
                    PoDate = reader["po_date"]?.ToString() ?? string.Empty,
                    SupplierName = reader["SupplierName"]?.ToString() ?? string.Empty,
                    TotalPoQty = reader["poqty"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["poqty"]),
                    DirectorateName = reader["facility_aut_name"]?.ToString() ?? string.Empty,
                    DirectorateId = reader["facility_aut_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["facility_aut_id"]),
                });
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading PO reallocation header.", detail = ex.Message });
            }
        }

        /// <summary>PORealloaction.aspx — consignee rows for the grid.</summary>
        [HttpGet("po-reallocation/rows")]
        public async Task<IActionResult> GetPoReallocationRows([FromQuery] int poId)
        {
            if (poId <= 0)
                return BadRequest(new { message = "poId is required." });

            const string sql = @"
SELECT p.po_id, p.po_item_id, p.consignee_id, p.indent_item_id, p.indent_id,
       p.INDENT_CONSOLIDATION_ID, l.location_name, p.quantity,
       ISNULL(sd.Issue_id, 0) AS Issue_id, ISNULL(ld.location_name, '') AS DLocation,
       ISNULL(r.receipt_id, 0) AS receipt_id, ISNULL(lr.location_name, '') AS Rlocation
FROM po_items p
INNER JOIN maslocations l ON l.location_id = p.consignee_id
LEFT OUTER JOIN SupplierDispatch sd ON sd.po_id = p.po_id AND sd.location_id = p.consignee_id
LEFT OUTER JOIN maslocations ld ON ld.location_id = sd.location_id
LEFT OUTER JOIN receipts r ON r.po_id = p.po_id AND r.location_id = p.consignee_id AND r.issue_id = sd.Issue_id
LEFT OUTER JOIN maslocations lr ON lr.location_id = r.location_id
WHERE p.po_id = @PoId";

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@PoId", poId);
                await using var reader = await cmd.ExecuteReaderAsync();
                var list = new List<PoReallocationRowDto>();
                while (await reader.ReadAsync())
                {
                    int receiptId = reader["receipt_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["receipt_id"]);
                    list.Add(new PoReallocationRowDto
                    {
                        PoId = reader["po_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["po_id"]),
                        PoItemId = reader["po_item_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["po_item_id"]),
                        ConsigneeId = reader["consignee_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["consignee_id"]),
                        IndentItemId = reader["indent_item_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["indent_item_id"]),
                        IndentId = reader["indent_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["indent_id"]),
                        IndentConsolidationId = reader["INDENT_CONSOLIDATION_ID"] == DBNull.Value ? 0 : Convert.ToInt32(reader["INDENT_CONSOLIDATION_ID"]),
                        LocationName = reader["location_name"]?.ToString() ?? string.Empty,
                        Quantity = reader["quantity"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["quantity"]),
                        IssueId = reader["Issue_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["Issue_id"]),
                        DLocation = reader["DLocation"]?.ToString() ?? string.Empty,
                        ReceiptId = receiptId,
                        RLocation = reader["Rlocation"]?.ToString() ?? string.Empty,
                        CanReallocate = receiptId == 0,
                    });
                }
                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading PO reallocation rows.", detail = ex.Message });
            }
        }

        /// <summary>PORealloaction.aspx — district dropdown options.</summary>
        [HttpGet("po-reallocation/districts")]
        public async Task<IActionResult> GetDistricts()
        {
            const string sql = @"SELECT DP_DistrictID, DBStart_Name_En FROM Districts ORDER BY DBStart_Name_En";
            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                await using var reader = await cmd.ExecuteReaderAsync();
                var list = new List<DistrictOptionDto>();
                while (await reader.ReadAsync())
                {
                    list.Add(new DistrictOptionDto
                    {
                        DistrictId = reader["DP_DistrictID"] == DBNull.Value ? 0 : Convert.ToInt32(reader["DP_DistrictID"]),
                        DistrictName = reader["DBStart_Name_En"]?.ToString() ?? string.Empty,
                    });
                }
                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading districts.", detail = ex.Message });
            }
        }

        /// <summary>PORealloaction.aspx — locations for a district within a directorate.</summary>
        [HttpGet("po-reallocation/locations")]
        public async Task<IActionResult> GetLocationsByDistrict([FromQuery] int districtId, [FromQuery] int authorityId)
        {
            if (districtId <= 0)
                return BadRequest(new { message = "districtId is required." });

            const string sql = @"
SELECT location_id, location_name FROM maslocations
WHERE DP_DistrictID = @DistrictId AND (@AuthorityId = 0 OR authority = @AuthorityId)
ORDER BY location_name";
            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@DistrictId", districtId);
                cmd.Parameters.AddWithValue("@AuthorityId", authorityId);
                await using var reader = await cmd.ExecuteReaderAsync();
                var list = new List<LocationOptionDto>();
                while (await reader.ReadAsync())
                {
                    list.Add(new LocationOptionDto
                    {
                        LocationId = reader["location_id"] == DBNull.Value ? 0 : Convert.ToInt32(reader["location_id"]),
                        LocationName = reader["location_name"]?.ToString() ?? string.Empty,
                    });
                }
                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading locations.", detail = ex.Message });
            }
        }

        /// <summary>PORealloaction.aspx — reallocation history grid.</summary>
        [HttpGet("po-reallocation/history")]
        public async Task<IActionResult> GetPoReallocationHistory([FromQuery] int poId)
        {
            if (poId <= 0)
                return BadRequest(new { message = "poId is required." });

            const string sql = @"
SELECT p.po_no, oldl.location_name AS oldLocation, upL.location_name AS newLocation,
       CONVERT(VARCHAR, pa.entryDT, 103) AS entryDT, pa.remark, '.pdf' AS ext,
       pa.doc_id AS extensionId, pa.doc_id AS path
FROM PO_Reallocation pa
INNER JOIN purchase_order p ON p.po_id = pa.po_id
INNER JOIN maslocations oldl ON oldl.location_id = pa.PrevLocationid
INNER JOIN maslocations upL ON upL.location_id = pa.UpLocationid
WHERE p.po_id = @PoId AND pa.UpdateCat = 'Reallocation'
ORDER BY pa.entryDT DESC";

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@PoId", poId);
                await using var reader = await cmd.ExecuteReaderAsync();
                var list = new List<PoReallocationHistoryRowDto>();
                while (await reader.ReadAsync())
                {
                    list.Add(new PoReallocationHistoryRowDto
                    {
                        PoNo = reader["po_no"]?.ToString() ?? string.Empty,
                        OldLocation = reader["oldLocation"]?.ToString() ?? string.Empty,
                        NewLocation = reader["newLocation"]?.ToString() ?? string.Empty,
                        Remark = reader["remark"]?.ToString() ?? string.Empty,
                        EntryDate = reader["entryDT"]?.ToString() ?? string.Empty,
                        ExtensionId = reader["extensionId"] == DBNull.Value ? 0 : Convert.ToInt32(reader["extensionId"]),
                        Path = reader["path"]?.ToString() ?? string.Empty,
                        Ext = reader["ext"]?.ToString() ?? string.Empty,
                    });
                }
                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading reallocation history.", detail = ex.Message });
            }
        }

        /// <summary>PORealloaction.aspx BtnReallocate_Click — apply reallocation for checked rows + store approval PDF.</summary>

        //[HttpPost("po-reallocation")]
        //public async Task<IActionResult> SavePoReallocation(
        //    [FromForm] int poId,
        //    [FromForm] string remark,
        //    [FromForm] string items,
        //    [FromForm] IFormFile? file)
        [HttpPost("po-reallocation")]
        [RequestSizeLimit(FileValidationHelper.MaxPdfSizeBytes + 1024)]
        public async Task<IActionResult> SavePoReallocation(
            [FromForm] int poId,
            [FromForm] string remark,
            [FromForm] string items,
            IFormFile? file)
        {
            if (poId <= 0)
                return BadRequest(new { message = "poId is required." });
            if (string.IsNullOrWhiteSpace(items))
                return BadRequest(new { message = "Select at least one row." });

            if (!FileValidationHelper.ValidatePdf(file, out var fileErr, maxSizeBytes: FileValidationHelper.MaxPdfSizeBytes))
                return BadRequest(new { message = fileErr });

            remark = InputSanitizer.Sanitize(remark, 1000);

            List<PoReallocationSaveItemDto>? parsedItems;
            try
            {
                parsedItems = System.Text.Json.JsonSerializer.Deserialize<List<PoReallocationSaveItemDto>>(items);
            }
            catch (System.Text.Json.JsonException)
            {
                return BadRequest(new { message = "Invalid items payload." });
            }

            if (parsedItems == null || parsedItems.Count == 0)
                return BadRequest(new { message = "No Checkbox is selected." });

            foreach (var item in parsedItems)
            {
                if (item.NewLocationId <= 0)
                    return BadRequest(new { message = "Please Select Location." });
            }

            try
            {
                byte[] fileBytes;
                await using (var ms = new MemoryStream())
                {
                    await file.CopyToAsync(ms);
                    fileBytes = ms.ToArray();
                }

                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();

                foreach (var item in parsedItems)
                {
                    // Update indent facility
                    const string updateIndent = @"
UPDATE indent SET facility_id = @NewLocationId
WHERE facility_id = @ConsigneeId AND indent_id = @IndentId AND indent_consolidation_id = @IndentConsolidationId";
                    await using (var cmd = new SqlCommand(updateIndent, conn))
                    {
                        cmd.Parameters.AddWithValue("@NewLocationId", item.NewLocationId);
                        cmd.Parameters.AddWithValue("@ConsigneeId", item.ConsigneeId);
                        cmd.Parameters.AddWithValue("@IndentId", item.IndentId);
                        cmd.Parameters.AddWithValue("@IndentConsolidationId", item.IndentConsolidationId);
                        await cmd.ExecuteNonQueryAsync();
                    }

                    // Update supplier dispatch (only when a dispatch exists)
                    if (item.IssueId != 0)
                    {
                        const string updateDispatch = @"
UPDATE SupplierDispatch SET location_id = @NewLocationId
WHERE location_id = @ConsigneeId AND po_id = @PoId AND Issue_id = @IssueId";
                        await using (var cmd = new SqlCommand(updateDispatch, conn))
                        {
                            cmd.Parameters.AddWithValue("@NewLocationId", item.NewLocationId);
                            cmd.Parameters.AddWithValue("@ConsigneeId", item.ConsigneeId);
                            cmd.Parameters.AddWithValue("@PoId", item.PoId);
                            cmd.Parameters.AddWithValue("@IssueId", item.IssueId);
                            await cmd.ExecuteNonQueryAsync();
                        }
                    }

                    // Update PO items consignee
                    const string updatePoItems = @"
UPDATE po_items SET consignee_id = @NewLocationId
WHERE consignee_id = @ConsigneeId AND po_id = @PoId AND po_item_id = @PoItemId";
                    await using (var cmd = new SqlCommand(updatePoItems, conn))
                    {
                        cmd.Parameters.AddWithValue("@NewLocationId", item.NewLocationId);
                        cmd.Parameters.AddWithValue("@ConsigneeId", item.ConsigneeId);
                        cmd.Parameters.AddWithValue("@PoId", item.PoId);
                        cmd.Parameters.AddWithValue("@PoItemId", item.PoItemId);
                        await cmd.ExecuteNonQueryAsync();
                    }

                    // Insert reallocation record
                    const string insertRealloc = @"
INSERT INTO PO_Reallocation(po_id, po_item_id, remark, PrevLocationid, UpLocationid, EntryDT, UpdateCat)
VALUES(@PoId, @PoItemId, @Remark, @ConsigneeId, @NewLocationId, GETDATE(), 'Reallocation')";
                    await using (var cmd = new SqlCommand(insertRealloc, conn))
                    {
                        cmd.Parameters.AddWithValue("@PoId", item.PoId);
                        cmd.Parameters.AddWithValue("@PoItemId", item.PoItemId);
                        cmd.Parameters.AddWithValue("@Remark", string.IsNullOrWhiteSpace(remark) ? DBNull.Value : remark.Trim());
                        cmd.Parameters.AddWithValue("@ConsigneeId", item.ConsigneeId);
                        cmd.Parameters.AddWithValue("@NewLocationId", item.NewLocationId);
                        await cmd.ExecuteNonQueryAsync();
                    }
                }

                // Store approval PDF in Mongo (PORealloaction collection keyed by extensionId)
                int relocCount = 0;
                const string countSql = @"SELECT COUNT(RelocID) FROM PO_Reallocation WHERE po_id = @PoId";
                await using (var countCmd = new SqlCommand(countSql, conn))
                {
                    countCmd.Parameters.AddWithValue("@PoId", poId);
                    var count = await countCmd.ExecuteScalarAsync();
                    relocCount = count == null || count == DBNull.Value ? 0 : Convert.ToInt32(count);
                }
                int docId = relocCount + 1;

                await _mongoService.UpsertReallocationFile(docId, fileBytes, ".pdf");

                const string updateDoc = @"
UPDATE PO_Reallocation SET FileName = @DocId, doc_id = @DocId, doc_Name = @DocName
WHERE po_id = @PoId AND FileName IS NULL";
                await using (var docCmd = new SqlCommand(updateDoc, conn))
                {
                    docCmd.Parameters.AddWithValue("@DocId", docId);
                    docCmd.Parameters.AddWithValue("@DocName", $"{poId}_{docId}_ReAlloc");
                    docCmd.Parameters.AddWithValue("@PoId", poId);
                    await docCmd.ExecuteNonQueryAsync();
                }

                return Ok(new { message = "Reallocation has been Saved Successfully" });
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error saving reallocation.", detail = ex.Message });
            }
        }

        /// <summary>DisplayPOAllocationFile.ashx — download reallocation approval PDF from Mongo.</summary>
        [HttpGet("po-reallocation/file/{docId:int}")]
        public async Task<IActionResult> DownloadReallocationFile(int docId)
        {
            try
            {
                var mongoFile = await _mongoService.GetReallocationFile(docId);
                if (mongoFile == null || mongoFile.ExtFile == null || mongoFile.ExtFile.Length == 0)
                    return NotFound(new { message = "File not found." });

                string ext = string.IsNullOrWhiteSpace(mongoFile.Ext) ? ".pdf" : mongoFile.Ext;
                string contentType = ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? "application/pdf" : "application/octet-stream";
                return File(mongoFile.ExtFile, contentType, $"POReallocation_{docId}{ext}");
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Error downloading file.", detail = ex.Message });
            }
        }

        /// <summary>EMSPOAmmendment.aspx fillpos — header summary for a PO.</summary>
        [HttpGet("po-amendment/header")]
        public async Task<IActionResult> GetPoAmendmentHeader([FromQuery] int poId)
        {
            if (poId <= 0)
                return BadRequest(new { message = "poId is required." });

            const string sql = @"
SELECT p.po_id, m.item_name, m.item_code_as_per_tender AS itemcode,
       t.tender_no AS SchemeName, f.year AS AccYear, s.name AS SupplierName,
       p.po_no, CONVERT(VARCHAR, p.po_date, 103) AS PoDate,
       CONVERT(VARCHAR, p.soissueDT, 103) AS soissueDT, ISNULL(p.outward_no, '') AS outward_no,
       SUM(pi.quantity) AS poqty,
       ROUND(SUM(pi.quantity) * pi.basicrate, 0) + ROUND(SUM(pi.quantity) * pi.basicrate * pi.percentage / 100, 0) AS poValue,
       MAX(pi.basicrate) AS basicrate, MAX(pi.percentage) AS percentvalue,
       ROUND(MAX(pi.basicrate) + (MAX(pi.basicrate) * MAX(pi.percentage) / 100), 2) AS finalrate
FROM purchase_order p
INNER JOIN po_items pi ON pi.po_id = p.po_id
INNER JOIN tenders t ON t.tender_id = p.tender_id
INNER JOIN masitems m ON m.item_id = pi.item_id
INNER JOIN mas_financial_year f ON f.financial_year_id = p.financial_year_id
INNER JOIN massuppliers s ON s.supplier_id = p.supplier_id
WHERE p.po_id = @PoId
GROUP BY p.po_id, m.item_name, m.item_code_as_per_tender, t.tender_no, f.year, s.name,
         p.po_no, p.po_date, p.soissueDT, p.outward_no, pi.basicrate, pi.percentage";

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@PoId", poId);
                await using var reader = await cmd.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                    return NotFound(new { message = "PO not found." });

                return Ok(new PoAmendmentHeaderDto
                {
                    PoId = poId,
                    ItemName = reader["item_name"]?.ToString() ?? string.Empty,
                    ItemCode = reader["itemcode"]?.ToString() ?? string.Empty,
                    SchemeName = reader["SchemeName"]?.ToString() ?? string.Empty,
                    AccYear = reader["AccYear"]?.ToString() ?? string.Empty,
                    PoNo = reader["po_no"]?.ToString() ?? string.Empty,
                    PoDate = reader["PoDate"]?.ToString() ?? string.Empty,
                    SoIssueDt = reader["soissueDT"]?.ToString() ?? string.Empty,
                    OutwardNo = reader["outward_no"]?.ToString() ?? string.Empty,
                    SupplierName = reader["SupplierName"]?.ToString() ?? string.Empty,
                    TotalPoQty = reader["poqty"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["poqty"]),
                    PoValue = reader["poValue"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["poValue"]),
                    BasicRate = reader["basicrate"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["basicrate"]),
                    GstPercent = reader["percentvalue"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["percentvalue"]),
                    FinalRate = reader["finalrate"] == DBNull.Value ? 0 : Convert.ToDecimal(reader["finalrate"]),
                });
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading PO amendment header.", detail = ex.Message });
            }
        }

        /// <summary>EMSPOAmmendment.aspx fillamendment — amendment types.</summary>
        [HttpGet("po-amendment/types")]
        public async Task<IActionResult> GetPoAmendmentTypes()
        {
            const string sql = @"SELECT amendid, AmenmentType FROM masamendment";
            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                await using var reader = await cmd.ExecuteReaderAsync();
                var list = new List<PoAmendmentTypeDto>();
                while (await reader.ReadAsync())
                {
                    list.Add(new PoAmendmentTypeDto
                    {
                        AmendId = reader["amendid"] == DBNull.Value ? 0 : Convert.ToInt32(reader["amendid"]),
                        AmenmentType = reader["AmenmentType"]?.ToString() ?? string.Empty,
                    });
                }
                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading amendment types.", detail = ex.Message });
            }
        }

        /// <summary>EMSPOAmmendment.aspx fillgrid — amendment history.</summary>
        [HttpGet("po-amendment/history")]
        public async Task<IActionResult> GetPoAmendmentHistory([FromQuery] int poId)
        {
            if (poId <= 0)
                return BadRequest(new { message = "poId is required." });

            const string sql = @"
SELECT po.po_no, CONVERT(VARCHAR, poi.amenddate, 103) AS amenddate, poi.Nasti_LetterNo,
       poi.remarks, poi.FileName, poi.po_ammdid, '.pdf' AS ext
FROM PODTAmendment poi
INNER JOIN purchase_order po ON po.po_id = poi.po_id
WHERE poi.filename IS NOT NULL AND po.po_id = @PoId
ORDER BY poi.entryDT DESC";

            try
            {
                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@PoId", poId);
                await using var reader = await cmd.ExecuteReaderAsync();
                var list = new List<PoAmendmentHistoryRowDto>();
                while (await reader.ReadAsync())
                {
                    list.Add(new PoAmendmentHistoryRowDto
                    {
                        PoAmmdId = reader["po_ammdid"] == DBNull.Value ? 0 : Convert.ToInt32(reader["po_ammdid"]),
                        PoNo = reader["po_no"]?.ToString() ?? string.Empty,
                        AmendDate = reader["amenddate"]?.ToString() ?? string.Empty,
                        NastiLetterNo = reader["Nasti_LetterNo"]?.ToString() ?? string.Empty,
                        Remark = reader["remarks"]?.ToString() ?? string.Empty,
                        FileName = reader["FileName"]?.ToString() ?? string.Empty,
                        Ext = reader["ext"]?.ToString() ?? string.Empty,
                    });
                }
                return Ok(list);
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading amendment history.", detail = ex.Message });
            }
        }

        /// <summary>EMSPOAmmendment.aspx lbtnUpdateHeaderInfo_Click — save amendment + upload PDF.</summary>
        [HttpPost("po-amendment")]
        //public async Task<IActionResult> SavePoAmendment(
        //    [FromForm] int poId,
        //    [FromForm] string dispatchNo,
        //    [FromForm] string amendDate,
        //    [FromForm] string prevSoIssueDt,
        //    [FromForm] string prevSoIssueNo,
        //    [FromForm] string remarks,
        //    [FromForm] int amendTypeId,
        //    [FromForm] string isReprintReq,
        //    [FromForm] IFormFile? file)
        public async Task<IActionResult> SavePoAmendment(
            [FromForm] int poId,
            [FromForm] string dispatchNo,
            [FromForm] string amendDate,
            [FromForm] string prevSoIssueDt,
            [FromForm] string prevSoIssueNo,
            [FromForm] string remarks,
            [FromForm] int amendTypeId,
            [FromForm] string isReprintReq,
            IFormFile? file)
        {
            if (poId <= 0)
                return BadRequest(new { message = "poId is required." });
            if (amendTypeId <= 0)
                return BadRequest(new { message = "Select Amendment Type." });
            if (string.IsNullOrWhiteSpace(amendDate))
                return BadRequest(new { message = "Amendment date is required." });

            remarks = InputSanitizer.Sanitize(remarks, 1000);
            if (string.IsNullOrWhiteSpace(remarks))
                return BadRequest(new { message = "Remark should not be empty." });

            dispatchNo = InputSanitizer.Sanitize(dispatchNo, 100);
            prevSoIssueNo = InputSanitizer.Sanitize(prevSoIssueNo, 100);

            if (!FileValidationHelper.ValidatePdf(file, out var fileErr, maxSizeBytes: FileValidationHelper.MaxPdfSizeBytes))
                return BadRequest(new { message = fileErr });

            if (!DateTime.TryParse(amendDate, out DateTime amendDt))
                return BadRequest(new { message = "Invalid amendment date." });
            if (amendDt > DateTime.Now)
                return BadRequest(new { message = "You cannot select greater than today's date." });

            DateTime poDate;
            try
            {
                poDate = GetSoIssueDateAsync(poId, prevSoIssueDt);
            }
            catch (Exception)
            {
                poDate = amendDt;
            }
            if (amendDt < poDate)
                return BadRequest(new { message = "You cannot select less than PO Date." });

            try
            {
                byte[] fileBytes;
                await using (var ms = new MemoryStream())
                {
                    await file.CopyToAsync(ms);
                    fileBytes = ms.ToArray();
                }

                await using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();

                string isReprint = string.IsNullOrWhiteSpace(isReprintReq) ? "N" : (isReprintReq.ToUpperInvariant() == "Y" ? "Y" : "N");
                string sanitizedRemarks = remarks.Trim().Replace("'", "''");
                string sanitizedDispatch = dispatchNo.Trim().Replace("'", "''");
                string prevNo = string.IsNullOrWhiteSpace(prevSoIssueNo) ? "0" : prevSoIssueNo.Trim().Replace("'", "''");
                string prevDtSql = string.IsNullOrWhiteSpace(prevSoIssueDt)
                    ? "NULL"
                    : "'" + prevSoIssueDt.Replace("'", "''") + "'";

                string insertSql = $@"
INSERT INTO PODTAmendment(po_id, Nasti_LetterNo, amenddate, entryDT, Prev_SoissueDT, Prev_SoissueNo,
                          Remarks, amendid, IsReprintReq)
VALUES({poId}, '{sanitizedDispatch}', '{amendDt:yyyy-MM-dd HH:mm:ss}', GETDATE(), {prevDtSql},
       {prevNo}, '{sanitizedRemarks}', {amendTypeId}, '{isReprint}')";
                await using (var cmd = new SqlCommand(insertSql, conn))
                {
                    await cmd.ExecuteNonQueryAsync();
                }

                int poAmmdId = 0;
                const string getIdSql = @"SELECT MAX(po_ammdid) FROM PODTAmendment WHERE po_id = @PoId AND FileName IS NULL";
                await using (var getIdCmd = new SqlCommand(getIdSql, conn))
                {
                    getIdCmd.Parameters.AddWithValue("@PoId", poId);
                    var result = await getIdCmd.ExecuteScalarAsync();
                    poAmmdId = result == null || result == DBNull.Value ? 0 : Convert.ToInt32(result);
                }

                if (poAmmdId <= 0)
                    return StatusCode(500, new { message = "Could not determine amendment id." });

                if (isReprint == "Y")
                {
                    const string updatePo = @"
UPDATE purchase_order SET po_ammid = @PoAmmdId, status = 'Waiting For Approval',
       soissueDT = NULL, outward_no = NULL WHERE po_id = @PoId";
                    await using (var cmd = new SqlCommand(updatePo, conn))
                    {
                        cmd.Parameters.AddWithValue("@PoAmmdId", poAmmdId);
                        cmd.Parameters.AddWithValue("@PoId", poId);
                        await cmd.ExecuteNonQueryAsync();
                    }
                }

                // Store PDF in Mongo (POAmendment collection keyed by po_ammdid)
                string filenameIns = $"POAmend{poId}{poAmmdId}";
                await _mongoService.UpsertPoAmendmentFile(poAmmdId, fileBytes, ".pdf", filenameIns);

                const string updateFileName = @"UPDATE PODTAmendment SET FileName = @FileName WHERE po_ammdid = @PoAmmdId";
                await using (var cmd = new SqlCommand(updateFileName, conn))
                {
                    cmd.Parameters.AddWithValue("@FileName", filenameIns);
                    cmd.Parameters.AddWithValue("@PoAmmdId", poAmmdId);
                    await cmd.ExecuteNonQueryAsync();
                }

                const string updateSoIssue = @"UPDATE purchase_order SET soissueDT = @AmendDt WHERE po_id = @PoId";
                await using (var cmd = new SqlCommand(updateSoIssue, conn))
                {
                    cmd.Parameters.AddWithValue("@AmendDt", amendDt);
                    cmd.Parameters.AddWithValue("@PoId", poId);
                    await cmd.ExecuteNonQueryAsync();
                }

                return Ok(new { message = "Saved Successfully" });
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error saving amendment.", detail = ex.Message });
            }
        }

        /// <summary>DisplayPOAmendFile.ashx — download amendment PDF from Mongo.</summary>
        [HttpGet("po-amendment/file/{poAmmdId:int}")]
        public async Task<IActionResult> DownloadPoAmendmentFile(int poAmmdId)
        {
            try
            {
                var mongoFile = await _mongoService.GetPoAmendmentFile(poAmmdId);
                if (mongoFile == null || mongoFile.FilePath == null || mongoFile.FilePath.Length == 0)
                    return NotFound(new { message = "File not found." });

                string ext = string.IsNullOrWhiteSpace(mongoFile.Ext) ? ".pdf" : mongoFile.Ext;
                string contentType = ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? "application/pdf" : "application/octet-stream";
                return File(mongoFile.FilePath, contentType, $"POAmendment_{poAmmdId}{ext}");
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Error downloading file.", detail = ex.Message });
            }
        }

        private DateTime GetSoIssueDateAsync(int poId, string prevSoIssueDt)
        {
            // Legacy: uses soissueDT if present else po_date for the "PO date" comparison.
            if (DateTime.TryParse(prevSoIssueDt, out DateTime parsed))
                return parsed;
            return DateTime.MinValue;
        }

        private static MasFileNoRowDto ReadMasFileNoRow(SqlDataReader reader)
        {
            return new MasFileNoRowDto
            {
                PoId = reader["ponoid"] == DBNull.Value ? 0 : Convert.ToInt32(reader["ponoid"]),
                PoNo = reader["pono"]?.ToString() ?? string.Empty,
                PoDate = reader["PODT"]?.ToString() ?? string.Empty,
                SchemeCode = reader["schemecode"]?.ToString() ?? string.Empty,
                ItemCode = reader["itemcode"]?.ToString() ?? string.Empty,
                SupplierName = reader["suppliername"]?.ToString() ?? string.Empty,
                SupplierId = reader["supplierid"] == DBNull.Value ? 0 : Convert.ToInt32(reader["supplierid"]),
                FileNo = reader["fileNo"]?.ToString() ?? string.Empty,
                FileDt = reader["fileDT"]?.ToString() ?? string.Empty,
            };
        }
    }
}
