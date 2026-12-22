using System.Collections.Immutable;
using System.Text.Json;

namespace MCPGateway.Configuration;

// Paths use only contract names and numeric indexes. Neither parser messages nor
// attacker-controlled property names and values are safe to return on failure.
internal readonly record struct Field(JsonElement Element, string Path)
{
    internal bool Missing => Element.ValueKind == JsonValueKind.Undefined;

    internal ConfigurationException Error(string reason = "invalid or missing field") => new(Path, reason);

    internal void Object(params ReadOnlySpan<string> names)
    {
        if (Element.ValueKind != JsonValueKind.Object)
            throw Error("expected an object");

        var seen = new HashSet<string>();
        foreach (var item in Element.EnumerateObject())
        {
            string name;
            try
            {
                name = item.Name;
            }
            catch (InvalidOperationException)
            {
                throw Error("malformed property name");
            }
            if (!names.Contains(name))
                throw Error("unknown property");
            if (!seen.Add(name))
                throw this[name].Error("duplicate property");
            if (item.Value.ValueKind == JsonValueKind.Null)
                throw this[name].Error("null is not allowed");
        }
    }

    internal Field this[string name]
    {
        get
        {
            try
            {
                return new(!Missing && Element.TryGetProperty(name, out var value) ? value : default, $"{Path}.{name}");
            }
            catch (InvalidOperationException)
            {
                // Looking up a discriminator can decode names before Object validates them.
                throw Error("malformed property name");
            }
        }
    }

    internal string Text()
    {
        try
        {
            if (Element.ValueKind != JsonValueKind.String || Element.GetString() is not { } value ||
                string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
                throw Error();
            return value;
        }
        catch (InvalidOperationException)
        {
            // JsonDocument defers decoding escaped Unicode until a field is read.
            throw Error("malformed string");
        }
    }

    internal string Token()
    {
        var value = Text();
        return value.Any(char.IsWhiteSpace) ? throw Error() : value;
    }

    internal string Identifier() => Identifier(allowDots: false);

    internal string IdentifierWithDots() => Identifier(allowDots: true);

    private string Identifier(bool allowDots)
    {
        var value = Token();
        if (!IsIdentifier(value, allowDots))
            throw Error();
        return value;
    }

    internal static bool IsIdentifier(string value, bool allowDots = false) =>
        !(value.Length is 0 or > 64 || !char.IsAsciiLetterOrDigit(value[0]) ||
            value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' && !(allowDots && c == '.')));

    internal bool Boolean() => Element.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw Error()
    };

    internal ImmutableArray<T> List<T>(Func<Field, T> convert, bool optional = false, bool allowEmpty = false)
    {
        if (Missing && optional)
            return [];
        if (Element.ValueKind != JsonValueKind.Array || (!allowEmpty && Element.GetArrayLength() == 0))
            throw Error("invalid or missing list");

        var items = ImmutableArray.CreateBuilder<T>(Element.GetArrayLength());
        var seen = new HashSet<T>();
        foreach (var value in Element.EnumerateArray())
        {
            var item = new Field(value, $"{Path}[{items.Count}]");
            var converted = convert(item);
            if (!seen.Add(converted))
                throw item.Error("duplicate entry");
            items.Add(converted);
        }
        return items.MoveToImmutable();
    }

    internal static bool IsId(string id) => id.Length is > 0 and <= 64 && id[0] != '-' && id[^1] != '-' &&
        !id.Contains("--", StringComparison.Ordinal) && id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    internal Guid GuidValue() => GuidValue(Token(), this);

    internal static Guid GuidValue(string token, Field field) =>
        Guid.TryParseExact(token, "D", out var value) && value != Guid.Empty &&
        token.Equals(value.ToString("D"), StringComparison.OrdinalIgnoreCase) ? value : throw field.Error();
}
