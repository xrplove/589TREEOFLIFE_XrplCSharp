using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Xrpl.Client.Json.Converters
{
    /// <summary>
    /// A <see cref="decimal"/> read from a number or a string, scientific notation included, that is
    /// null when the value lies beyond <see cref="decimal"/>'s range. rippled writes some ratios over
    /// the ledger's whole range (a <c>book_offers</c> quality can reach 1e95), and one such value
    /// must not make the whole response unreadable.
    /// </summary>
    internal sealed class DecimalOrNullConverter : JsonConverter<decimal?>
    {
        public override decimal? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            string raw = reader.TokenType switch
            {
                JsonTokenType.Null => null,
                JsonTokenType.String => reader.GetString(),
                JsonTokenType.Number => Raw(ref reader),
                _ => throw new JsonException($"Cannot convert {reader.TokenType} to decimal."),
            };

            if (raw == null)
                return null;

            return decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal value) ? value : null;
        }

        private static string Raw(ref Utf8JsonReader reader)
        {
            using JsonDocument document = JsonDocument.ParseValue(ref reader);
            return document.RootElement.GetRawText();
        }

        public override void Write(Utf8JsonWriter writer, decimal? value, JsonSerializerOptions options)
        {
            if (value is { } number)
                writer.WriteNumberValue(number);
            else
                writer.WriteNullValue();
        }
    }
}
