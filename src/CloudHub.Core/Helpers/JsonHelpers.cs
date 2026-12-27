using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CloudHub.Core.Helpers;

public static class CloudHubJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}

/// <summary>MySQL DATETIME text, which the server writes in UTC and sends without saying so.</summary>
public sealed class UtcDateTimeConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        DateTimeOffset.TryParse(reader.GetString(), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) ? at : default;

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}

/// <summary>A PHP associative array: an object, or [] when it is empty.</summary>
public sealed class PhpMapConverter : JsonConverter<IReadOnlyDictionary<string, long>>
{
    public override IReadOnlyDictionary<string, long> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            return JsonSerializer.Deserialize<Dictionary<string, long>>(ref reader, options) ?? [];
        reader.Skip();
        return new Dictionary<string, long>();
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyDictionary<string, long> value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, (IDictionary<string, long>)new Dictionary<string, long>(value), options);
}
