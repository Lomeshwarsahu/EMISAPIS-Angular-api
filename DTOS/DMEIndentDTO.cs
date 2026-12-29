namespace EMISAPIS.DTOS
{
    public class DmeFacHeadDto
    {
        public int HeadId { get; set; }
        public string HeadNo { get; set; } = string.Empty;
        public string HeadName { get; set; } = string.Empty;
    }

    /// <summary>Finance fund head (Mas_MainHead) with its active sub heads (SubHead). Created only by Finance.</summary>
    public class FundHeadDto
    {
        public int MHID { get; set; }
        public string MainHead { get; set; } = string.Empty;
        public List<FundSubHeadDto> SubHeads { get; set; } = new();
    }

    public class FundSubHeadDto
    {
        public int SHID { get; set; }
        public string SubHead { get; set; } = string.Empty;
    }

    public class CreateDmeFacHeadRequest
    {
        public string HeadNo { get; set; } = string.Empty;
        public string HeadName { get; set; } = string.Empty;
        public int UserId { get; set; }
    }

    public class FacilityIndentRowDto
    {
        public int IndentId { get; set; }
        public string McName { get; set; } = string.Empty;
        public int UserId { get; set; }
        public string ConsolidatedDate { get; set; } = string.Empty;
        public string AsLetterNo { get; set; } = string.Empty;
        public string AsDate { get; set; } = string.Empty;
        public string DispatchNo { get; set; } = string.Empty;
        public string DispatchDate { get; set; } = string.Empty;
        public int NosIndentQty { get; set; }
        public string EStatus { get; set; } = string.Empty;
        public string UploadStatus { get; set; } = string.Empty;
        public int FinancialYearId { get; set; }
    }

    public class CreateFacilityIndentRequest
    {
        public int UserId { get; set; }
        /// <summary>Legacy DMEFACHead id. No longer sent; new indents use MHID/SHID.</summary>
        public int BudgetId { get; set; }
        /// <summary>Finance main head (Mas_MainHead.MHID).</summary>
        public int MHID { get; set; }
        /// <summary>Finance sub head (SubHead.SHID); required when the main head has active sub heads.</summary>
        public int SHID { get; set; }
        public int FinancialYearId { get; set; }
        public string IndentDate { get; set; } = string.Empty;
        public string AsLetterNo { get; set; } = string.Empty;
        public string AsDate { get; set; } = string.Empty;
    }

    public class FacilityIndentHeaderDto
    {
        public int IndentId { get; set; }
        public int UserId { get; set; }
        public string McName { get; set; } = string.Empty;
        public string BudgetName { get; set; } = string.Empty;
        public string IndentDate { get; set; } = string.Empty;
        public int FinancialYearId { get; set; }
        public string Year { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string StatusLabel { get; set; } = string.Empty;
        public string AsLetterNo { get; set; } = string.Empty;
        public string AsDate { get; set; } = string.Empty;
        public string DispatchNo { get; set; } = string.Empty;
        public bool IsCompleted { get; set; }
    }

    public class FacilityIndentEquipmentDto
    {
        public int ItemId { get; set; }
        public string ItemCode { get; set; } = string.Empty;
        public string ItemName { get; set; } = string.Empty;
        public string ItemNameDisplay { get; set; } = string.Empty;
        public decimal ApproxRate { get; set; }
        /// <summary>Equipment category (maseqpcat.eqpcatname via masitems.eqpcatid); empty when not mapped.</summary>
        public string CategoryName { get; set; } = string.Empty;
    }

    public class FacilityIndentDeptRowDto
    {
        public int LocationId { get; set; }
        public string LocationName { get; set; } = string.Empty;
        public decimal CurrentStock { get; set; }
        public decimal Pipeline { get; set; }
        public decimal ExistingIndentQty { get; set; }
        public decimal ApproxRate { get; set; }
    }

    public class FacilityIndentItemRowDto
    {
        public int IndentItemId { get; set; }
        public int LocationId { get; set; }
        public string LocationName { get; set; } = string.Empty;
        public int ItemId { get; set; }
        public string ItemCode { get; set; } = string.Empty;
        public string ItemName { get; set; } = string.Empty;
        public decimal EstimatedCost { get; set; }
        public decimal IndentQuantity { get; set; }
        public decimal Value { get; set; }
        public decimal CurrentStock { get; set; }
        public decimal Pipeline { get; set; }
        public string Remarks { get; set; } = string.Empty;
        public string RcStatus { get; set; } = string.Empty;
    }

    public class AddFacilityIndentItemRequest
    {
        public int UserId { get; set; }
        public int ItemId { get; set; }
        public int LocationId { get; set; }
        public decimal FacilityIndQty { get; set; }
        public decimal ApproxRate { get; set; }
        public string Remarks { get; set; } = string.Empty;
    }

    public class DeleteFacilityIndentItemsRequest
    {
        public int UserId { get; set; }
        public List<int> IndentItemIds { get; set; } = new();
    }

    /// <summary>DMEFACADDIndent.aspx — OTP contact from users table.</summary>
    public class FacilityIndentOtpContactDto
    {
        public string Mobile { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string FacilityName { get; set; } = string.Empty;
    }

    public class FacilityIndentSendOtpRequest
    {
        public int UserId { get; set; }
        public string? Mobile { get; set; }
        public string? Email { get; set; }
    }

    public class ChangePasswordContactDto
    {
        public int UserId { get; set; }
        public string UserName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string Mobile { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
    }

    public class ChangePasswordSendOtpRequest
    {
        public int UserId { get; set; }
        public string? Mobile { get; set; }
        public string? Email { get; set; }
    }

    public class ChangePasswordRequest
    {
        public int UserId { get; set; }
        public string OTP { get; set; } = string.Empty;
        public string NewPassword { get; set; } = string.Empty;
        public string ConfirmPassword { get; set; } = string.Empty;
        public string Mobile { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
    }

    public class FacilityIndentReportDto
    {
        public FacilityIndentHeaderDto Header { get; set; } = new();
        public List<FacilityIndentReportLineDto> Lines { get; set; } = new();
        /// <summary>rdlDMEAIReport "Dispatch Date" (dd/MM/yyyy).</summary>
        public string DispatchDate { get; set; } = string.Empty;
        /// <summary>rdlDMEAIReport signature block (facility_type.SealDesignation).</summary>
        public string SealDesignation { get; set; } = string.Empty;
    }

    public class FacilityIndentReportLineDto
    {
        public string ItemCode { get; set; } = string.Empty;
        public string ItemName { get; set; } = string.Empty;
        public string LocationName { get; set; } = string.Empty;
        public decimal IndentQuantity { get; set; }
        public decimal EstimatedCost { get; set; }
        public decimal Value { get; set; }
        public string RcStatus { get; set; } = string.Empty;
        public string Supplier { get; set; } = string.Empty;
        public string PriceIncGst { get; set; } = string.Empty;
        public string TenderNo { get; set; } = string.Empty;
        public string TenderStatus { get; set; } = string.Empty;
        public string Remarks { get; set; } = string.Empty;
    }


    public class UserListDTO
    {
        public int UserId { get; set; }
        public string EmailId { get; set; } = string.Empty;
        public string UserName { get; set; } = string.Empty;
        public string Designation { get; set; } = string.Empty;
    }
    public class ConsolidatedIndentDTO
    {
        public string Description { get; set; } = string.Empty;
        public int IndentId { get; set; }
        public int LocationId { get; set; }
        public int DirectorateId { get; set; }
        public int FinancialYearId { get; set; }
        public string ConsolidatedDate { get; set; } = string.Empty;
        public string Entrydate { get; set; } = string.Empty;
        
        public decimal FinalQty { get; set; }
        public int NosIndentQty { get; set; }
        public string EStatus { get; set; } = string.Empty;
        public string UploadStatus { get; set; } = string.Empty;
        public string UserName { get; set; } = string.Empty;
        public int UserId { get; set; }
        public string DirApproved { get; set; } = string.Empty;
        public string? DispatchNo { get; set; }
        public DateTime? DispatchDT { get; set; }
    }


    public class IndentFacilityDetailDto
    {
        public int? UserId { get; set; }
        public string? UserName { get; set; }
        public int? DirectorateId { get; set; }
        public string? Year { get; set; }
        public int? FinancialYearId { get; set; }
        public string? IndentNo { get; set; }
        public string? ConsolidatedDate { get; set; }
        public string? Status { get; set; }
        public string? BudgetName { get; set; }
        public string? DispatchNo { get; set; }
        public string? ASLetterNo { get; set; }
        public string? ASDate { get; set; }
        public string? IsApproved { get; set; } // 'Y' = frozen and sent to CGMSC
    }


    public class SavedIndentItemDto
    {
        public int IndentItemId { get; set; }
        public int LocationId { get; set; }
        public string LocationName { get; set; } = string.Empty;
        public decimal CurrentStock { get; set; }
        public decimal Pipeline { get; set; }
        public int ItemId { get; set; }
        public string ItemName { get; set; } = string.Empty;
        public decimal IndentQuantity { get; set; }
        public decimal EstimatedCost { get; set; }
        public long Value { get; set; }
        public string ItemCodeAsPerTender { get; set; } = string.Empty;
        public string Remarks { get; set; } = string.Empty;
        public string RCStatus { get; set; } = string.Empty;
        public int FacilityId { get; set; }
        public decimal FinalQty { get; set; }
        public string? FilePath { get; set; }
    }

    public class EquipmentDropdownItemDto
    {
        public int ItemId { get; set; }
        public string ItemName { get; set; } = string.Empty;
    }

    public class UpdateDirApproveQtyRequestDto
    {
        public int IndentId { get; set; }
        public int IndentItemId { get; set; }
        public decimal DirApproveQty { get; set; }
    }
    public class FreezeAndSendToCgmscRequestDto
    {
        public int IndentId { get; set; }
        public string? Otp { get; set; }
        public string DispatchNo { get; set; } = string.Empty;
        public string DispatchDate { get; set; } = string.Empty;
        public int ApprovedBy { get; set; }
        public IFormFile? LetterFile { get; set; }
    }

    //public class FreezeAndSendToCgmscRequestDto
    //{
    //    public int IndentId { get; set; }
    //    public string Otp { get; set; } = string.Empty;
    //    public string DispatchNo { get; set; } = string.Empty;
    //    public string DispatchDate { get; set; } = string.Empty;
    //    public int ApprovedBy { get; set; }
    //    public IFormFile? LetterFile { get; set; }
    //}
    public class SavedConsigneeIndentItemDto
    {
        public int LocationId { get; set; }
        public string LocationName { get; set; } = string.Empty;
        public decimal CurrentStock { get; set; }
        public decimal Pipeline { get; set; }
        public int ItemId { get; set; }
        public string ItemName { get; set; } = string.Empty;
        public decimal IndentQuantity { get; set; }
        public decimal EstimatedCost { get; set; }
        public long Value { get; set; }
        public string EqpCode { get; set; } = string.Empty;
        public string Remarks { get; set; } = string.Empty;
        public string RCStatus { get; set; } = string.Empty;
        public string TenderDT { get; set; } = string.Empty;
        public string TenderNo { get; set; } = string.Empty;
        public string FinalStatus { get; set; } = string.Empty;
        public string Supplier { get; set; } = string.Empty;
        public decimal PriceIncGST { get; set; }
    }

}
