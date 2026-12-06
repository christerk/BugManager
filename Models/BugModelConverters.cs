using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BugManager.Models;

/// <summary>
/// Reads the API's positional tag arrays (<c>["App / FFB", null, "162"]</c>) as <see cref="BugTag"/>.
/// Also tolerates a bare string, which is what an older response shape used.
/// </summary>
public sealed class BugTagConverter : JsonConverter<BugTag>
{
    public override BugTag? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            return new BugTag(reader.GetString() ?? string.Empty);
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException($"Expected a tag array but found {reader.TokenType}.");
        }

        string? label = null;
        string? id = null;
        var slot = 0;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                break;
            }

            string? value;
            switch (reader.TokenType)
            {
                case JsonTokenType.String:
                    value = reader.GetString();
                    break;
                case JsonTokenType.Number:
                    // Raw text rather than GetInt32, which throws on a decimal or an id past int range.
                    value = System.Text.Encoding.UTF8.GetString(reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan);
                    break;
                case JsonTokenType.StartObject:
                case JsonTokenType.StartArray:
                    // An unexpected nested shape: step over all of it, or the reader would resume
                    // inside it and the closing bracket would end this tag early.
                    reader.Skip();
                    value = null;
                    break;
                default:
                    value = null; // null, true/false
                    break;
            }

            if (value is not null)
            {
                if (slot == 0)
                {
                    label = value;
                }
                else if (slot > 1)
                {
                    // Slot 1 has only ever been observed as null; anything past it is the id.
                    id = value;
                }
            }

            slot++;
        }

        return new BugTag(label ?? string.Empty) { Id = id };
    }

    public override void Write(Utf8JsonWriter writer, BugTag value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        writer.WriteStringValue(value.Label);
        writer.WriteNullValue();
        writer.WriteStringValue(value.Id);
        writer.WriteEndArray();
    }
}

/// <summary>
/// FUMBBL formats its timestamps as "2026-09-14 16:08:22" — a space rather than the ISO 'T'
/// separator, so <see cref="DateTime"/> needs help. Unparseable or missing values come back as
/// null instead of failing the whole response.
/// </summary>
public sealed class FumbblDateTimeConverter : JsonConverter<DateTime?>
{
    private const string WireFormat = "yyyy-MM-dd HH:mm:ss";

    public override DateTime? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException($"Expected a date string but found {reader.TokenType}.");
        }

        var text = reader.GetString();

        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (DateTime.TryParseExact(text, WireFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
        {
            return exact;
        }

        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var loose))
        {
            return loose;
        }

        return null;
    }

    public override void Write(Utf8JsonWriter writer, DateTime? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStringValue(value.Value.ToString(WireFormat, CultureInfo.InvariantCulture));
    }
}

/// <summary>
/// Reads numbers that the API sometimes sends quoted (<c>"score": "0"</c>) and sometimes not
/// (<c>"numPosts": 6</c>). Anything unreadable becomes zero rather than throwing.
/// </summary>
public sealed class LenientIntConverter : JsonConverter<int>
{
    public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
                if (reader.TryGetInt32(out var n))
                {
                    return n;
                }

                // Out of int range or fractional: clamp/truncate instead of throwing.
                return reader.TryGetDouble(out var d) && !double.IsNaN(d)
                    ? (int)Math.Clamp(Math.Truncate(d), int.MinValue, int.MaxValue)
                    : 0;

            case JsonTokenType.String:
                return int.TryParse(reader.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 0;

            case JsonTokenType.StartObject:
            case JsonTokenType.StartArray:
                // Converters must consume the whole value, or the serializer fails the entire reply.
                reader.Skip();
                return 0;

            default:
                return 0;
        }
    }

    public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value);
}
