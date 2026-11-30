using MongoDB.Driver;

namespace EMISAPIS.Helpers
{
    public class MongoService
    {
        private readonly IMongoCollection<ReceiptItemFiles> _collection;
        private readonly IMongoCollection<DescrepencyFiles> _descrepencyCollection;
        private readonly IMongoCollection<EelSubmissionFiles> _eelSubmissionCollection;
        private readonly IMongoCollection<PoReallocationFile> _reallocationCollection;
        private readonly IMongoCollection<PoAmendmentFile> _amendmentCollection;
        // Legacy TenderItemsPriceGEM/AR: reagent & accessories lists, keyed by live_tender_price.tPpriceid (same shape as PORealloaction).
        private readonly IMongoCollection<PoReallocationFile> _priceReagentCollection;
        private readonly IMongoCollection<PoReallocationFile> _priceAccessoriesCollection;
        // Legacy TenderCoverAObClaimAfterB (Freeze Cover B): "Demo for Bulk" PDF, keyed by tender_id (same shape as PORealloaction).
        private readonly IMongoCollection<PoReallocationFile> _demoFileCollection;
        // Legacy MongoDB_Class.Insert_Performance_File: uploaded performance certificate, keyed by po_id.
        private readonly IMongoCollection<PoReallocationFile> _perfCertificateCollection;

        public MongoService()
        {
            var client = new MongoClient("mongodb://localhost:27017");
            var database = client.GetDatabase("EMS");
            _collection = database.GetCollection<ReceiptItemFiles>("ReceiptItemFiles");
            _descrepencyCollection = database.GetCollection<DescrepencyFiles>("DescrepencyFiles");
            _eelSubmissionCollection = database.GetCollection<EelSubmissionFiles>("masEELSubmission");
            _reallocationCollection = database.GetCollection<PoReallocationFile>("PORealloaction");
            _amendmentCollection = database.GetCollection<PoAmendmentFile>("POAmendment");
            _priceReagentCollection = database.GetCollection<PoReallocationFile>("PriceRAFile");
            _priceAccessoriesCollection = database.GetCollection<PoReallocationFile>("PriceAccFile");
<<<<<<< HEAD
            _demoFileCollection = database.GetCollection<PoReallocationFile>("DemoFile");
            _perfCertificateCollection = database.GetCollection<PoReallocationFile>("PerCertificate");
=======
>>>>>>> main
        }

        public async Task<ReceiptItemFiles?> GetFile(int itemId)
        {
            return await _collection
                .Find(x => x.item_detail_id == itemId)
                .FirstOrDefaultAsync();
        }

        public async Task UpsertInstallationFile(int itemDetailId, string fileType, byte[] fileBytes)
        {
            ReceiptItemFiles? existing = await GetFile(itemDetailId);
            if (existing == null)
            {
                existing = new ReceiptItemFiles { item_detail_id = itemDetailId };
            }

            switch (fileType.ToLowerInvariant())
            {
                case "insreport":
                    existing.File = fileBytes;
                    break;
                case "insphoto":
                    existing.FilePhoto = fileBytes;
                    break;
                case "waranty":
                    existing.FileWarrantyCard = fileBytes;
                    break;
                case "chalan":
                    existing.FileChalan = fileBytes;
                    break;
                default:
                    throw new InvalidOperationException("Invalid file type.");
            }

            await _collection.ReplaceOneAsync(
                x => x.item_detail_id == itemDetailId,
                existing,
                new ReplaceOptions { IsUpsert = true });
        }

        public async Task<DescrepencyFiles?> GetDescrepencyFile(int descrepencyId)
        {
            return await _descrepencyCollection
                .Find(x => x.decrepencyid == descrepencyId)
                .FirstOrDefaultAsync();
        }

        public async Task UpsertDescrepencyFile(
            int descrepencyId,
            string fileKind,
            string fileToken,
            byte[] fileBytes,
            string ext = ".pdf")
        {
            DescrepencyFiles? existing = await GetDescrepencyFile(descrepencyId);
            if (existing == null)
            {
                existing = new DescrepencyFiles
                {
                    decrepencyid = descrepencyId,
                    ext = ext,
                };
            }

            string kind = fileKind.Trim().ToLowerInvariant();
            if (kind is "denied" or "deniedletter")
            {
                existing.DeniedLetter = fileToken;
                existing.DeniedFile = fileBytes;
            }
            else if (kind is "received" or "receivedcopy")
            {
                existing.ReceivedCopy = fileToken;
                existing.ReceivedCopyFile = fileBytes;
            }
            else
            {
                throw new InvalidOperationException("Invalid discrepancy file kind.");
            }

            existing.ext = string.IsNullOrWhiteSpace(ext) ? ".pdf" : ext;
            await _descrepencyCollection.ReplaceOneAsync(
                x => x.decrepencyid == descrepencyId,
                existing,
                new ReplaceOptions { IsUpsert = true });
        }

        public async Task<EelSubmissionFiles?> GetEelSubmission(int eelId)
        {
            return await _eelSubmissionCollection
                .Find(x => x.EELID == eelId)
                .FirstOrDefaultAsync();
        }

        // Legacy MongoDB_Class.Insert_DEMO_File: a new document per upload
        public async Task InsertDemoFile(int tenderId, string fileName, byte[] fileBytes, string ext = ".pdf")
        {
            await _demoFileCollection.InsertOneAsync(new PoReallocationFile
            {
                ExtensionId = tenderId,
                ExtFileName = fileName,
                ExtFile = fileBytes,
                Ext = ext,
            });
        }

        public async Task UpsertReallocationFile(int extensionId, byte[] fileBytes, string ext = ".pdf")
        {
            PoReallocationFile existing = await GetReallocationFile(extensionId) ?? new PoReallocationFile
            {
                ExtensionId = extensionId,
                Ext = ext,
            };
            existing.ExtFile = fileBytes;
            await _reallocationCollection.ReplaceOneAsync(
                x => x.ExtensionId == extensionId,
                existing,
                new ReplaceOptions { IsUpsert = true });
        }

        public async Task<PoReallocationFile?> GetPerformanceCertificateFile(int poId)
        {
            return await _perfCertificateCollection
                .Find(x => x.ExtensionId == poId)
                .FirstOrDefaultAsync();
        }

        public async Task<PoReallocationFile?> GetReallocationFile(int extensionId)
        {
            return await _reallocationCollection
                .Find(x => x.ExtensionId == extensionId)
                .FirstOrDefaultAsync();
        }

        public async Task UpsertPoAmendmentFile(int poAmmdId, byte[] fileBytes, string ext = ".pdf", string fileName = "")
        {
            PoAmendmentFile existing = await GetPoAmendmentFile(poAmmdId) ?? new PoAmendmentFile
            {
                PoAmmdId = poAmmdId,
                Ext = ext,
            };
            existing.FilePath = fileBytes;
            existing.FileName = fileName;
            await _amendmentCollection.ReplaceOneAsync(
                x => x.PoAmmdId == poAmmdId,
                existing,
                new ReplaceOptions { IsUpsert = true });
        }

        public async Task<PoAmendmentFile?> GetPoAmendmentFile(int poAmmdId)
        {
            return await _amendmentCollection
                .Find(x => x.PoAmmdId == poAmmdId)
                .FirstOrDefaultAsync();
        }

        public async Task<PoReallocationFile?> GetTenderPriceFile(int tPriceId, bool reagent)
        {
            var collection = reagent ? _priceReagentCollection : _priceAccessoriesCollection;
            return await collection
                .Find(x => x.ExtensionId == tPriceId)
                .FirstOrDefaultAsync();
        }
    }
}
