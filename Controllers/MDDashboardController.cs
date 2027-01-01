using EMISAPIS.Helpers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace EMISAPIS.Controllers
{
    /// <summary>Read-only figures for the MD login. The MD's user_type is AD, shared with other CGMSC head office users.</summary>
    [ApiController]
    [Route("api/[controller]")]
    [Authorize(Roles = "AD")]
    public class MDDashboardController : ControllerBase
    {
        private readonly IConfiguration _config;

        public MDDashboardController(IConfiguration config) => _config = config;

        // One row per issued PO. Same PO, supply, receipt, installation and payment rules as the V_POPaymentStatus view.
        private const string PoCte = @"
WITH po AS (
    SELECT p.po_id, p.directorate_id, o.ordered, o.value,
           ISNULL(s.qty, 0) AS supplied, ISNULL(r.qty, 0) AS received, ISNULL(i.qty, 0) AS installed, ISNULL(pay.amount, 0) AS paid,
           CASE WHEN p.status <> 'Completed' AND o.ordered > ISNULL(s.qty, 0) THEN 1 ELSE 0 END AS pendingSupply,
           CASE WHEN p.status <> 'Completed' AND ISNULL(r.qty, 0) > ISNULL(i.qty, 0) THEN 1 ELSE 0 END AS pendingInstall,
           CASE WHEN ISNULL(pay.amount, 0) = 0 THEN 1 ELSE 0 END AS unpaid
    FROM purchase_order p
    INNER JOIN (SELECT po_id, SUM(quantity) AS ordered, SUM(totalprice) AS value FROM po_items GROUP BY po_id) o ON o.po_id = p.po_id
    LEFT JOIN (SELECT d.po_id, SUM(x.Supplyqty) AS qty FROM SupplierDispatch d
               INNER JOIN Issue_item_details x ON x.Issue_id = d.Issue_id
               WHERE d.status = 'C' GROUP BY d.po_id) s ON s.po_id = p.po_id
    LEFT JOIN (SELECT po_id, SUM(receipt_qty) AS qty FROM receipts
               WHERE recieved_date IS NOT NULL AND status IN ('C', 'Received') GROUP BY po_id) r ON r.po_id = p.po_id
    LEFT JOIN (SELECT r.po_id, SUM(x.received_qty) AS qty FROM receipts r
               INNER JOIN receipt_item_details x ON x.receipt_id = r.receipt_id
               WHERE r.recieved_date IS NOT NULL AND r.status = 'C' GROUP BY r.po_id) i ON i.po_id = p.po_id
    LEFT JOIN (SELECT s.po_id, SUM(s.SANCTIONEDAMOUNT) AS amount FROM BLPSANCTIONS s
               INNER JOIN BLPPAYMENTS b ON b.PAYMENTID = s.PAYMENTID
               WHERE s.STATUS = 'P' AND b.PAIDON IS NOT NULL GROUP BY s.po_id) pay ON pay.po_id = p.po_id
    WHERE p.status IN ('Completed', 'Order Placed', 'Partially Received')
      AND (@YearId = 0 OR p.financial_year_id = @YearId)
)";

        // GET api/MDDashboard/summary?yearId=20   (0 = all years)
        [HttpGet("summary")]
        public async Task<IActionResult> GetSummary([FromQuery] int yearId = 0)
        {
            const string sql = PoCte + @"
SELECT f.facility_aut_id, f.facility_aut_code, f.facility_aut_name, ISNULL(ind.n, 0) AS indents,
       COUNT(po.po_id) AS pos, ISNULL(SUM(po.value), 0) AS value, ISNULL(SUM(po.ordered), 0) AS ordered,
       ISNULL(SUM(po.supplied), 0) AS supplied, ISNULL(SUM(po.installed), 0) AS installed, ISNULL(SUM(po.paid), 0) AS paid,
       ISNULL(SUM(po.pendingSupply), 0) AS pendingSupply, ISNULL(SUM(po.pendingInstall), 0) AS pendingInstall,
       ISNULL(SUM(po.unpaid), 0) AS unpaid, ISNULL(SUM(CASE WHEN po.unpaid = 1 THEN po.value END), 0) AS unpaidValue
FROM facility_aut f
LEFT JOIN po ON po.directorate_id = f.facility_aut_id
LEFT JOIN (SELECT directorate_id, COUNT(*) AS n FROM indent_consolidation
           WHERE status = 'C' AND (@YearId = 0 OR financial_year_id = @YearId)
           GROUP BY directorate_id) ind ON ind.directorate_id = f.facility_aut_id
GROUP BY f.facility_aut_id, f.facility_aut_code, f.facility_aut_name, f.ordercase, ind.n
HAVING COUNT(po.po_id) > 0 OR ISNULL(ind.n, 0) > 0
ORDER BY f.ordercase;
SELECT COUNT(*) FROM tenders WHERE @YearId = 0 OR financial_year_id = @YearId;";

            await using var con = new SqlConnection(_config.GetConnectionString("DefaultConnection"));
            await con.OpenAsync();
            await using var cmd = new SqlCommand(sql, con);
            cmd.Parameters.AddWithValue("@YearId", yearId);
            await using var dr = await cmd.ExecuteReaderAsync();

            var rows = new List<object>();
            while (await dr.ReadAsync())
            {
                rows.Add(new
                {
                    DirectorateId = Convert.ToInt32(dr["facility_aut_id"]),
                    Code = dr["facility_aut_code"].ToString(),
                    Name = dr["facility_aut_name"].ToString(),
                    Indents = Convert.ToInt32(dr["indents"]),
                    Pos = Convert.ToInt32(dr["pos"]),
                    PoValue = Convert.ToDecimal(dr["value"]),
                    Ordered = Convert.ToInt64(dr["ordered"]),
                    Supplied = Convert.ToInt64(dr["supplied"]),
                    Installed = Convert.ToInt64(dr["installed"]),
                    Paid = Convert.ToDecimal(dr["paid"]),
                    PendingSupply = Convert.ToInt32(dr["pendingSupply"]),
                    PendingInstall = Convert.ToInt32(dr["pendingInstall"]),
                    Unpaid = Convert.ToInt32(dr["unpaid"]),
                    UnpaidValue = Convert.ToDecimal(dr["unpaidValue"]),
                });
            }
            await dr.NextResultAsync();
            await dr.ReadAsync();
            return Ok(new { Tenders = dr.GetInt32(0), Directorates = rows });
        }

        // ---- Detail tables: indent | tender | po | finance | warranty ----
        // Every tab gives rows with the same leading columns, so months and groups use one query:
        // month (yyyy-MM), gid / gname / district (consignee, or supplier for finance), docId, itemId, m1, m2 (tab totals).

        // One row per equipment in a completed indent (joins as Reports/report-indent-po-details). m1 = indent qty, m2 = PO qty.
        // rate = estimated cost per unit saved with the indent, else the item master's; blank when neither has one.
        private const string IndentRows = @"
SELECT CONVERT(char(7), c.consolidated_date, 126) AS month, l.location_id AS gid, l.location_name AS gname, d.DBStart_Name_En AS district,
       c.indent_consolidation_id AS docId, i.item_id AS itemId, CAST(i.indent_quantity AS decimal(18, 2)) AS m1, CAST(ISNULL(po.qty, 0) AS decimal(18, 2)) AS m2,
       ISNULL(NULLIF(LTRIM(RTRIM(c.indent_con_no)), ''), 'No number (ID ' + CONVERT(varchar, c.indent_consolidation_id) + ')') AS docNo, c.description AS letterNo, c.consolidated_date AS docDate, f.facility_aut_code AS directorate, t.tender_no AS tenderNo,
       m.item_code_as_per_tender AS itemCode, m.item_name AS itemName, po.po_no AS poNo,
       CAST(COALESCE(NULLIF(ci.estimated_cost, 0), NULLIF(m.estimated_cost, 0)) AS decimal(18, 2)) AS rate, ISNULL(po.value, 0) AS poValue
FROM indent_items i
INNER JOIN indent n ON n.indent_id = i.indent_id
INNER JOIN indent_cons_items ci ON ci.indent_cons_items_id = n.indent_cons_items_id
INNER JOIN indent_consolidation c ON c.indent_consolidation_id = ci.indent_consolidated_id
INNER JOIN maslocations l ON l.location_id = n.facility_id
INNER JOIN masitems m ON m.item_id = i.item_id
LEFT JOIN facility_aut f ON f.facility_aut_id = c.directorate_id
LEFT JOIN Districts d ON d.DP_DistrictID = l.DP_DistrictID
LEFT JOIN (SELECT pi.indent_id, pi.item_id, SUM(pi.quantity) AS qty, SUM(pi.totalprice) AS value, MAX(p.po_no) AS po_no, MAX(p.tender_id) AS tender_id
           FROM po_items pi INNER JOIN purchase_order p ON p.po_id = pi.po_id
           WHERE p.status IN ('Completed', 'Order Placed', 'Partially Received')
           GROUP BY pi.indent_id, pi.item_id) po ON po.indent_id = i.indent_id AND po.item_id = i.item_id
LEFT JOIN tenders t ON t.tender_id = COALESCE(po.tender_id, NULLIF(i.tender_id, 0), NULLIF(ci.tender_id, 0))
WHERE c.status = 'C' AND (@YearId = 0 OR c.financial_year_id = @YearId)
  AND (@DirectorateId = 0 OR c.directorate_id = @DirectorateId) AND (@TenderId = 0 OR t.tender_id = @TenderId)";

        // One row per PO, consignee and equipment. m1 = PO qty, m2 = value.
        // Receipts carry no item, so received / installed are per PO and consignee (14 consignees have two items on one PO).
        private const string PoRows = @"
SELECT CONVERT(char(7), p.po_date, 126) AS month, o.consignee_id AS gid, ISNULL(l.location_name, '-') AS gname, d.DBStart_Name_En AS district,
       p.po_id AS docId, o.item_id AS itemId, CAST(o.qty AS decimal(18, 2)) AS m1, CAST(ISNULL(o.value, 0) AS decimal(18, 2)) AS m2,
       p.po_no AS docNo, p.po_date AS docDate, f.facility_aut_code AS directorate, t.tender_no AS tenderNo,
       m.item_code_as_per_tender AS itemCode, m.item_name AS itemName, sp.name AS supplier,
       ISNULL(s.qty, 0) AS supplied, ISNULL(r.qty, 0) AS received, ISNULL(x.qty, 0) AS installed
FROM purchase_order p
INNER JOIN (SELECT po_id, consignee_id, item_id, SUM(quantity) AS qty, SUM(totalprice) AS value
            FROM po_items GROUP BY po_id, consignee_id, item_id) o ON o.po_id = p.po_id
LEFT JOIN maslocations l ON l.location_id = o.consignee_id
LEFT JOIN Districts d ON d.DP_DistrictID = l.DP_DistrictID
LEFT JOIN masitems m ON m.item_id = o.item_id
LEFT JOIN massuppliers sp ON sp.supplier_id = p.supplier_id
LEFT JOIN facility_aut f ON f.facility_aut_id = p.directorate_id
LEFT JOIN tenders t ON t.tender_id = p.tender_id
LEFT JOIN (SELECT sd.po_id, sd.location_id, sx.item_id, SUM(sx.Supplyqty) AS qty FROM SupplierDispatch sd
           INNER JOIN Issue_item_details sx ON sx.Issue_id = sd.Issue_id
           WHERE sd.status = 'C' GROUP BY sd.po_id, sd.location_id, sx.item_id) s
       ON s.po_id = p.po_id AND s.location_id = o.consignee_id AND s.item_id = o.item_id
LEFT JOIN (SELECT po_id, location_id, SUM(receipt_qty) AS qty FROM receipts
           WHERE recieved_date IS NOT NULL AND status IN ('C', 'Received') GROUP BY po_id, location_id) r
       ON r.po_id = p.po_id AND r.location_id = o.consignee_id
LEFT JOIN (SELECT rc.po_id, rc.location_id, SUM(ri.received_qty) AS qty FROM receipts rc
           INNER JOIN receipt_item_details ri ON ri.receipt_id = rc.receipt_id
           WHERE rc.recieved_date IS NOT NULL AND rc.status = 'C' GROUP BY rc.po_id, rc.location_id) x
       ON x.po_id = p.po_id AND x.location_id = o.consignee_id
WHERE p.status IN ('Completed', 'Order Placed', 'Partially Received') AND (@YearId = 0 OR p.financial_year_id = @YearId)
  AND (@DirectorateId = 0 OR p.directorate_id = @DirectorateId) AND (@TenderId = 0 OR p.tender_id = @TenderId)";

        // One row per paid sanction; the year is the year of payment. m1 = gross, m2 = cheque amount.
        private const string FinanceRows = @"
SELECT CONVERT(char(7), b.PAIDON, 126) AS month, p.supplier_id AS gid, ISNULL(sp.name, '-') AS gname, CAST(NULL AS varchar(1)) AS district,
       s.SANCTIONID AS docId, o.item_id AS itemId, CAST(ISNULL(s.SANCTIONEDAMOUNT, 0) AS decimal(18, 2)) AS m1, CAST(ISNULL(s.chequeAmt, 0) AS decimal(18, 2)) AS m2,
       s.SANCTIONNO AS docNo, s.SANCTIONDATE AS docDate, f.facility_aut_code AS directorate, t.tender_no AS tenderNo,
       m.item_code_as_per_tender AS itemCode, m.item_name AS itemName, p.po_no AS poNo, b.PAIDON AS paidOn, b.AIDNO AS chequeNo,
       ISNULL(inv.bills, 0) AS bills, ISNULL(s.DEDUCTIONS, 0) AS deductions, ISNULL(s.ADMINCHARGES, 0) AS adminCharges,
       ISNULL(o.value, 0) AS poValue, ISNULL(o.value, 0) - ISNULL(tot.paid, 0) AS balance
FROM BLPSANCTIONS s
INNER JOIN BLPPAYMENTS b ON b.PAYMENTID = s.PAYMENTID AND b.PAIDON IS NOT NULL
INNER JOIN purchase_order p ON p.po_id = s.po_id
LEFT JOIN (SELECT po_id, MIN(item_id) AS item_id, SUM(totalprice) AS value FROM po_items GROUP BY po_id) o ON o.po_id = p.po_id
LEFT JOIN (SELECT s2.po_id, SUM(s2.SANCTIONEDAMOUNT) AS paid FROM BLPSANCTIONS s2
           INNER JOIN BLPPAYMENTS b2 ON b2.PAYMENTID = s2.PAYMENTID AND b2.PAIDON IS NOT NULL
           WHERE s2.STATUS = 'P' GROUP BY s2.po_id) tot ON tot.po_id = s.po_id
LEFT JOIN (SELECT SANCTIONID, COUNT(*) AS bills FROM BLPINVOICES GROUP BY SANCTIONID) inv ON inv.SANCTIONID = s.SANCTIONID
LEFT JOIN masitems m ON m.item_id = o.item_id
LEFT JOIN massuppliers sp ON sp.supplier_id = p.supplier_id
LEFT JOIN facility_aut f ON f.facility_aut_id = p.directorate_id
LEFT JOIN tenders t ON t.tender_id = p.tender_id
WHERE s.STATUS = 'P'
  AND (@YearId = 0 OR EXISTS (SELECT 1 FROM mas_financial_year y WHERE y.financial_year_id = @YearId AND b.PAIDON BETWEEN y.from_date AND y.to_date))
  AND (@DirectorateId = 0 OR p.directorate_id = @DirectorateId) AND (@TenderId = 0 OR p.tender_id = @TenderId)";

        // One row per tender, as many as the Tenders card. The group is the cover status (-1 = not set). m1 = items, m2 = PO value.
        private const string TenderRows = @"
SELECT CONVERT(char(7), t.tender_date, 126) AS month, ISNULL(c.CSID, -1) AS gid, ISNULL(c.CStatus, 'Status not set') AS gname, CAST(NULL AS varchar(1)) AS district,
       t.tender_id AS docId, t.tender_id AS itemId, CAST(ISNULL(i.items, 0) AS decimal(18, 2)) AS m1, CAST(ISNULL(p.value, 0) AS decimal(18, 2)) AS m2,
       t.tender_no AS docNo, t.tender_date AS docDate, t.tender_description AS description, y.year AS yearName,
       t.cover_a AS coverA, t.cover_b AS coverB, t.cover_c AS coverC, ISNULL(p.pos, 0) AS pos, '' AS itemName
FROM tenders t
LEFT JOIN MasCoverStatus c ON c.CSID = t.csid
LEFT JOIN mas_financial_year y ON y.financial_year_id = t.financial_year_id
LEFT JOIN (SELECT tender_id, COUNT(DISTINCT item_id) AS items FROM tender_items GROUP BY tender_id) i ON i.tender_id = t.tender_id
LEFT JOIN (SELECT p.tender_id, COUNT(DISTINCT p.po_id) AS pos, SUM(pi.totalprice) AS value
           FROM purchase_order p INNER JOIN po_items pi ON pi.po_id = p.po_id
           WHERE p.status IN ('Completed', 'Order Placed', 'Partially Received') GROUP BY p.tender_id) p ON p.tender_id = t.tender_id
WHERE @YearId = 0 OR t.financial_year_id = @YearId";

        // One row per installed equipment entry with its warranty, all years: CGMSC supplies (receipts), then the facilities' own entries
        // (existing_item) unless the same serial number is already in the receipts of that place. month = warranty end, m1 = qty, m2 = 0.
        private const string WarrantyRows = @"
SELECT CONVERT(char(7), w.warrantyTo, 126) AS month, l.location_id AS gid, l.location_name AS gname, d.DBStart_Name_En AS district,
       w.docId, w.item_id AS itemId, CAST(w.qty AS decimal(18, 2)) AS m1, CAST(0 AS decimal(18, 2)) AS m2, w.warrantyTo AS docDate,
       m.item_code_as_per_tender AS itemCode, m.item_name AS itemName, w.make, w.model, w.serialNo, w.installed, w.source, w.poNo, w.supplier, st.status
FROM (
    SELECT x.item_detail_id AS docId, r.location_id, o.item_id, ISNULL(x.received_qty, 1) AS qty, x.make, x.model_no AS model, x.make_no AS serialNo,
           x.installation_date AS installed, NULLIF(x.warenty_to, '1900-01-01') AS warrantyTo, 'CGMSC PO' AS source, p.po_no AS poNo, sp.name AS supplier
    FROM receipt_item_details x
    INNER JOIN receipts r ON r.receipt_id = x.receipt_id AND r.status = 'C' AND r.recieved_date IS NOT NULL
    INNER JOIN purchase_order p ON p.po_id = r.po_id
    INNER JOIN (SELECT po_id, MIN(item_id) AS item_id FROM po_items GROUP BY po_id) o ON o.po_id = r.po_id
    LEFT JOIN massuppliers sp ON sp.supplier_id = p.supplier_id
    UNION ALL
    SELECT -e.existing_item_id, e.location_id, e.item_id, 1, e.make, e.model, e.make_no, e.installation_date,
           CASE WHEN e.warranty_upto > '1901-01-01' THEN e.warranty_upto END, 'Facility entry', e.po_number, NULL
    FROM existing_item e
    LEFT JOIN (SELECT DISTINCT r.location_id, o.item_id, LTRIM(RTRIM(x.make_no)) AS serialNo
               FROM receipt_item_details x
               INNER JOIN receipts r ON r.receipt_id = x.receipt_id AND r.status = 'C' AND r.recieved_date IS NOT NULL
               INNER JOIN (SELECT po_id, MIN(item_id) AS item_id FROM po_items GROUP BY po_id) o ON o.po_id = r.po_id
               WHERE LEN(LTRIM(RTRIM(x.make_no))) > 3) same
           ON same.location_id = e.location_id AND same.item_id = e.item_id AND same.serialNo = LTRIM(RTRIM(e.make_no))
    WHERE same.item_id IS NULL
) w
CROSS APPLY (SELECT CASE WHEN w.warrantyTo IS NULL THEN 'No date' WHEN w.warrantyTo < CAST(GETDATE() AS date) THEN 'Expired'
                         WHEN w.warrantyTo <= DATEADD(day, 90, CAST(GETDATE() AS date)) THEN 'Expiring soon' ELSE 'In warranty' END AS status) st
INNER JOIN maslocations l ON l.location_id = w.location_id
INNER JOIN masitems m ON m.item_id = w.item_id
LEFT JOIN Districts d ON d.DP_DistrictID = l.DP_DistrictID
WHERE (@ItemId = 0 OR w.item_id = @ItemId) AND (@Pending = '' OR st.status = @Pending)";

        // Contents of a set (such as a nursing college kit), entered on some of its POs. Shown per equipment, from its latest PO that has the list.
        private const string ItemParts = @"
SELECT x.item_id, s.SubPOItemid, s.SUbPOItemNAME, s.SUBPOQTY, s.BasicRate, s.GST, s.FinalRate, s.SUBPOValue, x.po_id
FROM MasSubpoitems s
INNER JOIN (SELECT pi.item_id, MAX(pi.po_id) AS po_id FROM po_items pi
            WHERE pi.po_id IN (SELECT PO_ID FROM MasSubpoitems) GROUP BY pi.item_id) x ON x.po_id = s.PO_ID";

        public class DetailFilter
        {
            public int YearId { get; set; }
            public int DirectorateId { get; set; }
            public int TenderId { get; set; }
            public string? Month { get; set; } // yyyy-MM, blank = all
            public int GroupId { get; set; }   // consignee or supplier, 0 = all
            public string? Pending { get; set; } // po: supply | install | payment, as the overview cards; warranty: the status
            public int ItemId { get; set; }    // warranty only, 0 = all
            public int DocId { get; set; }     // one indent (or PO / sanction), 0 = all
        }

        private async Task<List<object>> QueryAsync(string tab, string select, DetailFilter filter, Func<SqlDataReader, object> map)
        {
            await using var con = new SqlConnection(_config.GetConnectionString("DefaultConnection"));
            await con.OpenAsync();
            await using var cmd = new SqlCommand($"{RowsCte(tab, filter.Pending)} {select}", con);
            cmd.Parameters.AddWithValue("@YearId", filter.YearId);
            cmd.Parameters.AddWithValue("@DirectorateId", filter.DirectorateId);
            cmd.Parameters.AddWithValue("@TenderId", filter.TenderId);
            cmd.Parameters.AddWithValue("@Month", filter.Month ?? "");
            cmd.Parameters.AddWithValue("@GroupId", filter.GroupId);
            cmd.Parameters.AddWithValue("@DocId", filter.DocId);
            cmd.Parameters.AddWithValue("@ItemId", filter.ItemId);
            cmd.Parameters.AddWithValue("@Pending", filter.Pending ?? "");
            await using var dr = await cmd.ExecuteReaderAsync();
            var rows = new List<object>();
            while (await dr.ReadAsync()) rows.Add(map(dr));
            return rows;
        }

        private static string RowsCte(string tab, string? pending)
        {
            var flag = pending switch { "supply" => "pendingSupply", "install" => "pendingInstall", "payment" => "unpaid", _ => null };
            if (tab == "po" && flag != null)
                return $"{PoCte}, d AS ({PoRows} AND p.po_id IN (SELECT po_id FROM po WHERE {flag} = 1))";
            return $"WITH d AS ({tab switch { "indent" => IndentRows, "tender" => TenderRows, "po" => PoRows, "warranty" => WarrantyRows, _ => FinanceRows }})";
        }

        // GET api/MDDashboard/indent/months?yearId=20
        [HttpGet("{tab:regex(^(indent|tender|po|finance|warranty)$)}/months")]
        [PagedReport("Month")]
        public async Task<IActionResult> GetMonths(string tab, [FromQuery] DetailFilter filter)
        {
            return Ok(await QueryAsync(tab, @"
SELECT month, COUNT(DISTINCT docId) AS docs, COUNT(DISTINCT gid) AS groups, SUM(m1) AS m1, SUM(m2) AS m2
FROM d WHERE @GroupId = 0 OR gid = @GroupId GROUP BY month ORDER BY month DESC", filter, dr => new
            {
                Month = dr["month"].ToString(),
                Docs = Convert.ToInt32(dr["docs"]),
                Groups = Convert.ToInt32(dr["groups"]),
                M1 = Convert.ToDecimal(dr["m1"]),
                M2 = Convert.ToDecimal(dr["m2"]),
            }));
        }

        // GET api/MDDashboard/po/groups?yearId=20&month=2026-09   (consignees; suppliers for finance)
        [HttpGet("{tab:regex(^(indent|tender|po|finance|warranty)$)}/groups")]
        [PagedReport("", SearchWords = true)]
        public async Task<IActionResult> GetGroups(string tab, [FromQuery] DetailFilter filter)
        {
            return Ok(await QueryAsync(tab, @"
SELECT gid, gname, district, COUNT(DISTINCT docId) AS docs, COUNT(DISTINCT itemId) AS items, SUM(m1) AS m1, SUM(m2) AS m2
FROM d WHERE @Month = '' OR month = @Month GROUP BY gid, gname, district ORDER BY docs DESC, gname, gid", filter, dr => new
            {
                Id = dr["gid"] == DBNull.Value ? 0 : Convert.ToInt32(dr["gid"]),
                Name = dr["gname"].ToString(),
                District = dr["district"].ToString(),
                Docs = Convert.ToInt32(dr["docs"]),
                Items = Convert.ToInt32(dr["items"]),
                M1 = Convert.ToDecimal(dr["m1"]),
                M2 = Convert.ToDecimal(dr["m2"]),
            }));
        }

        // GET api/MDDashboard/po/rows?yearId=20&month=2026-09&groupId=2291&page=1&rows=50
        [HttpGet("{tab:regex(^(indent|tender|po|finance|warranty)$)}/rows")]
        [PagedReport("DocDate", SearchWords = true, SimilarIn = "ItemName")]
        public async Task<IActionResult> GetRows(string tab, [FromQuery] DetailFilter filter)
        {
            static decimal? Money(object value) => value == DBNull.Value ? null : Convert.ToDecimal(value);
            static string Date(object value) => value == DBNull.Value ? "" : ((DateTime)value).ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture);
            const string select = @"
SELECT d.*, ISNULL(parts.n, 0) AS parts
FROM d LEFT JOIN (SELECT item_id, COUNT(*) AS n FROM (" + ItemParts + @") a GROUP BY item_id) parts ON parts.item_id = d.itemId
WHERE (@Month = '' OR month = @Month) AND (@GroupId = 0 OR gid = @GroupId) AND (@DocId = 0 OR docId = @DocId)
ORDER BY docDate DESC, docId DESC, gname, itemName";
            return Ok(await QueryAsync(tab, select, filter, tab switch
            {
                "indent" => dr => new
                {
                    DocId = Convert.ToInt32(dr["docId"]), DocNo = dr["docNo"].ToString(), DocDate = Date(dr["docDate"]), Directorate = dr["directorate"].ToString(),
                    District = dr["district"].ToString(), Consignee = dr["gname"].ToString(),
                    ItemId = Convert.ToInt32(dr["itemId"]), Parts = Convert.ToInt32(dr["parts"]),
                    ItemCode = dr["itemCode"].ToString(), ItemName = dr["itemName"].ToString(),
                    Qty = Convert.ToDecimal(dr["m1"]), PoQty = Convert.ToDecimal(dr["m2"]),
                    Rate = Money(dr["rate"]), Amount = Convert.ToDecimal(dr["m1"]) * Money(dr["rate"]), PoValue = Convert.ToDecimal(dr["poValue"]),
                    PoNo = dr["poNo"].ToString(), TenderNo = dr["tenderNo"].ToString(),
                },
                "tender" => dr => new
                {
                    DocId = Convert.ToInt32(dr["docId"]), DocNo = dr["docNo"].ToString(), DocDate = Date(dr["docDate"]),
                    Year = dr["yearName"].ToString(), Description = dr["description"].ToString(), Status = dr["gname"].ToString(),
                    CoverA = Date(dr["coverA"]), CoverB = Date(dr["coverB"]), CoverC = Date(dr["coverC"]),
                    Items = Convert.ToInt32(dr["m1"]), Pos = Convert.ToInt32(dr["pos"]), PoValue = Convert.ToDecimal(dr["m2"]),
                },
                "warranty" => dr => new
                {
                    ItemCode = dr["itemCode"].ToString(), ItemName = dr["itemName"].ToString(),
                    District = dr["district"].ToString(), Consignee = dr["gname"].ToString(), Qty = Convert.ToDecimal(dr["m1"]),
                    Make = dr["make"].ToString(), Model = dr["model"].ToString(), SerialNo = dr["serialNo"].ToString(),
                    Installed = Date(dr["installed"]), DocDate = Date(dr["docDate"]), Status = dr["status"].ToString(),
                    Supplier = dr["supplier"].ToString(), PoNo = dr["poNo"].ToString(), Source = dr["source"].ToString(),
                },
                "po" => dr => new
                {
                    DocNo = dr["docNo"].ToString(), DocDate = Date(dr["docDate"]), Directorate = dr["directorate"].ToString(),
                    TenderNo = dr["tenderNo"].ToString(), Supplier = dr["supplier"].ToString(),
                    District = dr["district"].ToString(), Consignee = dr["gname"].ToString(),
                    ItemId = Convert.ToInt32(dr["itemId"]), Parts = Convert.ToInt32(dr["parts"]),
                    ItemCode = dr["itemCode"].ToString(), ItemName = dr["itemName"].ToString(),
                    Qty = Convert.ToDecimal(dr["m1"]), Supplied = Convert.ToInt64(dr["supplied"]),
                    Received = Convert.ToInt64(dr["received"]), Installed = Convert.ToInt64(dr["installed"]),
                    Value = Convert.ToDecimal(dr["m2"]),
                },
                _ => dr => new
                {
                    PaidOn = Date(dr["paidOn"]), Supplier = dr["gname"].ToString(), PoNo = dr["poNo"].ToString(),
                    Directorate = dr["directorate"].ToString(), TenderNo = dr["tenderNo"].ToString(), ItemName = dr["itemName"].ToString(),
                    DocNo = dr["docNo"].ToString(), DocDate = Date(dr["docDate"]), Bills = Convert.ToInt32(dr["bills"]),
                    Gross = Convert.ToDecimal(dr["m1"]), Deductions = Convert.ToDecimal(dr["deductions"]),
                    AdminCharges = Convert.ToDecimal(dr["adminCharges"]), Cheque = Convert.ToDecimal(dr["m2"]),
                    ChequeNo = dr["chequeNo"].ToString(), PoValue = Convert.ToDecimal(dr["poValue"]), Balance = Convert.ToDecimal(dr["balance"]),
                },
            }));
        }

        // GET api/MDDashboard/warranty/status?itemId=1704   (quantity and consignees per warranty status)
        [HttpGet("warranty/status")]
        public async Task<IActionResult> GetWarrantyStatus([FromQuery] DetailFilter filter)
        {
            return Ok(await QueryAsync("warranty", @"
SELECT status, SUM(m1) AS qty, COUNT(DISTINCT gid) AS consignees FROM d
WHERE (@Month = '' OR month = @Month) AND (@GroupId = 0 OR gid = @GroupId) GROUP BY status", filter, dr => new
            {
                Status = dr["status"].ToString(), Qty = Convert.ToDecimal(dr["qty"]), Consignees = Convert.ToInt32(dr["consignees"]),
            }));
        }

        // GET api/MDDashboard/warranty/items   (equipments for the filter)
        [HttpGet("warranty/items")]
        public async Task<IActionResult> GetWarrantyItems()
        {
            return Ok(await QueryAsync("warranty", "SELECT itemId, itemCode, itemName, COUNT(*) AS n FROM d GROUP BY itemId, itemCode, itemName ORDER BY itemName, itemId",
                new DetailFilter(), dr => new
            {
                Id = Convert.ToInt32(dr["itemId"]), Label = $"{dr["itemName"].ToString()!.Trim()} [{dr["itemCode"]}] ({dr["n"]})",
            }));
        }

        // GET api/MDDashboard/equipment/rows?search=anesthesia&page=1   (every equipment of the item master, all years)
        [HttpGet("equipment/rows")]
        [PagedReport("", SearchWords = true, SimilarIn = "ItemName")]
        public async Task<IActionResult> GetEquipment()
        {
            return Ok(await QueryAsync("warranty", @"
SELECT m.item_id, LTRIM(RTRIM(m.item_name)) AS itemName, m.item_code_as_per_tender AS itemCode, ISNULL(i.qty, 0) AS indentQty, ISNULL(p.qty, 0) AS poQty,
       ISNULL(w.qty, 0) AS installed, ISNULL(w.consignees, 0) AS consignees, ISNULL(w.active, 0) AS active, ISNULL(w.soon, 0) AS soon,
       ISNULL(w.expired, 0) AS expired, ISNULL(w.noDate, 0) AS noDate
FROM masitems m
LEFT JOIN (SELECT itemId, SUM(m1) AS qty, COUNT(DISTINCT gid) AS consignees, SUM(CASE WHEN status = 'In warranty' THEN m1 END) AS active,
                  SUM(CASE WHEN status = 'Expiring soon' THEN m1 END) AS soon, SUM(CASE WHEN status = 'Expired' THEN m1 END) AS expired,
                  SUM(CASE WHEN status = 'No date' THEN m1 END) AS noDate FROM d GROUP BY itemId) w ON w.itemId = m.item_id
LEFT JOIN (SELECT i.item_id, SUM(i.indent_quantity) AS qty FROM indent_items i
           INNER JOIN indent n ON n.indent_id = i.indent_id
           INNER JOIN indent_cons_items ci ON ci.indent_cons_items_id = n.indent_cons_items_id
           INNER JOIN indent_consolidation c ON c.indent_consolidation_id = ci.indent_consolidated_id AND c.status = 'C'
           GROUP BY i.item_id) i ON i.item_id = m.item_id
LEFT JOIN (SELECT pi.item_id, SUM(pi.quantity) AS qty FROM po_items pi INNER JOIN purchase_order p ON p.po_id = pi.po_id
           WHERE p.status IN ('Completed', 'Order Placed', 'Partially Received') GROUP BY pi.item_id) p ON p.item_id = m.item_id
WHERE m.parent_item_id IS NOT NULL OR i.qty > 0 OR p.qty > 0 OR w.qty > 0
ORDER BY itemName, m.item_id", new DetailFilter(), dr => new
            {
                ItemId = Convert.ToInt32(dr["item_id"]), ItemName = dr["itemName"].ToString(), ItemCode = dr["itemCode"].ToString(),
                IndentQty = Convert.ToDecimal(dr["indentQty"]), PoQty = Convert.ToDecimal(dr["poQty"]), Installed = Convert.ToDecimal(dr["installed"]),
                Consignees = Convert.ToInt32(dr["consignees"]), Active = Convert.ToDecimal(dr["active"]), Soon = Convert.ToDecimal(dr["soon"]),
                Expired = Convert.ToDecimal(dr["expired"]), NoDate = Convert.ToDecimal(dr["noDate"]),
            }));
        }

        // GET api/MDDashboard/item-parts?itemId=5878&page=1   (contents of one set)
        [HttpGet("item-parts")]
        [PagedReport("", SearchWords = true, SimilarIn = "Name")]
        public async Task<IActionResult> GetItemParts([FromQuery] int itemId)
        {
            const string sql = "SELECT a.*, p.po_no FROM (" + ItemParts + @") a
INNER JOIN purchase_order p ON p.po_id = a.po_id WHERE a.item_id = @ItemId ORDER BY a.SubPOItemid";
            await using var con = new SqlConnection(_config.GetConnectionString("DefaultConnection"));
            await con.OpenAsync();
            await using var cmd = new SqlCommand(sql, con);
            cmd.Parameters.AddWithValue("@ItemId", itemId);
            await using var dr = await cmd.ExecuteReaderAsync();
            static decimal Number(object value) => value == DBNull.Value ? 0 : Convert.ToDecimal(value);
            var rows = new List<object>();
            while (await dr.ReadAsync())
            {
                rows.Add(new
                {
                    Name = dr["SUbPOItemNAME"].ToString(),
                    Qty = Number(dr["SUBPOQTY"]),
                    BasicRate = Number(dr["BasicRate"]),
                    Gst = Number(dr["GST"]),
                    Rate = Number(dr["FinalRate"]),
                    Value = Number(dr["SUBPOValue"]),
                    PoNo = dr["po_no"].ToString(),
                });
            }
            return Ok(rows);
        }

        // GET api/MDDashboard/tender/items?docId=895&page=1   (equipments of one tender, with the quantity ordered on its POs)
        [HttpGet("tender/items")]
        [PagedReport("", SearchWords = true, SimilarIn = "ItemName")]
        public async Task<IActionResult> GetTenderItems([FromQuery] int docId)
        {
            const string sql = @"
SELECT m.item_code_as_per_tender AS itemCode, m.item_name AS itemName, i.qty, ISNULL(p.qty, 0) AS poQty, ISNULL(p.value, 0) AS poValue
FROM (SELECT item_id, SUM(tender_quantity) AS qty FROM tender_items WHERE tender_id = @TenderId GROUP BY item_id) i
INNER JOIN masitems m ON m.item_id = i.item_id
LEFT JOIN (SELECT pi.item_id, SUM(pi.quantity) AS qty, SUM(pi.totalprice) AS value
           FROM po_items pi INNER JOIN purchase_order p ON p.po_id = pi.po_id
           WHERE p.tender_id = @TenderId AND p.status IN ('Completed', 'Order Placed', 'Partially Received') GROUP BY pi.item_id) p ON p.item_id = i.item_id
ORDER BY m.item_name, m.item_id";
            await using var con = new SqlConnection(_config.GetConnectionString("DefaultConnection"));
            await con.OpenAsync();
            await using var cmd = new SqlCommand(sql, con);
            cmd.Parameters.AddWithValue("@TenderId", docId);
            await using var dr = await cmd.ExecuteReaderAsync();
            var rows = new List<object>();
            while (await dr.ReadAsync())
            {
                rows.Add(new
                {
                    ItemCode = dr["itemCode"].ToString(),
                    ItemName = dr["itemName"].ToString(),
                    Qty = dr["qty"] == DBNull.Value ? 0 : Convert.ToDecimal(dr["qty"]),
                    PoQty = Convert.ToInt64(dr["poQty"]),
                    PoValue = Convert.ToDecimal(dr["poValue"]),
                });
            }
            return Ok(rows);
        }
    }
}
