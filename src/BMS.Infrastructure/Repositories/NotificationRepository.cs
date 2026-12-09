using BMS.Core.Entities;
using BMS.Core.Interfaces;
using MongoDB.Driver;

namespace BMS.Infrastructure.Repositories
{
    /// <summary>
    /// MongoDB implementation of <see cref="INotificationRepository"/> over <c>notifications</c> (I3-034).
    /// Replaces the legacy EF Core implementation.
    /// </summary>
    public sealed class NotificationRepository : INotificationRepository
    {
        private const string BroadcastUser = "ALL";
        private const string BroadcastRole = "All";
        private readonly IMongoCollection<Notification> _notifications;
        private readonly IMongoCollection<Patient> _patients;

        /// <summary>Creates the repository bound to <c>notifications</c>.</summary>
        public NotificationRepository(IMongoDatabase database)
        {
            _notifications = database.GetCollection<Notification>("notifications");
            _patients = database.GetCollection<Patient>("patients");
        }

        private static FilterDefinitionBuilder<Notification> F => Builders<Notification>.Filter;
        private static FilterDefinition<Notification> ForUser(string userId) => F.In(n => n.UserId, new[] { userId, BroadcastUser });

        private async Task<IReadOnlyList<Notification>> ListAsync(FilterDefinition<Notification> filter, CancellationToken ct) =>
            await _notifications.Find(filter).SortByDescending(n => n.CreatedAt).Limit(INotificationRepository.MaxResults).ToListAsync(ct);

        /// <inheritdoc />
        public Task<IReadOnlyList<Notification>> GetByUserIdAsync(string userId, CancellationToken ct = default) =>
            ListAsync(ForUser(userId), ct);

        /// <inheritdoc />
        public Task<IReadOnlyList<Notification>> GetByRoleAsync(string role, CancellationToken ct = default) =>
            ListAsync(F.In(n => n.Role, new[] { role, BroadcastRole }), ct);

        private async Task<List<string>> ResolveRecipientIdsAsync(string userId, CancellationToken ct)
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { userId, BroadcastUser };
            if (!string.IsNullOrWhiteSpace(userId))
            {
                var patient = await _patients
                    .Find(Builders<Patient>.Filter.Or(
                        Builders<Patient>.Filter.Eq(p => p.AccountId, userId),
                        Builders<Patient>.Filter.Eq(p => p.Id, userId),
                        Builders<Patient>.Filter.Eq(p => p.PatientCodeField, userId)))
                    .FirstOrDefaultAsync(ct);
                if (patient != null)
                {
                    if (!string.IsNullOrWhiteSpace(patient.Id)) ids.Add(patient.Id);
                    if (!string.IsNullOrWhiteSpace(patient.PatientCode)) ids.Add(patient.PatientCode);
                }
            }
            return ids.ToList();
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<Notification>> GetByUserAndRoleAsync(string userId, string? role, CancellationToken ct = default)
        {
            var recipientIds = await ResolveRecipientIdsAsync(userId, ct);
            var userFilter = F.In(n => n.UserId, recipientIds);

            if (string.IsNullOrWhiteSpace(role))
                return await ListAsync(userFilter, ct);

            var broadcastTarget = F.Or(
                F.Eq(n => n.UserId, ""),
                F.Eq(n => n.UserId, null!),
                F.Eq(n => n.UserId, BroadcastUser),
                F.Regex(n => n.UserId, new MongoDB.Bson.BsonRegularExpression("^ROLE_", "i")));
            var roleBroadcastFilter = broadcastTarget & F.In(n => n.Role, new[] { role.Trim(), BroadcastRole });

            return await ListAsync(userFilter | roleBroadcastFilter, ct);
        }

        /// <inheritdoc />
        public async Task<Notification?> GetByIdAsync(string id, CancellationToken ct = default) =>
            await _notifications.Find(F.Eq(n => n.NotificationId, id)).FirstOrDefaultAsync(ct);

        /// <inheritdoc />
        public Task AddAsync(Notification entity, CancellationToken ct = default) =>
            _notifications.InsertOneAsync(entity, cancellationToken: ct);

        /// <inheritdoc />
        public async Task<bool> MarkAsReadAsync(string id, DateTime readAt, CancellationToken ct = default)
        {
            var result = await _notifications.UpdateOneAsync(F.Eq(n => n.NotificationId, id),
                Builders<Notification>.Update.Set(n => n.IsRead, true).Set(n => n.ReadAt, readAt), cancellationToken: ct);
            return result.MatchedCount > 0;
        }

        /// <inheritdoc />
        public async Task<long> MarkAllAsReadAsync(string userId, DateTime readAt, CancellationToken ct = default)
        {
            var recipientIds = await ResolveRecipientIdsAsync(userId, ct);
            var filter = F.In(n => n.UserId, recipientIds) & F.Eq(n => n.IsRead, false);
            var result = await _notifications.UpdateManyAsync(filter,
                Builders<Notification>.Update.Set(n => n.IsRead, true).Set(n => n.ReadAt, readAt), cancellationToken: ct);
            return result.ModifiedCount;
        }
    }
}
