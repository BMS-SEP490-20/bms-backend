using System.Text.RegularExpressions;
using BMS.Application.Interfaces;
using BMS.Core.Entities;
using BMS.Infrastructure.Mongo;
using BMS.Infrastructure.Repositories;
using MongoDB.Bson;
using MongoDB.Driver;

namespace BMS.Api.Startup;

/// <summary>Tạo index cần thiết cho login + (chỉ Development) sửa hash mẫu không hợp lệ.</summary>
public sealed partial class MongoInitializer(
    IMongoDatabase db,
    MongoCollections names,
    IPasswordHasher hasher,
    IConfiguration config,
    IHostEnvironment env,
    IUserRoleMigration roleMigration,
    IFlowIndexInitializer flowIndexes,
    ILogger<MongoInitializer> logger) : IHostedService
{
    [GeneratedRegex(@"^\$2[abxy]\$\d{2}\$[./A-Za-z0-9]{53}$")]
    private static partial Regex BcryptFormat();

    public async Task StartAsync(CancellationToken ct)
    {
        try
        {
            await CreateIndexesAsync(ct);

            await roleMigration.MigrateLegacyPatientRoleIdAsync(ct);
            await flowIndexes.EnsureAsync(ct);
            await EnsureCoreShiftsAndReagentsAsync(ct);
            if (env.IsDevelopment())
            {
                await FixSampleHashesAsync(ct);
                await SeedServicePackagesIfEmptyAsync(ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "MongoInitializer failed");
        }
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    private async Task CreateIndexesAsync(CancellationToken ct)
    {
        var users = db.GetCollection<User>(names.Users);
        var ci = UserRepository.CaseInsensitive;
        await users.Indexes.CreateManyAsync(
        [
            new CreateIndexModel<User>(Builders<User>.IndexKeys.Ascending(u => u.Username),
                new CreateIndexOptions { Name = "ix_username_ci", Collation = ci }),
            new CreateIndexModel<User>(Builders<User>.IndexKeys.Ascending(u => u.Email),
                new CreateIndexOptions { Name = "ix_email_ci", Collation = ci })
        ], ct);

        var tokens = db.GetCollection<RefreshToken>(names.RefreshTokens);
        await tokens.Indexes.CreateManyAsync(
        [
            new CreateIndexModel<RefreshToken>(Builders<RefreshToken>.IndexKeys.Ascending(t => t.TokenHash),
                new CreateIndexOptions { Name = "ux_token_hash", Unique = true }),
            new CreateIndexModel<RefreshToken>(Builders<RefreshToken>.IndexKeys.Ascending(t => t.FamilyId),
                new CreateIndexOptions { Name = "ix_family" }),
            new CreateIndexModel<RefreshToken>(Builders<RefreshToken>.IndexKeys.Ascending(t => t.UserId),
                new CreateIndexOptions { Name = "ix_user" }),

            new CreateIndexModel<RefreshToken>(Builders<RefreshToken>.IndexKeys.Ascending(t => t.ExpiresAt),
                new CreateIndexOptions { Name = "ttl_expires", ExpireAfter = TimeSpan.FromDays(7) })
        ], ct);

        var resets = db.GetCollection<PasswordResetToken>(names.PasswordResetTokens);
        await resets.Indexes.CreateManyAsync(
        [
            new CreateIndexModel<PasswordResetToken>(Builders<PasswordResetToken>.IndexKeys.Ascending(t => t.TokenHash),
                new CreateIndexOptions { Name = "ux_reset_token_hash", Unique = true }),
            new CreateIndexModel<PasswordResetToken>(Builders<PasswordResetToken>.IndexKeys.Ascending(t => t.UserId),
                new CreateIndexOptions { Name = "ix_reset_user" }),
            new CreateIndexModel<PasswordResetToken>(Builders<PasswordResetToken>.IndexKeys.Ascending(t => t.ExpiresAt),
                new CreateIndexOptions { Name = "ttl_reset_expires", ExpireAfter = TimeSpan.FromDays(1) })
        ], ct);

        var packages = db.GetCollection<ServicePackage>(names.ServicePackages);
        await packages.Indexes.CreateManyAsync(
        [

            new CreateIndexModel<ServicePackage>(Builders<ServicePackage>.IndexKeys.Ascending(p => p.Code),
                new CreateIndexOptions<ServicePackage>
                {
                    Name = "ux_package_code_active",
                    Unique = true,
                    PartialFilterExpression = new BsonDocument("IsDeleted", false)
                }),
            new CreateIndexModel<ServicePackage>(
                Builders<ServicePackage>.IndexKeys.Ascending(p => p.IsDeleted).Ascending(p => p.IsActive).Ascending(p => p.Name),
                new CreateIndexOptions { Name = "ix_package_list" }),
            new CreateIndexModel<ServicePackage>(Builders<ServicePackage>.IndexKeys.Ascending(p => p.Price),
                new CreateIndexOptions { Name = "ix_package_price" })
        ], ct);
    }

    /// <summary>
    /// Dữ liệu seed có hash giả ("$2a$11$eD8.SampleHashAdmin01") nên không đăng nhập được.
    /// Ở môi trường Development, nếu cấu hình DevSeed:DefaultPassword thì hash lại các tài khoản đó.
    /// </summary>
    private async Task FixSampleHashesAsync(CancellationToken ct)
    {
        var password = config["DevSeed:DefaultPassword"];
        if (string.IsNullOrWhiteSpace(password)) return;

        var users = db.GetCollection<User>(names.Users);
        var rawCol = db.GetCollection<BsonDocument>(names.Users);
        var all = await users.Find(FilterDefinition<User>.Empty).ToListAsync(ct);
        var fixedCount = 0;
        string? newHash = null;

        foreach (var u in all.Where(u => !BcryptFormat().IsMatch(u.PasswordHash ?? "")))
        {
            newHash ??= hasher.Hash(password);
            var idFilter = ObjectId.TryParse(u.Id, out var oid)
                ? Builders<BsonDocument>.Filter.Eq("_id", oid)
                : Builders<BsonDocument>.Filter.Eq("_id", u.Id);

            var update = Builders<BsonDocument>.Update
                .Set("Password", newHash)
                .Set("PasswordHash", newHash)
                .Set("passwordHash", newHash);

            await rawCol.UpdateOneAsync(idFilter, update, cancellationToken: ct);
            fixedCount++;
        }

        if (fixedCount > 0)
            logger.LogWarning("[DEV ONLY] Re-hashed {Count} sample account(s) with DevSeed:DefaultPassword", fixedCount);
    }

    private async Task SeedServicePackagesIfEmptyAsync(CancellationToken ct)
    {
        var packages = db.GetCollection<ServicePackage>(names.ServicePackages);
        var count = await packages.CountDocumentsAsync(FilterDefinition<ServicePackage>.Empty, cancellationToken: ct);
        if (count > 0) return;

        var now = DateTime.UtcNow;
        var initialPackages = new List<ServicePackage>
        {
            new()
            {
                Code = "PKG_GEN_01",
                Name = "Gói Xét Nghiệm Tổng Quát Cơ Bản",
                Description = "Kiểm tra công thức máu, đường huyết, mỡ máu, chức năng gan thận cơ bản.",
                Category = "General Checkup",
                PreparationNotes = "Nhịn ăn sáng từ 8-12 tiếng trước khi lấy máu.",
                Price = 650000m,
                DiscountPrice = 585000m,
                IsActive = true,
                IsDeleted = false,
                CreatedAt = now,
                CreatedBy = "SYSTEM",
                Tests =
                [
                    new ServicePackageTest { Code = "RBC", Name = "Số lượng Hồng cầu (Red Blood Cells)" },
                    new ServicePackageTest { Code = "WBC", Name = "Số lượng Bạch cầu (White Blood Cells)" },
                    new ServicePackageTest { Code = "HGB", Name = "Huyết sắc tố (Hemoglobin)" },
                    new ServicePackageTest { Code = "PLT", Name = "Số lượng Tiểu cầu (Platelets)" },
                    new ServicePackageTest { Code = "GLU", Name = "Đường huyết lúc đói (Fasting Glucose)" },
                    new ServicePackageTest { Code = "AST", Name = "Men gan AST (GOT)" },
                    new ServicePackageTest { Code = "ALT", Name = "Men gan ALT (GPT)" },
                    new ServicePackageTest { Code = "CRE", Name = "Creatinine máu (Chức năng thận)" },
                    new ServicePackageTest { Code = "CHOL", Name = "Cholesterol toàn phần" }
                ]
            },
            new()
            {
                Code = "PKG_LIVER_02",
                Name = "Gói Tầm Soát Chức Năng Gan Chuyên Sâu",
                Description = "Đánh giá tổn thương tế bào gan và chức năng bài tiết mật.",
                Category = "Specialized",
                PreparationNotes = "Không uống rượu bia ít nhất 24 giờ trước khi xét nghiệm.",
                Price = 320000m,
                DiscountPrice = 290000m,
                IsActive = true,
                IsDeleted = false,
                CreatedAt = now,
                CreatedBy = "SYSTEM",
                Tests =
                [
                    new ServicePackageTest { Code = "AST", Name = "Men gan AST (GOT)" },
                    new ServicePackageTest { Code = "ALT", Name = "Men gan ALT (GPT)" }
                ]
            },
            new()
            {
                Code = "PKG_DIAB_03",
                Name = "Gói Theo Dõi Tiểu Đường & Mỡ Máu",
                Description = "Dành cho bệnh nhân có nguy cơ tim mạch, béo phì, đái tháo đường.",
                Category = "Chronic Disease",
                PreparationNotes = "Nhịn ăn tối thiểu 8 tiếng, chỉ uống nước lọc.",
                Price = 280000m,
                DiscountPrice = 250000m,
                IsActive = true,
                IsDeleted = false,
                CreatedAt = now,
                CreatedBy = "SYSTEM",
                Tests =
                [
                    new ServicePackageTest { Code = "GLU", Name = "Đường huyết lúc đói (Fasting Glucose)" },
                    new ServicePackageTest { Code = "CHOL", Name = "Cholesterol toàn phần" },
                    new ServicePackageTest { Code = "CRE", Name = "Creatinine máu (Chức năng thận)" }
                ]
            }
        };

        await packages.InsertManyAsync(initialPackages, cancellationToken: ct);
        logger.LogInformation("Seeded {Count} default service packages into collection {Collection}", initialPackages.Count, names.ServicePackages);
    }

    private async Task EnsureCoreShiftsAndReagentsAsync(CancellationToken ct)
    {
        try
        {
            var reagentsCol = db.GetCollection<BsonDocument>("reagents");
            var coreReagents = new (string Id, string Code, string Name, string Mfr, string Lot, int Qty, string Unit, int Min)[]
            {
                ("REA-CELLPACK-DCL", "REA-CELLPACK-DCL", "Dung dịch pha loãng Cellpack DCL (20L)", "Sysmex", "LOT-DCL-2026-88B", 25, "Thùng", 5),
                ("REA-STROMATOLYSER-4DL", "REA-4DL", "Hóa chất ly giải hồng cầu Stromatolyser 4DL (5L)", "Sysmex", "LOT-4DL-2026-01A", 20, "Can", 4),
                ("REA-ROCHE-GLUC", "REA-GLUC-COBAS", "Thuốc thử định lượng Glucose GOD-PAP (Cassette 800 tests)", "Roche", "LOT-GLU-9901", 30, "Hộp", 3),
                ("REA-ROCHE-ALTL", "REA-ALTL-COBAS", "Thuốc thử đo hoạt độ men gan ALT/AST (Cassette 500 tests)", "Roche", "LOT-ALT-5520", 25, "Hộp", 4),
                ("REA-ROCHE-HBA1C", "REA-HBA1C-COBAS", "Thuốc thử định lượng HbA1c Tina-quant Gen.3 (500 tests)", "Roche", "LOT-HBA1C-2026", 24, "Hộp", 4),
                ("REA-ROCHE-LIPID", "REA-LIPID-COBAS", "Bộ thuốc thử Mỡ máu Cholesterol / Triglyceride / HDL / LDL", "Roche", "LOT-LIPID-2026", 28, "Hộp", 4),
                ("REA-ABBOTT-HEPA", "REA-HEPA-ARCH", "Bộ sinh phẩm miễn dịch Viêm gan HBsAg / Anti-HCV Architect", "Abbott", "LOT-HEPA-2026", 20, "Hộp", 3),
                ("REA-STAGO-COAG", "REA-COAG-STA", "Thuốc thử đông máu PT / APTT / Fibrinogen STA-Neoplastine", "Stago", "LOT-COAG-2026", 18, "Hộp", 3),
                ("TUBE-EDTA-PURPLE", "TUBE-EDTA-PURPLE", "Ống nghiệm chân không nắp Tím K2-EDTA (2mL)", "BD Vacutainer", "LOT-EDTA-2026", 500, "Ống", 50),
                ("TUBE-SERUM-RED", "TUBE-SERUM-RED", "Ống nghiệm chân không nắp Đỏ/Vàng Serum Gel SST (4mL)", "BD Vacutainer", "LOT-SERUM-2026", 500, "Ống", 50),
                ("TUBE-CITRATE-BLUE", "TUBE-CITRATE-BLUE", "Ống nghiệm đông máu nắp Xanh Dương Na-Citrate 3.2% (2.7mL)", "BD Vacutainer", "LOT-CIT-2026", 300, "Ống", 30),
                ("SUP-CUVETTE-TIP", "SUP-CUVETTE-TIP", "Cuvette quang học & Đầu côn dẫn mẫu tự động", "Roche", "LOT-CUV-2026", 800, "Bộ", 100),
                ("SUP-NEEDLE-21G", "SUP-NEEDLE-21G", "Kim lấy máu chân không 2 đầu 21G kèm Holder", "BD Vacutainer", "LOT-NDL-2026", 600, "Cái", 60),
                ("SUP-PREP-KIT", "SUP-PREP-KIT", "Bộ sát khuẩn lấy mẫu (Bông cồn 70°, băng cá nhân, garo)", "MedLab Supply", "LOT-PREP-2026", 600, "Bộ", 60)
            };

            var validExpiry = new DateTime(2027, 12, 31, 0, 0, 0, DateTimeKind.Utc);
            foreach (var r in coreReagents)
            {
                var doc = new BsonDocument
                {
                    ["_id"] = r.Id,
                    ["reagent_code"] = r.Code,
                    ["reagent_name"] = r.Name,
                    ["manufacturer"] = r.Mfr,
                    ["lot_number"] = r.Lot,
                    ["quantity_in_stock"] = r.Qty,
                    ["unit"] = r.Unit,
                    ["min_threshold"] = r.Min,
                    ["expiry_date"] = validExpiry,
                    ["status"] = "In_Stock"
                };
                await reagentsCol.ReplaceOneAsync(
                    Builders<BsonDocument>.Filter.Eq("_id", r.Id),
                    doc,
                    new ReplaceOptions { IsUpsert = true },
                    ct);
            }

            var shiftsCol = db.GetCollection<BsonDocument>("doctor_shifts");
            var staffTemplates = new (string DocId, string Name, string Role, string Dept, string RoomId, string RoomName, (string Type, string Start, string End, int Max)[] Shifts)[]
            {
                ("670560000000000000000002", "BS. CKI Nguyễn Văn Minh", "Doctor", "Huyết học & Miễn dịch học lâm sàng", "ROOM-101", "Phòng khám Huyết học Tổng quát 1",
                    [("Morning", "07:00", "11:30", 40), ("Afternoon", "13:00", "17:00", 40), ("Evening", "17:30", "20:30", 30)]),
                ("670560000000000000000003", "ThS. BS Lê Văn Thành", "Doctor", "Nội tiết & Đái tháo đường", "ROOM-102", "Phòng khám Nội tiết - Chuyển hóa",
                    [("Morning", "07:00", "11:30", 35), ("Afternoon", "13:00", "17:00", 35), ("Evening", "17:30", "20:30", 25)]),
                ("670560000000000000000004", "KTV. Phạm Quốc Hưng", "Lab", "Xét Nghiệm Huyết Học & Sinh Hóa", "LAB-ROOM-201", "Phòng Phân tích Huyết học & Đông máu",
                    [("Morning", "07:00", "11:30", 50), ("Afternoon", "13:00", "17:00", 50), ("Evening", "17:30", "20:30", 40)]),
                ("6aeaf52ca152c4744805e620", "KTV. Lê Minh Tuấn", "Lab", "Xét Nghiệm Sinh Hóa - Miễn Dịch", "LAB-ROOM-202", "Phòng Phân tích Sinh hóa & Miễn dịch tự động",
                    [("Morning", "07:00", "11:30", 50), ("Afternoon", "13:00", "17:00", 50)]),
                ("670560000000000000000007", "Lễ tân Đỗ Lan Anh", "Receptionist", "Tiếp Đón & Điều Phối Bệnh Nhân", "QUAY-01", "Quầy Tiếp Đón 01 (Sảnh Tầng 1)",
                    [("Morning", "07:00", "11:30", 60), ("Afternoon", "13:00", "17:00", 60), ("Evening", "17:30", "20:30", 45)]),
                ("670560000000000000000006", "ĐD. Lê Thị Mai", "Receptionist", "Tiếp Đón & Bàn Giao", "QUAY-02", "Quầy Thu Ngân & Bàn Giao (Sảnh Tầng 1)",
                    [("Morning", "07:00", "11:30", 50), ("Afternoon", "13:00", "17:00", 50)])
            };

            var startDate = new DateTime(2026, 11, 23, 0, 0, 0, DateTimeKind.Utc);
            for (var d = 0; d < 28; d++)
            {
                var shiftDate = startDate.AddDays(d);
                foreach (var st in staffTemplates)
                {
                    var docOid = ObjectId.Parse(st.DocId);
                    foreach (var s in st.Shifts)
                    {
                        var filter = Builders<BsonDocument>.Filter.And(
                            Builders<BsonDocument>.Filter.In("doctor_id", new BsonValue[] { docOid, st.DocId }),
                            Builders<BsonDocument>.Filter.Eq("shift_date", shiftDate),
                            Builders<BsonDocument>.Filter.Eq("shift_type", s.Type)
                        );
                        var exists = await shiftsCol.Find(filter).Limit(1).AnyAsync(ct);
                        if (!exists)
                        {
                            var newShift = new BsonDocument
                            {
                                ["_id"] = ObjectId.GenerateNewId(),
                                ["doctor_id"] = docOid,
                                ["employee_name"] = st.Name,
                                ["employee_role"] = st.Role,
                                ["department"] = st.Dept,
                                ["room_id"] = st.RoomId,
                                ["room_name"] = st.RoomName,
                                ["shift_date"] = shiftDate,
                                ["shift_type"] = s.Type,
                                ["shift_start"] = s.Start,
                                ["shift_end"] = s.End,
                                ["max_patients"] = s.Max,
                                ["current_patients_count"] = 0,
                                ["status"] = "Approved",
                                ["created_at"] = DateTime.UtcNow,
                                ["created_by"] = "6aeaf52ca152c4744805e621"
                            };
                            await shiftsCol.InsertOneAsync(newShift, cancellationToken: ct);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "EnsureCoreShiftsAndReagentsAsync warning");
        }
    }
}
