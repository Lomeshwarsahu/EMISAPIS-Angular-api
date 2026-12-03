using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using EMISAPIS.DTOS;
using EMISAPIS.Helpers;
using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;

namespace EMISAPIS.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class PerformanceController : ControllerBase
    {
        private readonly IConfiguration _config;
        private readonly OtpSmsService _otpSms;

        public PerformanceController(IConfiguration config, OtpSmsService otpSms)
        {
            _config = config;
            _otpSms = otpSms;
        }

        /// <summary>
        /// Performancecertificate.aspx lnkOtp / lnkOtpPO (smsmail.GetOTPForLeavy / GetOTPForPOPerformance).
        /// serviceType 1 = tender leavy (refId = tenderId), 2 = PO performance (refId = poId).
        /// Text + DLT template come from masOTPTable.
        /// </summary>
        [HttpPost("SendOtp")]
        public async Task<IActionResult> SendOtp([FromBody] PerformanceSendOtpDto dto)
        {
            if (dto == null || dto.UserId <= 0 || dto.RefId <= 0 || (dto.ServiceType != 1 && dto.ServiceType != 2))
                return BadRequest(new { message = "userId, refId and serviceType (1 or 2) are required." });

            using var conn = new SqlConnection(ConnStr);
            await conn.OpenAsync();

            string mobile;
            using (var cmd = new SqlCommand("SELECT storeOfficerMob FROM users WHERE user_id = @uid", conn))
            {
                cmd.Parameters.AddWithValue("@uid", dto.UserId);
                mobile = ((await cmd.ExecuteScalarAsync())?.ToString() ?? "").Trim();
            }
            if (mobile.Length != 10)
                return BadRequest(new { message = "No valid mobile number registered for this user." });

            string text, para2, para3, templateId;
            using (var cmd = new SqlCommand("SELECT TemplateID, text, para2, para3 FROM masOTPTable WHERE ServiceType = @st", conn))
            {
                cmd.Parameters.AddWithValue("@st", dto.ServiceType);
                using var r = await cmd.ExecuteReaderAsync();
                if (!await r.ReadAsync())
                    return StatusCode(500, new { message = "OTP template not found in masOTPTable." });
                templateId = r["TemplateID"]?.ToString() ?? "";
                text = r["text"]?.ToString() ?? "";
                para2 = r["para2"]?.ToString() ?? "";
                para3 = r["para3"]?.ToString() ?? "";
            }
            var parts = text.Split(',');
            if (parts.Length < 4)
                return StatusCode(500, new { message = "masOTPTable text is not in the expected format." });

            var otp = System.Security.Cryptography.RandomNumberGenerator.GetInt32(1000, 10000).ToString();
            var msg = otp + parts[1] + para2 + parts[2] + para3 + parts[3];

            using (var cmd = new SqlCommand("UPDATE users SET OTP = @otp WHERE user_id = @uid", conn))
            {
                cmd.Parameters.AddWithValue("@otp", otp);
                cmd.Parameters.AddWithValue("@uid", dto.UserId);
                await cmd.ExecuteNonQueryAsync();
            }

            var (sent, detail) = await _otpSms.TrySendOtpAsync(mobile, otp, templateId, messageTemplate: msg);
            if (!sent && _otpSms.Options.Enabled)
                return StatusCode(502, new { message = "OTP saved but SMS gateway failed. Please retry.", detail });

            try
            {
                var refCol = dto.ServiceType == 1 ? "tender_id" : "poid";
                using var log = new SqlCommand(
                    $"INSERT INTO smslog(mobno, sms, entrydate, module, {refCol}, OTP) VALUES(@mob, @sms, GETDATE(), @st, @ref, @otp)", conn);
                log.Parameters.AddWithValue("@mob", mobile);
                log.Parameters.AddWithValue("@sms", msg);
                log.Parameters.AddWithValue("@st", dto.ServiceType.ToString());
                log.Parameters.AddWithValue("@ref", dto.RefId);
                log.Parameters.AddWithValue("@otp", otp);
                await log.ExecuteNonQueryAsync();
            }
            catch (SqlException)
            {
                // smslog is audit only; schema may differ per server.
            }

            return Ok(new { message = "OTP sent to mobile ********" + mobile[^3..] });
        }

        private string ConnStr => _config.GetConnectionString("DefaultConnection");

        [HttpGet("GetPerformanceGrid")]
        public IActionResult GetPerformanceGrid([FromQuery] int userId)
        {
            var list = new List<PerformanceGridDto>();
            using var conn = new SqlConnection(ConnStr);
            conn.Open();

            string whuser, joinwh, whponoid, pflag;
            if (userId == 1)
            {
                whuser = " and m.TOUSERID in (1)";
                joinwh = " inner join ";
                pflag = " and PRESENTFILEFLAG = 'Y'";
                whponoid = "";
            }
            else
            {
                joinwh = " left outer join ";
                whuser = " and m.TOUSERID in (5,29)";
                whponoid = " and pres.PONOID is null ";
                pflag = "";
            }

            string sql = @" select distinct
 p.outward_no+'/'+p.po_no as pono,
 (case when p.soissueDT is null then convert(varchar,p.po_date,103) else convert(varchar,p.soissueDT,103) end) as po_date,
 pi.quantity as POQTY,inst.instQTY
 ,convert(varchar,LastInstDT,103) as LastInstDT1,LastInstDT
 ,sp.name
 ,te.tender_no
 ,case when te.performacereq='Y' then 'Yes' else case when te.performacereq='N' then 'No' else 'NA' end end as PRequired
 ,mp.PStatus,sp.supplier_id
 ,p.Potype
 ,p.po_id
 ,te.releasetype,te.releasevalue,ms.item_code_as_per_tender,ms.item_name
 ,isnull(cpp.status,'No Online Complain') as CStatus
 ,case when rtrim(ltrim(te.releasetype))='W' then Convert(varchar,(DATEADD(WEEK, te.releasevalue,red.LastInstDT)),103)
  else case when rtrim(ltrim(te.releasetype))='M' then Convert(varchar,(DATEADD(MONTH, te.releasevalue,red.LastInstDT)),103) else 'NA' end end as LimitDT
 ,case when rec20by is not null then 'Forward' else '' end as PresentFile,p.fileno,Convert(varchar,p.filedt,103) as filedt
 ,case when rec20by is not null then 'Download' else '' end as DownloadPerf
 ,te.tender_id
 from BLPTAXS t
 inner join BLPSANCTIONS s on s.SANCTIONID=t.SANCTIONID
 inner join MASBUDGET b on b.BUDGETID=s.BUDGETID
 inner join purchase_order p on p.po_id=s.po_id
 INNER JOIN tenders te on te.tender_id = p.tender_id
 LEFT OUTER JOIN
 (
   SELECT sum(pi.quantity) AS quantity, pi.po_id, pi.item_id, sum(pi.totalprice) AS totalprice
   FROM po_items pi GROUP BY pi.po_id, pi.item_id
 ) pi ON pi.po_id = p.po_id
 LEFT OUTER JOIN
 (
   SELECT max(ri.installation_date) LastInstDT, r.po_id
   FROM receipts r inner join receipt_item_details ri ON ri.receipt_id = r.receipt_id
   WHERE r.recieved_date IS NOT NULL AND r.status IN ('C')
   GROUP BY r.po_id
 ) AS red ON red.po_id = pi.po_id
 LEFT OUTER JOIN
 (
   SELECT sum(ri.received_qty) as instQTY,r.po_id
   FROM receipts r inner join receipt_item_details ri ON ri.receipt_id = r.receipt_id
   WHERE r.recieved_date IS NOT NULL AND r.status IN ('C')
   GROUP BY r.po_id
 ) AS inst ON inst.po_id = pi.po_id
 inner join masitems ms on ms.item_id = pi.item_id
 inner join massuppliers sp on sp.supplier_id=p.supplier_id
 inner join BLPPAYMENTS py on py.paymentid=s.paymentid
 inner join MasCGMSCAccNos mcn on mcn.bankid = py.CGMSCPAIDBANKID
 left outer join MasPStatus mp on mp.PType=py.status
 left outer join
 (
   select cp.status,cp.location_id,cp.item_id,cp.item_detail_id,r.po_id from complaints cp
   inner join receipt_item_details ric on ric.item_detail_id = cp.item_detail_id
   inner join receipts r on r.receipt_id=ric.receipt_id and r.location_id=cp.location_id
 ) cpp on cpp.po_id = pi.po_id
 " + joinwh + @"
 (
   select Max(m.PONOID) as PONOID from users u
   inner join masfilemovementother m on m.TOUSERID=u.user_id " + pflag + " and Ptype=2 " + whuser + @"
   group by m.PONOID
 ) pres on pres.PONOID=p.po_id and pres.PONOID = pi.po_id
 where py.STATUS='P' and t.TAXTYPEID=250 and isnull(t.TAXVALUE,0)>0 " + whponoid + @" and isnull(ISRELEASE,'N')='N'
 order by LastInstDT ";

            using var cmd = new SqlCommand(sql, conn);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var limitDT = reader["LimitDT"]?.ToString() ?? "";
                var cstatus = reader["CStatus"]?.ToString() ?? "";

                bool isEligible = false;
                if (limitDT != "NA" && limitDT != "")
                {
                    if (DateTime.TryParseExact(limitDT, "dd/MM/yyyy",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out DateTime dtLimit))
                    {
                        isEligible = DateTime.Now > dtLimit;
                    }
                }
                else if (limitDT == "NA")
                {
                    isEligible = true;
                }

                string rowColor = "white";
                bool canRelease = true;

                if (cstatus == "Booked" || !isEligible)
                    rowColor = "LightPink";
                else if (cstatus != "Booked" && !isEligible)
                    rowColor = "LightBlue";
                else
                    rowColor = "LightGreen";

                if (cstatus == "Booked") canRelease = false;
                if (!isEligible) canRelease = false;

                list.Add(new PerformanceGridDto
                {
                    PoId = reader["po_id"] != DBNull.Value ? Convert.ToInt32(reader["po_id"]) : 0,
                    Pono = reader["pono"]?.ToString() ?? "",
                    PoDate = reader["po_date"]?.ToString() ?? "",
                    POQTY = reader["POQTY"] != DBNull.Value ? Convert.ToDecimal(reader["POQTY"]) : 0,
                    InstQTY = reader["instQTY"] != DBNull.Value ? Convert.ToDecimal(reader["instQTY"]) : 0,
                    LastInstDT1 = reader["LastInstDT1"]?.ToString() ?? "",
                    Name = reader["name"]?.ToString() ?? "",
                    TenderNo = reader["tender_no"]?.ToString() ?? "",
                    PRequired = reader["PRequired"]?.ToString() ?? "",
                    PStatus = reader["PStatus"]?.ToString() ?? "",
                    SupplierId = reader["supplier_id"] != DBNull.Value ? Convert.ToInt32(reader["supplier_id"]) : 0,
                    Potype = reader["Potype"]?.ToString() ?? "",
                    ReleaseType = reader["releasetype"]?.ToString() ?? "",
                    ReleaseValue = reader["releasevalue"] != DBNull.Value ? Convert.ToInt32(reader["releasevalue"]) : 0,
                    ItemCode = reader["item_code_as_per_tender"]?.ToString() ?? "",
                    ItemName = reader["item_name"]?.ToString() ?? "",
                    CStatus = cstatus,
                    LimitDT = limitDT,
                    PresentFile = reader["PresentFile"]?.ToString() ?? "",
                    FileNo = reader["fileno"]?.ToString() ?? "",
                    Filedt = reader["filedt"]?.ToString() ?? "",
                    DownloadPerf = reader["DownloadPerf"]?.ToString() ?? "",
                    TenderId = reader["tender_id"] != DBNull.Value ? Convert.ToInt32(reader["tender_id"]) : 0,
                    RowColor = rowColor,
                    CanRelease = canRelease
                });
            }
            return Ok(list);
        }

        [HttpGet("GetTenderLeavy")]
        public IActionResult GetTenderLeavy([FromQuery] int tenderId)
        {
            using var conn = new SqlConnection(ConnStr);
            conn.Open();
            string sql = @"SELECT A.TENDER_NO,
              convert(varchar(10), A.TENDER_DATE, 103) as TENDER_DATE,
              A.TENDER_ID, a.releasetype, a.performacereq, a.releasevalue,
              CONVERT(varchar(10),A.performanceentrydt,103) as performanceentrydt
              FROM TENDERS A
              WHERE A.TENDER_ID=@tid";
            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@tid", tenderId);
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                return Ok(new TenderLeavyDto
                {
                    TenderId = Convert.ToInt32(reader["TENDER_ID"]),
                    TenderNo = reader["TENDER_NO"]?.ToString() ?? "",
                    TenderDate = reader["TENDER_DATE"]?.ToString() ?? "",
                    ReleaseType = reader["releasetype"]?.ToString() ?? "M",
                    Performacereq = reader["performacereq"]?.ToString() ?? "Y",
                    ReleaseValue = reader["releasevalue"] != DBNull.Value ? Convert.ToInt32(reader["releasevalue"]) : 0,
                    PerformanceEntryDt = reader["performanceentrydt"]?.ToString() ?? ""
                });
            }
            return Ok(new TenderLeavyDto());
        }

        [HttpPost("UpdateTenderLeavy")]
        public IActionResult UpdateTenderLeavy([FromBody] UpdateTenderLeavyDto dto)
        {
            using var conn = new SqlConnection(ConnStr);
            conn.Open();

            string errMsg = "";
            if ((dto.ReleaseType == "M" || dto.ReleaseType == "W") && (!dto.ReleaseValue.HasValue || dto.ReleaseValue == 0))
                errMsg = "Please Enter Release Duration (No.of (Week/Month))";
            if ((dto.ReleaseType == "M" || dto.ReleaseType == "W") && dto.Performacereq == "NA")
                errMsg = "Performance Certificate will be Yes or No";
            if (dto.ReleaseType == "NA" && dto.ReleaseValue.HasValue && dto.ReleaseValue > 0)
                errMsg = "Release Duration should be Blank in case of Not Required";
            if (dto.ReleaseType == "NA" && dto.Performacereq == "Y")
                errMsg = "Performance Certificate will not be Required";

            if (!string.IsNullOrEmpty(errMsg))
                return BadRequest(new { message = errMsg });

            string sql = @"UPDATE TENDERS SET releasetype=@rt, performacereq=@pr, releasevalue=@rv,
              performanceentrydt=GETDATE(), PReleaseOTP=@otp WHERE TENDER_ID=@tid";
            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@rt", dto.ReleaseType);
            cmd.Parameters.AddWithValue("@pr", dto.Performacereq);
            cmd.Parameters.AddWithValue("@rv", (object)dto.ReleaseValue ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@otp", dto.Otp ?? "");
            cmd.Parameters.AddWithValue("@tid", dto.TenderId);
            cmd.ExecuteNonQuery();

            return Ok(new { message = "Performance Release Clause Successfully Updated In Tender" });
        }

        [HttpGet("GetPerformanceHeader")]
        public IActionResult GetPerformanceHeader([FromQuery] int poId)
        {
            using var conn = new SqlConnection(ConnStr);
            conn.Open();
            string sql = @" select A.PO_ID,
              convert(varchar,case when a.soissueDT is null then a.po_date else a.soissueDT end,103) as po_date,
              a.TENDER_ID, a.PO_NO,nosc,POQTY,isnull(dis,0) as dis,isnull(receipt_qty,0) as receipt_qty,isnull(insQTY,0) as insQTY,
              make,model,percentage,basic_rate,item_code_as_per_tender,item_name,b.item_id,
              case when te.releasetype='W' then 'Week' else 'Month' end as releasetype,te.releasevalue
              from purchase_order a
              INNER JOIN tenders te on te.tender_id = a.tender_id
              left outer join
              (
                select count(distinct consignee_id) as nosc, sum(quantity) POQTY,sum(dis) as dis,sum(receipt_qty) as receipt_qty,sum(insQTY) insQTY,
                a.po_id, a.make,a.model,a.percentage,a.basic_rate,item_code_as_per_tender,item_name,a.item_id
                from
                (
                  select pi.consignee_id,pi.quantity,d.dis,r.receipt_qty,i.insQTY,pi.po_id,ci.make,ci.model,ci.percentage,ci.basic_rate,
                  m.item_code_as_per_tender,m.item_name,m.item_id
                  from po_items pi
                  inner join contract_items ci on ci.contract_item_id=pi.contract_item_id
                  inner join maslocations l on l.location_id=pi.consignee_id
                  inner join masitems m on m.item_id=pi.item_id
                  left outer join
                  (select r.location_id,sum(r.receipt_qty) as receipt_qty,r.po_id from receipts r group by r.location_id,r.po_id) r
                    on r.location_id=pi.consignee_id and r.po_id=pi.po_id
                  left outer join
                  (select r.location_id,sum(ri.received_qty) as insQTY,r.po_id from receipts r
                   inner join receipt_item_details ri on ri.receipt_id=r.receipt_id group by r.location_id,r.po_id) i
                    on i.location_id=pi.consignee_id and i.po_id=pi.po_id
                  left outer join
                  (select sum(si.Supplyqty) dis,s.po_id,s.location_id from SupplierDispatch s
                   inner join Issue_item_details si on si.Issue_id=s.Issue_id group by s.location_id,s.po_id) d
                    on d.location_id=pi.consignee_id and d.po_id=pi.po_id
                  where pi.po_id=@poId
                ) a
                group by a.po_id,a.make,a.model,a.percentage,a.basic_rate,item_code_as_per_tender,item_name,item_id
              ) b on b.po_id=a.po_id
              where a.po_id=@poId";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@poId", poId);
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                return Ok(new PerformanceHeaderDto
                {
                    PoId = Convert.ToInt32(reader["PO_ID"]),
                    PoDate = reader["po_date"]?.ToString() ?? "",
                    TenderId = reader["TENDER_ID"] != DBNull.Value ? Convert.ToInt32(reader["TENDER_ID"]) : 0,
                    PoNo = reader["PO_NO"]?.ToString() ?? "",
                    NoOfConsignee = reader["nosc"] != DBNull.Value ? Convert.ToInt32(reader["nosc"]) : 0,
                    POQTY = reader["POQTY"] != DBNull.Value ? Convert.ToDecimal(reader["POQTY"]) : 0,
                    DispatchQty = reader["dis"] != DBNull.Value ? Convert.ToDecimal(reader["dis"]) : 0,
                    ReceiptQty = reader["receipt_qty"] != DBNull.Value ? Convert.ToDecimal(reader["receipt_qty"]) : 0,
                    InsQTY = reader["insQTY"] != DBNull.Value ? Convert.ToDecimal(reader["insQTY"]) : 0,
                    ItemCode = reader["item_code_as_per_tender"]?.ToString() ?? "",
                    ItemName = reader["item_name"]?.ToString() ?? "",
                    Make = reader["make"]?.ToString() ?? "",
                    Model = reader["model"]?.ToString() ?? "",
                    Percentage = reader["percentage"] != DBNull.Value ? Convert.ToDecimal(reader["percentage"]) : 0,
                    BasicRate = reader["basic_rate"] != DBNull.Value ? Convert.ToDecimal(reader["basic_rate"]) : 0,
                    ReleaseType = reader["releasetype"]?.ToString() ?? "",
                    ReleaseValue = reader["releasevalue"] != DBNull.Value ? Convert.ToInt32(reader["releasevalue"]) : 0
                });
            }
            return Ok(new PerformanceHeaderDto());
        }

        [HttpGet("GetConsigneeInstallation")]
        public IActionResult GetConsigneeInstallation([FromQuery] int poId)
        {
            var list = new List<ConsigneeInstallationDto>();
            using var conn = new SqlConnection(ConnStr);
            conn.Open();
            string sql = @" select 0 as SlNo, l.location_name, pi.consignee_id,
              sum(pi.quantity) POQTY,isnull(dis,0) as dis,isnull(receiptQTY,0) as receiptQTY,isnull(insqty,0)insqty,
              '.pdf' as ext,pi.po_id,'' as InstalationReportFile, ins.installation_date
              from po_items pi
              inner join maslocations l on l.location_id=pi.consignee_id
              left outer join
              (select sum(si.Supplyqty) dis,s.po_id,s.location_id from SupplierDispatch s
               inner join Issue_item_details si on si.Issue_id=s.Issue_id
               where s.status='C' group by s.location_id,s.po_id) d on d.location_id=pi.consignee_id and d.po_id=pi.po_id
              left outer join
              (select isnull(sum(r.receipt_qty),0) as receiptQTY,r.po_id,r.location_id
               from receipts r where r.recieved_date is not null and r.status in ('C','Received')
               group by po_id,r.location_id) as re on re.po_id=pi.po_id and re.location_id=pi.consignee_id
              left outer join
              (select sum(ri.received_qty) as insqty,r.po_id,r.location_id,convert(varchar,Max(installation_date),103) as installation_date
               from receipts r left outer join receipt_item_details ri on ri.receipt_id=r.receipt_id
               where r.recieved_date is not null and r.status in ('C')
               group by r.po_id,r.location_id) as ins on ins.po_id=pi.po_id and ins.location_id=pi.consignee_id
              where pi.po_id=@poId
              group by pi.consignee_id,pi.po_id,l.location_name,dis,receiptQTY,insqty,ins.installation_date";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@poId", poId);
            using var reader = cmd.ExecuteReader();
            int sno = 0;
            while (reader.Read())
            {
                sno++;
                list.Add(new ConsigneeInstallationDto
                {
                    SlNo = sno,
                    LocationName = reader["location_name"]?.ToString() ?? "",
                    ConsigneeId = reader["consignee_id"] != DBNull.Value ? Convert.ToInt32(reader["consignee_id"]) : 0,
                    POQTY = reader["POQTY"] != DBNull.Value ? Convert.ToDecimal(reader["POQTY"]) : 0,
                    Dis = reader["dis"] != DBNull.Value ? Convert.ToDecimal(reader["dis"]) : 0,
                    ReceiptQTY = reader["receiptQTY"] != DBNull.Value ? Convert.ToDecimal(reader["receiptQTY"]) : 0,
                    Insqty = reader["insqty"] != DBNull.Value ? Convert.ToDecimal(reader["insqty"]) : 0,
                    InstallationDate = reader["installation_date"]?.ToString() ?? ""
                });
            }
            return Ok(list);
        }

        [HttpPost("SavePerformanceRelease")]
        public IActionResult SavePerformanceRelease([FromBody] SavePerformanceReleaseDto dto)
        {
            using var conn = new SqlConnection(ConnStr);
            conn.Open();

            string sql1 = @" Update receipt_item_details set Recom20='Y',RecomDT=getdate()
              where receipt_id in (select receipt_id from receipts where po_id=@poId)";
            using (var cmd1 = new SqlCommand(sql1, conn))
            {
                cmd1.Parameters.AddWithValue("@poId", dto.PoId);
                cmd1.ExecuteNonQuery();
            }

            string sql2 = @" update purchase_order set Rec20by=@userId, Rec20DT=GETDATE() where po_id=@poId";
            using (var cmd2 = new SqlCommand(sql2, conn))
            {
                cmd2.Parameters.AddWithValue("@userId", dto.UserId);
                cmd2.Parameters.AddWithValue("@poId", dto.PoId);
                cmd2.ExecuteNonQuery();
            }

            return Ok(new { message = "Performance Release Successfully Updated for this PO, Please Take Forward Action" });
        }

        [HttpGet("GetSendToUsers")]
        public IActionResult GetSendToUsers([FromQuery] int userId, [FromQuery] string flag)
        {
            var list = new List<SendToUserDto>();
            string whereClause = "";
            if (flag == "S")
            {
                if (userId == 12 || userId == 11)
                    whereClause = " and roleid in (16,14) ";
                else if (userId == 14)
                    whereClause = " and roleid in (12,16) ";
                else if (userId == 16)
                    whereClause = " and roleid in (17,18,19) ";
                else if (userId == 17)
                    whereClause = " and user_id in (16,18,19) ";
                else if (userId == 18)
                    whereClause = " and user_id in (16,17,19) ";
                else if (userId == 19)
                    whereClause = " and user_id in (16,17,18) ";
                else
                    whereClause = " and user_id in (1) ";
            }
            else
            {
                if (userId == 29)
                    whereClause = " and user_id in (1) ";
                else if (userId == 5)
                    whereClause = " and user_id in (1) ";
                else if (userId == 1)
                    whereClause = " and user_id in (21) ";
            }

            using var conn = new SqlConnection(ConnStr);
            conn.Open();
            string sql = "select user_id, user_name from users where 1=1 " + whereClause;
            using var cmd = new SqlCommand(sql, conn);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new SendToUserDto
                {
                    UserId = Convert.ToInt32(reader["user_id"]),
                    UserName = reader["user_name"]?.ToString() ?? ""
                });
            }
            return Ok(list);
        }

        [HttpPost("ForwardPerformanceFile")]
        public IActionResult ForwardPerformanceFile([FromBody] ForwardFilePerformanceDto dto)
        {
            using var conn = new SqlConnection(ConnStr);
            conn.Open();

            string checkSql = @"select 1 from masfilemovementother where presentfileflag='Y' and ponoid=@poId";
            using (var cmd = new SqlCommand(checkSql, conn))
            {
                cmd.Parameters.AddWithValue("@poId", dto.PonoId);
                var exists = cmd.ExecuteScalar();
                if (exists != null)
                {
                    string updSql = @"update masfilemovementother set presentfileflag='N' where ponoid=@poId";
                    using var updCmd = new SqlCommand(updSql, conn);
                    updCmd.Parameters.AddWithValue("@poId", dto.PonoId);
                    updCmd.ExecuteNonQuery();
                }
            }

            DateTime fwdDate = DateTime.TryParseExact(dto.ForwardDate, "dd/MM/yyyy",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out DateTime parsed) ? parsed : DateTime.Now;

            string insSql = @"insert into masfilemovementother(userid,todate,entryDT,remarks,Flag,presentfileflag,touserid,ponoid,Ptype)
              values(@userId, @fwdDate, GETDATE(), @remarks, @flag, 'Y', @toUserId, @poId, 2)";
            using var insCmd = new SqlCommand(insSql, conn);
            insCmd.Parameters.AddWithValue("@userId", dto.UserId);
            insCmd.Parameters.AddWithValue("@fwdDate", fwdDate.ToString("yyyy-MM-dd HH:mm:ss.fff"));
            insCmd.Parameters.AddWithValue("@remarks", dto.Remarks ?? "");
            insCmd.Parameters.AddWithValue("@flag", dto.Flag ?? "S");
            insCmd.Parameters.AddWithValue("@toUserId", dto.ToUserId);
            insCmd.Parameters.AddWithValue("@poId", dto.PonoId);
            insCmd.ExecuteNonQuery();

            return Ok(new { message = "File Forwarded Successfully!" });
        }

        // Performance/EMISPerf20_RDLC.aspx (Per20Certificate.rdlc) as printable HTML; ReportViewer is not available on .NET 6.
        [HttpGet("generate-perf20-pdf")]
        public IActionResult GeneratePerf20Pdf([FromQuery] int poNoId)
        {
            if (poNoId <= 0)
                return BadRequest(new { message = "PONOID is required." });

            const string headerSql = @" select A.PO_ID, convert(varchar,case when a.soissueDT is null then  a.po_date else a.soissueDT end,103) as po_date,sp.name  as SupplierName,  a.TENDER_ID, a.outward_no+'-'+a.PO_NO as PO_NO,nosc,POQTY,isnull(dis,0) as dis ,isnull(receipt_qty,0) as receipt_qty,isnull(insQTY,0) as insQTY,
make,model,percentage,basic_rate,single_unit_price ,item_code_as_per_tender,item_name,b.item_id,case when te.releasetype='W' then 'Week' else 'Month' end as releasetype,te.releasevalue,te.tender_no
 from purchase_order a
inner join massuppliers sp on sp.supplier_id=a.supplier_id
 INNER JOIN  tenders te on te.tender_id = a.tender_id
left outer join 
(

select count (distinct consignee_id) as nosc, sum(quantity) POQTY,sum(dis) as dis,sum(receipt_qty) as receipt_qty,sum(insQTY) insQTY
,a.po_id,
a.make,a.model,a.percentage,a.basic_rate,a.single_unit_price ,a.item_code_as_per_tender ,a.item_name,a.item_id
from 
(

select pi.consignee_id,pi.quantity,d.dis,r.receipt_qty,i.insQTY,pi.po_id,ci.make,ci.model,ci.percentage,ci.basic_rate,ci.single_unit_price
,m.item_code_as_per_tender ,m.item_name,m.item_id
 from po_items pi 
inner join  contract_items ci on ci.contract_item_id=pi.contract_item_id
inner join maslocations l on l.location_id=pi.consignee_id
inner join masitems m on m.item_id=pi.item_id

left outer join 
(
select r.location_id,sum(r.receipt_qty) as receipt_qty,r.po_id from receipts r
group by r.location_id,r.po_id

) r on r.location_id=pi.consignee_id and r.po_id=pi.po_id

left outer join 
(
select r.location_id,sum(ri.received_qty) as insQTY,r.po_id from receipts r
inner join receipt_item_details ri on ri.receipt_id=r.receipt_id
group by r.location_id,r.po_id
) i on i.location_id=pi.consignee_id and i.po_id=pi.po_id

left outer join
(
select sum(si.Supplyqty) dis,s.po_id,s.location_id from SupplierDispatch s 
inner join Issue_item_details si on si.Issue_id=s.Issue_id
group by s.location_id,s.po_id
) d on d.location_id=pi.consignee_id and d.po_id=pi.po_id
where pi.po_id= @PoId 
) a 
group by a.po_id,a.make,a.model,a.percentage,a.basic_rate,a.single_unit_price ,
item_code_as_per_tender ,item_name,item_id
) b on b.po_id=a.po_id
where a.po_id=@PoId";
            const string itemsSql = @" select l.location_name, make_no as Srno,convert(varchar,installation_date,103) as installation_date ,convert(varchar,warenty_from,103) as warenty_from ,convert(varchar,warenty_to,103) as warenty_to,
compDT,CloseDT,ComplDetail,ActionTaken,case when CompStatus is null then 'No Complain' else CompStatus end as CompStatus
,POQTY as ConPOQTY,dis as ConDisp,receiptQTY as conRec,insqty as Coninst,

r.po_id,r.location_id,ri.item_detail_id from receipt_item_details ri 
inner join receipts r on r.receipt_id=ri.receipt_id
inner join maslocations l on l.location_id=r.location_id

left outer join 
(
select 0 as SlNo, l.location_name, pi.consignee_id,sum(pi.quantity) POQTY,isnull(dis,0) as dis ,isnull(receiptQTY,0) as receiptQTY ,isnull(insqty,0)insqty
,pi.po_id from po_items pi 

  inner join maslocations l on l.location_id=pi.consignee_id
 left outer join
(
select sum(si.Supplyqty) dis,s.po_id,s.location_id from SupplierDispatch s 
inner join Issue_item_details si on si.Issue_id=s.Issue_id
where s.status='C'  
group by s.location_id,s.po_id
) d on d.location_id=pi.consignee_id and d.po_id=pi.po_id

 left outer join 
 (
 select isnull(sum(r.receipt_qty),0) as receiptQTY ,r.po_id,r.location_id 
 from receipts r
where r.recieved_date is not null and r.status in ('C','Received') 
group by po_id,r.location_id
 )as re on re.po_id=pi.po_id  and re.location_id=pi.consignee_id


  left outer join 
 (
 select sum(ri.received_qty) as insqty,r.po_id,r.location_id from receipts r
left outer join receipt_item_details ri on ri.receipt_id=r.receipt_id
where r.recieved_date is not null and r.status in ('C') 
group by r.po_id,r.location_id
 )as ins on ins.po_id=pi.po_id  and ins.location_id=pi.consignee_id
where pi.po_id=@PoId 
group by pi.consignee_id,pi.po_id,l.location_name,dis,receiptQTY,insqty
) d on d.consignee_id=l.location_id and d.po_id=r.po_id

left outer join 
( 
select cp.status as CompStatus,cp.location_id,cp.item_id,cp.item_detail_id,r.po_id,convert(varchar,complaint_date,103) as compDT,convert(varchar,comp_closed_on,103) as CloseDT,complaint_details as ComplDetail,cp.preventive_action  as ActionTaken from complaints cp
inner join receipt_item_details ric on ric.item_detail_id = cp.item_detail_id 
inner join receipts r on r.receipt_id=ric.receipt_id and r.location_id=cp.location_id
 ) cpp on cpp.po_id = r.po_id  and cpp.location_id=l.location_id and cpp.item_detail_id=ri.item_detail_id
where r.po_id=@PoId 
order by l.location_id";

            DataTable dtHeader = Query(headerSql, ("@PoId", poNoId));
            if (dtHeader.Rows.Count == 0)
                return NotFound(new { message = "Purchase order not found." });
            DataTable dtItems = Query(itemsSql, ("@PoId", poNoId));
            DataRow h = dtHeader.Rows[0];

            var report = new HtmlReportBuilder("EMIS: Performance Certificate")
                .InfoGrid(new (string, object?)[]
                {
                    ("Supplier", h["SupplierName"]),
                    ("Tender No", h["tender_no"]),
                    ("PO No", h["PO_NO"]),
                    ("PO Date", h["po_date"]),
                    ("Item", $"{h["item_code_as_per_tender"]} - {h["item_name"]}"),
                    ("Make / Model", $"{h["make"]} / {h["model"]}"),
                    ("PO / Receipt / Installed Qty", $"{h["POQTY"]} / {h["receipt_qty"]} / {h["insQTY"]}"),
                    ("Release Period", $"{h["releasevalue"]} {h["releasetype"]}"),
                });

            // Consignee summary (one row per location), then the serial-wise installation / complaint log.
            var consignees = dtItems.AsEnumerable()
                .GroupBy(r => r["location_id"]?.ToString())
                .Select(g => g.First());
            report.Heading("Consignee Wise Installation Summary")
                .Table(consignees,
                    ("Consignee", r => r["location_name"]),
                    ("PO QTY", r => r["ConPOQTY"]),
                    ("Received QTY", r => r["conRec"]),
                    ("Installed QTY", r => r["Coninst"]))
                .Heading("Consignee Wise Installation/Complain Log Details")
                .Table(dtItems.AsEnumerable(),
                    ("Consignee", r => r["location_name"]),
                    ("Machine Serial No", r => r["Srno"]),
                    ("Installation Date", r => r["installation_date"]),
                    ("Warranty Upto", r => r["warenty_to"]),
                    ("Complain Status", r => r["CompStatus"]),
                    ("Complain Detail", r => r["CompStatus"]?.ToString() == "No Complain" ? "-" : $"{r["ComplDetail"]} Dated: {r["compDT"]}"),
                    ("Action Details", r => r["CompStatus"]?.ToString() == "No Complain" ? "-" : $"{r["ActionTaken"]} Closed DT: {r["CloseDT"]}"))
                .Signatures("BME", "GM(EQP)");

            return Content(report.Build(), "text/html");
        }

        [HttpGet("get-cheque-prep-grid")]
        public IActionResult GetChequePrepGrid([FromQuery] string? status)
        {
            var list = new List<ChequePrepGridDto>();
            try
            {
                using var conn = new SqlConnection(ConnStr);
                conn.Open();

                string whereClause = "";
                if (!string.IsNullOrEmpty(status))
                {
                    whereClause = status == "Complete"
                        ? " AND ISNULL(cp.cheque_no, '') != '' "
                        : " AND (cp.cheque_no IS NULL OR cp.cheque_no = '') ";
                }

                string sql = @"SELECT cp.payment_id, cp.payment_no, cp.po_no, cp.fund,
                    cp.no_of_supplier, cp.no_of_pos, cp.to_be_released_amt,
                    cp.withheld_recovered_amt, cp.status,
                    cp.cgmsc_account_no, cp.cheque_no,
                    CONVERT(varchar, cp.cheque_dt, 103) AS cheque_dt,
                    CONVERT(varchar, cp.paid_on, 103) AS paid_on
                    FROM Payment20ChequePrep cp WHERE 1=1 " + whereClause;

                using var cmd = new SqlCommand(sql, conn);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    list.Add(new ChequePrepGridDto
                    {
                        PaymentId = Convert.ToInt32(reader["payment_id"]),
                        PaymentNo = reader["payment_no"]?.ToString() ?? "",
                        PoNo = reader["po_no"]?.ToString() ?? "",
                        Fund = reader["fund"]?.ToString() ?? "",
                        NoOfSupplier = reader["no_of_supplier"] != DBNull.Value ? Convert.ToInt32(reader["no_of_supplier"]) : 0,
                        NoOfPos = reader["no_of_pos"] != DBNull.Value ? Convert.ToInt32(reader["no_of_pos"]) : 0,
                        ToBeReleasedAmt = reader["to_be_released_amt"] != DBNull.Value ? Convert.ToDecimal(reader["to_be_released_amt"]) : 0,
                        WithheldRecoveredAmt = reader["withheld_recovered_amt"] != DBNull.Value ? Convert.ToDecimal(reader["withheld_recovered_amt"]) : 0,
                        Status = reader["status"]?.ToString() ?? "",
                        CgmscAccountNo = reader["cgmsc_account_no"]?.ToString() ?? "",
                        ChequeNo = reader["cheque_no"]?.ToString() ?? "",
                        ChequeDt = reader["cheque_dt"]?.ToString() ?? "",
                        PaidOn = reader["paid_on"]?.ToString() ?? ""
                    });
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[PerformanceController] GetChequePrepGrid handled exception: {ex.Message}");
            }
            return Ok(list);
        }

        [HttpPost("update-cheque-info")]
        public IActionResult UpdateChequeInfo([FromBody] UpdateChequeInfoDto dto)
        {
            try
            {
                using var conn = new SqlConnection(ConnStr);
                conn.Open();
                string sql = @"UPDATE Payment20ChequePrep SET cheque_no=@cn, cheque_dt=@cd, paid_on=@po WHERE payment_id=@pid";
                using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@cn", dto.ChequeNo ?? "");
                cmd.Parameters.AddWithValue("@cd", (object)dto.ChequeDt ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@po", (object)dto.PaidOn ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@pid", dto.PaymentId);
                cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[PerformanceController] UpdateChequeInfo handled exception: {ex.Message}");
            }
            return Ok(new { message = "Cheque info updated successfully" });
        }

        // Performance/SanctionNotSheet.aspx (rdlcSanc20.rdlc): 20% release sanction notesheet as printable HTML.
        [HttpGet("generate-sanction-notesheet")]
        public IActionResult GenerateSanctionNotesheet([FromQuery] int paymentid)
        {
            if (paymentid <= 0)
                return BadRequest(new { message = "Paymentid is required." });

            const string sql = @" select c.item_name as name , b.BUDGETNAME,te.tender_no,p.outward_no+'/'+p.po_no as pono, 

convert(varchar,(case when p.soissueDT is not null then soissueDT else p.po_date end),105) as podate
,installedQTY,c.nosCon,Convert(varchar,LInstallationDT,105) as LInstallationDT,te.releasevalue,case when rtrim(ltrim(te.releasetype)) ='W' then 'Week' else 'Month' end as Releasep
,cast(Round(bp.SANCTIONEDAMOUNT,0) as bigint) as sanctionamt,cast(Round(bp.supchequeamt,0) as bigint) as supchequeamt,
cast(Round(TAXVALUE,0) as bigint) as Witled,Convert(varchar,bp.AIDDATE,105) as AIDDATE,bp.AIDNO,cast(Round(r.releaseamt,0) as bigint) as releaseamt
,r.po_id
,case when rtrim(ltrim(te.releasetype)) ='W' then Convert(varchar,(DATEADD(WEEK, te.releasevalue,i.LInstallationDT)),105)
else case when rtrim(ltrim(te.releasetype))  ='M' then Convert(varchar,(DATEADD(MONTH, te.releasevalue,i.LInstallationDT)),105)  else 
'NA'  end end as LimitDT 
,isnull(cpp.status,'No Online Complain') as CStatus
,te.tender_id,sp.supplier_id,p.po_id
,case when te.performacereq='Y' then 'Yes' else case when  te.performacereq='N' then 'No'
else 'NA' end end as Prequired
,POQTY,nosCon
from BLPTaxsRelease r
left outer  join 
(
select p.po_id,count(distinct p.consignee_id) as nosCon,m.item_name,sum(p.quantity) as POQTY from po_items p
inner join masitems m on m.item_id=p.item_id
group by p.po_id,m.item_name 

) c on c.po_id=r.po_id

left outer join 
(
select t.TAXID,t.TAXVALUE,t.SANCTIONID from BLPTAXS t
where  t.TAXTYPEID=250 
)  t on t.TAXID=r.taxid

left outer join 
(
select s.SANCTIONID,sum(s.SANCTIONEDAMOUNT) as SANCTIONEDAMOUNT,s.po_id,max(p.AIDDATE) as AIDDATE
,p.AIDNO,sum(s.chequeAmt) as supchequeamt from BLPSANCTIONS s
inner join BLPPAYMENTS p on p.PAYMENTID=s.PAYMENTID
where p.STATUS='P'
group by s.po_id,s.SANCTIONID,p.AIDNO
) bp on bp.po_id=r.po_id and bp.SANCTIONID=t.SANCTIONID

left outer join 
(
select sum(bi.INVOICEABSQTY) as installedQTY,b.po_id,b.SANCTIONID,count(distinct pi.consignee_id) nosCin,LInstallationDT from BLPINVOICES b 
inner join BLPINVOICEITEMS bi on bi.INVOICEID=b.INVOICEID
inner join po_items pi on pi.po_item_id=bi.ORDERITEMID
inner join receipt_item_details r on r.item_detail_id =bi.RECEIPTITEMID
left outer join 
(
select b.SANCTIONID,b.po_id,max(r.installation_date) as LInstallationDT from  receipt_item_details r
inner join BLPINVOICEITEMS bi on bi.RECEIPTITEMID=r.item_detail_id
inner join BLPINVOICES b on b.INVOICEID=bi.INVOICEID
group by SANCTIONID,b.po_id
) ins on ins.po_id=b.po_id and ins.SANCTIONID=b.SANCTIONID
group by b.po_id,b.SANCTIONID,LInstallationDT
) i on i.po_id=r.po_id and i.SANCTIONID=t.SANCTIONID


left outer join 
( 
select cp.status,cp.location_id,cp.item_id,cp.item_detail_id,r.po_id from complaints cp
inner join receipt_item_details ric on ric.item_detail_id = cp.item_detail_id 
inner join receipts r on r.receipt_id=ric.receipt_id and r.location_id=cp.location_id
 ) cpp on cpp.po_id =r.po_id  
inner join MASBUDGET b on b.BUDGETID=r.fundid
inner join  purchase_order p on p.po_id=r.po_id
inner join massuppliers sp on sp.supplier_id=p.supplier_id
inner join tenders te on te.tender_id=p.tender_id
where r.paymentid=@PaymentId";
            DataTable dt = Query(sql, ("@PaymentId", paymentid));
            if (dt.Rows.Count == 0)
                return NotFound(new { message = "No release found for this payment." });
            DataRow first = dt.Rows[0];

            var report = new HtmlReportBuilder("Sanction Notesheet: Performance (20%) Release")
                .InfoGrid(new (string, object?)[]
                {
                    ("Tender No", first["tender_no"]),
                    ("Fund", first["BUDGETNAME"]),
                    ("Performance Required", first["Prequired"]),
                    ("Release Clause", $"{first["releasevalue"]} {first["Releasep"]}"),
                })
                .Table(dt.AsEnumerable(),
                    ("PO Number", r => $"{r["pono"]} Dt {r["podate"]}"),
                    ("Item Name", r => r["name"]),
                    ("PO QTY", r => r["POQTY"]),
                    ("Installed QTY", r => r["installedQTY"]),
                    ("Last Inst Date", r => r["LInstallationDT"]),
                    ("Gross Paid", r => r["sanctionamt"]),
                    ("Supplier Paid", r => r["supchequeamt"]),
                    ("Witheld", r => r["Witled"]),
                    ("Paid Info", r => $"{r["AIDNO"]}, Dt {r["AIDDATE"]}"),
                    ("To be Released Amt", r => r["releaseamt"]),
                    ("Complain Status", r => r["CStatus"]));

            return Content(report.Build(), "text/html");
        }

        // Performancecertificate.aspx "Download": uploaded performance certificate PDF (Mongo PerCertificate, keyed by po_id).
        [HttpGet("perf-certificate-file")]
        public async Task<IActionResult> GetPerfCertificateFile([FromQuery] int poId)
        {
            if (poId <= 0)
                return BadRequest(new { message = "poId is required." });

            var file = await new MongoService().GetPerformanceCertificateFile(poId);
            if (file == null || file.ExtFile == null || file.ExtFile.Length == 0)
                return NotFound(new { message = "Performance certificate not uploaded." });

            string name = string.IsNullOrWhiteSpace(file.ExtFileName) ? $"PerfCertificate_{poId}" : file.ExtFileName;
            return File(file.ExtFile, "application/pdf", name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? name : name + ".pdf");
        }

        private DataTable Query(string sql, params (string Name, object Value)[] parameters)
        {
            var dt = new DataTable();
            using var conn = new SqlConnection(ConnStr);
            using var cmd = new SqlCommand(sql, conn);
            foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
            using var da = new SqlDataAdapter(cmd);
            da.Fill(dt);
            return dt;
        }

        // ── Performace20 Consignee ──────────────────────────────────────

        [HttpGet("get-consignee-detail")]
        public IActionResult GetConsigneeDetail([FromQuery] int poId)
        {
            var header = new ConsigneeDetailHeaderDto();
            var grid = new List<ConsigneeDetailGridDto>();

            using var conn = new SqlConnection(ConnStr);
            conn.Open();

            string headerSql = @"select a.po_id,
              convert(varchar,case when a.soissueDT is null then a.po_date else a.soissueDT end,103) as po_date,
              a.po_no, b.item_code_as_per_tender, b.item_name,
              b.percentage, b.basic_rate, b.nosc, b.model, b.make,
              b.POQTY, b.dis, b.receipt_qty, b.insQTY, te.releasetype, te.releasevalue
              from purchase_order a
              inner join (
                select pi.po_id, max(ci.make) as make, max(ci.model) as model, max(ci.percentage) as percentage,
                  max(ci.basic_rate) as basic_rate, max(m.item_code_as_per_tender) as item_code_as_per_tender,
                  max(m.item_name) as item_name, count(distinct pi.consignee_id) as nosc,
                  sum(pi.quantity) as POQTY, isnull(sum(d.dis),0) as dis,
                  isnull(sum(r.receipt_qty),0) as receipt_qty, isnull(sum(i.insQTY),0) as insQTY
                from po_items pi
                inner join contract_items ci on ci.contract_item_id = pi.contract_item_id
                inner join masitems m on m.item_id = pi.item_id
                left outer join (select r.location_id, sum(r.receipt_qty) as receipt_qty, r.po_id
                  from receipts r group by r.location_id, r.po_id) r
                  on r.location_id = pi.consignee_id and r.po_id = pi.po_id
                left outer join (select r.location_id, sum(ri.received_qty) as insQTY, r.po_id
                  from receipts r inner join receipt_item_details ri on ri.receipt_id = r.receipt_id
                  group by r.location_id, r.po_id) i
                  on i.location_id = pi.consignee_id and i.po_id = pi.po_id
                left outer join (select sum(si.Supplyqty) as dis, s.po_id, s.location_id
                  from SupplierDispatch s inner join Issue_item_details si on si.Issue_id = s.Issue_id
                  group by s.location_id, s.po_id) d
                  on d.location_id = pi.consignee_id and d.po_id = pi.po_id
                where pi.po_id = @poId
                group by pi.po_id
              ) b on b.po_id = a.po_id
              inner join tenders te on te.tender_id = a.tender_id
              where a.po_id = @poId";

            using (var cmd = new SqlCommand(headerSql, conn))
            {
                cmd.Parameters.AddWithValue("@poId", poId);
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    header.PoId = Convert.ToInt32(reader["po_id"]);
                    header.PoDate = reader["po_date"]?.ToString() ?? "";
                    header.PoNo = reader["po_no"]?.ToString() ?? "";
                    header.ItemCode = reader["item_code_as_per_tender"]?.ToString() ?? "";
                    header.ItemName = reader["item_name"]?.ToString() ?? "";
                    header.Percentage = reader["percentage"] != DBNull.Value ? Convert.ToDecimal(reader["percentage"]) : 0;
                    header.BasicRate = reader["basic_rate"] != DBNull.Value ? Convert.ToDecimal(reader["basic_rate"]) : 0;
                    header.NoOfConsignee = reader["nosc"] != DBNull.Value ? Convert.ToInt32(reader["nosc"]) : 0;
                    header.Model = reader["model"]?.ToString() ?? "";
                    header.Make = reader["make"]?.ToString() ?? "";
                    header.POQTY = reader["POQTY"] != DBNull.Value ? Convert.ToDecimal(reader["POQTY"]) : 0;
                    header.DispatchQty = reader["dis"] != DBNull.Value ? Convert.ToDecimal(reader["dis"]) : 0;
                    header.ReceiptQty = reader["receipt_qty"] != DBNull.Value ? Convert.ToDecimal(reader["receipt_qty"]) : 0;
                    header.InsQTY = reader["insQTY"] != DBNull.Value ? Convert.ToDecimal(reader["insQTY"]) : 0;
                    var rt = reader["releasetype"]?.ToString() ?? "";
                    var rv = reader["releasevalue"] != DBNull.Value ? Convert.ToInt32(reader["releasevalue"]) : 0;
                    header.ReleaseType = rt == "W" ? "Week" : rt == "M" ? "Month" : rt;
                    header.ReleaseDur = rv > 0 ? rv.ToString() : "";
                }
            }

            string gridSql = @"select l.location_name,
              pi.quantity as po_qty, isnull(d.dis,0) as dispatched_qty,
              isnull(r.receipt_qty,0) as received_qty, isnull(i.insQTY,0) as installed_qty,
              i.installation_date
              from po_items pi
              inner join maslocations l on l.location_id = pi.consignee_id
              left outer join (select r.location_id, sum(r.receipt_qty) as receipt_qty, r.po_id
                from receipts r group by r.location_id, r.po_id) r
                on r.location_id = pi.consignee_id and r.po_id = pi.po_id
              left outer join (select r.location_id, sum(ri.received_qty) as insQTY, r.po_id,
                  convert(varchar, max(ri.installation_date), 103) as installation_date
                from receipts r inner join receipt_item_details ri on ri.receipt_id = r.receipt_id
                where r.recieved_date is not null and r.status in ('C')
                group by r.location_id, r.po_id) i
                on i.location_id = pi.consignee_id and i.po_id = pi.po_id
              left outer join (select sum(si.Supplyqty) as dis, s.po_id, s.location_id
                from SupplierDispatch s inner join Issue_item_details si on si.Issue_id = s.Issue_id
                where s.status = 'C' group by s.location_id, s.po_id) d
                on d.location_id = pi.consignee_id and d.po_id = pi.po_id
              where pi.po_id = @poId
              order by l.location_name";

            using (var cmd = new SqlCommand(gridSql, conn))
            {
                cmd.Parameters.AddWithValue("@poId", poId);
                using var reader = cmd.ExecuteReader();
                int sno = 0;
                while (reader.Read())
                {
                    sno++;
                    grid.Add(new ConsigneeDetailGridDto
                    {
                        Sno = sno,
                        LocationName = reader["location_name"]?.ToString() ?? "",
                        PoQty = reader["po_qty"] != DBNull.Value ? Convert.ToDecimal(reader["po_qty"]) : 0,
                        DispatchedQty = reader["dispatched_qty"] != DBNull.Value ? Convert.ToDecimal(reader["dispatched_qty"]) : 0,
                        ReceivedQty = reader["received_qty"] != DBNull.Value ? Convert.ToDecimal(reader["received_qty"]) : 0,
                        InstalledQty = reader["installed_qty"] != DBNull.Value ? Convert.ToDecimal(reader["installed_qty"]) : 0,
                        InstallationDate = reader["installation_date"]?.ToString() ?? ""
                    });
                }
            }

            return Ok(new ConsigneeDetailResponseDto { Header = header, Grid = grid });
        }

        [HttpPost("upload-consignee-performance")]
        public IActionResult UploadConsigneePerformance([FromBody] UploadConsigneePerformanceDto dto)
        {
            using var conn = new SqlConnection(ConnStr);
            conn.Open();
            string sql = @"update purchase_order set
              PerfCertType = @perfCertType, Rec20by = @userId, Rec20DT = GETDATE()
              where po_id = @poId";
            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@poId", dto.PoId);
            cmd.Parameters.AddWithValue("@perfCertType", dto.PerfCertType);
            cmd.Parameters.AddWithValue("@userId", dto.UserId);
            cmd.ExecuteNonQuery();
            return Ok(new { message = "Consignee performance uploaded successfully" });
        }

        // ── FIN Release ────────────────────────────────────────────────

        [HttpGet("get-release-years")]
        public IActionResult GetReleaseYears()
        {
            // Performance/PerformancecertificateFIN.aspx FillYear()
            var list = new List<ReleaseYearDto>();
            try
            {
                using var conn = new SqlConnection(ConnStr);
                conn.Open();
                const string sql = "select year, financial_year_id from mas_financial_year where financial_year_id > 15 order by from_date desc";
                using var cmd = new SqlCommand(sql, conn);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    list.Add(new ReleaseYearDto
                    {
                        ReleaseYearId = Convert.ToInt32(reader["financial_year_id"]),
                        ReleaseYearName = reader["year"]?.ToString() ?? ""
                    });
                }
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading release years.", detail = ex.Message });
            }
            return Ok(list);
        }

        [HttpGet("get-funds")]
        public IActionResult GetFunds()
        {
            // Performance/PerformancecertificateFIN.aspx FillBudget() — "Fund" is the budget head (MASBUDGET)
            var list = new List<FundDto>();
            try
            {
                using var conn = new SqlConnection(ConnStr);
                conn.Open();
                const string sql = "select budgetid, budgetname from MASBUDGET order by budgetname";
                using var cmd = new SqlCommand(sql, conn);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    list.Add(new FundDto
                    {
                        FundId = Convert.ToInt32(reader["budgetid"]),
                        FundName = reader["budgetname"]?.ToString() ?? ""
                    });
                }
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading funds.", detail = ex.Message });
            }
            return Ok(list);
        }

        [HttpGet("get-fin-release-grid")]
        public IActionResult GetFinReleaseGrid([FromQuery] int releaseYearId, [FromQuery] int fundId)
        {
            // Performance/PerformancecertificateFIN.aspx fillgrid(): pending 20% withheld taxes (TAXTYPEID 250) not yet
            // released, file forwarded to FIN. Release year is not a grid filter in the legacy page; fund = BUDGETID (optional).
            var list = new List<FinReleaseGridDto>();
            string sql = @"  select  distinct
 p.outward_no+'/'+p.po_no as pono,(case when p.soissueDT is null then convert(varchar,p.po_date,103) else convert(varchar,p.soissueDT,103) end) as po_date,
 pi.quantity as POQTY,inst.instQTY
 ,convert(varchar,LastInstDT,103) as LastInstDT1,LastInstDT

 

 ,te.tender_no

 ,case when  te.performacereq ='Y' then 'Yes' else case when  te.performacereq ='N' then  'No' else 'NA' end end as PRequired
 ,mp.PStatus,sp.supplier_id
 ,p.Potype
 ,p.po_id
,te.releasetype,te.releasevalue,ms.item_code_as_per_tender,ms.item_name
,isnull(cpp.status,'No Online Complain') as CStatus
, case when rtrim(ltrim(te.releasetype)) ='W' then Convert(varchar,(DATEADD(WEEK, te.releasevalue,red.LastInstDT)),103)
else case when rtrim(ltrim(te.releasetype))  ='M' then Convert(varchar,(DATEADD(MONTH, te.releasevalue,red.LastInstDT)),103)  else 
'NA'  end end as LimitDT 
, case when rec20by is not null then 'Forward' else '' end as PresentFile,p.fileno,Convert(varchar,p.filedt,103) as filedt
,case when rec20by is not null then 'Download' else '' end as DownloadPerf
,cast(Round(t.TAXVALUE,0) as bigint) as WithledAmt,cast(Round(s.SANCTIONEDAMOUNT,0) as bigint) as SANCTIONEDAMOUNT,Convert(varchar,s.SANCTIONDATE,103) as SANCTIONDATE
,s.SANCTIONID,cast(Round(isnull(rt.RecoveredAmt,0),0) as bigint) as RecoveredAmt ,isnull(rt.Remarks,'-') as Remarks,t.TAXID
,cast(Round(isnull(rt.ReleaseAmt,0),0) as bigint) as  ReleaseAmt
 ,sp.name
,s.BUDGETID,b.BUDGETNAME,
s.PAYMENTID
,bp.AIDNO,Convert(varchar,bp.AIDDATE,103) as AIDDATE
,bp.CGMSCPAIDBANKID,mc.ACCOUNTNAME as cgmscACNAME,mc.ACCOUNTNO as CGMSCACNO,mc.BRANCH as cgmscBranch,mc.IFSCCODE
,bp.SUPPAIDBANKID,sc.BANKNAME,sc.IFSCCODE,sc.BRANCH as supBranch,sc.ACCOUNTNO,sc.ACCOUNTNAME as supACNAME
  from BLPTAXS t
inner join BLPSANCTIONS s on s.SANCTIONID=t.SANCTIONID
inner join MASBUDGET b on b.BUDGETID=s.BUDGETID
inner join purchase_order p on p.po_id=s.po_id
INNER JOIN  tenders te on te.tender_id = p.tender_id
inner join BLPPAYMENTS bp on bp.PAYMENTID=s.PAYMENTID
LEFT OUTER join MasSupplierAccNos sc on sc.BANKACCOUNTID=bp.SUPPAIDBANKID
inner join MasCGMSCAccNos mc on mc.bankid=bp.CGMSCPAIDBANKID
LEFT OUTER JOIN
(
SELECT   
sum(pi.quantity) AS quantity, pi.po_id, pi.item_id, sum(pi.totalprice) AS totalprice
FROM po_items pi
 GROUP BY pi.po_id, pi.item_id
 ) pi ON pi.po_id = p.po_id 
 LEFT OUTER JOIN
(
SELECT max(ri.installation_date) LastInstDT, r.po_id
FROM   receipts r 
inner join receipt_item_details ri ON ri.receipt_id = r.receipt_id
WHERE r.recieved_date IS NOT NULL AND r.status IN ('C')
GROUP BY r.po_id
) AS red ON red.po_id = pi.po_id
 LEFT OUTER JOIN
(
SELECT sum(ri.received_qty) as instQTY,r.po_id
FROM   receipts r 
inner join receipt_item_details ri ON ri.receipt_id = r.receipt_id
WHERE r.recieved_date IS NOT NULL AND r.status IN ('C')
GROUP BY r.po_id
) AS inst ON inst.po_id = pi.po_id
inner join masitems ms on ms.item_id = pi.item_id
inner join massuppliers sp on sp.supplier_id=p.supplier_id
inner join BLPPAYMENTS py on py.paymentid=s.paymentid 
inner join MasCGMSCAccNos mcn on mcn.bankid = py.CGMSCPAIDBANKID
left outer join MasPStatus mp on mp.PType=py.status 

left outer join 
( 
select cp.status,cp.location_id,cp.item_id,cp.item_detail_id,r.po_id from complaints cp
inner join receipt_item_details ric on ric.item_detail_id = cp.item_detail_id 
inner join receipts r on r.receipt_id=ric.receipt_id and r.location_id=cp.location_id
 ) cpp on cpp.po_id = pi.po_id  

 left outer join 
 (
 select  Max(m.PONOID) as PONOID  from users u 
inner join masfilemovementother m on m.TOUSERID=u.user_id and  Ptype=2  and m.TOUSERID in (5,29)
group by m.PONOID

 ) pres on pres.PONOID=p.po_id 

 left outer join

 (select RecoveredAmt,Remarks,TAXID, SanctionID,ReleaseAmt from BLPTaxsRelease )
 rt on rt.taxid = t.TAXID and rt.SanctionID = t.SANCTIONID

where py.STATUS='P'  and t.TAXTYPEID=250  and isnull(t.TAXVALUE,0)>0 and pres.PONOID is not null and isnull(t.ISRELEASE,'N')='N'  and t.paymentid is null
" + (fundId > 0 ? " and s.BUDGETID = @fundId" : "") + @"
order by s.BUDGETID, sp.supplier_id";
            try
            {
                using var conn = new SqlConnection(ConnStr);
                conn.Open();
                using var cmd = new SqlCommand(sql, conn);
                if (fundId > 0) cmd.Parameters.AddWithValue("@fundId", fundId);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var limitDT = reader["LimitDT"]?.ToString() ?? "";
                    bool isEligible = limitDT == "NA";
                    if (!isEligible && DateTime.TryParseExact(limitDT, "dd/MM/yyyy",
                            System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.None, out var dtLimit))
                    {
                        isEligible = DateTime.Now > dtLimit;
                    }

                    list.Add(new FinReleaseGridDto
                    {
                        PoId = reader["po_id"] != DBNull.Value ? Convert.ToInt32(reader["po_id"]) : 0,
                        Fund = reader["BUDGETNAME"]?.ToString() ?? "",
                        SupplierName = reader["name"]?.ToString() ?? "",
                        NastiNo = reader["fileno"]?.ToString() ?? "",
                        PoNo = reader["pono"]?.ToString() ?? "",
                        InstalledQty = reader["instQTY"] != DBNull.Value ? Convert.ToDecimal(reader["instQTY"]) : 0,
                        LastInstalledDate = reader["LastInstDT1"]?.ToString() ?? "",
                        ChequeDt = reader["AIDDATE"]?.ToString() ?? "",
                        WithheldAmt = reader["WithledAmt"] != DBNull.Value ? Convert.ToDecimal(reader["WithledAmt"]) : 0,
                        RecoveredAmount = reader["RecoveredAmt"] != DBNull.Value ? Convert.ToDecimal(reader["RecoveredAmt"]) : 0,
                        ToBeReleasedAmt = reader["ReleaseAmt"] != DBNull.Value ? Convert.ToDecimal(reader["ReleaseAmt"]) : 0,
                        Remarks = reader["Remarks"]?.ToString() ?? "",
                        PaidFrom = string.Join(", ", new[] { reader["cgmscACNAME"]?.ToString(), reader["CGMSCACNO"]?.ToString(), reader["cgmscBranch"]?.ToString() }.Where(x => !string.IsNullOrWhiteSpace(x))),
                        PaidTo = string.Join(", ", new[] { reader["supACNAME"]?.ToString(), reader["ACCOUNTNO"]?.ToString(), reader["supBranch"]?.ToString() }.Where(x => !string.IsNullOrWhiteSpace(x))),
                        TenderNo = reader["tender_no"]?.ToString() ?? "",
                        PerformanceRequired = reader["PRequired"]?.ToString() ?? "",
                        ComplaintStatus = reader["CStatus"]?.ToString() ?? "",
                        IsEligible = isEligible,
                    });
                }
            }
            catch (SqlException ex)
            {
                return StatusCode(500, new { message = "Error loading FIN release grid.", detail = ex.Message });
            }
            return Ok(list);
        }

        [HttpPost("update-release-data")]
        public IActionResult UpdateReleaseData([FromBody] UpdateReleaseDataDto dto)
        {
            using var conn = new SqlConnection(ConnStr);
            conn.Open();
            string sql = @"update payment_release set
              recovered_amount = @recoveredAmount, remarks = @remarks, updated_by = @userId, updated_dt = GETDATE()
              where po_id = @poId";
            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@poId", dto.PoId);
            cmd.Parameters.AddWithValue("@recoveredAmount", (object)dto.RecoveredAmount ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@remarks", dto.Remarks ?? "");
            cmd.Parameters.AddWithValue("@userId", dto.UserId);
            cmd.ExecuteNonQuery();
            return Ok(new { message = "Release data updated successfully" });
        }

        [HttpPost("go-for-cheque-preparation")]
        public IActionResult GoForChequePreparation([FromBody] GoForChequePreparationDto dto)
        {
            using var conn = new SqlConnection(ConnStr);
            conn.Open();
            foreach (var poId in dto.PoIds)
            {
                string sql = @"insert into cheque_preparation_batch(po_id, created_by, created_dt, status)
                  values(@poId, @userId, GETDATE(), 'Pending')";
                using var cmd = new SqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("@poId", poId);
                cmd.Parameters.AddWithValue("@userId", dto.UserId);
                cmd.ExecuteNonQuery();
            }
            return Ok(new { message = "Cheque preparation batch created successfully" });
        }

        [HttpGet("get-forward-users")]
        public IActionResult GetForwardUsers([FromQuery] int userId, [FromQuery] string flag)
        {
            var list = new List<ForwardUserDto>();
            string whereClause = "";
            if (flag == "S")
            {
                if (userId == 12 || userId == 11)
                    whereClause = " and roleid in (16,14) ";
                else if (userId == 14)
                    whereClause = " and roleid in (12,16) ";
                else if (userId == 16)
                    whereClause = " and roleid in (17,18,19) ";
                else if (userId == 17)
                    whereClause = " and user_id in (16,18,19) ";
                else if (userId == 18)
                    whereClause = " and user_id in (16,17,19) ";
                else if (userId == 19)
                    whereClause = " and user_id in (16,17,18) ";
                else
                    whereClause = " and user_id in (1) ";
            }
            else
            {
                if (userId == 29) whereClause = " and user_id in (1) ";
                else if (userId == 5) whereClause = " and user_id in (1) ";
                else if (userId == 1) whereClause = " and user_id in (21) ";
            }

            using var conn = new SqlConnection(ConnStr);
            conn.Open();
            string sql = "select user_id, user_name from users where 1=1 " + whereClause;
            using var cmd = new SqlCommand(sql, conn);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new ForwardUserDto
                {
                    UserId = Convert.ToInt32(reader["user_id"]),
                    UserName = reader["user_name"]?.ToString() ?? ""
                });
            }
            return Ok(list);
        }

        [HttpPost("forward-file")]
        public IActionResult ForwardFile([FromBody] ForwardFilePerformanceDto dto)
        {
            using var conn = new SqlConnection(ConnStr);
            conn.Open();

            string checkSql = "select 1 from masfilemovementother where presentfileflag='Y' and ponoid=@poId";
            using (var cmd = new SqlCommand(checkSql, conn))
            {
                cmd.Parameters.AddWithValue("@poId", dto.PonoId);
                var exists = cmd.ExecuteScalar();
                if (exists != null)
                {
                    string updSql = "update masfilemovementother set presentfileflag='N' where ponoid=@poId";
                    using var updCmd = new SqlCommand(updSql, conn);
                    updCmd.Parameters.AddWithValue("@poId", dto.PonoId);
                    updCmd.ExecuteNonQuery();
                }
            }

            DateTime fwdDate = DateTime.TryParseExact(dto.ForwardDate, "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out DateTime parsed) ? parsed : DateTime.Now;

            string insSql = @"insert into masfilemovementother(userid,todate,entryDT,remarks,Flag,presentfileflag,touserid,ponoid,Ptype)
              values(@userId, @fwdDate, GETDATE(), @remarks, @flag, 'Y', @toUserId, @poId, 2)";
            using var insCmd = new SqlCommand(insSql, conn);
            insCmd.Parameters.AddWithValue("@userId", dto.UserId);
            insCmd.Parameters.AddWithValue("@fwdDate", fwdDate.ToString("yyyy-MM-dd HH:mm:ss.fff"));
            insCmd.Parameters.AddWithValue("@remarks", dto.Remarks ?? "");
            insCmd.Parameters.AddWithValue("@flag", dto.Flag ?? "S");
            insCmd.Parameters.AddWithValue("@toUserId", dto.ToUserId);
            insCmd.Parameters.AddWithValue("@poId", dto.PonoId);
            insCmd.ExecuteNonQuery();

            return Ok(new { message = "File Forwarded Successfully!" });
        }
    }
}
