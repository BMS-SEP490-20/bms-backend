using System.Globalization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;

namespace BMS.Core.Serialization;

/// <summary>
/// Deserializes DateTime? from BsonDateTime, BsonNull, or legacy/string ISO dates without crashing.
/// Always serializes as BsonDateTime or BsonNull.
/// </summary>
public sealed class FlexibleNullableDateTimeSerializer : SerializerBase<DateTime?>
{
    public override DateTime? Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
    {
        var bsonType = context.Reader.GetCurrentBsonType();
        switch (bsonType)
        {
            case BsonType.Null:
                context.Reader.ReadNull();
                return null;
            case BsonType.DateTime:
                var ms = context.Reader.ReadDateTime();
                return DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
            case BsonType.String:
                var raw = context.Reader.ReadString()?.Trim();
                if (string.IsNullOrEmpty(raw)) return null;
                if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt))
                    return dt;
                if (DateTime.TryParseExact(raw, new[] { "dd/MM/yyyy", "yyyy-MM-dd" }, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var exactDt))
                    return exactDt;
                return null;
            default:
                context.Reader.SkipValue();
                return null;
        }
    }

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, DateTime? value)
    {
        if (!value.HasValue)
        {
            context.Writer.WriteNull();
            return;
        }
        var utc = value.Value.Kind == DateTimeKind.Utc
            ? value.Value
            : value.Value.ToUniversalTime();
        var ms = new DateTimeOffset(utc).ToUnixTimeMilliseconds();
        context.Writer.WriteDateTime(ms);
    }
}
