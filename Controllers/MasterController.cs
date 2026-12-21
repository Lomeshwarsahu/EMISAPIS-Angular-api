using EMISAPIS.DTOS;
using EMISAPIS.Helpers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace EMISAPIS.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class MasterController : ControllerBase
    {
        private readonly IConfiguration _config;
        private readonly IWebHostEnvironment _env;

        public MasterController(IConfiguration config, IWebHostEnvironment env)
        {
            _config = config;
            _env = env;
        }

        private string ConnStr() => _config.GetConnectionString("DefaultConnection")!;

        #region DHS Facility Users Locations

        [HttpGet("districts")]
        public async Task<IActionResult> GetDistricts()
        {
            var list = new List<DistrictDto>();
            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();
            using var cmd = new SqlCommand("SELECT DP_DistrictID, DBStart_Name_En FROM Districts ORDER BY DBStart_Name_En", conn);
            using var dr = await cmd.ExecuteReaderAsync();
            while (await dr.ReadAsync())
            {
                list.Add(new DistrictDto
                {
                    DP_DistrictID = Convert.ToInt32(dr["DP_DistrictID"]),
                    DBStart_Name_En = dr["DBStart_Name_En"]?.ToString() ?? string.Empty
                });
            }
            return Ok(list);
        }

        [HttpGet("facility-types")]
        public async Task<IActionResult> GetFacilityTypes([FromQuery] int authority = 0)
        {
            var list = new List<FacilityTypeDto>();
            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();
            var sql = authority > 0
                ? "SELECT facility_type_id, facility_type_name FROM facility_type WHERE authority = @authority ORDER BY facility_type_name"
                : "SELECT facility_type_id, facility_type_name FROM facility_type ORDER BY facility_type_name";
            using var cmd = new SqlCommand(sql, conn);
            if (authority > 0) cmd.Parameters.AddWithValue("@authority", authority);
            using var dr = await cmd.ExecuteReaderAsync();
            while (await dr.ReadAsync())
            {
                list.Add(new FacilityTypeDto
                {
                    FacilityTypeId = Convert.ToInt32(dr["facility_type_id"]),
                    FacilityTypeName = dr["facility_type_name"]?.ToString() ?? string.Empty
                });
            }
            return Ok(list);
        }

        [HttpPost("dhs-facility-grid")]
        public async Task<IActionResult> GetDHSFacilityGrid([FromBody] DHSFacilityGridRequest req)
        {
            var list = new List<DHSFacilityGridDto>();
            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();

            var sql = @"SELECT f.facility_type_id, f.authority, f.location_id, f.location_name,
                        d.DBStart_Name_En as District, u.user_id, u.e_mail_id, u.StoreNo, u.StoreName
                        FROM maslocations f
                        INNER JOIN facility_type ft ON ft.facility_type_id = f.facility_type_id
                        LEFT OUTER JOIN Districts d ON d.DP_DistrictID = f.DP_DistrictID
                        LEFT OUTER JOIN users u ON u.location_id = f.location_id
                        WHERE f.facility_type_id = @ftId AND f.DP_DistrictID = @distId
                        ORDER BY d.DBStart_Name_En";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@ftId", req.FacilityTypeId);
            cmd.Parameters.AddWithValue("@distId", req.DistrictId);
            using var dr = await cmd.ExecuteReaderAsync();
            while (await dr.ReadAsync())
            {
                list.Add(new DHSFacilityGridDto
                {
                    FacilityTypeId = Convert.ToInt32(dr["facility_type_id"]),
                    Authority = dr["authority"] == DBNull.Value ? 0 : Convert.ToInt32(dr["authority"]),
                    LocationId = Convert.ToInt32(dr["location_id"]),
                    LocationName = dr["location_name"]?.ToString() ?? string.Empty,
                    District = dr["District"]?.ToString() ?? string.Empty,
                    UserId = dr["user_id"] == DBNull.Value ? 0 : Convert.ToInt32(dr["user_id"]),
                    EmailId = dr["e_mail_id"]?.ToString() ?? string.Empty,
                    StoreNo = dr["StoreNo"]?.ToString() ?? string.Empty,
                    StoreName = dr["StoreName"]?.ToString() ?? string.Empty
                });
            }
            return Ok(list);
        }

        [HttpPost("dhs-add-facility-user")]
        public async Task<IActionResult> AddFacilityUser([FromBody] AddFacilityUserRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.EmailId))
                return BadRequest("Email is required");

            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();

            using (var dupCmd = new SqlCommand(
                "SELECT COUNT(*) FROM users WHERE LTRIM(RTRIM(e_mail_id)) = @email OR location_id = @locId", conn))
            {
                dupCmd.Parameters.AddWithValue("@email", req.EmailId.Trim());
                dupCmd.Parameters.AddWithValue("@locId", req.LocationId);
                if (Convert.ToInt32(await dupCmd.ExecuteScalarAsync()) > 0)
                    return BadRequest(new { message = "This Login ID already exists, or the location already has a User ID" });
            }

            // DME Facility is role 9 under authority 12. Other facilities retain the FU defaults.
            var sql = @"INSERT INTO users (user_name, e_mail_id, password, passcommon, user_type, designation,
                                           location_id, pmis, hrms, ems, authority, roleid)
                        SELECT l.location_name, @email, @password, @password,
                               CASE WHEN l.authority = 12 THEN 'DME' ELSE 'FU' END, 'Facility',
                               l.location_id, 'F', 'F', 'T',
                               CASE WHEN l.authority = 12 THEN 12 END,
                               CASE WHEN l.authority = 12 THEN 9 END
                        FROM maslocations l WHERE l.location_id = @locId AND l.location_name IS NOT NULL";
            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@email", req.EmailId.Trim());
            cmd.Parameters.AddWithValue("@password", "salt{yls3DI1n}hash{uTr9CjqETs4TWI85p3sij5xg2Vo=}");
            cmd.Parameters.AddWithValue("@locId", req.LocationId);
            if (await cmd.ExecuteNonQueryAsync() == 0)
                return BadRequest(new { message = "Location not found" });

            return Ok(new { message = "Saved Successfully" });
        }

        #endregion

        #region Health Facility Details (NodleMaster)

        [HttpGet("nodle-master-grid")]
        public async Task<IActionResult> GetNodleMasterGrid([FromQuery] int userId)
        {
            var list = new List<NodleMasterGridDto>();
            if (userId <= 0) return Ok(list);

            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();

            var sql = @"SELECT d.DBStart_Name_En, m.location_id, m.location_name,
                        ft.facility_type_name, u.e_mail_id as User_Id, u.storeOfficerMob, u.emailID,
                        u.USER_ID as UserId, nd.id as NodleId, nd.name, nd.designation, nd.Mobileno, nd.emailid
                        FROM maslocations m
                        INNER JOIN facility_type ft ON ft.facility_type_id = m.facility_type_id
                        INNER JOIN Districts d ON d.DP_DistrictID = m.DP_DistrictID
                        INNER JOIN users u ON u.location_id = m.location_id
                        LEFT OUTER JOIN (
                            SELECT id, USER_ID, name, designation, Mobileno, emailid FROM NodleMaster WHERE Isactive = 'Y'
                        ) nd ON nd.user_id = u.user_id
                        WHERE m.authority = 5 AND ft.facility_type_id NOT IN (13)
                        AND m.DP_DistrictID IN (
                            SELECT l.DP_DistrictID FROM users u
                            INNER JOIN maslocations l ON l.location_id = u.location_id
                            WHERE u.user_id = @userId
                        )
                        ORDER BY m.DP_DistrictID, ft.facility_type_id";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@userId", userId);
            using var dr = await cmd.ExecuteReaderAsync();
            while (await dr.ReadAsync())
            {
                list.Add(new NodleMasterGridDto
                {
                    DistrictName = dr["DBStart_Name_En"]?.ToString() ?? string.Empty,
                    LocationId = Convert.ToInt32(dr["location_id"]),
                    LocationName = dr["location_name"]?.ToString() ?? string.Empty,
                    FacilityTypeName = dr["facility_type_name"]?.ToString() ?? string.Empty,
                    UserEmail = dr["User_Id"]?.ToString() ?? string.Empty,
                    StoreOfficerMob = dr["storeOfficerMob"]?.ToString() ?? string.Empty,
                    EmailID = dr["emailID"]?.ToString() ?? string.Empty,
                    UserId = Convert.ToInt32(dr["UserId"]),
                    NodleId = dr["NodleId"] == DBNull.Value ? 0 : Convert.ToInt32(dr["NodleId"]),
                    NodleName = dr["name"]?.ToString() ?? string.Empty,
                    NodleDesignation = dr["designation"]?.ToString() ?? string.Empty,
                    NodleMobile = dr["Mobileno"]?.ToString() ?? string.Empty,
                    NodleEmail = dr["emailid"]?.ToString() ?? string.Empty
                });
            }
            return Ok(list);
        }

        [HttpPost("nodle-master-save")]
        public async Task<IActionResult> SaveNodleMaster([FromBody] NodleMasterSaveRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.Designation)
                || string.IsNullOrWhiteSpace(req.EmailId) || string.IsNullOrWhiteSpace(req.MobileNo))
                return BadRequest("All fields are required");

            if (!IsValidMobileNo(req.MobileNo))
                return BadRequest("Not a valid Mobile No, Must be Start with 5,6,7,8 or 9");

            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();

            var sql = @"INSERT INTO NodleMaster (user_id, Name, Designation, Emailid, MobileNO, EntryDate, Isactive)
                        VALUES (@userId, @name, @designation, @emailid, @mobileno, GETDATE(), 'Y')";
            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@userId", req.UserId);
            cmd.Parameters.AddWithValue("@name", req.Name);
            cmd.Parameters.AddWithValue("@designation", req.Designation);
            cmd.Parameters.AddWithValue("@emailid", req.EmailId);
            cmd.Parameters.AddWithValue("@mobileno", req.MobileNo);
            await cmd.ExecuteNonQueryAsync();

            return Ok(new { message = "Save Successfully" });
        }

        [HttpPost("nodle-master-delete")]
        public async Task<IActionResult> DeleteNodleMaster([FromBody] NodleMasterDeleteRequest req)
        {
            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();
            using var cmd = new SqlCommand("UPDATE NodleMaster SET Isactive = 'N' WHERE id = @id", conn);
            cmd.Parameters.AddWithValue("@id", req.Id);
            await cmd.ExecuteNonQueryAsync();
            return Ok(new { message = "Deleted Successfully" });
        }

        private static bool IsValidMobileNo(string mobNo)
        {
            if (string.IsNullOrEmpty(mobNo)) return false;
            var first = mobNo[0];
            return first == '5' || first == '6' || first == '7' || first == '8' || first == '9';
        }

        #endregion

        #region Item Specification

        /// <summary>
        /// masitems differs between DBs: server/legacy EMS has maseqpcat + eqpcatid + CME_EEL,
        /// older EMIS copies only mascategory + categoryId + iseel. Resolve once per request.
        /// </summary>
        private static async Task<(ReportSpecificationSchema Cat, string? EelColumn)> ResolveEelSchemaAsync(SqlConnection conn)
        {
            var cat = await ReportSpecificationSchemaResolver.ResolveAsync(conn);
            if (cat.HasCmeEelColumn) return (cat, "CME_EEL");
            using var cmd = new SqlCommand("SELECT COL_LENGTH('dbo.masitems', 'iseel')", conn);
            return (cat, await cmd.ExecuteScalarAsync() is DBNull or null ? null : "iseel");
        }

        [HttpGet("eqp-categories")]
        public async Task<IActionResult> GetEqpCategories()
        {
            var list = new List<EqpCategoryDto>();
            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();
            var (cat, _) = await ResolveEelSchemaAsync(conn);
            if (!cat.HasCategoryTable) return Ok(list);

            using var cmd = new SqlCommand(
                $"SELECT {cat.CategoryIdColumn} AS id, {cat.CategoryNameColumn} AS name FROM dbo.{cat.CategoryTable} ORDER BY {cat.CategoryNameColumn}", conn);
            using var dr = await cmd.ExecuteReaderAsync();
            while (await dr.ReadAsync())
            {
                list.Add(new EqpCategoryDto
                {
                    Eqpcatid = Convert.ToInt32(dr["id"]),
                    Eqpcatname = dr["name"]?.ToString()?.Trim() ?? string.Empty
                });
            }
            return Ok(list);
        }

        [HttpGet("item-spec-grid")]
        public async Task<IActionResult> GetItemSpecGrid([FromQuery] int? categoryId, [FromQuery] string? search)
        {
            var list = new List<ItemSpecGridDto>();
            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();
            var (cat, eelCol) = await ResolveEelSchemaAsync(conn);
            if (!cat.HasCategoryTable) return Ok(list);

            var eelFilter = eelCol == null ? "1 = 1" : $"ISNULL(m.{eelCol}, 'N') = 'Y'";
            var uploadSelect = cat.HasUploadTable
                ? "CASE WHEN mu.item_id IS NOT NULL THEN 1 ELSE 0 END as HasFile, ISNULL(mu.FILE_NAME, '') as FileName"
                : "0 as HasFile, '' as FileName";
            var uploadJoin = cat.HasUploadTable ? "LEFT OUTER JOIN masitems_upload mu ON mu.item_id = m.item_id" : "";

            var sql = $@"SELECT DISTINCT m.item_id, m.item_code_as_per_tender, m.item_name, c.{cat.CategoryNameColumn} AS eqpcatname,
                        {uploadSelect}
                        FROM masitems m
                        INNER JOIN dbo.{cat.CategoryTable} c ON m.{cat.ItemCategoryFkColumn} = c.{cat.CategoryIdColumn}
                        {uploadJoin}
                        WHERE {eelFilter}";

            if (categoryId.HasValue && categoryId > 0)
                sql += $" AND m.{cat.ItemCategoryFkColumn} = @catId";

            if (!string.IsNullOrWhiteSpace(search))
                sql += $" AND (m.item_name LIKE @search OR c.{cat.CategoryNameColumn} LIKE @search OR m.item_code_as_per_tender LIKE @search)";

            sql += " ORDER BY m.item_code_as_per_tender";

            using var cmd = new SqlCommand(sql, conn);
            if (categoryId.HasValue && categoryId > 0)
                cmd.Parameters.AddWithValue("@catId", categoryId.Value);
            if (!string.IsNullOrWhiteSpace(search))
                cmd.Parameters.AddWithValue("@search", $"%{search}%");

            using var dr = await cmd.ExecuteReaderAsync();
            while (await dr.ReadAsync())
            {
                list.Add(new ItemSpecGridDto
                {
                    ItemId = Convert.ToInt32(dr["item_id"]),
                    ItemCodeAsPerTender = dr["item_code_as_per_tender"]?.ToString() ?? string.Empty,
                    ItemName = dr["item_name"]?.ToString() ?? string.Empty,
                    Eqpcatname = dr["eqpcatname"]?.ToString() ?? string.Empty,
                    HasFile = Convert.ToBoolean(dr["HasFile"]),
                    FileName = dr["FileName"]?.ToString() ?? string.Empty
                });
            }
            return Ok(list);
        }

        [HttpGet("item-spec-download/{itemId}")]
        public async Task<IActionResult> GetItemSpecDownloadInfo(int itemId)
        {
            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();
            // Legacy may hold several rows per item; prefer the current upload "<itemId>.pdf".
            using var cmd = new SqlCommand(@"SELECT TOP 1 upload_folder_name, FILE_NAME FROM masitems_upload
                WHERE item_id = @itemId ORDER BY CASE WHEN FILE_NAME = @preferred THEN 0 ELSE 1 END", conn);
            cmd.Parameters.AddWithValue("@itemId", itemId);
            cmd.Parameters.AddWithValue("@preferred", $"{itemId}.pdf");
            using var dr = await cmd.ExecuteReaderAsync();
            if (await dr.ReadAsync())
            {
                return Ok(new ItemSpecDownloadDto
                {
                    UploadFolderName = dr["upload_folder_name"]?.ToString() ?? string.Empty,
                    FileName = dr["FILE_NAME"]?.ToString() ?? string.Empty
                });
            }
            return NotFound(new { message = "File not found" });
        }

        [HttpPost("item-spec-upload/{itemId}")]
        [RequestSizeLimit(FileValidationHelper.MaxPdfSizeBytes + 1024)]
        public async Task<IActionResult> UploadItemSpec(int itemId, IFormFile file)
        {
            if (itemId <= 0)
                return BadRequest(new { message = "Valid itemId is required." });

            if (!FileValidationHelper.ValidatePdf(file, out var fileErr, maxSizeBytes: 2_000_000))
                return BadRequest(new { message = fileErr });

            var folderName = "Specification";
            var fileName = $"{itemId}.pdf";
            // Same folder ReportSpecification/items/{id}/download reads from (legacy EMSRole/Specification).
            var configured = _config["FileStorage:SpecificationPath"];
            var uploadsDir = string.IsNullOrWhiteSpace(configured)
                ? Path.GetFullPath(Path.Combine(LegacyFileRoot.Resolve(_config, _env), folderName))
                : Path.GetFullPath(configured);
            Directory.CreateDirectory(uploadsDir);
            var filePath = Path.Combine(uploadsDir, fileName);

            using (var stream = new FileStream(filePath, FileMode.Create))
            {
                await file.CopyToAsync(stream);
            }

            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();

            using (var delCmd = new SqlCommand("DELETE FROM masitems_upload WHERE item_id = @itemId", conn))
            {
                delCmd.Parameters.AddWithValue("@itemId", itemId);
                await delCmd.ExecuteNonQueryAsync();
            }

            var sql = @"INSERT INTO masitems_upload (upload_folder_name, file_name, item_id)
                        VALUES (@folder, @file, @itemId)";
            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@folder", folderName);
            cmd.Parameters.AddWithValue("@file", fileName);
            cmd.Parameters.AddWithValue("@itemId", itemId);
            await cmd.ExecuteNonQueryAsync();

            return Ok(new { message = "Uploaded Successfully" });
        }

        #endregion

        #region Item Master (Directorate of Medical Education)

        private const string DmeItemMissing =
            "masitems.DME_ITEM column is missing. Run documentation/dme-ems-migration/sql/masitems-dme-item-column.sql.";

        /// <summary>Items of this page are flagged masitems.DME_ITEM = 'Y' (added by sql/masitems-dme-item-column.sql).</summary>
        private static async Task<bool> HasDmeItemColumnAsync(SqlConnection conn)
        {
            using var cmd = new SqlCommand("SELECT COL_LENGTH('dbo.masitems', 'DME_ITEM')", conn);
            return await cmd.ExecuteScalarAsync() is not (null or DBNull);
        }

        /// <summary>Only the Directorate of Medical Education login (masrole 4 'DME'); roleid 9 'DME Facility' is refused.</summary>
        private async Task<bool> IsDirectorateAsync(SqlConnection conn)
        {
            using var cmd = new SqlCommand("SELECT COUNT(1) FROM users WHERE user_name = @user AND roleid = 4", conn);
            cmd.Parameters.AddWithValue("@user", User.Identity?.Name ?? string.Empty);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync()) > 0;
        }

        /// <summary>Item Types for the dropdowns: mascategory (Equipment / Reagent / Furniture).</summary>
        [HttpGet("item-master-types")]
        public async Task<IActionResult> GetItemMasterTypes()
        {
            var list = new List<ItemMasterOptionDto>();
            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();
            using var cmd = new SqlCommand("SELECT categoryId, categoryName FROM mascategory ORDER BY categoryId", conn);
            using var dr = await cmd.ExecuteReaderAsync();
            while (await dr.ReadAsync())
                list.Add(new ItemMasterOptionDto { Id = Convert.ToInt32(dr[0]), Name = dr[1]?.ToString()?.Trim() ?? string.Empty });
            return Ok(list);
        }

        /// <summary>Items with DME_ITEM = 'Y' only, kept separate from the rest of masitems.</summary>
        [HttpGet("item-master-grid")]
        public async Task<IActionResult> GetItemMasterGrid([FromQuery] int? itemType, [FromQuery] string? search)
        {
            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();
            if (!await HasDmeItemColumnAsync(conn))
                return StatusCode(500, new { message = DmeItemMissing });

            var sql = @"SELECT m.item_id, m.item_code_as_per_tender, m.item_name, ISNULL(c.categoryName, '') AS item_type, m.estimated_cost,
                        CASE WHEN EXISTS (SELECT 1 FROM masitems_upload u WHERE u.item_id = m.item_id) THEN 1 ELSE 0 END AS has_spec
                        FROM masitems m
                        LEFT JOIN mascategory c ON c.categoryId = m.categoryId
                        WHERE m.DME_ITEM = 'Y'";
            if (itemType > 0) sql += " AND m.categoryId = @type";
            if (!string.IsNullOrWhiteSpace(search)) sql += " AND (m.item_name LIKE @search OR m.item_code_as_per_tender LIKE @search)";
            sql += " ORDER BY m.item_code_as_per_tender";

            using var cmd = new SqlCommand(sql, conn);
            if (itemType > 0) cmd.Parameters.AddWithValue("@type", itemType.Value);
            if (!string.IsNullOrWhiteSpace(search)) cmd.Parameters.AddWithValue("@search", $"%{search.Trim()}%");

            var list = new List<ItemMasterGridDto>();
            using var dr = await cmd.ExecuteReaderAsync();
            while (await dr.ReadAsync())
            {
                list.Add(new ItemMasterGridDto
                {
                    ItemId = Convert.ToInt32(dr["item_id"]),
                    ItemCode = dr["item_code_as_per_tender"]?.ToString() ?? string.Empty,
                    ItemName = dr["item_name"]?.ToString() ?? string.Empty,
                    ItemType = dr["item_type"]?.ToString()?.Trim() ?? string.Empty,
                    Rate = dr["estimated_cost"] == DBNull.Value ? null : Convert.ToDouble(dr["estimated_cost"]),
                    HasSpecification = Convert.ToInt32(dr["has_spec"]) == 1,
                });
            }
            return Ok(list);
        }

        /// <summary>
        /// Adds a DME item (DME_ITEM = 'Y') with the legacy ItemsBME.aspx equipment fields. Returns the new item_id so
        /// the page can upload the specification PDF via item-spec-upload/{itemId} (→ masitems_upload).
        /// </summary>
        [HttpPost("item-master-add")]
        public async Task<IActionResult> AddItemMasterItem([FromBody] ItemMasterAddRequest req)
        {
            var code = req.ItemCode?.Trim() ?? string.Empty;
            var name = req.ItemName?.Trim() ?? string.Empty;
            if (code.Length == 0 || name.Length == 0 || req.CategoryId <= 0)
                return BadRequest(new { message = "Item Code, Item Name and Item Type are required." });
            if (req.Price < 0 || req.PreventivePeriod < 0)
                return BadRequest(new { message = "Rate and Preventive Period cannot be negative." });

            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();
            if (!await IsDirectorateAsync(conn))
                return StatusCode(403, new { message = "Only Directorate of Medical Education can add items." });
            if (!await HasDmeItemColumnAsync(conn))
                return StatusCode(500, new { message = DmeItemMissing });

            using (var chk = new SqlCommand("SELECT COUNT(1) FROM masitems WHERE item_code_as_per_tender = @code", conn))
            {
                chk.Parameters.AddWithValue("@code", code);
                if (Convert.ToInt32(await chk.ExecuteScalarAsync()) > 0)
                    return Conflict(new { message = $"Item Code {code} already exists." });
            }

            // parent_item_id = 1 as in legacy ItemsBME inserts. The SELECT returns no row for an unknown
            // Item Type, so nothing is inserted and SCOPE_IDENTITY() is NULL.
            const string sql = @"INSERT INTO masitems (item_name, item_code_as_per_tender, parent_item_id, estimated_cost, preventive_period,
                                     amc, warrenty, installation, preventive_maintanence, categoryId, DME_ITEM)
                                 SELECT @name, @code, 1, @price, @period, @amc, @warranty, @installation, @pm, c.categoryId, 'Y'
                                 FROM mascategory c WHERE c.categoryId = @type;
                                 SELECT CAST(SCOPE_IDENTITY() AS int);";
            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@name", name);
            cmd.Parameters.AddWithValue("@code", code);
            cmd.Parameters.AddWithValue("@type", req.CategoryId);
            cmd.Parameters.AddWithValue("@price", req.Price.HasValue ? req.Price.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@period", req.PreventivePeriod ?? 0);
            static string Flag(string? v) => v == "t" ? "t" : "f";
            cmd.Parameters.AddWithValue("@amc", Flag(req.AMC));
            cmd.Parameters.AddWithValue("@warranty", Flag(req.Warranty));
            cmd.Parameters.AddWithValue("@installation", Flag(req.Installation));
            cmd.Parameters.AddWithValue("@pm", Flag(req.PrevMaint));

            var newId = await cmd.ExecuteScalarAsync();
            if (newId == null || newId == DBNull.Value)
                return BadRequest(new { message = "Invalid Item Type." });

            return Ok(new { message = $"Item {code} added successfully.", itemId = Convert.ToInt32(newId) });
        }

        #endregion

        #region Medical Facility Users Locations (DME authority=12)

        [HttpGet("medical-college-users")]
        public async Task<IActionResult> GetMedicalCollegeUsers()
        {
            var list = new List<MedicalCollegeUserDto>();
            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();
            using var cmd = new SqlCommand("SELECT user_name, user_id FROM users WHERE authority = 12 AND user_id != 12 ORDER BY user_name", conn);
            using var dr = await cmd.ExecuteReaderAsync();
            while (await dr.ReadAsync())
            {
                list.Add(new MedicalCollegeUserDto
                {
                    UserId = Convert.ToInt32(dr["user_id"]),
                    UserName = dr["user_name"]?.ToString() ?? string.Empty
                });
            }
            return Ok(list);
        }

        [HttpPost("med-facility-grid")]
        public async Task<IActionResult> GetMedFacilityGrid([FromBody] MedFacilityGridRequest req)
        {
            var list = new List<MedFacilityGridDto>();
            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();

            string sql;
            if (req.AuthorityId != 12)
            {
                sql = @"SELECT f.facility_type_id, f.authority, f.location_id, f.location_name,
                        d.DBStart_Name_En as District, u.user_id, u.e_mail_id, u.StoreNo, u.StoreName
                        FROM maslocations f
                        INNER JOIN facility_type ft ON ft.facility_type_id = f.facility_type_id
                        LEFT OUTER JOIN Districts d ON d.DP_DistrictID = f.DP_DistrictID
                        LEFT OUTER JOIN users u ON u.location_id = f.location_id
                        WHERE f.facility_type_id = @ftId AND f.DP_DistrictID = @distId
                        ORDER BY d.DBStart_Name_En";
            }
            else
            {
                sql = @"SELECT f.facility_type_id, f.authority, f.location_id, f.location_name,
                        u.user_name as District, u.user_id, u.e_mail_id, u.StoreNo, u.StoreName
                        FROM maslocations f
                        INNER JOIN facility_type ft ON ft.facility_type_id = f.facility_type_id
                        LEFT OUTER JOIN Districts d ON d.DP_DistrictID = f.DP_DistrictID
                        LEFT OUTER JOIN users u ON u.user_id = f.user_id
                        WHERE f.facility_type_id = @ftId AND u.user_id = @userId
                        ORDER BY u.user_id";
            }

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@ftId", req.FacilityTypeId);
            if (req.AuthorityId != 12)
                cmd.Parameters.AddWithValue("@distId", req.DistrictId);
            else
                cmd.Parameters.AddWithValue("@userId", req.UserId);

            using var dr = await cmd.ExecuteReaderAsync();
            while (await dr.ReadAsync())
            {
                list.Add(new MedFacilityGridDto
                {
                    FacilityTypeId = Convert.ToInt32(dr["facility_type_id"]),
                    Authority = dr["authority"] == DBNull.Value ? 0 : Convert.ToInt32(dr["authority"]),
                    LocationId = Convert.ToInt32(dr["location_id"]),
                    LocationName = dr["location_name"]?.ToString() ?? string.Empty,
                    District = dr["District"]?.ToString() ?? string.Empty,
                    UserId = dr["user_id"] == DBNull.Value ? 0 : Convert.ToInt32(dr["user_id"]),
                    EmailId = dr["e_mail_id"]?.ToString() ?? string.Empty,
                    StoreNo = dr["StoreNo"]?.ToString() ?? string.Empty,
                    StoreName = dr["StoreName"]?.ToString() ?? string.Empty
                });
            }
            return Ok(list);
        }

        [HttpPost("med-facility-add")]
        public async Task<IActionResult> AddMedFacility([FromBody] AddMedFacilityRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.LocationName) || req.DistrictId <= 0
                || req.FacilityTypeId <= 0 || string.IsNullOrWhiteSpace(req.MobileNo)
                || string.IsNullOrWhiteSpace(req.Address1) || string.IsNullOrWhiteSpace(req.EmailId))
                return BadRequest("Please Enter Location Name/District/Address1/Mobile No");

            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();

            var sql = @"INSERT INTO maslocations (location_name, user_id, DP_DistrictID, facility_type_id, authority,
                        address_1, address_2, address_3, mob_no, conduct_person, email_id)
                        VALUES (@locName, @userId, @distId, @facTypeId, @authority,
                        @addr1, @addr2, @addr3, @mob, @contact, @email)";
            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@locName", req.LocationName);
            cmd.Parameters.AddWithValue("@userId", req.UserId > 0 ? req.UserId : 0);
            cmd.Parameters.AddWithValue("@distId", req.DistrictId);
            cmd.Parameters.AddWithValue("@facTypeId", req.FacilityTypeId);
            cmd.Parameters.AddWithValue("@authority", req.Authority);
            cmd.Parameters.AddWithValue("@addr1", req.Address1);
            cmd.Parameters.AddWithValue("@addr2", req.Address2 ?? string.Empty);
            cmd.Parameters.AddWithValue("@addr3", req.Address3 ?? string.Empty);
            cmd.Parameters.AddWithValue("@mob", req.MobileNo);
            cmd.Parameters.AddWithValue("@contact", req.ContactPerson ?? string.Empty);
            cmd.Parameters.AddWithValue("@email", req.EmailId.Trim());
            await cmd.ExecuteNonQueryAsync();

            return Ok(new { message = "Saved Successfully" });
        }

        #endregion

        #region Master Supplier Add

        [HttpGet("supplier-detail/{supplierId}")]
        public async Task<IActionResult> GetSupplierDetail(int supplierId)
        {
            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();

            var sql = @"SELECT supplier_id, name, service_engineer_name, service_engineer_number,
                        mobile_no, email_id, GST_no, ph_no, tin_no, address
                        FROM massuppliers WHERE supplier_id = @supplierId";
            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@supplierId", supplierId);
            using var dr = await cmd.ExecuteReaderAsync();
            if (await dr.ReadAsync())
            {
                return Ok(new SupplierDetailDto
                {
                    SupplierId = Convert.ToInt32(dr["supplier_id"]),
                    Name = dr["name"]?.ToString() ?? string.Empty,
                    ServiceEngineerName = dr["service_engineer_name"]?.ToString() ?? string.Empty,
                    ServiceEngineerNumber = dr["service_engineer_number"]?.ToString() ?? string.Empty,
                    MobileNo = dr["mobile_no"]?.ToString() ?? string.Empty,
                    EmailId = dr["email_id"]?.ToString() ?? string.Empty,
                    GSTNo = dr["GST_no"]?.ToString() ?? string.Empty,
                    PhNo = dr["ph_no"]?.ToString() ?? string.Empty,
                    TinNo = dr["tin_no"]?.ToString() ?? string.Empty,
                    Address = dr["address"]?.ToString() ?? string.Empty
                });
            }
            return NotFound(new { message = "Supplier not found" });
        }

        [HttpPost("supplier-check-mobile")]
        public async Task<IActionResult> CheckMobileExists([FromBody] SupplierAddRequest req)
        {
            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();
            using var cmd = new SqlCommand("SELECT COUNT(*) FROM massuppliers WHERE mobile_no = @mobile", conn);
            cmd.Parameters.AddWithValue("@mobile", req.MobileNo);
            var count = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            return Ok(new { exists = count > 0 });
        }

        [HttpPost("supplier-add")]
        public async Task<IActionResult> AddSupplier([FromBody] SupplierAddRequest req)
        {
            var validation = ValidateSupplier(req);
            if (validation != null) return BadRequest(validation);

            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();

            using (var checkCmd = new SqlCommand("SELECT COUNT(*) FROM massuppliers WHERE mobile_no = @mobile", conn))
            {
                checkCmd.Parameters.AddWithValue("@mobile", req.MobileNo);
                var exists = Convert.ToInt32(await checkCmd.ExecuteScalarAsync());
                if (exists > 0)
                    return BadRequest("Mobile No already exists, please enter different mobile no");
            }

            var sql = @"INSERT INTO massuppliers (name, service_engineer_name, service_engineer_number, mobile_no,
                        email_id, GST_no, ph_no, tin_no, address, entrydate)
                        VALUES (@name, @seName, @seNo, @mobile, @email, @gst, @ph, @tin, @address, GETDATE())";
            using var cmd = new SqlCommand(sql, conn);
            AddSupplierParameters(cmd, req);
            await cmd.ExecuteNonQueryAsync();

            return Ok(new { message = "Record Successfully Inserted" });
        }

        [HttpPost("supplier-update")]
        public async Task<IActionResult> UpdateSupplier([FromBody] SupplierEditRequest req)
        {
            var validation = ValidateSupplier(req);
            if (validation != null) return BadRequest(validation);

            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();

            using (var checkCmd = new SqlCommand(
                "SELECT COUNT(*) FROM massuppliers WHERE mobile_no = @mobile AND supplier_id != @sid", conn))
            {
                checkCmd.Parameters.AddWithValue("@mobile", req.MobileNo);
                checkCmd.Parameters.AddWithValue("@sid", req.SupplierId);
                var exists = Convert.ToInt32(await checkCmd.ExecuteScalarAsync());
                if (exists > 0)
                    return BadRequest("Mobile No already exists, please enter different mobile no");
            }

            var sql = @"UPDATE massuppliers SET name = @name, email_id = @email, ph_no = @ph, address = @address,
                        mobile_no = @mobile, GST_no = @gst, service_engineer_name = @seName,
                        service_engineer_number = @seNo, tin_no = @tin, update_date = GETDATE()
                        WHERE supplier_id = @supplierId";
            using var cmd = new SqlCommand(sql, conn);
            AddSupplierParameters(cmd, req);
            cmd.Parameters.AddWithValue("@supplierId", req.SupplierId);
            await cmd.ExecuteNonQueryAsync();

            return Ok(new { message = "Record Successfully Updated" });
        }

        private static string? ValidateSupplier(SupplierAddRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.Name)) return "Please insert Supplier Name.";
            if (string.IsNullOrWhiteSpace(req.ContactPersonName)) return "Please insert Contact Person Name.";
            if (string.IsNullOrWhiteSpace(req.ContactPersonNumber)) return "Please insert Contact Person Number.";
            if (string.IsNullOrWhiteSpace(req.MobileNo)) return "Please insert Mobile Number.";
            if (string.IsNullOrWhiteSpace(req.EmailId)) return "Please insert Email Id.";
            if (string.IsNullOrWhiteSpace(req.GSTNo)) return "Please insert GST No.";
            if (string.IsNullOrWhiteSpace(req.Address)) return "Please insert Address";
            if (req.Name.Length > 100) return "The limit of Supplier name is 100 character";
            if (req.ContactPersonName.Length > 100) return "The limit of Contact person name is 100 characters";
            if (req.MobileNo.Length != 10) return "The limit of Mobile Number is 10 digits";
            if (req.EmailId.Length > 50) return "The limit of Email Id is 50 characters";
            if (req.GSTNo.Length > 15) return "The limit of GST No is 15 characters";
            if (!string.IsNullOrWhiteSpace(req.TinNo) && req.TinNo.Length > 15) return "The limit of tin No is 15 digits";
            if (req.Address.Length > 500) return "The limit of Address is 500 characters";
            return null;
        }

        private static void AddSupplierParameters(SqlCommand cmd, SupplierAddRequest req)
        {
            cmd.Parameters.AddWithValue("@name", req.Name.Trim());
            cmd.Parameters.AddWithValue("@seName", req.ContactPersonName.Trim());
            cmd.Parameters.AddWithValue("@seNo", req.ContactPersonNumber.Trim());
            cmd.Parameters.AddWithValue("@mobile", req.MobileNo.Trim());
            cmd.Parameters.AddWithValue("@email", req.EmailId.Trim());
            cmd.Parameters.AddWithValue("@gst", req.GSTNo.Trim());
            cmd.Parameters.AddWithValue("@ph", req.PhNo?.Trim() ?? string.Empty);
            cmd.Parameters.AddWithValue("@tin", req.TinNo?.Trim() ?? string.Empty);
            cmd.Parameters.AddWithValue("@address", req.Address.Trim());
        }

        #endregion

        #region Store Home

        [HttpGet("store-home/{userId}")]
        public async Task<IActionResult> GetStoreHome(int userId)
        {
            if (userId <= 0)
                return Ok(new StoreHomeDto());

            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();

            var sql = @"SELECT user_name, address, address2, HODName, HODNo, emailID,
                        user_id, e_mail_id, storeOfficer, storeOfficerMob, storelandline
                        FROM users WHERE user_id = @userId";
            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@userId", userId);
            using var dr = await cmd.ExecuteReaderAsync();
            if (await dr.ReadAsync())
            {
                return Ok(new StoreHomeDto
                {
                    UserName = dr["user_name"]?.ToString() ?? string.Empty,
                    Address = dr["address"]?.ToString() ?? string.Empty,
                    Address2 = dr["address2"]?.ToString() ?? string.Empty,
                    HODName = dr["HODName"]?.ToString() ?? string.Empty,
                    HODNo = dr["HODNo"]?.ToString() ?? string.Empty,
                    EmailID = dr["emailID"]?.ToString() ?? string.Empty,
                    LoginEmail = dr["e_mail_id"]?.ToString() ?? string.Empty,
                    StoreOfficer = dr["storeOfficer"]?.ToString() ?? string.Empty,
                    StoreOfficerMob = dr["storeOfficerMob"]?.ToString() ?? string.Empty,
                    StoreLandline = dr["storelandline"]?.ToString() ?? string.Empty
                });
            }
            return Ok(new StoreHomeDto());
        }

        [HttpPost("store-home-update/{userId}")]
        public async Task<IActionResult> UpdateStoreHome(int userId, [FromBody] StoreHomeUpdateRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.UserName) || string.IsNullOrWhiteSpace(req.Address)
                || string.IsNullOrWhiteSpace(req.HODNo) || string.IsNullOrWhiteSpace(req.EmailID)
                || string.IsNullOrWhiteSpace(req.StoreOfficerMob) || string.IsNullOrWhiteSpace(req.StoreOfficer)
                || string.IsNullOrWhiteSpace(req.StoreLandline))
                return BadRequest("Please Fill all the fields");

            using var conn = new SqlConnection(ConnStr());
            await conn.OpenAsync();

            var sql = @"UPDATE users SET user_name = @userName, address = @address, address2 = @address2,
                        HODName = @hodName, HODNo = @hodNo, emailID = @emailID, updateDT = GETDATE(),
                        storeOfficerMob = @storeOfficerMob, storeOfficer = @storeOfficer,
                        storelandline = @storeLandline WHERE user_id = @userId";
            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@userId", userId);
            cmd.Parameters.AddWithValue("@userName", req.UserName);
            cmd.Parameters.AddWithValue("@address", req.Address);
            cmd.Parameters.AddWithValue("@address2", req.Address2 ?? string.Empty);
            cmd.Parameters.AddWithValue("@hodName", req.HODName);
            cmd.Parameters.AddWithValue("@hodNo", req.HODNo);
            cmd.Parameters.AddWithValue("@emailID", req.EmailID);
            cmd.Parameters.AddWithValue("@storeOfficerMob", req.StoreOfficerMob);
            cmd.Parameters.AddWithValue("@storeOfficer", req.StoreOfficer);
            cmd.Parameters.AddWithValue("@storeLandline", req.StoreLandline);
            await cmd.ExecuteNonQueryAsync();

            return Ok(new { message = "Contact Updated Successfully" });
        }

        #endregion
    }
}
