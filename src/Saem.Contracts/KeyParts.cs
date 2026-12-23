using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Saem.Contracts;

/// <summary>
/// What a source system names an entity by: one text or, where only several columns together name it (an order line's id and an
/// operation number), one text for each, in the declared order. The same shape names the columns of a key, the fields a relation
/// follows and the values they hold. On the wire one is a string and several are an array of strings.
/// </summary>
[JsonConverter(typeof(Converter))]
public sealed class KeyParts : IReadOnlyList<string>, IEquatable<KeyParts>
{
    private static readonly JsonWriterOptions TextOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string[] _parts;

    /// <summary>One text.</summary>
    public KeyParts(string part)
    {
        ArgumentNullException.ThrowIfNull(part);
        _parts = [part];
        Text = part;
    }

    /// <summary>One text for each part, in order. A key of one part is that part, however it was given.</summary>
    /// <exception cref="ArgumentException">There is no part, or one of them is missing.</exception>
    public KeyParts(IEnumerable<string> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        _parts = [.. parts];
        if (_parts.Length == 0 || _parts.Any(p => p is null))
        {
            throw new ArgumentException("A key is one text or several, each of them given.", nameof(parts));
        }

        Text = _parts.Length == 1 ? _parts[0] : Written(_parts);
    }

    /// <summary>
    /// The key as one text: itself, or the parts of several as a JSON array without spaces, which no choice of a separator can
    /// make ambiguous. Two keys of one entity type have the same text only when they are the same key.
    /// </summary>
    public string Text { get; }

    /// <inheritdoc />
    public int Count => _parts.Length;

    /// <inheritdoc />
    public string this[int index] => _parts[index];

    /// <summary>The key of <paramref name="count"/> parts that <paramref name="text"/> is the <see cref="Text"/> of; null when it is that of no such key.</summary>
    public static KeyParts? Read(string text, int count)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (count == 1)
        {
            return new KeyParts(text);
        }

        try
        {
            using var written = JsonDocument.Parse(text);
            return written.RootElement.ValueKind == JsonValueKind.Array
                && written.RootElement.GetArrayLength() == count
                && written.RootElement.EnumerateArray().All(p => p.ValueKind == JsonValueKind.String)
                    ? new KeyParts(written.RootElement.EnumerateArray().Select(p => p.GetString()!))
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>One text is a key of one part.</summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(part))]
    public static implicit operator KeyParts?(string? part) => part is null ? null : new KeyParts(part);

    /// <summary>Whether both are the same parts in the same order.</summary>
    public static bool operator ==(KeyParts? left, KeyParts? right) => left is null ? right is null : left.Equals(right);

    /// <summary>Whether the two differ in a part or in their order.</summary>
    public static bool operator !=(KeyParts? left, KeyParts? right) => !(left == right);

    /// <inheritdoc />
    public bool Equals(KeyParts? other) => other is not null && _parts.AsSpan().SequenceEqual(other._parts);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as KeyParts);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(_parts.Length, StringComparer.Ordinal.GetHashCode(Text));

    /// <inheritdoc />
    public IEnumerator<string> GetEnumerator() => ((IEnumerable<string>)_parts).GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>The parts as a message to a person names them, with a comma between; what is stored or compared is <see cref="Text"/>.</summary>
    public override string ToString() => string.Join(", ", _parts);

    private static string Written(string[] parts)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, TextOptions))
        {
            Write(writer, parts);
        }

        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void Write(Utf8JsonWriter writer, string[] parts)
    {
        writer.WriteStartArray();
        foreach (var part in parts)
        {
            writer.WriteStringValue(part);
        }

        writer.WriteEndArray();
    }

    /// <summary>Reads and writes one part as a string and several as an array of strings.</summary>
    public sealed class Converter : JsonConverter<KeyParts>
    {
        /// <inheritdoc />
        public override KeyParts Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                return new KeyParts(reader.GetString()!);
            }

            if (reader.TokenType != JsonTokenType.StartArray)
            {
                throw new JsonException("A key is a string, or an array of strings where several parts together make it.");
            }

            var parts = new List<string>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                parts.Add(reader.TokenType == JsonTokenType.String
                    ? reader.GetString()!
                    : throw new JsonException("Each part of a key is a string."));
            }

            return parts.Count == 0 ? throw new JsonException("A key has at least one part.") : new KeyParts(parts);
        }

        /// <inheritdoc />
        public override void Write(Utf8JsonWriter writer, KeyParts value, JsonSerializerOptions options)
        {
            ArgumentNullException.ThrowIfNull(writer);
            ArgumentNullException.ThrowIfNull(value);
            if (value.Count == 1)
            {
                writer.WriteStringValue(value.Text);
            }
            else
            {
                KeyParts.Write(writer, value._parts);
            }
        }
    }
}
