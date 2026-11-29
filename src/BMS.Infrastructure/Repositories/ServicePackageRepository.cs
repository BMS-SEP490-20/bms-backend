using BMS.Application.DTOs.Common;
using BMS.Application.DTOs.ServicePackages;
using BMS.Application.Interfaces;
using BMS.Core.Entities;
using BMS.Core.Exceptions;
using BMS.Infrastructure.Mongo;
using MongoDB.Bson;
using MongoDB.Driver;

namespace BMS.Infrastructure.Repositories;

public sealed class ServicePackageRepository : IServicePackageRepository
{
    private readonly IMongoDatabase _db;
    private readonly IMongoCollection<ServicePackage> _col;

    public ServicePackageRepository(IMongoDatabase db, MongoCollections names)
    {
        _db = db;
        _col = db.GetCollection<ServicePackage>(names.ServicePackages);
    }

    private static readonly FilterDefinitionBuilder<ServicePackage> F = Builders<ServicePackage>.Filter;

    public async Task<ServicePackage?> GetByIdAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var trimmed = id.Trim();

        if (ObjectId.TryParse(trimmed, out _))
        {
            var byId = await _col.Find(F.And(F.Eq(x => x.Id, trimmed), F.Eq(x => x.IsDeleted, false)))
                .FirstOrDefaultAsync(ct);
            if (byId != null) return byId;
        }

        return await _col.Find(F.And(
                F.Or(F.Eq(x => x.Id, trimmed), F.Eq(x => x.Code, trimmed.ToUpperInvariant())),
                F.Eq(x => x.IsDeleted, false)))
            .FirstOrDefaultAsync(ct);
    }

    public async Task<PagedResult<ServicePackage>> SearchAsync(ServicePackageQuery q, CancellationToken ct = default)
    {
        var filters = new List<FilterDefinition<ServicePackage>> { F.Eq(x => x.IsDeleted, false) };

        if (q.IsActive is { } active) filters.Add(F.Eq(x => x.IsActive, active));
        if (q.MinPrice is { } min) filters.Add(F.Gte(x => x.Price, min));
        if (q.MaxPrice is { } max) filters.Add(F.Lte(x => x.Price, max));
        if (!string.IsNullOrWhiteSpace(q.Category)) filters.Add(F.Eq(x => x.Category, q.Category));

        if (!string.IsNullOrWhiteSpace(q.Keyword))
        {
            var kw = q.Keyword.Trim();

            var escapedKw = System.Text.RegularExpressions.Regex.Escape(kw);
            var regex = new BsonRegularExpression(escapedKw, "i");

            var testFilter = Builders<ServicePackageTest>.Filter;
            var testCriteriaFilter = testFilter.Or(
                testFilter.Eq(t => t.Code, kw.ToUpperInvariant()),
                testFilter.Regex(t => t.Name, regex));

            filters.Add(F.Or(
                F.Regex(x => x.Code, regex),
                F.Regex(x => x.Name, regex),
                F.Regex(x => x.Description, regex),
                F.ElemMatch(x => x.Tests, testCriteriaFilter)));
        }

        var combined = filters.Count == 1 ? filters[0] : F.And(filters);
        var total = await _col.CountDocumentsAsync(combined, cancellationToken: ct);

        if (total == 0)
        {
            return new PagedResult<ServicePackage>([], q.Page, q.PageSize, 0);
        }

        var items = await _col.Find(combined)
            .Sort(BuildSort(q))
            .Skip((q.Page - 1) * q.PageSize)
            .Limit(q.PageSize)
            .ToListAsync(ct);

        return new PagedResult<ServicePackage>(items, q.Page, q.PageSize, total);
    }

    public async Task<IReadOnlyList<ServicePackage>> GetActiveByCodesAsync(IReadOnlyCollection<string> codes, CancellationToken ct = default)
        => codes.Count == 0
            ? []
            : await _col.Find((F.In(x => x.Code, codes) | F.In(x => x.Id, codes)) & F.Eq(x => x.IsDeleted, false) & F.Eq(x => x.IsActive, true)).ToListAsync(ct);

    public async Task<bool> CodeExistsAsync(string code, CancellationToken ct = default)
        => await _col.Find(F.And(F.Eq(x => x.Code, code), F.Eq(x => x.IsDeleted, false)))
            .Limit(1).AnyAsync(ct);

    public async Task<bool> HasActiveDependenciesAsync(string id, string code, CancellationToken ct = default)
    {
        try
        {
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddCandidate(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                var trimmed = raw.Trim();
                candidates.Add(trimmed);
                candidates.Add(trimmed.ToUpperInvariant());
                if (trimmed.StartsWith("PKG-", StringComparison.OrdinalIgnoreCase))
                {
                    var withoutPrefix = trimmed[4..].Trim();
                    if (!string.IsNullOrEmpty(withoutPrefix))
                    {
                        candidates.Add(withoutPrefix);
                        candidates.Add(withoutPrefix.ToUpperInvariant());
                    }
                }
                else
                {
                    candidates.Add($"PKG-{trimmed.ToUpperInvariant()}");
                }
            }

            AddCandidate(id);
            AddCandidate(code);
            var candidateArr = candidates.ToArray();

            var fb = Builders<BsonDocument>.Filter;
            var cancelledAppointmentStatuses = new object[] { "Cancelled", "Rejected", "NoShow", 5, 6 };

            var appointments = _db.GetCollection<BsonDocument>("appointments");
            var packageMatch = fb.Or(
                fb.In("packageId", candidateArr),
                fb.In("package_id", candidateArr),
                fb.In("packageCode", candidateArr),
                fb.In("package_code", candidateArr),
                fb.In("service_package_id", candidateArr),
                fb.In("service_package_code", candidateArr),
                fb.AnyIn("test_packages", candidateArr),
                fb.AnyIn("package_ids", candidateArr));

            var activeAppointmentFilter = fb.Nin("status", cancelledAppointmentStatuses);
            var inAppointment = await appointments.Find(fb.And(packageMatch, activeAppointmentFilter))
                .Limit(1)
                .AnyAsync(ct);
            if (inAppointment) return true;

            var testOrders = _db.GetCollection<BsonDocument>("test_orders");
            var orderMatch = fb.Or(
                fb.In("package_id", candidateArr),
                fb.In("package_code", candidateArr),
                fb.In("packageId", candidateArr),
                fb.In("packageCode", candidateArr),
                fb.In("service_package_id", candidateArr),
                fb.In("service_package_code", candidateArr),
                fb.In("items.test_code", candidateArr),
                fb.In("items.testCode", candidateArr));
            var activeOrderFilter = fb.Nin("status", new object[] { 6, "Cancelled" });
            var inOrder = await testOrders.Find(fb.And(orderMatch, activeOrderFilter))
                .Limit(1)
                .AnyAsync(ct);
            if (inOrder) return true;

            var bloodSamples = _db.GetCollection<BsonDocument>("blood_samples");
            var sampleMatch = fb.Or(
                fb.In("package_id", candidateArr),
                fb.In("package_code", candidateArr),
                fb.In("packageId", candidateArr),
                fb.In("packageCode", candidateArr));
            var activeSampleFilter = fb.And(
                fb.Ne("is_deleted", true),
                fb.Nin("status", new object[] { 6, "Rejected", "Cancelled" }));
            return await bloodSamples.Find(fb.And(sampleMatch, activeSampleFilter))
                .Limit(1)
                .AnyAsync(ct);
        }
        catch
        {
            return false;
        }
    }

    public async Task InsertAsync(ServicePackage package, CancellationToken ct = default)
    {
        try
        {
            await _col.InsertOneAsync(package, cancellationToken: ct);
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            throw new ServicePackageCodeAlreadyExistsException(package.Code);
        }
    }

    public async Task<bool> ReplaceAsync(ServicePackage package, CancellationToken ct = default)
    {
        var result = await _col.ReplaceOneAsync(
            F.And(F.Eq(x => x.Id, package.Id), F.Eq(x => x.IsDeleted, false)),
            package, cancellationToken: ct);
        return result.MatchedCount == 1;
    }

    public async Task<bool> SoftDeleteAsync(string id, DateTime now, string? userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;

        var result = await _col.UpdateOneAsync(
            F.And(F.Eq(x => x.Id, id), F.Eq(x => x.IsDeleted, false)),
            Builders<ServicePackage>.Update
                .Set(x => x.IsDeleted, true)
                .Set(x => x.IsActive, false)
                .Set(x => x.DeletedAt, now)
                .Set(x => x.DeletedBy, userId),
            cancellationToken: ct);
        return result.MatchedCount == 1;
    }

    private static SortDefinition<ServicePackage> BuildSort(ServicePackageQuery q)
    {
        var sb = Builders<ServicePackage>.Sort;
        SortDefinition<ServicePackage> primary = q.SortBy switch
        {
            "name"  => q.SortDesc ? sb.Descending(x => x.Name)  : sb.Ascending(x => x.Name),
            "code"  => q.SortDesc ? sb.Descending(x => x.Code)  : sb.Ascending(x => x.Code),
            "price" => q.SortDesc ? sb.Descending(x => x.Price) : sb.Ascending(x => x.Price),
            _       => q.SortDesc ? sb.Descending(x => x.CreatedAt) : sb.Ascending(x => x.CreatedAt)
        };

        return sb.Combine(primary, sb.Ascending(x => x.Id));
    }
}
