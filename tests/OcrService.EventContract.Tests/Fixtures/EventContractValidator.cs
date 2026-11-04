using System.Globalization;
using System.Text.Json;

namespace OcrService.EventContract.Tests.Fixtures;

internal static class EventContractValidator
{
    public static IReadOnlyList<string> Validate(JsonElement schema, JsonElement message)
    {
        var errors = new List<string>();
        Validate(schema, message, "$", errors);
        return errors;
    }

    private static void Validate(JsonElement schema, JsonElement value, string path, ICollection<string> errors)
    {
        if (schema.TryGetProperty("type", out var types) && !MatchesAnyType(types, value))
        {
            errors.Add($"{path}: value does not match the declared type.");
            return;
        }

        if (schema.TryGetProperty("const", out var constant) && value.GetRawText() != constant.GetRawText())
        {
            errors.Add($"{path}: value does not match the contract constant.");
        }

        if (schema.TryGetProperty("enum", out var values)
            && !values.EnumerateArray().Any(candidate => candidate.GetRawText() == value.GetRawText()))
        {
            errors.Add($"{path}: value is not a supported contract value.");
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            ValidateString(schema, value, path, errors);
        }

        if (value.ValueKind == JsonValueKind.Number && schema.TryGetProperty("minimum", out var minimum)
            && value.GetDouble() < minimum.GetDouble())
        {
            errors.Add($"{path}: value is below the contract minimum.");
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            ValidateObject(schema, value, path, errors);
        }
    }

    private static void ValidateString(JsonElement schema, JsonElement value, string path, ICollection<string> errors)
    {
        var text = value.GetString() ?? string.Empty;
        if (schema.TryGetProperty("minLength", out var minimumLength) && text.Length < minimumLength.GetInt32())
        {
            errors.Add($"{path}: string is shorter than the contract minimum.");
        }

        if (!schema.TryGetProperty("format", out var format))
        {
            return;
        }

        var isValid = format.GetString() switch
        {
            "uuid" => Guid.TryParse(text, out _),
            "date-time" => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _),
            _ => true,
        };
        if (!isValid)
        {
            errors.Add($"{path}: string does not match the contract format.");
        }
    }

    private static void ValidateObject(JsonElement schema, JsonElement value, string path, ICollection<string> errors)
    {
        if (!schema.TryGetProperty("properties", out var properties))
        {
            return;
        }

        if (schema.TryGetProperty("required", out var required))
        {
            foreach (var name in required.EnumerateArray().Select(item => item.GetString() ?? string.Empty))
            {
                if (!value.TryGetProperty(name, out _))
                {
                    errors.Add($"{path}.{name}: required by the contract.");
                }
            }
        }

        var allowsAdditionalProperties = !schema.TryGetProperty("additionalProperties", out var additional)
            || additional.ValueKind != JsonValueKind.False;
        foreach (var property in value.EnumerateObject())
        {
            if (!properties.TryGetProperty(property.Name, out var propertySchema))
            {
                if (!allowsAdditionalProperties)
                {
                    errors.Add($"{path}.{property.Name}: property is not allowed by the contract.");
                }

                continue;
            }

            Validate(propertySchema, property.Value, $"{path}.{property.Name}", errors);
        }
    }

    private static bool MatchesAnyType(JsonElement types, JsonElement value) => types.ValueKind switch
    {
        JsonValueKind.String => MatchesType(types.GetString() ?? string.Empty, value),
        JsonValueKind.Array => types.EnumerateArray().Any(type => MatchesType(type.GetString() ?? string.Empty, value)),
        _ => true,
    };

    private static bool MatchesType(string type, JsonElement value) => type switch
    {
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null,
        "number" => value.ValueKind == JsonValueKind.Number,
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
        _ => true,
    };
}
